using System.Text.Json.Nodes;
using Koma.Core.Imaging;
using Koma.Core.IO;

namespace Koma.Cbz;

/// <summary>Resultado de verificar un capítulo (mismos campos que VerificationReport::toArray de PHP).</summary>
public sealed class VerificationReport(string dir, int? expected, bool hasManifest)
{
    public string Dir { get; } = dir;
    public int? Expected { get; } = expected;
    public bool HasManifest { get; } = hasManifest;
    public List<string> Missing { get; } = [];
    public List<(string File, string Reason)> Corrupt { get; } = [];
    public List<string> Duplicates { get; } = [];
    public List<string> Partials { get; } = [];
    public List<string> Unexpected { get; } = [];
    public List<(string File, string Expected)> ExtensionMismatch { get; } = [];
    public SortedDictionary<string, int> Extensions { get; } = new(StringComparer.Ordinal);
    /// <summary>Índice → archivo válido (en orden de página).</summary>
    public SortedDictionary<int, string> ValidFiles { get; } = [];
    public List<int> Excluded { get; } = [];
    /// <summary>Página que falta o está dañada → por qué (el error de la descarga si se guardó, o lo que se ve en disco).</summary>
    public SortedDictionary<int, string> MissingReasons { get; } = [];
    public int Found { get; set; }
    public long TotalBytes { get; set; }

    public bool Complete => Expected is > 0 && Missing.Count == 0 && Corrupt.Count == 0 && ValidFiles.Count + Excluded.Count == Expected;

    public string Status => Found == 0 ? "VACÍO" : Complete ? "COMPLETO" : "INCOMPLETO";

    public JsonObject ToJson() => new()
    {
        ["dir"] = Dir,
        ["expected"] = Expected,
        ["found"] = Found,
        ["valid"] = ValidFiles.Count,
        ["excluded"] = new JsonArray(Excluded.Select(i => (JsonNode)i).ToArray()),
        ["missing"] = Strings(Missing),
        ["corrupt"] = new JsonArray(Corrupt.Select(c => (JsonNode)new JsonObject { ["file"] = c.File, ["reason"] = c.Reason }).ToArray()),
        ["duplicates"] = Strings(Duplicates),
        ["partials"] = Strings(Partials),
        ["unexpected"] = Strings(Unexpected),
        ["extensionMismatch"] = new JsonArray(ExtensionMismatch.Select(c => (JsonNode)new JsonObject { ["file"] = c.File, ["expected"] = c.Expected }).ToArray()),
        ["extensions"] = Extensions.Count == 0 ? new JsonArray() : new JsonObject(Extensions.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))),
        ["totalBytes"] = TotalBytes,
        ["hasManifest"] = HasManifest,
        ["complete"] = Complete,
        ["status"] = Status,
    };

    private static JsonArray Strings(IEnumerable<string> items) => new(items.Select(s => (JsonNode)s).ToArray());
}

/// <summary>
/// Verificación de un capítulo ya cargado en memoria: páginas
/// presentes, tamaño mínimo, firma de imagen, extensión y, en carpetas, que la imagen no esté truncada.
/// </summary>
public static class ChapterVerifier
{
    public static VerificationReport Verify(LoadedChapter c, int minBytes = 1024)
    {
        var expected = c.PageCount;
        var report = new VerificationReport(c.FilePath, expected, c.Manifest is not null);
        report.Found = c.Pages.Values.Sum(l => l.Count);
        report.Partials.AddRange(c.Partials);
        var excluded = c.ExcludedPages();
        var recorded = c.RecordedNames();
        var maxIndex = c.Pages.Count > 0 ? c.Pages.Keys.Max() : 0;
        var limit = expected ?? maxIndex;
        var padding = c.IsArchive ? 3 : c.Padding ?? PagePadding(expected ?? maxIndex);
        var failed = ChapterManifest.FailedPages(c.Manifest);

        for (var i = 1; i <= limit; i++)
        {
            if (excluded.Contains(i))
            {
                report.Excluded.Add(i); // quitada por el usuario: ni se exige ni se usa
                continue;
            }
            var placeholder = recorded.GetValueOrDefault(i) ?? i.ToString().PadLeft(padding, '0') + ".*";
            if (!c.Pages.TryGetValue(i, out var files) || files.Count == 0)
            {
                report.Missing.Add(placeholder);
                report.MissingReasons[i] = failed.GetValueOrDefault(i)
                    ?? "No se descargó: el archivo no está en el capítulo (descarga interrumpida o sin intentar).";
                continue;
            }
            if (files.Count > 1)
            {
                report.Duplicates.Add(string.Join(" / ", files));
            }
            string? valid = null;
            foreach (var file in files)
            {
                var bytes = c.Page(file)!;
                report.TotalBytes += bytes.Length;
                var real = ImageFormat.Detect(bytes);
                var ext = Path.GetExtension(file).TrimStart('.').ToLowerInvariant();
                var reason = bytes.Length < minBytes ? $"demasiado pequeño ({bytes.Length} bytes)"
                    : real is null ? "no es una imagen válida"
                    : !c.IsArchive && !ImageFormat.LooksComplete(bytes, real) ? "imagen truncada"
                    : real != (ext == "jpeg" ? "jpg" : ext) ? $"extensión .{ext} pero el contenido es {real}"
                    : null;
                if (reason is not null)
                {
                    report.Corrupt.Add((file, reason));
                    continue;
                }
                valid ??= file;
                report.Extensions[real!] = report.Extensions.GetValueOrDefault(real!) + 1;
                if (!c.IsArchive && recorded.TryGetValue(i, out var rec) && rec != file)
                {
                    report.ExtensionMismatch.Add((file, rec));
                }
            }
            if (valid is not null)
            {
                report.ValidFiles[i] = valid;
            }
            else
            {
                // Todas las copias de esa página están dañadas: también cuenta como faltante.
                var name = c.IsArchive ? recorded.GetValueOrDefault(i) ?? files[0] : placeholder;
                if (!report.Missing.Contains(name))
                {
                    report.Missing.Add(name);
                }
                var damage = report.Corrupt.LastOrDefault(x => files.Contains(x.File)).Reason;
                report.MissingReasons[i] = failed.GetValueOrDefault(i) is { } error
                    ? error + (damage is null ? "" : $" (el archivo guardado está dañado: {damage})")
                    : $"El archivo guardado está dañado: {damage ?? "no es una imagen válida"}.";
            }
        }
        if (expected is { } exp)
        {
            foreach (var (i, files) in c.Pages)
            {
                if (i > exp)
                {
                    report.Unexpected.AddRange(files);
                }
            }
        }
        return report;
    }

    /// <summary>Ceros a la izquierda de las páginas: mínimo 3 (001), más si hay más de 999.</summary>
    public static int PagePadding(int pages) => PathSanitizer.PagePadding(pages);
}
