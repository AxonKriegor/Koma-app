using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using SkiaSharp;

namespace Koma.Cbz.Optimize;

/// <summary>Resultado de optimizar un capítulo.</summary>
/// <param name="Replaced">Se sustituyó por la versión optimizada (comprobada).</param>
/// <param name="Before">Bytes de las páginas antes.</param>
/// <param name="After">Bytes de las páginas después (o los que habría tenido si no compensaba).</param>
public sealed record OptimizeOutcome(bool Replaced, long Before, long After, int Pages, string Message)
{
    public long Saved => Replaced ? Math.Max(0, Before - After) : 0;
}

/// <summary>Estimación del ahorro de un capítulo con unas pocas páginas de muestra.</summary>
/// <param name="Total">Bytes de todas las páginas.</param>
/// <param name="EstimatedAfter">Bytes estimados tras optimizar (igual que Total si no compensaría).</param>
public sealed record OptimizeEstimate(long Total, long EstimatedAfter, bool AlreadyOptimized);

/// <summary>
/// Optimizar un capítulo ya guardado (.cbz o carpeta de capítulo) con la tubería única (<see cref="PageOptimizer"/>).
/// Siempre en una copia («.part»): se comprueba que cada página nueva se decodifica entera con las mismas medidas y que
/// están todas (CRC al escribir); solo entonces sustituye al original. Una página que en WebP ocupa más se deja como
/// estaba; GIF y AVIF no se tocan. Si el capítulo no ahorra al menos <see cref="OptimizeSettings.MinSavingPercent"/>, no
/// se cambia nada.
/// </summary>
/// <remarks>
/// <para>Regla de chapter.json (D-06): <b>los números de página no cambian</b> («001.jpg» pasa a «001.webp», nunca a otro
/// número ni en partes), así las páginas quitadas, las posiciones de lectura y los marcadores siguen valiendo. El
/// chapter.json se pone al día (nombre y peso de cada página que cambió) y se marca <c>optimizedQuality</c> (y
/// <c>optimizedAt</c>): no se vuelve a recomprimir a una calidad igual o mayor.</para>
/// <para>Recomprime con los codificadores del Compresor, también
/// optimiza sin pérdida los PNG que quedan en PNG, escribe con <see cref="CbzWriter"/> y conserva lo que tuviera el
/// ComicInfo.xml.</para>
/// </remarks>
public static class ChapterOptimizer
{
    /// <summary>En chapter.json: calidad con la que se optimizó.</summary>
    public const string QualityKey = ChapterManifest.QualityKey;

    private static readonly CultureInfo Es = CultureInfo.GetCultureInfo("es-ES");

    private sealed record Page(int Index, string Name, string NewName, byte[] Bytes, int Width, int Height, PageChange Change)
    {
        public bool Changed => Change != PageChange.None;
    }

    public static int? OptimizedQuality(JsonObject? manifest) =>
        manifest?[QualityKey] is JsonValue v && ChapterManifest.TryInt(v, out var q) ? q : null;

    /// <summary>¿Ya se optimizó con esta calidad o una menor? (solo lee el chapter.json).</summary>
    public static bool AlreadyOptimized(string path, int quality)
    {
        var manifest = path.EndsWith(".cbz", StringComparison.OrdinalIgnoreCase)
            ? ChapterArchive.ReadManifest(path)
            : ChapterManifest.Load(Path.Combine(path, ChapterManifest.FileName));
        return OptimizedQuality(manifest?.Data) is { } q && q <= quality;
    }

    /// <summary>Estima el ahorro recomprimiendo como mucho <paramref name="samplePages"/> páginas repartidas por el capítulo.</summary>
    public static OptimizeEstimate Estimate(string path, OptimizeSettings settings, int samplePages = 4)
    {
        var loaded = LoadedChapter.Load(path);
        var files = loaded.Pages.SelectMany(kv => kv.Value).ToList();
        var total = files.Sum(f => (long)(loaded.Page(f)?.Length ?? 0));
        if (settings.Quality is not { } quality) return new OptimizeEstimate(total, total, false);
        if (OptimizedQuality(loaded.Manifest) is { } q && q <= quality) return new OptimizeEstimate(total, total, true);
        if (files.Count == 0 || total == 0) return new OptimizeEstimate(total, total, false);
        var step = Math.Max(1, files.Count / Math.Max(1, samplePages));
        long before = 0, after = 0;
        for (var i = 0; i < files.Count && i / step < samplePages; i += step)
        {
            var bytes = loaded.Page(files[i])!;
            before += bytes.Length;
            after += PageOptimizer.Process(bytes, quality, settings.OptimizePng, splitStrips: false).After;
        }
        if (before == 0) return new OptimizeEstimate(total, total, false);
        var estimated = (long)(total * (after / (double)before));
        return new OptimizeEstimate(total, settings.Worthwhile(total, estimated) ? estimated : total, false);
    }

    /// <summary>Porcentaje ahorrado (0–100).</summary>
    public static double Saving(long before, long after) => OptimizeSettings.Saving(before, after);

    /// <param name="minBytes">Tamaño mínimo de una página válida (la verificación).</param>
    public static OptimizeOutcome Optimize(string path, OptimizeSettings settings, int minBytes = 1024, CancellationToken ct = default)
    {
        if (settings.Quality is not { } quality) throw new ArgumentException("Falta la calidad WebP.", nameof(settings));
        var isCbz = path.EndsWith(".cbz", StringComparison.OrdinalIgnoreCase);
        if (!isCbz && Directory.Exists(path) && Directory.EnumerateDirectories(path).Any())
            return new OptimizeOutcome(false, 0, 0, 0, "la carpeta del capítulo tiene subcarpetas: no se toca");
        var loaded = LoadedChapter.Load(path);
        var report = ChapterVerifier.Verify(loaded, minBytes);
        if (report.Missing.Count > 0 || report.Corrupt.Count > 0 || report.Duplicates.Count > 0 || report.ValidFiles.Count == 0 || loaded.Partials.Count > 0)
            return new OptimizeOutcome(false, 0, 0, 0, "incompleto, con páginas dañadas o repetidas: no se toca (repáralo antes)");
        var files = loaded.Pages.SelectMany(kv => kv.Value.Select(f => (Index: kv.Key, Name: f))).ToList();
        var before = files.Sum(f => (long)loaded.Page(f.Name)!.Length);
        if (OptimizedQuality(loaded.Manifest) is { } done && done <= quality)
            return new OptimizeOutcome(false, before, before, files.Count, $"ya estaba optimizado (calidad {done})");

        // Recomprimir: trabajo de CPU, repartido entre los núcleos permitidos. Sin cortar tiras: el número de página no cambia.
        var pages = new Page[files.Count];
        Parallel.For(0, files.Count, new ParallelOptions { MaxDegreeOfParallelism = settings.Parallelism, CancellationToken = ct }, i =>
        {
            var (index, name) = files[i];
            var bytes = loaded.Page(name)!;
            var r = PageOptimizer.Process(bytes, quality, settings.OptimizePng, splitStrips: false);
            pages[i] = new Page(index, name, Path.ChangeExtension(name, r.Extension(name)), r.Bytes, r.Width, r.Height, r.Change);
        });
        ct.ThrowIfCancellationRequested();
        var after = pages.Sum(p => (long)p.Bytes.Length);
        var saving = Saving(before, after);
        if (!settings.Worthwhile(before, after))
            return new OptimizeOutcome(false, before, after, files.Count,
                $"ahorraría solo un {saving.ToString("0", Es)} % ({Size(before)} → {Size(after)}): se deja como está");
        if (Check(pages) is { } problem)
            throw new InvalidDataException($"La copia optimizada no supera la comprobación ({problem}); el original no se ha tocado.");

        var manifest = loaded.Manifest is { } m ? new ChapterManifest((JsonObject)m.DeepClone()) : null;
        if (manifest is not null)
        {
            foreach (var p in pages.Where(p => p.Changed)) manifest.RenamePage(p.Index, p.NewName, p.Bytes.Length);
            manifest.Data[QualityKey] = quality;
            manifest.Data["optimizedAt"] = ChapterManifest.Now();
        }

        if (isCbz) WriteCbz(path, pages, manifest);
        else WriteFolder(path, pages, manifest, ct);
        CbzWriter.Touch(Path.GetDirectoryName(path.TrimEnd(Path.DirectorySeparatorChar))!);
        return new OptimizeOutcome(true, before, after, files.Count,
            $"{Size(before)} → {Size(after)} (−{saving.ToString("0", Es)} %, {pages.Count(p => p.Change == PageChange.Webp)} de {pages.Length} páginas en WebP)");
    }

    /// <summary>Cada página que cambió se decodifica entera y con sus medidas (las PNG ya se compararon píxel a píxel). Null si está bien.</summary>
    private static string? Check(Page[] pages)
    {
        if (pages.Select(p => p.NewName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != pages.Length) return "dos páginas con el mismo nombre";
        foreach (var p in pages.Where(p => p.Change == PageChange.Webp))
        {
            SKBitmap? bitmap;
            try { bitmap = SKBitmap.Decode(p.Bytes); }
            catch (ArgumentException) { bitmap = null; }
            using (bitmap)
            {
                if (bitmap is null) return $"{p.NewName} no se decodifica";
                if (bitmap.Width != p.Width || bitmap.Height != p.Height) return $"{p.NewName} cambió de tamaño";
            }
        }
        return null;
    }

    private static void WriteCbz(string path, Page[] pages, ChapterManifest? manifest)
    {
        var names = pages.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var newPages = pages.OrderBy(p => p.Index).ThenBy(p => p.NewName, StringComparer.OrdinalIgnoreCase)
            .Select(p => new ChapterPage(p.NewName, p.Bytes, DateTime.Now)).ToList();
        // Lo que no es una página se copia tal cual (salvo chapter.json y ComicInfo.xml, que se rehacen si hay manifiesto).
        var extras = new List<ZipEntryData>();
        string? info = null;
        using (var reader = CbzReader.Open(path))
        {
            foreach (var e in reader.Entries)
            {
                if (names.Contains(e.Name) || ChapterArchive.PageName().IsMatch(e.Name)) continue;
                if (manifest is not null && e.Name == ComicInfo.FileName)
                {
                    info = reader.ReadText(e);
                    continue;
                }
                if (manifest is not null && e.Name == ChapterManifest.FileName) continue;
                extras.Add(EntryPacker.Pack(e.Name, reader.ReadEntry(e), CompressionMode.Best, e.Modified, e.Deflated).Entry);
            }
        }
        if (manifest is null)
        {
            CbzWriter.WriteVerified(path, [.. newPages.Select(p => EntryPacker.Stored(p.Name, p.Data, p.Modified)), .. extras]);
            return;
        }
        var entries = newPages.Select(p => EntryPacker.Stored(p.Name, p.Data, p.Modified)).Concat(extras).ToList();
        var now = DateTime.Now;
        entries.Add(Text(ChapterManifest.FileName, manifest.ToJson(), now));
        entries.Add(Text(ComicInfo.FileName, ComicInfo.FromManifest(manifest, newPages.Select(p => (p.Name, p.Data.LongLength)).ToList(), info), now));
        CbzWriter.WriteVerified(path, entries);
    }

    private static ZipEntryData Text(string name, string text, DateTime modified) =>
        EntryPacker.Pack(name, new UTF8Encoding(false).GetBytes(text), CompressionMode.Best, modified).Entry;

    /// <summary>Carpeta: copia completa en «.part», se comprueba y se cambia por la original (que queda en «.old» hasta el final).</summary>
    private static void WriteFolder(string original, Page[] pages, ChapterManifest? manifest, CancellationToken ct)
    {
        var part = original.TrimEnd(Path.DirectorySeparatorChar) + ".part";
        try
        {
            if (Directory.Exists(part)) Directory.Delete(part, recursive: true);
            Directory.CreateDirectory(part);
            var names = pages.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.EnumerateFiles(original))
            {
                var name = Path.GetFileName(file);
                if (names.Contains(name) || ChapterArchive.PageName().IsMatch(name)) continue;
                if (manifest is not null && name.Equals(ChapterManifest.FileName, StringComparison.OrdinalIgnoreCase)) continue;
                File.Copy(file, Path.Combine(part, name));
            }
            foreach (var p in pages) File.WriteAllBytes(Path.Combine(part, p.NewName), p.Bytes);
            if (manifest is not null) File.WriteAllText(Path.Combine(part, ChapterManifest.FileName), manifest.ToJson());
            ct.ThrowIfCancellationRequested();
            foreach (var p in pages)
            {
                if (!File.ReadAllBytes(Path.Combine(part, p.NewName)).AsSpan().SequenceEqual(p.Bytes))
                    throw new InvalidDataException($"La copia optimizada no supera la comprobación ({p.NewName} no coincide); el original no se ha tocado.");
            }
            var old = original.TrimEnd(Path.DirectorySeparatorChar) + ".old";
            if (Directory.Exists(old)) Directory.Delete(old, recursive: true);
            Directory.Move(original, old);
            try
            {
                Directory.Move(part, original);
            }
            catch (IOException)
            {
                Directory.Move(old, original); // vuelve el original
                throw;
            }
            Directory.Delete(old, recursive: true);
        }
        finally
        {
            if (Directory.Exists(part)) Directory.Delete(part, recursive: true);
        }
    }

    /// <summary>«12,3 MB».</summary>
    public static string Size(long bytes) => bytes switch
    {
        < 1024L * 1024 => $"{Math.Round(bytes / 1024d).ToString("N0", Es)} KB",
        < 1024L * 1024 * 1024 => $"{(bytes / 1024d / 1024).ToString("0.#", Es)} MB",
        _ => $"{(bytes / 1024d / 1024 / 1024).ToString("0.##", Es)} GB",
    };
}
