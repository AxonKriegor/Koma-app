using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Koma.Core.Naming;
using Koma.Net;
using Koma.Manga.Sources.Common;

namespace Koma.Manga.Sources.ManhwaWeb;

/// <summary>
/// ManhwaWeb (manhwaweb.com, web en React) por la API pública que usa la propia web, sin cuenta. Las fichas son
/// /manhwa/{id} o /manga/{id} y los capítulos /leer/{id}-{número} (/leer_18/ en los de adultos). Las imágenes vienen de
/// servidores variables (img2mw.xyz, ImageShack…) y piden el Referer de la web. Las novelas de texto no se admiten.
/// </summary>
public sealed partial class ManhwaWebSource(IHttpFetcher web, string domain = "manhwaweb.com",
    string api = "https://manhwawebbackend-production.up.railway.app") : IMangaSource
{
    [GeneratedRegex(@"^/(manhwa|manga|manhua)/([^/]+)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex SeriesPath();

    [GeneratedRegex(@"^/(leer|leer_18)/([^/]+)/?$", RegexOptions.IgnoreCase)]
    private static partial Regex ChapterPath();

    /// <summary>«ya-puedo-llorar_1773587597209-35» → serie «ya-puedo-llorar_1773587597209», capítulo 35 (o «35.5»).</summary>
    [GeneratedRegex(@"^(?<serie>.+)-(?<cap>\d+(?:\.\d+)?)(?:_(?<ver>\w+))?$")]
    private static partial Regex ChapterId();

    public string Domain => domain;
    public SourceDescriptor Descriptor => SourceCatalog.Find(SourceCatalog.ManhwaWeb)! with { Domain = domain };

    public UrlKind? Recognize(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return null;
        var host = u.Host.ToLowerInvariant();
        if (host != domain && host != "www." + domain) return null;
        if (ChapterPath().IsMatch(u.AbsolutePath)) return UrlKind.Chapter;
        if (SeriesPath().IsMatch(u.AbsolutePath)) return UrlKind.Series;
        return null;
    }

    public string NormalizeUrl(string url) => $"https://{domain}{new Uri(url.Trim()).AbsolutePath.TrimEnd('/')}";

    // ===================================================================== ficha

    public async Task<MangaInfo> GetSeriesAsync(string url, NetPriority priority, bool fresh = false, CancellationToken ct = default)
    {
        if (Recognize(url) != UrlKind.Series) throw new SourceException("La URL no es la ficha de una obra de ManhwaWeb (/manhwa/…).");
        var id = SeriesPath().Match(new Uri(url).AbsolutePath).Groups[2].Value;
        return ParseSeries(await JsonAsync($"{api}/manhwa/see/{Uri.EscapeDataString(id)}", priority, ct), domain);
    }

    public static MangaInfo ParseSeries(JsonNode? s, string domain = "manhwaweb.com")
    {
        var id = s.Str("real_id") ?? s.Str("_id") ?? throw new SourceException("ManhwaWeb no devolvió la obra.");
        var type = s.Str("_tipo");
        if (type is "novela" or "novel") throw new SourceException("Es una novela de texto: Koma solo descarga manga, manhwa y manhua por ahora.");
        var manga = new MangaInfo(SourceCatalog.ManhwaWeb, $"https://{domain}/manhwa/{id}", id)
        {
            Title = s.Str("name_esp") ?? s.Str("the_real_name") ?? s.Str("_name"),
            Description = s.Str("_sinopsis"),
            CoverUrl = s.Str("_imagen"),
            IsAdult = s.Str("_erotico") == "si",
            Type = type switch { "manhwa" => "Manhwa", "manhua" => "Manhua", "one_shot" => "One shot", _ => "Manga" },
            Status = s.Str("_status") switch
            {
                "publicandose" => "Publicándose", "finalizado" => "Finalizado", "pausado" => "Pausado", "cancelado" => "Cancelado", _ => null,
            },
            Demography = s.Str("_demografi") switch
            {
                "shonen" => "Shounen", "shojo" => "Shoujo", "seinen" => "Seinen", "josei" => "Josei", { } d => CultureInfo.CurrentCulture.TextInfo.ToTitleCase(d), _ => null,
            },
        };
        foreach (var g in s.Items("_categoris"))
            if (g is JsonObject o && o.FirstOrDefault().Value.Str() is { } name) manga.Genres.Add(name);
        foreach (var a in s.Items("autor").Select(x => x.Str("name")).OfType<string>()) if (!manga.Authors.Contains(a)) manga.Authors.Add(a);
        foreach (var a in s.Items("artista").Select(x => x.Str("name")).OfType<string>()) if (!manga.Artists.Contains(a)) manga.Artists.Add(a);
        foreach (var n in s.Items("others_name").Select(x => x.Str()).OfType<string>().Append(s.Str("_name")).OfType<string>())
            if (!string.Equals(n, manga.Title, StringComparison.OrdinalIgnoreCase) && !manga.Synonyms.Contains(n)) manga.Synonyms.Add(n);

        foreach (var c in s.Items("chapters"))
        {
            var number = c.Str("chapter");
            if (number is null || !ChapterNumber.TryParse(number, out _)) continue;
            var chapter = manga.Chapters.FirstOrDefault(x => x.Number == number);
            if (chapter is null) manga.Chapters.Add(chapter = new MangaChapter(number, null));
            var versions = c.Items("versions").ToList();
            if (versions.Count == 0) versions = [c];
            foreach (var v in versions)
            {
                var link = v.Str("link") ?? c.Str("link");
                if (link is null || !Uri.TryCreate(link, UriKind.Absolute, out var lu)) continue;
                var chapterId = lu.AbsolutePath.TrimEnd('/').Split('/')[^1];
                if (chapter.Versions.Any(x => x.UploadId == chapterId)) continue;
                var scan = string.Join(" & ", v.Items("joint").Select(j => j.Str("name")).OfType<string>());
                chapter.Versions.Add(new MangaVersion(chapterId, $"https://{domain}{lu.AbsolutePath}", scan.Length > 0 ? scan : null, null,
                    SourceJson.DayFromMillis(v.Long("create") ?? c.Long("create"))));
            }
        }
        // La web los da del primero al último: se dejan del más reciente al primero, como en las demás fuentes.
        manga.Chapters.Sort((x, y) => ChapterNumber.Parse(y.Number).CompareTo(ChapterNumber.Parse(x.Number)));
        return manga;
    }

    // ===================================================================== capítulo

    public async Task<ChapterInfo> AnalyzeChapterAsync(string url, NetPriority priority, CancellationToken ct = default)
    {
        if (Recognize(url) != UrlKind.Chapter) throw new SourceException("La URL no es un capítulo de ManhwaWeb (/leer/…).");
        url = NormalizeUrl(url);
        var id = ChapterPath().Match(new Uri(url).AbsolutePath).Groups[2].Value;
        return ParseChapter(await JsonAsync($"{api}/chapters/see/{Uri.EscapeDataString(id)}", priority, ct), url, domain);
    }

    public static ChapterInfo ParseChapter(JsonNode? root, string url, string domain = "manhwaweb.com")
    {
        var data = root.At("chapter") ?? throw new SourceException("ManhwaWeb no devolvió el capítulo.");
        var id = new Uri(url).AbsolutePath.TrimEnd('/').Split('/')[^1];
        var mangaId = root.Str("real_id") ?? ChapterId().Match(id).Groups["serie"].Value;
        var chapter = new ChapterInfo(SourceCatalog.ManhwaWeb, url)
        {
            UploadId = id,
            ChapterNumber = data.Str("chapter") ?? ChapterId().Match(id).Groups["cap"].Value,
            MangaTitle = root.Str("name"),
            MangaId = mangaId,
            MangaUrl = mangaId.Length > 0 ? $"https://{domain}/manhwa/{mangaId}" : null,
        };
        var index = 0;
        foreach (var img in data.Items("img").Select(i => SourceJson.CleanUrl(i.Str())).OfType<string>()) chapter.Pages.Add(new PageInfo(++index, img));
        if (root.Bool("roto")) chapter.Warnings.Add("ManhwaWeb marca este capítulo como roto: puede tener páginas dañadas.");
        if (chapter.Pages.Count == 0) throw new SourceException("ManhwaWeb no tiene las páginas de este capítulo.");
        return chapter;
    }

    // ===================================================================== resto

    public async Task<DiagnosticReport> DiagnoseAsync(string url, CancellationToken ct = default)
    {
        var report = new DiagnosticReport(url) { StrategyUsed = "API de ManhwaWeb" };
        try
        {
            if (Recognize(url) == UrlKind.Series)
            {
                var m = await GetSeriesAsync(url, NetPriority.Interactive, true, ct);
                report.Manga = report.Title = m.Title;
                report.ImagesFound = m.Chapters.Count;
                report.Strategies.Add(KeyValuePair.Create("capítulos", m.Chapters.Count));
            }
            else
            {
                var c = await AnalyzeChapterAsync(url, NetPriority.Interactive, ct);
                report.Manga = c.MangaTitle;
                report.Chapter = c.ChapterNumber;
                report.ImagesFound = c.PageCount;
                report.Hosts = c.Hosts;
                report.Warnings.AddRange(c.Warnings);
            }
            report.HtmlOk = true;
            report.HttpStatus = 200;
        }
        catch (SourceException e)
        {
            report.HttpStatus = e.Status == 0 ? null : e.Status;
            report.Errors.Add(e.Message);
        }
        return report;
    }

    /// <summary>Las imágenes piden el Referer de la web (sin él, 403).</summary>
    public IReadOnlyDictionary<string, string> ImageHeaders(ChapterInfo chapter) => new Dictionary<string, string> { ["Referer"] = $"https://{domain}/" };

    /// <summary>Los servidores de imágenes cambian (los da la API): cualquier https público; la red sigue bloqueando redes privadas.</summary>
    public bool IsAllowedImageUrl(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == "https";

    private async Task<JsonNode?> JsonAsync(string url, NetPriority priority, CancellationToken ct)
    {
        var headers = new Dictionary<string, string> { ["Referer"] = $"https://{domain}/", ["Origin"] = $"https://{domain}" };
        var r = await web.GetAsync(url, headers, "application/json", priority, ct);
        if (!r.Ok)
        {
            var message = r.Status == 404 ? "ManhwaWeb no encuentra esa obra o capítulo." : r.Describe();
            throw new SourceException(message, null, r.Status) { IsBlocked = r.IsChallenge, RetryAfterSeconds = r.RetryAfterSeconds };
        }
        return SourceJson.Parse(r.Text) ?? throw new SourceException("ManhwaWeb devolvió una respuesta que no es JSON (¿cambió la dirección de su API?).");
    }
}
