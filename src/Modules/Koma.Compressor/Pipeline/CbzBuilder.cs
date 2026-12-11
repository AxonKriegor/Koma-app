using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading.Channels;
using Koma.Cbz;
using Koma.Cbz.Optimize;
using Koma.Contracts.Compressor;
using Koma.Core.Imaging;
using Koma.Core.IO;
using Koma.Formats;
using Koma.Formats.Pdf;

namespace Koma.Compressor.Pipeline;

/// <summary>
/// Hace un CBZ: las imágenes en orden de páginas (la primera es la portada: va primera en el ZIP, con el nombre más bajo
/// y marcada en ComicInfo.xml), comprimidas en paralelo con todos los núcleos, escritas en un .part, comprobadas
/// (se vuelve a leer cada página y su CRC) y solo entonces con su nombre final.
/// </summary>
/// <remarks>
/// <para>Tubería sobre las piezas comunes de Koma: las páginas
/// salen de un <see cref="IPageSource"/> (carpeta, ZIP por streaming, RAR/7z/TAR, PDF), cada una pasa por
/// <see cref="PageOptimizer"/> (la misma tubería que los capítulos, D-06) y el archivo lo escribe <see cref="CbzWriter"/>.
/// El bucle: un lector, en orden y con turno de disco (lo más rápido en un disco mecánico), y todos los
/// núcleos comprimiendo lo ya leído.</para>
/// <para>Regla de chapter.json (D-06): un capítulo con chapter.json conserva los nombres de sus páginas (el manifiesto
/// las anota por su nombre); solo pasa a WebP si se pide expresamente (<see cref="BuildOptions.WebpForChapters"/>), sin
/// cortar tiras, y entonces el chapter.json se pone al día y lleva <c>optimizedQuality</c>.</para>
/// </remarks>
public static class CbzBuilder
{
    public static Task<BuildResult> BuildAsync(CbzJob job, BuildOptions o, SemaphoreSlim cpu, IProgress<BuildProgress>? progress = null,
        CancellationToken ct = default) => BuildAsync(job, o, cpu, PipelineEnvironment.Default, progress, ct);

    public static async Task<BuildResult> BuildAsync(CbzJob job, BuildOptions o, SemaphoreSlim cpu, PipelineEnvironment env,
        IProgress<BuildProgress>? progress = null, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var final = job.Output;
        if (!job.InPlace && File.Exists(final))
        {
            switch (o.Existing)
            {
                case ExistingFileMode.Skip:
                    return new BuildResult(final, 0, 0, new FileInfo(final).Length, 0, 0, sw.Elapsed, Skipped: true);
                case ExistingFileMode.KeepBoth:
                    final = CbzWriter.Unique(final);
                    break;
            }
        }
        progress?.Report(new BuildProgress(0, 0, "Esperando el disco…"));
        IPageSource source;
        using (await GateAsync(env, job.Source, ct))
        {
            progress?.Report(new BuildProgress(0, 0, "Leyendo…"));
            source = await OpenAsync(job, env, ct);
        }
        Built built;
        try
        {
            built = await ReadAndCompressAsync(job, o, cpu, env, source, progress, ct);
        }
        finally
        {
            // Antes de escribir: un .cbz rehecho en su sitio no puede seguir abierto.
            await source.DisposeAsync();
        }

        progress?.Report(new BuildProgress(built.PageCount, built.PageCount, "Guardando…"));
        string part;
        using (await GateAsync(env, final, ct, write: true))
        {
            part = await Task.Run(() => CbzWriter.WritePart(final, built.Entries), ct);
        }
        // La comprobación (CPU, el archivo recién escrito está en la caché) ya no retiene el disco: otro lee mientras.
        progress?.Report(new BuildProgress(built.PageCount, built.PageCount, "Comprobando…"));
        // Un .cbz rehecho en su sitio con páginas en WebP: el original va a la papelera (no se pisa).
        var recycle = job.InPlace && built.Webp > 0 && o.Recycle is not null && File.Exists(final);
        await Task.Run(() => CbzWriter.FinishPart(part, final, built.Entries, recycle ? () => o.Recycle!(final) : null), CancellationToken.None);
        return new BuildResult(final, built.PageCount, built.InputBytes, new FileInfo(final).Length, built.Deflated, built.PngOptimized, sw.Elapsed,
            Webp: built.Webp, Recycled: recycle, PdfOriginal: built.PdfOriginal, Strips: built.Strips, KeptNames: built.KeptNames);
    }

    private sealed record Built(List<ZipEntryData> Entries, int PageCount, long InputBytes, int Deflated, int PngOptimized, int Webp, int PdfOriginal,
        int Strips, bool KeptNames);

    /// <summary>Lo que llega del lector: bytes leídos, o una página de PDF dibujada aquí, o una ya codificada por un ayudante (Final).</summary>
    private readonly record struct Item(int Index, byte[] Bytes, PdfBitmap? Drawn, bool Final);

    private static async Task<Built> ReadAndCompressAsync(CbzJob job, BuildOptions o, SemaphoreSlim cpu, PipelineEnvironment env, IPageSource source,
        IProgress<BuildProgress>? progress, CancellationToken ct)
    {
        var pages = source.Pages;
        if (pages.Count == 0)
        {
            throw new InvalidOperationException("No tiene imágenes.");
        }
        var pdf = source as PdfPageSource;
        var chapterJson = source.Metadata?.ChapterJson;
        var keepNames = chapterJson is not null;
        // Las páginas de un PDF siempre se numeran (no tienen nombre propio).
        var stems = Stems(pages, (o.Renumber || pdf is not null) && !keepNames);
        var manifest = keepNames ? ChapterManifest.Parse(chapterJson!) : null;
        var webpQuality = WebpQualityFor(o, keepNames, manifest, pages, stems);
        // Un capítulo nunca se corta en partes: el número de cada página tiene que seguir siendo el mismo.
        var splitStrips = o.SplitStrips && !keepNames;
        var renamed = new string?[pages.Count];

        // Lo que sale de cada página: una entrada, o varias si es una tira cortada en partes.
        var entries = new ZipEntryData[pages.Count][];
        int done = 0, deflated = 0, optimized = 0, webps = 0, pdfOriginals = 0, strips = 0;
        var reportEvery = Math.Max(1, pages.Count / 40);

        // Un lector, en orden (lo más rápido en un disco mecánico), y todos los núcleos comprimiendo lo ya leído.
        // De un PDF pueden llegar páginas ya dibujadas (más pesadas en memoria): menos en espera.
        var queue = Channel.CreateBounded<Item>(new BoundedChannelOptions(
            pdf is null ? Math.Max(16, Environment.ProcessorCount * 2) : Math.Max(4, Environment.ProcessorCount / 2))
        {
            SingleWriter = pdf is null,
            FullMode = BoundedChannelFullMode.Wait,
        });
        // Si un trabajador falla, el lector no se queda esperando lugar en la fila.
        using var stopReader = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var rt = stopReader.Token;
        var reader = Task.Run(async () =>
        {
            try
            {
                if (pdf is not null)
                {
                    pdfOriginals = await ReadPdfAsync(pdf, job, env, webpQuality, queue.Writer, rt);
                }
                else
                {
                    using (await GateAsync(env, job.Source, rt))
                    {
                        for (var i = 0; i < pages.Count; i++)
                        {
                            byte[] bytes;
                            await using (var s = await source.OpenAsync(i, rt)) bytes = await ReadAllAsync(s, rt);
                            await queue.Writer.WriteAsync(new Item(i, bytes, null, false), rt);
                        }
                    }
                }
                queue.Writer.Complete();
            }
            catch (Exception e)
            {
                queue.Writer.Complete(e);
                throw;
            }
        }, rt);
        var workers = Enumerable.Range(0, Environment.ProcessorCount).Select(_ => Task.Run(async () =>
        {
            try
            {
                await Work();
            }
            catch
            {
                stopReader.Cancel();
                throw;
            }
        }, ct)).ToList();
        async Task Work()
        {
            await foreach (var item in queue.Reader.ReadAllAsync(ct))
            {
                await cpu.WaitAsync(ct);
                try
                {
                    var i = item.Index;
                    var read = item.Bytes;
                    var bytes = read;
                    // Página de PDF dibujada aquí: en WebP, o en JPEG de calidad alta si no se pidió WebP.
                    if (item.Drawn is { } drawn) bytes = PipelineEnvironment.PdfEncoder(drawn, webpQuality);
                    var drawnPdf = item.Drawn is not null || item.Final;
                    var format = ImageFormat.Detect(bytes);
                    if (drawnPdf && format == "webp") Interlocked.Increment(ref webps);
                    var from = drawnPdf ? "pdf" : format ?? Path.GetExtension(pages[i].Name).TrimStart('.').ToLowerInvariant();
                    // (una página de PDF dibujada ya está en su formato final)
                    IReadOnlyList<byte[]> parts = [bytes];
                    var converted = false;
                    if (!drawnPdf)
                    {
                        var r = PageOptimizer.Process(bytes, webpQuality, o.OptimizePng, splitStrips);
                        parts = r.Parts;
                        format = r.Format ?? format;
                        switch (r.Change)
                        {
                            case PageChange.Webp:
                                converted = true;
                                Interlocked.Increment(ref webps);
                                break;
                            case PageChange.Strip:
                                converted = true;
                                Interlocked.Increment(ref webps);
                                Interlocked.Increment(ref strips);
                                break;
                            case PageChange.Png:
                                Interlocked.Increment(ref optimized);
                                break;
                        }
                    }
                    var ext = format is null ? Path.GetExtension(pages[i].Name).ToLowerInvariant() : "." + format;
                    var original = pages[i].Name;
                    var name = stems[i] is { } stem ? stem + ext
                        : format == "webp" && (!keepNames || converted) ? Path.ChangeExtension(original, ".webp") : original;
                    if (keepNames && converted) renamed[i] = name;
                    // Las partes de una tira: «005_01.webp», «005_02.webp»… (en orden natural, detrás de la 004).
                    IReadOnlyList<string> partNames = parts.Count == 1 ? [name] : PageOptimizer.PartNames(name, parts.Count, ext);
                    var packed = new ZipEntryData[parts.Count];
                    for (var k = 0; k < parts.Count; k++)
                    {
                        var (entry, isDeflated) = EntryPacker.Pack(partNames[k], parts[k], o.Compression, pages[i].Modified == DateTime.MinValue ? DateTime.Now : pages[i].Modified);
                        if (isDeflated) Interlocked.Increment(ref deflated);
                        packed[k] = entry;
                    }
                    entries[i] = packed;
                    o.OnPage?.Invoke(new PageDone(job.Name, packed[0].Name, from, drawnPdf ? 0 : read.LongLength, ext.TrimStart('.'),
                        packed.Sum(e => e.Data.LongLength), packed.Length));
                    var n = Interlocked.Increment(ref done);
                    // Unas 40 veces por CBZ (no por página): con muchos a la vez, la ventana no se satura.
                    if (n == pages.Count || n % reportEvery == 0) progress?.Report(new BuildProgress(n, pages.Count, "Comprimiendo…"));
                }
                finally
                {
                    cpu.Release();
                }
            }
        }
        var tasks = workers.Append(reader).ToList();
        try
        {
            await Task.WhenAll(tasks);
        }
        catch when (!ct.IsCancellationRequested
            && tasks.Select(t => t.Exception?.InnerException).FirstOrDefault(e => e is not null and not OperationCanceledException) is { } real)
        {
            ExceptionDispatchInfo.Throw(real); // el error de verdad, no el corte del lector que provocó
        }

        // En un 7z o un RAR sólido, el ComicInfo.xml llega cuando la extracción pasa por él (suele ir al final).
        if (source is ArchivePageSource { Cached: true } archive) await archive.Extracted;
        var all = entries.SelectMany(e => e).ToList();
        var pageCount = all.Count;
        var modified = DateTime.Now;
        if (chapterJson is not null)
        {
            var json = chapterJson;
            if (manifest is not null && renamed.Any(r => r is not null))
            {
                // Páginas pasadas a WebP: el manifiesto anota su nombre y su peso nuevos, y con qué calidad se optimizó.
                for (var i = 0; i < pages.Count; i++)
                {
                    if (renamed[i] is { } now && ChapterArchive.PageIndex(Path.GetFileName(pages[i].Name)) is { } index)
                        manifest.RenamePage(index, Path.GetFileName(now), entries[i][0].Size);
                }
                manifest.Data[ChapterManifest.QualityKey] = webpQuality;
                manifest.Data["optimizedAt"] = ChapterManifest.Now();
                json = manifest.ToJson();
            }
            all.Add(EntryPacker.Pack(ChapterManifest.FileName, new UTF8Encoding(false).GetBytes(json), CompressionMode.Best, modified).Entry);
        }
        var guess = o.GuessInfo && job.Info is null ? GuessFor(job) : null;
        var xml = ComicInfo.Build(source.Metadata?.ComicInfoXml, job.Name, all.Take(pageCount).Select(e => e.Size).ToList(), set: job.Info, fill: guess);
        all.Add(EntryPacker.Pack(ComicInfo.FileName, new UTF8Encoding(false).GetBytes(xml), CompressionMode.Best, modified).Entry);

        var inputBytes = InputBytes(job, source);
        return new Built(all, pageCount, inputBytes, deflated, optimized, webps, pdfOriginals, strips, keepNames);
    }

    /// <summary>
    /// A WebP no: sin calidad pedida; un capítulo con chapter.json, salvo que se pida expresamente (y no si ya se optimizó
    /// con esa calidad o una menor); y si dos páginas quedarían con el mismo nombre («001.jpg» y «001.png» → «001.webp»).
    /// </summary>
    private static int? WebpQualityFor(BuildOptions o, bool keepNames, ChapterManifest? manifest, IReadOnlyList<PageEntry> pages, string?[] stems)
    {
        if (o.WebpQuality is not { } q) return null;
        if (keepNames && (!o.WebpForChapters || manifest?.OptimizedQuality is { } done && done <= q)) return null;
        var distinct = stems.All(s => s is not null)
            || pages.Select(p => Path.ChangeExtension(p.Name, null)).Distinct(StringComparer.OrdinalIgnoreCase).Count() == pages.Count;
        return distinct ? q : null;
    }

    /// <summary>
    /// Un PDF ya está en memoria: no ocupa el disco. Las páginas escaneadas van con su foto original (al instante); las demás
    /// se dibujan, repartidas entre procesos ayudantes si son varias (y lo que no llegue de ellos, aquí).
    /// </summary>
    private static async Task<int> ReadPdfAsync(PdfPageSource pdf, CbzJob job, PipelineEnvironment env, int? webpQuality, ChannelWriter<Item> writer,
        CancellationToken rt)
    {
        var doc = pdf.Document;
        var draw = new List<int>();
        var originals = new List<(int, byte[])>();
        for (var i = 0; i < pdf.Count; i++)
        {
            rt.ThrowIfCancellationRequested();
            if (doc.Original(i) is { } jpeg) originals.Add((i, jpeg));
            else draw.Add(i);
        }
        var sendOriginals = Task.Run(async () =>
        {
            foreach (var (i, jpeg) in originals) await writer.WriteAsync(new Item(i, jpeg, null, false), rt);
        }, rt);
        var rest = env.Helpers is { } helpers && draw.Count >= PdfHelperLauncher.MinPagesForHelpers
            ? await helpers.RenderAsync(job.Source, draw, webpQuality, (i, b) => writer.WriteAsync(new Item(i, b, null, true), rt), rt)
            : draw;
        // Se dibujan aquí, de a una (PDFium no admite más en un proceso) y se codifican en los trabajadores.
        foreach (var i in rest) await writer.WriteAsync(new Item(i, [], await Task.Run(() => doc.Render(i), rt), false), rt);
        await sendOriginals;
        return originals.Count;
    }

    /// <summary>Lo que ocupaba el original: las imágenes, o el archivo comprimido.</summary>
    private static long InputBytes(CbzJob job, IPageSource source)
    {
        if (job.Kind == SourceKind.Archive && File.Exists(job.Source)) return new FileInfo(job.Source).Length;
        return source.Pages.Sum(p => p.Bytes);
    }

    private static async Task<IPageSource> OpenAsync(CbzJob job, PipelineEnvironment env, CancellationToken ct) => job.Kind switch
    {
        SourceKind.Folder or SourceKind.Files => FileListPageSource.Open(job),
        SourceKind.Volume => await VolumePageSource.OpenAsync(job.Name, job.Parts ?? [], env.SourceOptions, ct),
        _ => await PageSource.OpenAsync(job.Source, env.SourceOptions, ct),
    };

    private static async Task<byte[]> ReadAllAsync(Stream s, CancellationToken ct)
    {
        if (s is MemoryStream { Position: 0 } ms && ms.TryGetBuffer(out var buffer) && buffer.Offset == 0 && buffer.Count == buffer.Array!.Length)
            return buffer.Array;
        using var copy = new MemoryStream(s.CanSeek ? (int)Math.Min(int.MaxValue, s.Length) : 0);
        await s.CopyToAsync(copy, ct);
        return copy.ToArray();
    }

    private static async Task<IDisposable?> GateAsync(PipelineEnvironment env, string path, CancellationToken ct, bool write = false) =>
        env.UseDiskGate ? await DiskGate.EnterAsync(path, ct, write) : null;

    /// <summary>
    /// Serie, número y tomo según los nombres: el del CBZ y, si solo dice «Capítulo 12», el de la carpeta que lo
    /// contiene (la de la serie).
    /// </summary>
    internal static ComicMetadata? GuessFor(CbzJob job)
    {
        var parent = Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(job.Source).TrimEnd('\\', '/')));
        var guess = ComicInfo.Guess(job.Name, string.IsNullOrEmpty(parent) ? null : parent);
        return guess.IsEmpty ? null : guess;
    }

    /// <summary>
    /// Nombre de cada página sin extensión, o null para dejar el original. Con todas en una carpeta (aunque dentro del ZIP
    /// viniera en una subcarpeta), el CBZ queda plano: 001, 002… Si vienen de varias carpetas es un tomo: cada capítulo en
    /// su carpeta (sin la que tienen todas en común), numerado desde 001, y las sueltas delante como «000_001»…, así la
    /// portada es la primera en cualquier lector.
    /// </summary>
    internal static string?[] Stems(IReadOnlyList<PageEntry> pages, bool renumber)
    {
        var stems = new string?[pages.Count];
        if (!renumber) return stems;
        var dirs = pages.Select(p => PageOrder.FolderOf(p.Name)).ToList();
        var common = CommonDir(dirs.Distinct().ToList());
        var groups = dirs.Select((d, i) => (Dir: common.Length == 0 ? d : d.Length == common.Length ? "" : d[(common.Length + 1)..], Index: i))
            .GroupBy(x => x.Dir).ToList();
        var tomo = groups.Count > 1;
        foreach (var g in groups)
        {
            var list = g.ToList();
            var padding = Math.Max(3, list.Count.ToString().Length);
            for (var n = 0; n < list.Count; n++)
            {
                var number = (n + 1).ToString().PadLeft(padding, '0');
                stems[list[n].Index] = !tomo ? number : g.Key.Length == 0 ? "000_" + number : g.Key + "/" + number;
            }
        }
        return stems;
    }

    /// <summary>La carpeta que tienen en común todas (por partes completas: «Tomo 1/Cap 1» y «Tomo 1/Cap 2» → «Tomo 1»).</summary>
    private static string CommonDir(IReadOnlyList<string> dirs)
    {
        if (dirs.Count == 0 || dirs.Any(d => d.Length == 0)) return "";
        var parts = dirs[0].Split('/');
        var n = parts.Length;
        foreach (var d in dirs.Skip(1))
        {
            var p = d.Split('/');
            var k = 0;
            while (k < Math.Min(n, p.Length) && string.Equals(parts[k], p[k], StringComparison.OrdinalIgnoreCase)) k++;
            n = k;
        }
        return string.Join('/', parts.Take(n));
    }
}
