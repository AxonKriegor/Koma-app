using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.XPath;
using Koma.Net;

using Koma.Manga.Sources.Html;

namespace Koma.Manga.Sources.ZonaTmo;

/// <summary>
/// Convierte el HTML de ZonaTMO en estructuras normalizadas (port de ZonaTMOExtractor de PHP).
/// Es puro: no hace peticiones (eso es <see cref="ZonaTmoSource"/>), por eso se prueba con los mismos
/// fixtures que la versión PHP. Todos los selectores vienen de zonatmo.json.
/// </summary>
public sealed partial class ZonaTmoExtractor(SourceConfig sel)
{
    private sealed record Candidate(int? Index, string Url);

    public SourceConfig Config => sel;

    // ================================================================ capítulo

    public (ChapterInfo Chapter, DiagnosticReport Report) ParseChapter(string html, string url, DiagnosticReport? report = null)
    {
        report ??= new DiagnosticReport(url);
        var doc = new HtmlDoc(html);
        var chapter = new ChapterInfo("zonatmo", url);

        report.HtmlBytes = Encoding.UTF8.GetByteCount(html);
        report.HtmlOk = html.Length > 0 && doc.Count("//body") > 0;
        var scripts = doc.InlineScripts();
        report.ScriptsFound = doc.Count("//script");
        report.ImgTagsTotal = doc.Count("//img");
        report.ViewerFound = sel.List("chapter.viewer_container").Any(expr => doc.Nodes(expr).Count > 0);

        ParseChapterMetadata(doc, scripts, url, chapter, report);
        ParsePages(doc, html, scripts, url, chapter, report);

        report.ImagesFound = chapter.PageCount;
        report.Hosts = chapter.Hosts;
        if (chapter.PageCount == 0)
        {
            if (sel.List("error_markers").Any(marker => html.Contains(marker, StringComparison.Ordinal)))
            {
                report.Errors.Add("La respuesta parece una página de verificación/bloqueo (Cloudflare), no el visor. "
                    + "La aplicación no intenta evadirla; ábrela en el navegador y reintenta más tarde.");
            }
            report.Errors.Add("No fue posible detectar las imágenes.");
        }
        report.Warnings = report.Warnings.Concat(chapter.Warnings).Distinct().ToList();
        chapter.Warnings = report.Warnings;
        chapter.Metadata["extraction"] = new Dictionary<string, object?>
        {
            ["strategy"] = report.StrategyUsed,
            ["strategies"] = report.Strategies.ToDictionary(kv => kv.Key, kv => kv.Value),
            ["scripts"] = report.ScriptsFound,
        };
        return (chapter, report);
    }

    private void ParseChapterMetadata(HtmlDoc doc, List<string> scripts, string url, ChapterInfo c, DiagnosticReport report)
    {
        var js = string.Join("\n", scripts);
        var vars = new Dictionary<string, string>();
        foreach (var (name, patterns) in sel.Pairs("chapter.script_vars"))
        {
            var list = patterns is JsonArray arr ? arr.Select(SourceConfig.Text).OfType<string>() : [SourceConfig.Text(patterns) ?? ""];
            foreach (var re in list)
            {
                if (SourceConfig.Match(re, js) is { } m && m.Groups.Count > 1)
                {
                    vars[name] = StripCSlashes(m.Groups[1].Value).Trim();
                    break;
                }
            }
        }

        var title = doc.First(sel.String("chapter.title_xpath", "//title"));
        report.Title = title;
        var fromTitle = Named(sel.String("chapter.title_regex"), title);
        var fromDesc = Named(sel.String("chapter.description_regex"), doc.First(sel.String("chapter.description_xpath")));
        var fromItem = Named(sel.String("chapter.current_item_regex"), doc.First(sel.String("chapter.current_item_xpath")));

        c.ChapterNumber = FirstNonEmpty(vars.GetValueOrDefault("chapter_number"), fromTitle.GetValueOrDefault("chapter"),
            fromDesc.GetValueOrDefault("chapter"), fromItem.GetValueOrDefault("chapter"))?.Trim();
        c.MangaTitle = FirstNonEmpty(fromTitle.GetValueOrDefault("manga"), fromDesc.GetValueOrDefault("manga"));

        var chapterTitle = FirstNonEmpty(fromTitle.GetValueOrDefault("title"), fromItem.GetValueOrDefault("title"));
        if (chapterTitle is not null)
        {
            var placeholder = sel.String("chapter.placeholder_title_regex");
            var lower = chapterTitle.ToLowerInvariant();
            var isPlaceholder = (placeholder.Length > 0 && SourceConfig.Match(placeholder, chapterTitle) is not null)
                || (c.ChapterNumber is { } n && (lower == n.ToLowerInvariant() || lower == "cap. " + n.ToLowerInvariant() || lower == "capítulo " + n.ToLowerInvariant()));
            c.ChapterTitle = isPlaceholder ? null : chapterTitle;
        }

        // IDs y enlaces
        foreach (var re in sel.List("url_patterns.chapter"))
        {
            if (SourceConfig.Match(re, UrlResolver.PathOf(url)) is { } m && m.Groups["id"].Success)
            {
                c.UploadId = m.Groups["id"].Value;
                break;
            }
        }
        c.UploadId ??= doc.First(sel.String("chapter.upload_id_xpath"));
        c.MangaId = vars.GetValueOrDefault("manga_id");

        foreach (var expr in sel.List("chapter.manga_link_xpath"))
        {
            var link = doc.Nodes(expr).Select(node => UrlResolver.Resolve(HtmlDoc.Text(node), url)).FirstOrDefault(href => MatchUrl(href, "manga") is not null);
            if (link is not null)
            {
                c.MangaUrl = link;
                break;
            }
        }
        if (c.MangaId is null && c.MangaUrl is not null)
        {
            c.MangaId = MatchUrl(c.MangaUrl, "manga")?.GetValueOrDefault("id");
        }
        if (!string.IsNullOrEmpty(vars.GetValueOrDefault("prev_url"))) c.PrevUrl = UrlResolver.Resolve(vars["prev_url"], url);
        if (!string.IsNullOrEmpty(vars.GetValueOrDefault("next_url"))) c.NextUrl = UrlResolver.Resolve(vars["next_url"], url);

        // Total declarado por el sitio
        int? expected = int.TryParse(vars.GetValueOrDefault("total_pages"), out var tp) ? tp : null;
        if (expected is null && doc.First(sel.String("chapter.page_counter_xpath")) is { } counter
            && SourceConfig.Match(sel.String("chapter.page_counter_regex"), counter) is { } cm && int.TryParse(cm.Groups[1].Value, out var cv))
        {
            expected = cv;
        }
        c.ExpectedPageCount = expected is > 0 ? expected : null;

        report.Manga = c.MangaTitle;
        report.Chapter = c.ChapterNumber;
        report.ExpectedTotal = c.ExpectedPageCount;
        if (c.MangaTitle is null) c.Warnings.Add("No se detectó el nombre del manga.");
        if (c.ChapterNumber is null) c.Warnings.Add("No se detectó el número de capítulo.");
    }

    private void ParsePages(HtmlDoc doc, string html, List<string> scripts, string url, ChapterInfo c, DiagnosticReport report)
    {
        List<Candidate>? chosen = null;
        foreach (var strategy in sel.Objects("chapter.page_strategies"))
        {
            var type = SourceConfig.Text(strategy["type"]) ?? "";
            var name = SourceConfig.Text(strategy["name"]) ?? (type.Length > 0 ? type : "strategy");
            List<Candidate> raw;
            try
            {
                raw = type switch
                {
                    "xpath" => StrategyXpath(doc, strategy, url),
                    "script" => StrategyScript(scripts, strategy, url),
                    "regex" => StrategyRegex(html, strategy, url),
                    _ => [],
                };
            }
            catch (Exception e) when (e is RegexMatchTimeoutException or XPathException or ArgumentException)
            {
                report.Warnings.Add($"Estrategia {name} falló: {e.Message}");
                raw = [];
            }
            var (accepted, discarded) = FilterCandidates(raw);
            report.Strategies.Add(KeyValuePair.Create(name, accepted.Count));
            if (chosen is null && accepted.Count > 0)
            {
                chosen = accepted;
                report.StrategyUsed = name;
                report.Discarded = discarded;
            }
            else if (chosen is null && discarded.Count > 0 && report.Discarded.Count == 0)
            {
                // Se informa de los descartes de la primera estrategia que encontró candidatos.
                report.Discarded = discarded;
            }
        }
        if (chosen is null)
        {
            return;
        }

        // Orden: el índice declarado por el sitio si es completo y único; si no, el del documento.
        var indexes = chosen.Select(x => x.Index).ToList();
        var allIndexed = indexes.All(i => i is not null);
        if (allIndexed && indexes.Distinct().Count() == indexes.Count)
        {
            chosen = chosen.OrderBy(x => x.Index).ToList(); // estable
            var sorted = chosen.Select(x => x.Index!.Value).ToList();
            if (!sorted.SequenceEqual(Enumerable.Range(sorted[0], sorted.Count)))
            {
                c.Warnings.Add("La numeración de páginas del sitio tiene huecos: " + string.Join(",", sorted));
            }
        }
        else if (allIndexed)
        {
            c.Warnings.Add("El sitio repite números de página; se usa el orden del documento.");
        }
        var i = 0;
        foreach (var cand in chosen)
        {
            c.Pages.Add(new PageInfo(++i, cand.Url, cand.Index));
        }
        if (c.ExpectedPageCount is { } exp && exp != c.PageCount)
        {
            c.Warnings.Add($"El sitio declara {exp} páginas pero se detectaron {c.PageCount}. Revisa el diagnóstico.");
        }
    }

    private List<Candidate> StrategyXpath(HtmlDoc doc, JsonObject s, string baseUrl)
    {
        var output = new List<Candidate>();
        var attrs = sel.List("chapter.image_attributes");
        var placeholder = sel.String("chapter.placeholder_src_regex");
        var imgExpr = SourceConfig.Text(s["image"]) ?? ".";
        var indexAttr = SourceConfig.Text(s["index_attr"]);
        var indexFromAlt = SourceConfig.Text(s["index_from_alt"]);
        foreach (var node in doc.Nodes(SourceConfig.Text(s["items"]) ?? ""))
        {
            var img = imgExpr == "." ? node : doc.Nodes(imgExpr, node).FirstOrDefault();
            if (img is null)
            {
                continue;
            }
            string? src = null;
            foreach (var attr in attrs)
            {
                var v = HtmlDoc.Attr(img, attr);
                if (v is not null && !(placeholder.Length > 0 && SourceConfig.Match(placeholder, v) is not null))
                {
                    src = v;
                    break;
                }
            }
            if (src is null)
            {
                continue;
            }
            int? index = null;
            if (!string.IsNullOrEmpty(indexAttr) && HtmlDoc.Attr(node, indexAttr) is { } iv && iv.All(char.IsAsciiDigit))
            {
                index = int.Parse(iv);
            }
            if (index is null && !string.IsNullOrEmpty(indexFromAlt))
            {
                var alt = HtmlDoc.Attr(img, "alt") ?? HtmlDoc.Attr(img, "title") ?? "";
                if (SourceConfig.Match(indexFromAlt, alt) is { } m && int.TryParse(m.Groups[1].Value, out var ai))
                {
                    index = ai;
                }
            }
            output.Add(new Candidate(index, UrlResolver.Resolve(src, baseUrl)));
        }
        return output;
    }

    [GeneratedRegex(@"(?:https?:)?//[^""'\s<>()\\]+?\.(?:webp|jpe?g|png|gif|avif)(?:\?[^""'\s<>()\\]*)?", RegexOptions.IgnoreCase)]
    private static partial Regex ScriptImageUrl();

    private static List<Candidate> StrategyScript(List<string> scripts, JsonObject s, string baseUrl)
    {
        var exclusions = (s["exclude_assignments"] as JsonArray)?.Select(SourceConfig.Text).OfType<string>().ToList() ?? [];
        var output = new List<Candidate>();
        foreach (var script in scripts)
        {
            var js = RemoveExcludedAssignments(script, exclusions).Replace("\\/", "/");
            output.AddRange(ScriptImageUrl().Matches(js).Select(m => new Candidate(null, UrlResolver.Resolve(m.Value, baseUrl))));
        }
        return output;
    }

    private List<Candidate> StrategyRegex(string html, JsonObject s, string baseUrl)
    {
        html = RemoveExcludedAssignments(html, ScriptExclusions());
        var found = new SortedDictionary<int, string>();
        foreach (var re in (s["patterns"] as JsonArray)?.Select(SourceConfig.Text).OfType<string>() ?? [])
        {
            if (SourceConfig.Pcre(re) is { } regex)
            {
                foreach (Match m in regex.Matches(html))
                {
                    found[m.Index] = m.Value;
                }
            }
        }
        return found.Values.Select(u => new Candidate(null, UrlResolver.Resolve(u, baseUrl))).ToList();
    }

    private List<string> ScriptExclusions() =>
        sel.Objects("chapter.page_strategies").FirstOrDefault(s => SourceConfig.Text(s["type"]) == "script")?["exclude_assignments"] is JsonArray arr
            ? arr.Select(SourceConfig.Text).OfType<string>().ToList()
            : [];

    private static string RemoveExcludedAssignments(string code, IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            code = Regex.Replace(code, @"\b" + Regex.Escape(name) + @"\s*=\s*\[[^\]]*\]", "", RegexOptions.Singleline);
        }
        return code;
    }

    /// <summary>Quita duplicados y URLs de hosts no permitidos (con el motivo, para el diagnóstico).</summary>
    private (List<Candidate> Accepted, List<(string Url, string Reason)> Discarded) FilterCandidates(List<Candidate> candidates)
    {
        var accepted = new List<Candidate>();
        var discarded = new List<(string, string)>();
        var seen = new HashSet<string>();
        foreach (var cand in candidates)
        {
            if (!cand.Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !cand.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                discarded.Add((cand.Url, "esquema no http(s)"));
                continue;
            }
            if (!IsAllowedImageHost(cand.Url))
            {
                discarded.Add((cand.Url, $"host no permitido ({UrlResolver.Host(cand.Url)})"));
                continue;
            }
            if (seen.Add(cand.Url))
            {
                accepted.Add(cand); // un duplicado conserva la primera aparición
            }
        }
        return (accepted, discarded);
    }

    public bool IsAllowedImageHost(string url)
    {
        var host = UrlResolver.Host(url);
        return host.Length > 0 && sel.List("image_hosts").Any(re => SourceConfig.Match(re, host) is not null);
    }

    // =================================================================== manga

    public MangaInfo ParseManga(string html, string url)
    {
        var doc = new HtmlDoc(html);
        var match = MatchUrl(url, "manga") ?? [];
        var manga = new MangaInfo("zonatmo", url, match.GetValueOrDefault("id"));

        var title = doc.First(sel.List("manga.title_xpath"));
        var cleanup = sel.String("manga.title_cleanup_regex");
        if (title is not null && cleanup.Length > 0 && SourceConfig.Pcre(cleanup) is { } clean)
        {
            title = clean.Replace(title, "").Trim();
        }
        manga.Title = string.IsNullOrEmpty(title) ? null : title;
        manga.Type = doc.First(sel.List("manga.type_xpath")) ?? match.GetValueOrDefault("type")?.ToUpperInvariant();
        var cover = doc.First(sel.List("manga.cover_xpath"));
        manga.CoverUrl = cover is null ? null : UrlResolver.Resolve(cover, url);
        manga.Description = doc.First(sel.List("manga.description_xpath"));
        manga.Status = doc.First(sel.List("manga.status_xpath"));
        var demography = doc.First(sel.List("manga.demography_xpath"));
        manga.Demography = string.IsNullOrEmpty(demography) ? null : Regex.Replace(demography, @"\s+", " ").Trim();
        manga.Genres = doc.Texts(sel.String("manga.genres_xpath"));
        manga.Synonyms = doc.Texts(sel.String("manga.synonyms_xpath"));
        manga.Authors = doc.Texts(sel.String("manga.authors_xpath"));
        manga.Artists = doc.Texts(sel.String("manga.artists_xpath"));

        IReadOnlyList<XPathNavigator> items = [];
        foreach (var expr in sel.List("manga.chapter_items_xpath"))
        {
            items = doc.Nodes(expr);
            if (items.Count > 0)
            {
                break;
            }
        }
        var seenUploads = new HashSet<string>();
        foreach (var li in items)
        {
            var label = doc.First(sel.String("manga.chapter_label_xpath"), li);
            var number = HtmlDoc.Attr(li, sel.String("manga.chapter_number_attr", "data-chapter-number"));
            if (number is null && label is not null && SourceConfig.Match(sel.String("manga.chapter_label_regex"), label) is { } lm)
            {
                number = lm.Groups["chapter"].Value;
            }
            if (number is null)
            {
                continue;
            }
            var entry = new MangaChapter(number, label);
            foreach (var link in doc.Nodes(sel.String("manga.version_link_xpath"), li))
            {
                var href = UrlResolver.Resolve(HtmlDoc.Attr(link, "href") ?? "", url);
                var uploadId = MatchUrl(href, "chapter")?.GetValueOrDefault("id");
                if (uploadId is null || !seenUploads.Add(uploadId))
                {
                    continue;
                }
                var scanNode = doc.Nodes(sel.String("manga.version_scan_xpath"), link).FirstOrDefault();
                string? date = null;
                if (doc.First(sel.String("manga.version_date_xpath"), link) is { } dateText
                    && SourceConfig.Match(sel.String("manga.version_date_regex"), dateText) is { } dm)
                {
                    date = $"{int.Parse(dm.Groups["y"].Value):D4}-{int.Parse(dm.Groups["m"].Value):D2}-{int.Parse(dm.Groups["d"].Value):D2}";
                }
                var scanName = scanNode is null ? null : HtmlDoc.Text(scanNode) is { Length: > 0 } sn ? sn : null;
                var scanHref = scanNode is null ? null : HtmlDoc.Attr(scanNode, "href");
                entry.Versions.Add(new MangaVersion(uploadId, href, scanName, scanHref is null ? null : UrlResolver.Resolve(scanHref, url), date));
            }
            if (entry.Versions.Count > 0)
            {
                manga.Chapters.Add(entry);
            }
        }
        return manga;
    }

    /// <summary>Completa un capítulo con los datos de la ficha del manga (scan, fecha, autores…).</summary>
    public void ApplyMangaInfo(ChapterInfo c, MangaInfo m)
    {
        if (m.Title is not null) c.MangaTitle = m.Title;
        c.MangaId ??= m.Id;
        c.MangaUrl ??= m.Url;
        void Set(string key, object? value)
        {
            if (value is not null && value is not List<string> { Count: 0 }) c.Metadata[key] = value;
        }
        Set("mangaType", m.Type);
        Set("coverUrl", m.CoverUrl);
        Set("authors", m.Authors);
        Set("artists", m.Artists);
        Set("genres", m.Genres);
        Set("status", m.Status);
        Set("synonyms", m.Synonyms);
        Set("description", m.Description);
        if (c.UploadId is not null && m.FindVersion(c.UploadId) is { } found)
        {
            c.ScanName = found.Version.ScanName;
            c.ScanUrl = found.Version.ScanUrl;
            c.PublishedAt = found.Version.Date;
            c.ChapterNumber ??= found.Chapter.Number;
            c.Metadata["versions"] = found.Chapter.Versions.Count;
        }
        else
        {
            c.Warnings.Add("Esta subida no aparece en la ficha del manga; no se pudo obtener scan ni fecha.");
        }
    }

    // ================================================================= helpers

    /// <summary>Grupos con nombre si la ruta de la URL coincide con el tipo ("chapter" o "manga").</summary>
    public Dictionary<string, string>? MatchUrl(string url, string type)
    {
        var path = UrlResolver.PathOf(url);
        foreach (var re in sel.List("url_patterns." + type))
        {
            if (SourceConfig.Pcre(re) is { } regex && regex.Match(path) is { Success: true } m)
            {
                return regex.GetGroupNames().Where(g => !int.TryParse(g, out _) && m.Groups[g].Success)
                    .ToDictionary(g => g, g => m.Groups[g].Value);
            }
        }
        return null;
    }

    private static Dictionary<string, string> Named(string pattern, string? input)
    {
        if (input is null || pattern.Length == 0 || SourceConfig.Pcre(pattern) is not { } regex || regex.Match(input) is not { Success: true } m)
        {
            return [];
        }
        return regex.GetGroupNames().Where(g => !int.TryParse(g, out _) && m.Groups[g].Success && m.Groups[g].Value.Length > 0)
            .ToDictionary(g => g, g => m.Groups[g].Value);
    }

    private static string? FirstNonEmpty(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();

    /// <summary>Como stripcslashes de PHP para los valores de variables JS (\/, \", \n, \xNN…).</summary>
    public static string StripCSlashes(string s)
    {
        if (!s.Contains('\\'))
        {
            return s;
        }
        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] != '\\' || i + 1 >= s.Length)
            {
                sb.Append(s[i]);
                continue;
            }
            var c = s[++i];
            switch (c)
            {
                case 'n': sb.Append('\n'); break;
                case 't': sb.Append('\t'); break;
                case 'r': sb.Append('\r'); break;
                case 'a': sb.Append('\a'); break;
                case 'v': sb.Append('\v'); break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'x' when i + 1 < s.Length && Uri.IsHexDigit(s[i + 1]):
                    var hex = new string(s.Skip(i + 1).TakeWhile(Uri.IsHexDigit).Take(2).ToArray());
                    sb.Append((char)Convert.ToInt32(hex, 16));
                    i += hex.Length;
                    break;
                case >= '0' and <= '7':
                    var oct = new string(s.Skip(i).TakeWhile(ch => ch is >= '0' and <= '7').Take(3).ToArray());
                    sb.Append((char)Convert.ToInt32(oct, 8));
                    i += oct.Length - 1;
                    break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }
}
