using System.Text.Json;
using System.Text.Json.Nodes;
using Koma.Core.Naming;
using Koma.Core.IO;
using Koma.Core.Imaging;
using Koma.Core.Text;

namespace Koma.Manga.Engine;

/// <summary>
/// Reglas automáticas de una serie («⋯ › Reglas de descarga…»), guardadas en JSON en <c>Series.Rules</c>. El scan preferido
/// sigue en su propia columna (<c>Series.PreferredGroup</c>); el diálogo edita las dos cosas.
/// </summary>
public sealed record SeriesRules
{
    /// <summary>Solo se descargan capítulos desde este número (incluido). Null: todos.</summary>
    public string? FromChapter { get; init; }
    /// <summary>Lo nuevo que detecta Novedades se pone en cola solo.</summary>
    public bool AutoDownload { get; init; }
    /// <summary>Al terminar cada descarga de la serie, lo descargado pasa a Listas.</summary>
    public bool MoveToReadyWhenDone { get; init; }
    /// <summary>No se descargan capítulos con más páginas que estas (suelen ser recopilatorios o errores de la fuente).</summary>
    public int? MaxPages { get; init; }
    /// <summary>No se descargan capítulos sin páginas.</summary>
    public bool SkipEmpty { get; init; }
    /// <summary>
    /// Taller por serie (D-06): cada capítulo que termina de descargarse se optimiza a WebP en el carril de disco (solo si
    /// ahorra lo suficiente; chapter.json manda: un capítulo ya optimizado con esa calidad o menos no se toca).
    /// </summary>
    public bool OptimizeAfterDownload { get; init; }
    /// <summary>Calidad WebP propia de la serie (50–100) para sus optimizaciones; null = la general de Descargas.</summary>
    public int? OptimizeQuality { get; init; }

    public static SeriesRules None { get; } = new();

    public bool IsEmpty => this == None;

    private static readonly string[] Keys = ["fromChapter", "autoDownload", "moveToReadyWhenDone", "maxPages", "skipEmpty", "optimizeAfterDownload", "optimizeQuality"];

    /// <summary>¿Es una calidad WebP válida para una serie?</summary>
    public static bool IsValidQuality(int quality) => quality is >= 50 and <= 100;

    /// <summary>Lee las reglas del JSON (lo que no se entiende se ignora: nunca falla).</summary>
    public static SeriesRules Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return None;
        try
        {
            if (JsonNode.Parse(json) is not JsonObject o) return None;
            return new SeriesRules
            {
                FromChapter = o["fromChapter"] is JsonValue f && f.TryGetValue<string>(out var from) && ChapterNumber.TryParse(from, out var n) ? n.Text : null,
                AutoDownload = Bool(o["autoDownload"]),
                MoveToReadyWhenDone = Bool(o["moveToReadyWhenDone"]),
                MaxPages = o["maxPages"] is JsonValue m && m.TryGetValue<int>(out var max) && max > 0 ? max : null,
                SkipEmpty = Bool(o["skipEmpty"]),
                OptimizeAfterDownload = Bool(o["optimizeAfterDownload"]),
                OptimizeQuality = o["optimizeQuality"] is JsonValue q && q.TryGetValue<int>(out var quality) && IsValidQuality(quality) ? quality : null,
            };
        }
        catch (JsonException)
        {
            return None;
        }

        static bool Bool(JsonNode? node) => node is JsonValue v && v.TryGetValue<bool>(out var b) && b;
    }

    /// <summary>
    /// JSON para guardar, conservando lo que otras partes de la app hayan guardado en el mismo campo. Null si no queda nada.
    /// </summary>
    public string? Merge(string? existing)
    {
        JsonObject o;
        try { o = (string.IsNullOrWhiteSpace(existing) ? null : JsonNode.Parse(existing) as JsonObject) ?? []; }
        catch (JsonException) { o = []; }
        foreach (var k in Keys) o.Remove(k);
        if (FromChapter is not null) o["fromChapter"] = FromChapter;
        if (AutoDownload) o["autoDownload"] = true;
        if (MoveToReadyWhenDone) o["moveToReadyWhenDone"] = true;
        if (MaxPages is { } max) o["maxPages"] = max;
        if (SkipEmpty) o["skipEmpty"] = true;
        if (OptimizeAfterDownload) o["optimizeAfterDownload"] = true;
        if (OptimizeQuality is { } quality && IsValidQuality(quality)) o["optimizeQuality"] = quality;
        return o.Count == 0 ? null : o.ToJsonString();
    }

    /// <summary>¿Se puede descargar este número según «solo desde el capítulo N»?</summary>
    public bool Allows(string number) =>
        FromChapter is null || !ChapterNumber.TryParse(FromChapter, out var from) || !ChapterNumber.TryParse(number, out var n) || n.SortKey >= from.SortKey;

    /// <summary>Motivo para no descargar un capítulo ya analizado (por sus páginas), o null.</summary>
    public string? SkipReason(int pages) =>
        SkipEmpty && pages == 0 ? "omitido por las reglas de la serie: el capítulo no tiene páginas"
        : MaxPages is { } max && pages > max ? $"omitido por las reglas de la serie: tiene {pages} páginas (máximo {max})"
        : null;

    /// <summary>Resumen corto («desde el 50 · lo nuevo se descarga solo · …»), o null sin reglas.</summary>
    public string? Summary()
    {
        var parts = new List<string>();
        if (FromChapter is not null) parts.Add($"desde el capítulo {FromChapter}");
        if (AutoDownload) parts.Add("lo nuevo se descarga solo");
        if (MoveToReadyWhenDone) parts.Add("pasa a Listas al terminar");
        if (MaxPages is { } max) parts.Add($"como mucho {max} páginas");
        if (SkipEmpty) parts.Add("sin capítulos vacíos");
        if (OptimizeAfterDownload) parts.Add(OptimizeQuality is { } q ? $"optimiza a WebP (calidad {q}) al descargar" : "optimiza a WebP al descargar");
        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }
}
