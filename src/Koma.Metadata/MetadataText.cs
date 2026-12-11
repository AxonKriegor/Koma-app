using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Koma.Core.Text;

namespace Koma.Metadata;

/// <summary>Limpieza de textos y comparación de títulos de los metadatos.</summary>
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

    [GeneratedRegex(@"\(\s*Source:[^)]*\)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex SourceNote();

    /// <summary>Descripción de AniList (con &lt;br&gt; e &lt;i&gt;) a texto: sin etiquetas ni la nota «(Source: …)».</summary>
    public static string? CleanHtml(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        var text = LineBreak().Replace(html, "\n");
        text = WebUtility.HtmlDecode(Tag().Replace(text, ""));
        return Tidy(SourceNote().Replace(text.TrimEnd(), ""));
    }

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

    /// <summary>Texto recortado a <paramref name="max"/> caracteres; null si está vacío.</summary>
    public static string? Clean(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        value = value.Trim();
        return value.Length <= max ? value : value[..max].TrimEnd();
    }

    /// <summary>Fechas «aaaa-mm-dd»; TMDB devuelve cadena vacía cuando no la conoce.</summary>
    public static DateOnly? Date(string? value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    /// <summary>
    /// Parecido de dos claves ya normalizadas (<see cref="TitleNormalizer.Normalize"/>), de 0 a 1: palabras en común
    /// (Jaccard) o una contenida en la otra, ponderada por la diferencia de largo.
    /// </summary>
    public static double Similarity(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return 0;
        if (a == b) return 1;
        var wa = a.Split(' ').ToHashSet();
        var wb = b.Split(' ').ToHashSet();
        var jaccard = (double)wa.Intersect(wb).Count() / wa.Union(wb).Count();
        var contains = a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal)
            ? 0.85 * Math.Min(a.Length, b.Length) / Math.Max(a.Length, b.Length) + 0.1
            : 0;
        return Math.Max(jaccard, contains);
    }

    /// <summary>El mayor parecido entre cualquiera de los títulos de una lista y cualquiera de la otra (sin normalizar).</summary>
    public static double BestSimilarity(IEnumerable<string> mine, IEnumerable<string> theirs)
    {
        var a = mine.Select(TitleNormalizer.Normalize).Where(t => t.Length > 0).Distinct().ToList();
        var best = 0.0;
        foreach (var t in theirs.Select(TitleNormalizer.Normalize).Where(t => t.Length > 0).Distinct())
        {
            foreach (var m in a) best = Math.Max(best, Similarity(m, t));
        }
        return best;
    }

    /// <summary>URL https limpia de un host permitido (o subdominio), o null: impide formar otras URL a partir de una respuesta.</summary>
    internal static string? SafeUrl(string? url, params string[] hosts)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(u.UserInfo)) return null;
        return hosts.Any(h => u.Host.Equals(h, StringComparison.OrdinalIgnoreCase) || u.Host.EndsWith("." + h, StringComparison.OrdinalIgnoreCase))
            ? u.AbsoluteUri
            : null;
    }
}
