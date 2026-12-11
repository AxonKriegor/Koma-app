using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using Koma.Core.IO;
using Koma.Core.Text;
using SkiaSharp;

namespace Koma.Cbz;

/// <summary>Una página lista para el CBZ de un capítulo, ya con su nombre final («001.jpg»).</summary>
public sealed record ChapterPage(string Name, byte[] Data, DateTime Modified);

/// <summary>
/// Capítulo guardado como un único .cbz (ZIP sin compresión):
/// <code>
///   001.webp, 002.jpg, …   páginas con su número original (sin comprimir)
///   chapter.json           el manifiesto (metadatos, páginas, excludedPages)
///   ComicInfo.xml          metadatos para otros lectores de cómics
/// </code>
/// Todas las escrituras pasan por <see cref="CbzWriter"/> (.part → CRC → renombrar).
/// </summary>
/// <remarks>
/// API: Pack, Extract, Rewrite, WriteAll y BuildClean. Escribe con <c>ZipWriter</c>, comprueba cada entrada por CRC y
/// el ComicInfo.xml lleva &lt;Pages&gt; con la
/// portada y conserva lo que tuviera el anterior.
/// </remarks>
public static partial class ChapterArchive
{
    [GeneratedRegex(@"^(\d+)\.(jpg|png|webp|gif|avif|bmp|jpeg)$", RegexOptions.IgnoreCase)]
    public static partial Regex PageName();

    /// <summary>Número de página de un nombre plano («007.webp» → 7), o null si no es una página de capítulo.</summary>
    public static int? PageIndex(string name) =>
        PageName().Match(name) is { Success: true } m && int.TryParse(m.Groups[1].ValueSpan, out var i) ? i : null;

    public static ChapterManifest? ReadManifest(string cbz)
    {
        try
        {
            using var zip = ZipFile.OpenRead(cbz);
            var entry = zip.GetEntry(ChapterManifest.FileName);
            if (entry is null)
            {
                return null;
            }
            using var s = entry.Open();
            return ChapterManifest.Parse(s);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// El empaquetado atómico de un capítulo: las páginas (sin comprimir), chapter.json y
    /// ComicInfo.xml, en un .part comprobado que luego reemplaza a <paramref name="cbz"/>.
    /// </summary>
    /// <param name="manifest">Sin manifiesto solo van las páginas (un CBZ ajeno).</param>
    /// <param name="comicInfo">El ComicInfo.xml anterior: lo que no sale del manifiesto se conserva.</param>
    /// <param name="extras">Otras entradas que se copian tal cual (comprimidas si ganan).</param>
    public static void Pack(string cbz, IReadOnlyList<ChapterPage> pages, ChapterManifest? manifest, string? comicInfo = null,
        IReadOnlyList<ChapterPage>? extras = null)
    {
        var entries = new List<ZipEntryData>(pages.Count + 2 + (extras?.Count ?? 0));
        foreach (var p in pages) entries.Add(EntryPacker.Stored(p.Name, p.Data, p.Modified));
        foreach (var e in extras ?? []) entries.Add(EntryPacker.Pack(e.Name, e.Data, CompressionMode.Best, e.Modified).Entry);
        if (manifest is not null)
        {
            var now = DateTime.Now;
            entries.Add(Text(ChapterManifest.FileName, manifest.ToJson(), now));
            var images = pages.Where(p => Core.Imaging.ImageFormat.IsImageName(p.Name)).Select(p => (p.Name, p.Data.LongLength)).ToList();
            entries.Add(Text(ComicInfo.FileName, ComicInfo.FromManifest(manifest, images, comicInfo), now));
        }
        CbzWriter.WriteVerified(cbz, entries);
        CbzWriter.Touch(Path.GetDirectoryName(Path.GetFullPath(cbz))!); // el índice de la biblioteca relee la carpeta del manga
    }

    /// <summary>
    /// Empaqueta la carpeta de trabajo (páginas + chapter.json) en el CBZ. Se escribe en .part y solo reemplaza el
    /// destino tras comprobar el ZIP.
    /// </summary>
    /// <returns>Páginas empaquetadas.</returns>
    public static int Pack(string dir, string cbz, ChapterManifest? manifest)
    {
        manifest ??= ChapterManifest.Load(Path.Combine(dir, ChapterManifest.FileName));
        var names = Directory.EnumerateFiles(dir).Select(Path.GetFileName).OfType<string>()
            .Where(n => PageName().IsMatch(n)).OrderBy(n => n, NaturalComparer.Instance).ToList();
        if (names.Count == 0 && manifest is null)
        {
            throw new InvalidOperationException("No hay páginas que empaquetar.");
        }
        var pages = names.Select(n =>
        {
            var file = Path.Combine(dir, n);
            return new ChapterPage(n, DiskGate.ReadAll(file), File.GetLastWriteTime(file));
        }).ToList();
        var info = Path.Combine(dir, ComicInfo.FileName);
        Pack(cbz, pages, manifest, File.Exists(info) ? File.ReadAllText(info) : null);
        return pages.Count;
    }

    /// <summary>Extrae las páginas (y el chapter.json) a una carpeta de trabajo. Solo nombres planos: sin «zip slip».</summary>
    public static int Extract(string cbz, string dir)
    {
        Directory.CreateDirectory(dir);
        var n = 0;
        using var zip = ZipFile.OpenRead(cbz);
        foreach (var e in zip.Entries)
        {
            var isPage = PageName().IsMatch(e.FullName);
            if (isPage || e.FullName == ChapterManifest.FileName)
            {
                e.ExtractToFile(Path.Combine(dir, e.FullName), overwrite: true);
                if (isPage) n++;
            }
        }
        return n;
    }

    /// <summary>
    /// Reescribe el CBZ con otro <c>chapter.json</c> (y su ComicInfo.xml) y sin las entradas indicadas (páginas
    /// borradas). Se escribe en .part y solo reemplaza el original tras comprobarlo.
    /// </summary>
    /// <returns>Entradas quitadas.</returns>
    public static int Rewrite(string cbz, ChapterManifest manifest, IReadOnlyCollection<string> drop)
    {
        var pages = new List<ChapterPage>();
        var extras = new List<ChapterPage>();
        string? info = null;
        var removed = 0;
        using (var reader = CbzReader.Open(cbz))
        {
            foreach (var e in reader.Entries)
            {
                if (e.Name == ChapterManifest.FileName) continue;
                if (e.Name == ComicInfo.FileName)
                {
                    info = reader.ReadText(e);
                    continue;
                }
                if (drop.Contains(e.Name))
                {
                    removed++;
                    continue;
                }
                var item = new ChapterPage(e.Name, reader.ReadEntry(e), e.Modified);
                (PageName().IsMatch(e.Name) ? pages : extras).Add(item);
            }
        }
        Pack(cbz, pages, manifest, info, extras);
        return removed;
    }

    /// <summary>
    /// Reescribe el CBZ entero con estas páginas (ya con su nombre final, «001.jpg»…) y este <c>chapter.json</c>: la
    /// edición del capítulo (páginas agregadas, insertadas o movidas). Se escribe en .part y solo reemplaza el original
    /// tras comprobarlo.
    /// </summary>
    public static void WriteAll(string cbz, ChapterManifest manifest, IReadOnlyList<(string Name, byte[] Bytes)> pages)
    {
        string? info = null;
        if (File.Exists(cbz))
        {
            try
            {
                using var reader = CbzReader.Open(cbz);
                info = reader.ComicInfoXml();
            }
            catch (InvalidDataException)
            {
                // dañado: se rehace sin lo anterior
            }
        }
        var now = DateTime.Now;
        Pack(cbz, pages.Select(p => new ChapterPage(p.Name, p.Bytes, now)).ToList(), manifest, info);
    }

    /// <summary>
    /// CBZ «limpio» para exportar (como CbzBuilder::buildFrom de PHP): solo las páginas válidas en orden, renumeradas 001,
    /// 002…, sin las quitadas, con ComicInfo.xml y sin chapter.json.
    /// </summary>
    /// <param name="convertWebp">WebP → JPG (calidad 92) dentro del CBZ, para lectores antiguos.</param>
    /// <param name="comment">Comentario del ZIP (la exportación guarda ahí de qué versión del capítulo salió).</param>
    /// <returns>Páginas del CBZ.</returns>
    public static int BuildClean(LoadedChapter chapter, VerificationReport report, bool allowIncomplete, string output, bool convertWebp,
        string? comment = null, int maxParallelism = 0)
    {
        if (report.ValidFiles.Count == 0)
        {
            throw new InvalidOperationException("No hay páginas válidas para crear el CBZ.");
        }
        if (!allowIncomplete && !report.Complete)
        {
            var missing = string.Join(", ", report.Missing.Take(5));
            throw new InvalidOperationException($"El capítulo está incompleto{(missing.Length > 0 ? $" ({missing})" : "")}. Repáralo antes de crear el CBZ.");
        }
        var manifest = chapter.Manifest is { } m ? new ChapterManifest((System.Text.Json.Nodes.JsonObject)m.DeepClone()) : new ChapterManifest([]);
        var padding = Math.Max(3, report.ValidFiles.Count.ToString().Length);
        var files = report.ValidFiles.Values.ToList();
        // Páginas ya en memoria: convertir WebP a JPG es trabajo de CPU y se reparte entre los núcleos permitidos.
        var pages = new (byte[] Bytes, string Ext)[files.Count];
        try
        {
            Parallel.For(0, files.Count, new ParallelOptions { MaxDegreeOfParallelism = maxParallelism > 0 ? maxParallelism : Environment.ProcessorCount }, i =>
            {
                var bytes = chapter.Page(files[i]) ?? throw new InvalidOperationException("No se pudo leer " + files[i]);
                var ext = Path.GetExtension(files[i]).TrimStart('.').ToLowerInvariant();
                pages[i] = convertWebp && ext == "webp" && ToJpeg(bytes) is { } jpg ? (jpg, "jpg") : (bytes, ext);
            });
        }
        catch (AggregateException e) when (e.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e.InnerException);
        }
        var now = DateTime.Now;
        var entries = pages.Select((p, i) => EntryPacker.Stored((i + 1).ToString().PadLeft(padding, '0') + "." + p.Ext, p.Bytes, now)).ToList();
        var xml = ComicInfo.Build(null, manifest.Text("manga") ?? Path.GetFileNameWithoutExtension(output), entries.Select(e => e.Size).ToList(),
            ComicInfo.Metadata(manifest), setFields: ComicInfo.ManifestFields);
        entries.Add(Text(ComicInfo.FileName, xml, now));
        CbzWriter.WriteVerified(output, entries, comment);
        CbzWriter.Touch(Path.GetDirectoryName(Path.GetFullPath(output))!);
        return pages.Length;
    }

    /// <summary>Comentario del ZIP, o null si no se puede abrir.</summary>
    public static string? CommentOf(string cbz)
    {
        try
        {
            using var zip = ZipFile.OpenRead(cbz);
            return zip.Comment;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>WebP → JPG con SkiaSharp (null si no se pudo decodificar).</summary>
    public static byte[]? ToJpeg(byte[] image)
    {
        SKBitmap? decoded;
        try
        {
            decoded = SKBitmap.Decode(image);
        }
        catch (ArgumentException)
        {
            return null; // formato que SkiaSharp no reconoce (lanza en vez de devolver null)
        }
        using var bitmap = decoded;
        if (bitmap is null) return null;
        using var img = SKImage.FromBitmap(bitmap);
        using var data = img.Encode(SKEncodedImageFormat.Jpeg, 92);
        return data?.ToArray();
    }

    /// <summary>"Tensei Shitara Slime Datta Ken - Capitulo 145.cbz" (como CbzBuilder::fileName).</summary>
    public static string FileName(ChapterManifest m, string fallback)
    {
        var manga = m.Text("manga");
        var chapter = m.Text("chapter");
        return PathSanitizer.Segment(manga is not null && chapter is not null ? $"{manga} - Capitulo {chapter}" : fallback, 180) + ".cbz";
    }

    /// <inheritdoc cref="CbzWriter.Touch"/>
    public static void Touch(string dir) => CbzWriter.Touch(dir);

    /// <summary>Un archivo de texto UTF-8 sin BOM (chapter.json, ComicInfo.xml), comprimido si gana.</summary>
    private static ZipEntryData Text(string name, string text, DateTime modified) =>
        EntryPacker.Pack(name, new UTF8Encoding(false).GetBytes(text), CompressionMode.Best, modified).Entry;
}
