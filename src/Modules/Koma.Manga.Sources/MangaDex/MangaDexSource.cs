using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Koma.Core.Naming;
using Koma.Net;
using Koma.Manga.Sources.Common;

namespace Koma.Manga.Sources.MangaDex;

/// <summary>
/// MangaDex por su API oficial (api.mangadex.org), en español (es y es-la). Reglas de la API que se cumplen:
/// User-Agent propio (lo pone el perfil de red de la fuente), ≤ 5 peticiones/s, el servidor de imágenes (/at-home) como
/// mucho 40 veces por minuto, capítulos retirados (isUnavailable) o alojados fuera (externalUrl, p. ej. MangaPlus)
/// descartados. Las imágenes se piden al servidor oficial uploads.mangadex.org (no a los nodos MD@Home, que exigirían
/// enviar un informe por cada imagen) y el grupo que tradujo se conserva como «scan».
/// </summary>
public sealed partial class MangaDexSource(IHttpFetcher web, string api = "https://api.mangadex.org") : IMangaSource
{
    public const string ImageHost = "uploads.mangadex.org";
    public static readonly string[] Languages = ["es-la", "es"];

    [GeneratedRegex(@"^/title/([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})", RegexOptions.IgnoreCase)]
    private static partial Regex TitlePath();

    [GeneratedRegex(@"^/chapter/([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})", RegexOptions.IgnoreCase)]
    private static partial Regex ChapterPath();

    // El servidor de imágenes admite 40 consultas por minuto por IP.
    private readonly RateLimiter _atHome = new(40 / 60.0, 0);

    public SourceDescriptor Descriptor => SourceCatalog.Find(SourceCatalog.MangaDex)!;

    public UrlKind? Recognize(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return null;
        if (!u.Host.Equals("mangadex.org", StringComparison.OrdinalIgnoreCase) && !u.Host.Equals("www.mangadex.org", StringComparison.OrdinalIgnoreCase)) return null;
        if (ChapterPath().IsMatch(u.AbsolutePath)) return UrlKind.Chapter;
        if (TitlePath().IsMatch(u.AbsolutePath)) return UrlKind.Series;
        return null;
    }

    public string NormalizeUrl(string url)
    {
        var u = new Uri(url.Trim());
        if (ChapterPath().Match(u.AbsolutePath) is { Success: true } c) return "https://mangadex.org/chapter/" + c.Groups[1].Value.ToLowerInvariant();
        if (TitlePath().Match(u.AbsolutePath) is { Success: true } t) return "https://mangadex.org/title/" + t.Groups[1].Value.ToLowerInvariant();
        return "https://mangadex.org" + u.AbsolutePath.TrimEnd('/');
    }

    private static string IdOf(string url, Regex pattern) => pattern.Match(new Uri(url).AbsolutePath).Groups[1].Value.ToLowerInvariant();

    // ===================================================================== ficha

    public async Task<MangaInfo> GetSeriesAsync(string url, NetPriority priority, bool fresh = false, CancellationToken ct = default)
    {
        if (Recognize(url) != UrlKind.Series) throw new SourceException("La URL no es la ficha de una obra de MangaDex (/title/…).");
        var id = IdOf(NormalizeUrl(url), TitlePath());
        var manga = ParseManga(await JsonAsync($"{api}/manga/{id}?includes[]=cover_art&includes[]=author&includes[]=artist", priority, ct));
        // Capítulos de 100 en 100 (la API no da más de 10.000).
        for (var offset = 0; offset < 10_000; offset += 100)
        {
            var feed = await JsonAsync($"{api}/manga/{id}/feed?{LanguageQuery("translatedLanguage")}&order[chapter]=desc&includes[]=scanlation_group" +
                "&contentRating[]=safe&contentRating[]=suggestive&contentRating[]=erotica&contentRating[]=pornographic" +
                $"&limit=100&offset={offset}", priority, ct);
            var total = AddFeed(manga, feed);
            if (offset + 100 >= total) break;
        }
        if (manga.Chapters.Count == 0)
        {
            // MangaDex sigue listando obras cuyos capítulos retiró a pedido de la editorial: se avisa en vez de agregarla vacía.
            var retired = await JsonAsync($"{api}/manga/{id}/feed?{LanguageQuery("translatedLanguage")}&includeUnavailable=1" +
                "&contentRating[]=safe&contentRating[]=suggestive&contentRating[]=erotica&contentRating[]=pornographic&limit=1", priority, ct);
            if (retired.Long("total") is > 0)
                throw new SourceException("MangaDex retiró los capítulos en español de esta obra por derechos de autor. Búscala en otra fuente.");
        }
        return manga;
    }

    private static string LanguageQuery(string name) => string.Join("&", Languages.Select(l => $"{name}[]={l}"));

    public static MangaInfo ParseManga(JsonNode? root)
    {
        var data = root.At("data") ?? throw new SourceException("MangaDex no devolvió la obra.");
        var id = data.Str("id") ?? throw new SourceException("MangaDex no devolvió la obra.");
        var a = data.At("attributes");
        var manga = new MangaInfo(SourceCatalog.MangaDex, "https://mangadex.org/title/" + id, id)
        {
            Title = Localized(a.At("title")) ?? Localized(a.At("altTitles.0")),
            Description = Localized(a.At("description")),
            Status = a.Str("status") switch
            {
                "ongoing" => "Publicándose", "completed" => "Finalizado", "hiatus" => "Pausado", "cancelled" => "Cancelado", _ => null,
            },
            Type = a.Str("originalLanguage") switch { "ko" => "Manhwa", "zh" or "zh-hk" => "Manhua", "ja" => "Manga", _ => "Manga" },
            Demography = a.Str("publicationDemographic") switch
            {
                "shounen" => "Shounen", "shoujo" => "Shoujo", "seinen" => "Seinen", "josei" => "Josei", _ => null,
            },
            IsAdult = a.Str("contentRating") is "erotica" or "pornographic",
        };
        foreach (var alt in a.Items("altTitles"))
            if (Localized(alt) is { } t && !string.Equals(t, manga.Title, StringComparison.OrdinalIgnoreCase) && !manga.Synonyms.Contains(t)) manga.Synonyms.Add(t);
        manga.Synonyms = manga.Synonyms.Take(6).ToList();
        foreach (var tag in a.Items("tags"))
            if (tag.Str("attributes.name.en") is { } en) manga.Genres.Add(Genres.GetValueOrDefault(en, en));
        foreach (var rel in data.Items("relationships"))
        {
            switch (rel.Str("type"))
            {
                case "author" when rel.Str("attributes.name") is { } n && !manga.Authors.Contains(n): manga.Authors.Add(n); break;
                case "artist" when rel.Str("attributes.name") is { } n && !manga.Artists.Contains(n): manga.Artists.Add(n); break;
                case "cover_art" when rel.Str("attributes.fileName") is { } f: manga.CoverUrl = $"https://{ImageHost}/covers/{id}/{f}.512.jpg"; break;
            }
        }
        return manga;
    }

    /// <summary>Añade los capítulos de una página del feed (agrupados por número; cada grupo o idioma es una versión). Devuelve el total.</summary>
    public static int AddFeed(MangaInfo manga, JsonNode? feed)
    {
        foreach (var c in feed.Items("data"))
        {
            var a = c.At("attributes");
            var id = c.Str("id");
            if (id is null || a.Str("externalUrl") is not null || a.Bool("isUnavailable") || a.Long("pages") is 0) continue;
            var number = a.Str("chapter") ?? "0"; // sin número: oneshot
            if (!ChapterNumber.TryParse(number, out _)) continue;
            var chapter = manga.Chapters.FirstOrDefault(x => x.Number == number);
            if (chapter is null)
            {
                chapter = new MangaChapter(number, a.Str("title"));
                manga.Chapters.Add(chapter);
            }
            chapter.Versions.Add(new MangaVersion(id, "https://mangadex.org/chapter/" + id, ScanOf(c), null, SourceJson.Day(a.Str("publishAt") ?? a.Str("readableAt"))));
        }
        return (int)(feed.Long("total") ?? 0);
    }

    /// <summary>Grupos que tradujeron («A & B») y el idioma si es de España: «Grupo (España)».</summary>
    private static string ScanOf(JsonNode chapter)
    {
        var groups = chapter.Items("relationships").Where(r => r.Str("type") == "scanlation_group").Select(r => r.Str("attributes.name")).OfType<string>().ToList();
        var name = groups.Count > 0 ? string.Join(" & ", groups) : "Sin grupo";
        return chapter.Str("attributes.translatedLanguage") == "es" ? name + " (España)" : name;
    }

    // ===================================================================== capítulo

    public async Task<ChapterInfo> AnalyzeChapterAsync(string url, NetPriority priority, CancellationToken ct = default)
    {
        if (Recognize(url) != UrlKind.Chapter) throw new SourceException("La URL no es un capítulo de MangaDex (/chapter/…).");
        url = NormalizeUrl(url);
        var id = IdOf(url, ChapterPath());
        var chapter = ParseChapter(await JsonAsync($"{api}/chapter/{id}?includes[]=manga&includes[]=scanlation_group", priority, ct), url);
        await _atHome.AcquireAsync(ct);
        ApplyAtHome(chapter, await JsonAsync($"{api}/at-home/server/{id}", priority, ct));
        return chapter;
    }

    public static ChapterInfo ParseChapter(JsonNode? root, string url)
    {
        var data = root.At("data") ?? throw new SourceException("MangaDex no devolvió el capítulo.");
        var a = data.At("attributes");
        if (a.Str("externalUrl") is { } external)
            throw new SourceException($"Este capítulo no está en MangaDex: se lee en otro sitio ({new Uri(external).Host}).");
        if (a.Bool("isUnavailable")) throw new SourceException("MangaDex retiró este capítulo (no está disponible).");
        var chapter = new ChapterInfo(SourceCatalog.MangaDex, url)
        {
            UploadId = data.Str("id"),
            ChapterNumber = a.Str("chapter") ?? "0",
            ChapterTitle = a.Str("title"),
            ScanName = ScanOf(data),
            PublishedAt = SourceJson.Day(a.Str("publishAt")),
            ExpectedPageCount = (int?)a.Long("pages"),
        };
        if (data.Items("relationships").FirstOrDefault(r => r.Str("type") == "manga") is { } manga)
        {
            chapter.MangaId = manga.Str("id");
            chapter.MangaUrl = "https://mangadex.org/title/" + chapter.MangaId;
            chapter.MangaTitle = Localized(manga.At("attributes.title"));
        }
        chapter.Metadata["credits"] = "MangaDex · " + chapter.ScanName;
        return chapter;
    }

    /// <summary>Páginas del servidor oficial (hash y nombres de /at-home/server).</summary>
    public static void ApplyAtHome(ChapterInfo chapter, JsonNode? root)
    {
        var hash = root.Str("chapter.hash") ?? throw new SourceException("MangaDex no devolvió las páginas del capítulo.");
        var index = 0;
        foreach (var file in root.Items("chapter.data").Select(f => f.Str()).OfType<string>())
            chapter.Pages.Add(new PageInfo(++index, $"https://{ImageHost}/data/{hash}/{file}"));
        if (chapter.Pages.Count == 0) throw new SourceException("El capítulo no tiene páginas en MangaDex.");
    }

    // ===================================================================== resto

    public async Task<DiagnosticReport> DiagnoseAsync(string url, CancellationToken ct = default)
    {
        var report = new DiagnosticReport(url) { StrategyUsed = "API oficial de MangaDex" };
        try
        {
            if (Recognize(url) == UrlKind.Series)
            {
                var m = await GetSeriesAsync(url, NetPriority.Interactive, true, ct);
                report.Manga = report.Title = m.Title;
                report.ImagesFound = m.Chapters.Count;
                report.Strategies.Add(KeyValuePair.Create("capítulos en español", m.Chapters.Count));
                report.Strategies.Add(KeyValuePair.Create("versiones", m.VersionCount));
            }
            else
            {
                var c = await AnalyzeChapterAsync(url, NetPriority.Interactive, ct);
                report.Manga = c.MangaTitle;
                report.Chapter = c.ChapterNumber;
                report.ImagesFound = c.PageCount;
                report.ExpectedTotal = c.ExpectedPageCount;
                report.Hosts = c.Hosts;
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

    public IReadOnlyDictionary<string, string> ImageHeaders(ChapterInfo chapter) => new Dictionary<string, string>();

    public bool IsAllowedImageUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == "https" && u.Host.Equals(ImageHost, StringComparison.OrdinalIgnoreCase);

    private async Task<JsonNode?> JsonAsync(string url, NetPriority priority, CancellationToken ct)
    {
        var r = await web.GetAsync(url, accept: "application/json", priority: priority, ct: ct);
        if (!r.Ok)
        {
            var message = r.Status == 404 ? "MangaDex no encuentra esa obra o capítulo." : r.Describe();
            throw new SourceException(message, null, r.Status) { IsBlocked = r.IsChallenge, RetryAfterSeconds = r.RetryAfterSeconds };
        }
        return SourceJson.Parse(r.Text) ?? throw new SourceException("MangaDex devolvió una respuesta que no es JSON.");
    }

    /// <summary>El texto en español si lo hay; si no, el inglés, el romanizado o el primero.</summary>
    private static string? Localized(JsonNode? map)
    {
        if (map is not JsonObject o || o.Count == 0) return map.Str();
        foreach (var lang in new[] { "es-la", "es", "en", "ja-ro", "ko-ro", "zh-ro" })
            if (o[lang].Str() is { } s) return s;
        return o.Select(kv => kv.Value.Str()).FirstOrDefault(s => s is not null);
    }

    /// <summary>Etiquetas habituales de MangaDex en español (el resto se deja en inglés).</summary>
    private static readonly Dictionary<string, string> Genres = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Action"] = "Acción", ["Adventure"] = "Aventura", ["Comedy"] = "Comedia", ["Drama"] = "Drama", ["Fantasy"] = "Fantasía",
        ["Romance"] = "Romance", ["Slice of Life"] = "Recuentos de la vida", ["School Life"] = "Vida escolar", ["Supernatural"] = "Sobrenatural",
        ["Mystery"] = "Misterio", ["Horror"] = "Terror", ["Psychological"] = "Psicológico", ["Sci-Fi"] = "Ciencia ficción", ["Sports"] = "Deportes",
        ["Tragedy"] = "Tragedia", ["Historical"] = "Histórico", ["Magic"] = "Magia", ["Martial Arts"] = "Artes marciales", ["Isekai"] = "Isekai",
        ["Demons"] = "Demonios", ["Monsters"] = "Monstruos", ["Military"] = "Militar", ["Music"] = "Música", ["Cooking"] = "Cocina",
        ["Mecha"] = "Mecha", ["Thriller"] = "Thriller", ["Crime"] = "Crimen", ["Medical"] = "Médico", ["Philosophical"] = "Filosófico",
        ["Reincarnation"] = "Reencarnación", ["Time Travel"] = "Viajes en el tiempo", ["Harem"] = "Harem", ["Gore"] = "Gore", ["Survival"] = "Supervivencia",
        ["Video Games"] = "Videojuegos", ["Villainess"] = "Villana", ["Office Workers"] = "Oficinistas", ["Superhero"] = "Superhéroes", ["Wuxia"] = "Wuxia",
        ["Boys' Love"] = "Boys Love", ["Girls' Love"] = "Girls Love", ["Award Winning"] = "Premiada", ["Long Strip"] = "Tira larga",
        ["Full Color"] = "A color", ["Web Comic"] = "Webcómic", ["Oneshot"] = "Oneshot", ["Adaptation"] = "Adaptación",
    };
}
