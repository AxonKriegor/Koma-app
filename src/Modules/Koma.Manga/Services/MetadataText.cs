using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Koma.Core.Naming;
using Koma.Core.IO;
using Koma.Core.Imaging;
using Koma.Core.Text;

namespace Koma.Manga.Services;

/// <summary>
/// Idioma de una sinopsis (ver <see cref="Koma.Contracts.TextLanguage"/>). Sirve para decidir si la sinopsis de la fuente
/// está en español y para marcar «(en inglés)» la de los metadatos.
/// </summary>
public static class SynopsisLanguage
{
    /// <summary>«es», «en» o null si no está claro (texto corto o de otro idioma).</summary>
    public static string? Detect(string? text) => Koma.Contracts.TextLanguage.Detect(text);

    public static bool IsSpanish(string? text) => Koma.Contracts.TextLanguage.IsSpanish(text);
}

/// <summary>Limpieza de textos y títulos de los metadatos.</summary>
public static partial class MetadataText
{
    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex LineBreak();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex Tag();

    [GeneratedRegex(@"\[([^\]]+)\]\((?:https?://)[^)]*\)")]
    private static partial Regex MarkdownLink();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex ManyLines();

    [GeneratedRegex(@"\s*[\(\[]\s*(?<y>(?:19|20)\d\d)\s*[\)\]]\s*$")]
    private static partial Regex TrailingYear();

    /// <summary>Descripción de AniList (con &lt;br&gt; e &lt;i&gt;) a texto: sin etiquetas ni la nota «(Source: …)».</summary>
    public static string? CleanHtml(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        var text = LineBreak().Replace(html, "\n");
        text = WebUtility.HtmlDecode(Tag().Replace(text, ""));
        return Tidy(SourceNote().Replace(text, ""));
    }

    [GeneratedRegex(@"\(\s*Source:[^)]*\)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex SourceNote();

    /// <summary>Descripción de MangaDex (markdown) a texto: sin enlaces, negritas ni la lista de enlaces del final.</summary>
    public static string? CleanMarkdown(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return null;
        var text = markdown.ReplaceLineEndings("\n");
        foreach (var cut in new[] { "\n---", "\n___", "\n**Links", "\n**Enlaces", "\n__Links" })
        {
            var i = text.IndexOf(cut, StringComparison.OrdinalIgnoreCase);
            if (i > 0) text = text[..i];
        }
        text = MarkdownLink().Replace(text, "$1").Replace("**", "", StringComparison.Ordinal).Replace("__", "", StringComparison.Ordinal);
        return Tidy(WebUtility.HtmlDecode(text));
    }

    private static string? Tidy(string text)
    {
        text = ManyLines().Replace(string.Join('\n', text.ReplaceLineEndings("\n").Split('\n').Select(l => l.Trim())), "\n\n").Trim();
        return text.Length == 0 ? null : text;
    }

    /// <summary>«Berserk (1989)» → («Berserk», 1989): el año entre paréntesis no ayuda a buscar, pero sí a elegir.</summary>
    public static (string Title, int? Year) SplitYear(string title)
    {
        var m = TrailingYear().Match(title);
        return m.Success && m.Index > 0 ? (title[..m.Index].Trim(), int.Parse(m.Groups["y"].Value, System.Globalization.CultureInfo.InvariantCulture)) : (title.Trim(), null);
    }

    /// <summary>Títulos de la serie para buscar y comparar: el principal (sin año) y los alternativos, sin repetir.</summary>
    public static IReadOnlyList<string> SeriesTitles(string title, string? altTitles)
    {
        var list = new List<string> { SplitYear(title).Title };
        foreach (var alt in (altTitles ?? "").Split(['\n', ';', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            list.Add(SplitYear(alt).Title);
        return list.Where(t => TitleNormalizer.Normalize(t).Length > 0).DistinctBy(TitleNormalizer.Normalize).ToList();
    }
}

/// <summary>
/// Tomos oficiales de <c>Series.VolumeMap</c>: JSON «tomo → números de capítulo» ({"1":["1","2"],"none":["120"]}). «none»
/// son los capítulos que MangaDex aún no ha puesto en ningún tomo.
/// </summary>
public static class VolumeMapJson
{
    public const string NoVolume = "none";

    /// <summary>
    /// ¿Los tomos oficiales cubren bastante de la ficha (el 40 % de sus capítulos) como para usarlos? En series con
    /// licencia MangaDex retira los capítulos y su /aggregate se queda en uno o dos tomos: no aportan nada.
    /// </summary>
    public static bool Covers(int inVolumes, int chapters) => inVolumes > 0 && inVolumes * 10 >= chapters * 4;

    /// <summary>Capítulos de <paramref name="numbers"/> que están en algún tomo numerado del mapa.</summary>
    public static int CountInVolumes(IReadOnlyList<Entry> map, IEnumerable<string> numbers)
    {
        var inMap = map.Where(e => !e.IsNone).SelectMany(e => e.Chapters)
            .Select(c => ChapterNumber.TryParse(c, out var n) ? n.Text : c).ToHashSet(StringComparer.Ordinal);
        return numbers.Count(c => inMap.Contains(ChapterNumber.TryParse(c, out var n) ? n.Text : c));
    }

    public sealed record Entry(string Volume, IReadOnlyList<string> Chapters)
    {
        public bool IsNone => Volume == NoVolume;
    }

    /// <summary>Tomos en orden (los numerados de menor a mayor; «none» al final). Vacío si no hay o está dañado.</summary>
    public static IReadOnlyList<Entry> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            var map = JsonSerializer.Deserialize<Dictionary<string, List<string>>>(json);
            if (map is null) return [];
            return Order(map.Select(kv => new Entry(kv.Key, kv.Value.Where(c => !string.IsNullOrWhiteSpace(c)).ToList())));
        }
        catch (JsonException) { return []; }
    }

    public static string? Serialize(IEnumerable<Entry> entries)
    {
        var list = Order(entries).Where(e => e.Chapters.Count > 0).ToList();
        if (!list.Any(e => !e.IsNone)) return null; // sin ningún tomo numerado no aporta nada
        var map = new Dictionary<string, List<string>>();
        foreach (var e in list) map[e.Volume] = e.Chapters.ToList();
        return JsonSerializer.Serialize(map);
    }

    private static List<Entry> Order(IEnumerable<Entry> entries) => entries
        .OrderBy(e => e.IsNone)
        .ThenBy(e => ChapterNumber.TryParse(e.Volume, out var n) ? n.SortKey : double.MaxValue)
        .ThenBy(e => e.Volume, StringComparer.Ordinal)
        .ToList();
}
