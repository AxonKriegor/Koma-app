using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Koma.Net;
using Koma.Manga.Sources;

namespace Koma.Manga.Services;

/// <summary>Resultado de analizar una URL pegada por el usuario.</summary>
public abstract record AnalysisResult(string Url);

public sealed record SeriesAnalysis(string Url, IMangaSource Source, MangaInfo Manga, int? ExistingSeriesId) : AnalysisResult(Url);

public sealed record ChapterAnalysis(string Url, IMangaSource Source, ChapterInfo Chapter, int? ExistingSeriesId) : AnalysisResult(Url);

/// <summary>No se pudo analizar: mensaje para el usuario y, si lo hay, el diagnóstico.</summary>
public sealed record AnalysisError(string Url, string Message, DiagnosticReport? Report = null, bool Blocked = false) : AnalysisResult(Url);

/// <summary>Analiza URLs de cualquier fuente activa (Añadir, barra de URL y Diagnóstico).</summary>
public sealed class AnalysisService(SourceRegistry sources, SeriesService series, ILogger<AnalysisService> logger)
{
    public async Task<AnalysisResult> AnalyzeAsync(string url, CancellationToken ct = default)
    {
        url = (url ?? "").Trim();
        if (url.Length == 0) return new AnalysisError(url, "Pega primero la URL de un manga o de un capítulo.");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return new AnalysisError(url, "No es una dirección web válida. Copia la URL completa desde el navegador (empieza por https://).");

        var detected = sources.Detect(url);
        if (detected is null) return new AnalysisError(url, Unsupported(url));
        var (source, kind) = detected.Value;
        try
        {
            if (kind == UrlKind.Series)
            {
                var manga = await source.GetSeriesAsync(url, NetPriority.Interactive, ct: ct);
                var existing = await series.FindIdAsync(source.Descriptor.Id, SeriesService.KeyOf(manga), ct);
                logger.LogInformation("Ficha analizada: {Source} {Url} ({Chapters} capítulos, {Versions} versiones)",
                    source.Descriptor.Id, manga.Url, manga.Chapters.Count, manga.VersionCount);
                return new SeriesAnalysis(source.NormalizeUrl(url), source, manga, existing);
            }
            var chapter = await source.AnalyzeChapterAsync(url, NetPriority.Interactive, ct);
            int? owner = chapter.MangaId is { } mid ? await series.FindIdAsync(source.Descriptor.Id, mid, ct) : null;
            logger.LogInformation("Capítulo analizado: {Source} {Url} ({Pages} páginas, estrategia {Strategy})",
                source.Descriptor.Id, chapter.SourceUrl, chapter.PageCount, chapter.Metadata.GetValueOrDefault("extraction") is Dictionary<string, object?> x ? x["strategy"] : null);
            return new ChapterAnalysis(chapter.SourceUrl, source, chapter, owner);
        }
        catch (SourceException e)
        {
            logger.LogWarning("No se pudo analizar {Url}: {Message}", url, e.Message);
            return new AnalysisError(url, e.Message, e.Report, e.IsBlocked);
        }
    }

    /// <summary>Diagnóstico de una URL: qué encontró cada estrategia, sin caché.</summary>
    public async Task<DiagnosticReport> DiagnoseAsync(string url, CancellationToken ct = default)
    {
        url = (url ?? "").Trim();
        var detected = Uri.TryCreate(url, UriKind.Absolute, out _) ? sources.Detect(url) : null;
        if (detected is null)
        {
            var report = new DiagnosticReport(url);
            report.Errors.Add(Unsupported(url));
            return report;
        }
        return await detected.Value.Source.DiagnoseAsync(url, ct);
    }

    /// <summary>Por qué una URL no se puede analizar, con lo que sí se admite.</summary>
    private string Unsupported(string url)
    {
        if (sources.OwnerOfDomain(url) is { } owner)
            return $"La URL es de {owner.Descriptor.Name}, pero no es la ficha de un manga ni un capítulo.";
        if (sources.DisabledOwnerOf(url) is { } off)
            return $"{off.Name} está desactivada en Configuración › Fuentes. Actívala para analizar sus URL.";
        return "La URL no es de ninguna fuente compatible. Fuentes activas: "
            + string.Join(", ", sources.All.Select(s => s.Descriptor.Domain)) + ".";
    }

    /// <summary>El análisis de un capítulo en JSON o TXT (modo prueba → Exportar).</summary>
    public static string Export(ChapterInfo c, string format)
    {
        if (format == "json")
        {
            return JsonSerializer.Serialize(new
            {
                source = c.Source, url = c.SourceUrl, uploadId = c.UploadId, manga = c.MangaTitle, mangaUrl = c.MangaUrl,
                chapter = c.ChapterNumber, title = c.ChapterTitle, scan = c.ScanName, publishedAt = c.PublishedAt,
                expectedPages = c.ExpectedPageCount, warnings = c.Warnings,
                pages = c.Pages.Select(p => new { index = p.Index, url = p.ImageUrl }),
            }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }
        var sb = new StringBuilder();
        sb.AppendLine($"{c.DisplayName}");
        sb.AppendLine($"URL: {c.SourceUrl}");
        if (c.ScanName is not null) sb.AppendLine($"Scan: {c.ScanName}");
        if (c.PublishedAt is not null) sb.AppendLine($"Fecha: {c.PublishedAt}");
        sb.AppendLine($"Páginas: {c.PageCount}");
        foreach (var w in c.Warnings) sb.AppendLine("AVISO: " + w);
        sb.AppendLine();
        foreach (var p in c.Pages) sb.AppendLine($"{p.Index:000}\t{p.ImageUrl}");
        return sb.ToString();
    }
}