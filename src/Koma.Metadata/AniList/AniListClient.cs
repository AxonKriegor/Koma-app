using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Koma.Core.Text;
using Koma.Net;

namespace Koma.Metadata.AniList;

/// <summary>
/// AniList (API GraphQL pública, sin clave) para manga y anime: búsqueda, ficha con relaciones manga ↔ anime, episodios y
/// calendario de emisión. Va por la red de la app con su perfil (<see cref="MetadataNetworks.AniList"/>: 30 peticiones
/// por minuto como tope). Además se respetan sus cabeceras: con el cupo agotado (X-RateLimit-Remaining) o tras un 429
/// (Retry-After), las siguientes peticiones esperan (en segundo plano) o fallan al momento (interactivas, si hay que
/// esperar más de 5 s). Debe ser único en la app (singleton) para que la pausa sea común.
/// </summary>
public sealed partial class AniListClient
{
    public const string Provider = "anilist";
    public const string Endpoint = "https://graphql.anilist.co";

    private const string Name = "AniList";
    private static readonly TimeSpan InteractiveMaxWait = TimeSpan.FromSeconds(5);

    private const string MediaFields = "id idMal type title{romaji english native} synonyms format status(version:2) countryOfOrigin isAdult " +
        "startDate{year month day} endDate{year month day} season seasonYear averageScore meanScore genres coverImage{extraLarge medium} " +
        "bannerImage description(asHtml:false) siteUrl episodes duration chapters volumes";

    public const string SearchQuery = "query($s:String,$t:MediaType){Page(perPage:10){media(search:$s,type:$t,sort:SEARCH_MATCH){" + MediaFields + "}}}";

    public const string DetailQuery = "query($id:Int){Media(id:$id){" + MediaFields + " nextAiringEpisode{episode airingAt} " +
        "airingSchedule(notYetAired:true,perPage:25){nodes{episode airingAt}} streamingEpisodes{title} " +
        "relations{edges{relationType(version:2) node{id type format status title{romaji english native}}}}}}";

    private readonly IHttpFetcher _web;
    private readonly TimeProvider _time;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly string _endpoint;
    private readonly object _gate = new();
    private DateTimeOffset _pauseUntil = DateTimeOffset.MinValue;

    /// <param name="web">La red de <see cref="MetadataNetworks.AniList"/>.</param>
    /// <param name="delay">Espera (null = Task.Delay); las pruebas la simulan.</param>
    public AniListClient(IHttpFetcher web, TimeProvider? time = null, Func<TimeSpan, CancellationToken, Task>? delay = null, string endpoint = Endpoint)
    {
        _web = web;
        _time = time ?? TimeProvider.System;
        _delay = delay ?? ((t, ct) => Task.Delay(t, ct));
        _endpoint = endpoint;
    }

    /// <summary>Hasta cuándo AniList pidió no consultar (o el pasado si no hay pausa).</summary>
    public DateTimeOffset PausedUntil
    {
        get
        {
            lock (_gate) return _pauseUntil;
        }
    }

    // ===================== Operaciones =====================

    /// <summary>Busca en AniList por parecido (una petición, hasta 10 resultados).</summary>
    public async Task<IReadOnlyList<AniListMedia>> SearchAsync(string text, AniListMediaType type, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var root = await QueryAsync(SearchQuery, new Dictionary<string, object?> { ["s"] = text.Trim(), ["t"] = TypeName(type) }, priority, ct);
        return ParseSearch(root);
    }

    /// <summary>Ficha completa (relaciones, próximo episodio y calendario); null si AniList no la tiene.</summary>
    public async Task<AniListMedia?> GetAsync(int id, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default)
    {
        try
        {
            var root = await QueryAsync(DetailQuery, new Dictionary<string, object?> { ["id"] = id }, priority, ct);
            return ParseMedia(root.At("data.Media"));
        }
        catch (MetadataException e) when (e.Kind == MetadataErrorKind.NotFound)
        {
            return null;
        }
    }

    // ===================== Elegir la obra =====================

    /// <summary>Parecido mínimo de títulos para aceptar una obra de AniList sin preguntar.</summary>
    public const double MinSimilarity = 0.7;

    /// <summary>
    /// La obra que mejor encaja con la serie: el mayor parecido de títulos, con
    /// pequeños ajustes: el año, el país esperado (manhwa → KR, manhua → CN, manga → JP), las novelas penalizadas si no se
    /// buscan y, a igualdad, el orden de AniList. null si ninguna llega a <see cref="MinSimilarity"/>.
    /// </summary>
    public static AniListMatch? PickBest(IReadOnlyList<AniListMedia> candidates, IReadOnlyList<string> seriesTitles, int? year = null,
        string? country = null, bool novel = false, bool oneShot = false)
    {
        var mine = seriesTitles.Select(TitleNormalizer.Normalize).Where(t => t.Length > 0).Distinct().ToList();
        AniListMatch? best = null;
        for (var i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            var similarity = 0.0;
            foreach (var t in c.Titles.Select(TitleNormalizer.Normalize).Where(t => t.Length > 0))
            {
                foreach (var m in mine) similarity = Math.Max(similarity, MetadataText.Similarity(m, t));
            }
            if (similarity < MinSimilarity) continue;
            var score = similarity - i * 0.005;
            if (year is { } y && c.YearStart is { } start) score += Math.Abs(start - y) <= 1 ? 0.1 : -0.05;
            if (country is not null && c.Country is not null) score += c.Country == country ? 0.05 : -0.05;
            if (novel) score += c.Format == "NOVEL" ? 0.1 : -0.1;
            else if (c.Format == "NOVEL") score -= 0.3;
            if (c.Format == "ONE_SHOT" && !oneShot) score -= 0.05;
            if (best is null || score > best.Score) best = new AniListMatch(c, score, similarity);
        }
        return best;
    }

    /// <summary>¿Es una portada del CDN de AniList? (lo único que se descarga a partir de una respuesta).</summary>
    public static bool IsCoverUrl(string? url) => MetadataText.SafeUrl(url, "anilist.co") is not null;

    // ===================== Lectura =====================

    /// <summary>Obras de una respuesta de búsqueda (data.Page.media).</summary>
    public static IReadOnlyList<AniListMedia> ParseSearch(JsonNode? root) =>
        root.Items("data.Page.media").Select(ParseMedia).OfType<AniListMedia>().ToList();

    /// <summary>Una obra (un elemento de la búsqueda o data.Media de la ficha); null si le faltan el id o el título.</summary>
    public static AniListMedia? ParseMedia(JsonNode? m)
    {
        if (m.Int("id") is not { } id || m.Str("title.romaji") is not { } romaji) return null;
        var score = m.Long("averageScore") ?? m.Long("meanScore");
        var relations = new List<AniListRelation>();
        foreach (var edge in m.Items("relations.edges"))
        {
            var node = edge.At("node");
            if (edge.Str("relationType") is not { } kind || node.Int("id") is not { } rid || ParseType(node.Str("type")) is not { } rtype) continue;
            var title = node.Str("title.romaji") ?? node.Str("title.english") ?? node.Str("title.native") ?? rid.ToString(CultureInfo.InvariantCulture);
            relations.Add(new AniListRelation(kind, rid, rtype, node.Str("format"), node.Str("status"), title));
        }
        return new AniListMedia
        {
            Id = id,
            Type = ParseType(m.Str("type")) ?? (m.Int("chapters") is not null || m.Int("volumes") is not null ? AniListMediaType.Manga : AniListMediaType.Anime),
            Romaji = romaji,
            English = m.Str("title.english"),
            Native = m.Str("title.native"),
            Synonyms = m.Strings("synonyms"),
            MalId = m.Int("idMal"),
            Format = m.Str("format"),
            Status = m.Str("status"),
            Country = m.Str("countryOfOrigin"),
            IsAdult = m.Bool("isAdult") ?? false,
            StartDate = FuzzyDate(m.At("startDate")),
            EndDate = FuzzyDate(m.At("endDate")),
            YearStart = m.Int("startDate.year"),
            YearEnd = m.Int("endDate.year"),
            Season = m.Str("season"),
            SeasonYear = m.Int("seasonYear"),
            Score = score is null ? null : (int)Math.Clamp(score.Value, 0, 100),
            Genres = m.Strings("genres"),
            CoverUrl = MetadataText.SafeUrl(m.Str("coverImage.extraLarge"), "anilist.co"),
            CoverThumb = MetadataText.SafeUrl(m.Str("coverImage.medium"), "anilist.co"),
            BannerUrl = MetadataText.SafeUrl(m.Str("bannerImage"), "anilist.co"),
            Description = MetadataText.CleanHtml(m.Str("description")),
            SiteUrl = MetadataText.SafeUrl(m.Str("siteUrl"), "anilist.co"),
            Episodes = Positive(m.Int("episodes")),
            Duration = Positive(m.Int("duration")),
            Chapters = Positive(m.Int("chapters")),
            Volumes = Positive(m.Int("volumes")),
            NextAiring = Airing(m.At("nextAiringEpisode")),
            AiringSchedule = m.Items("airingSchedule.nodes").Select(Airing).OfType<AniListAiring>().OrderBy(a => a.Episode).ToList(),
            Relations = relations,
            EpisodeTitles = EpisodeTitles(m.Items("streamingEpisodes").Select(e => e.Str("title"))),
        };
    }

    private static int? Positive(int? n) => n > 0 ? n : null;

    /// <summary>«Episode 3 - Título» (así los dan las plataformas de AniList) → 3: «Título». Sin número claro no se usa.</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"^\s*(?:Episode|Episodio|Ep\.?)\s*(\d{1,4})\s*(?:[-–—:.]\s*)?(.*?)\s*$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex EpisodeTitleRegex();

    internal static IReadOnlyDictionary<int, string> EpisodeTitles(IEnumerable<string?> titles)
    {
        var result = new Dictionary<int, string>();
        foreach (var t in titles)
        {
            if (t is null || EpisodeTitleRegex().Match(t) is not { Success: true } m) continue;
            var name = m.Groups[2].Value.Trim();
            if (name.Length is 0 or > 200 || !int.TryParse(m.Groups[1].Value, out var n) || n < 1) continue;
            result.TryAdd(n, name);
        }
        return result;
    }

    private static AniListAiring? Airing(JsonNode? n) =>
        n.Int("episode") is { } ep && n.Long("airingAt") is { } at ? new AniListAiring(ep, DateTimeOffset.FromUnixTimeSeconds(at)) : null;

    private static DateOnly? FuzzyDate(JsonNode? d)
    {
        if (d.Int("year") is not { } y || y is < 1 or > 9999) return null;
        var month = Math.Clamp(d.Int("month") ?? 1, 1, 12);
        var day = Math.Clamp(d.Int("day") ?? 1, 1, DateTime.DaysInMonth(y, month));
        return new DateOnly(y, month, day);
    }

    private static AniListMediaType? ParseType(string? type) => type switch
    {
        "ANIME" => AniListMediaType.Anime,
        "MANGA" => AniListMediaType.Manga,
        _ => null,
    };

    private static string TypeName(AniListMediaType type) => type == AniListMediaType.Anime ? "ANIME" : "MANGA";

    // ===================== Transporte =====================

    private async Task<JsonNode> QueryAsync(string query, IReadOnlyDictionary<string, object?> variables, NetPriority priority, CancellationToken ct)
    {
        await WaitAsync(priority, ct);
        var body = JsonSerializer.Serialize(new Dictionary<string, object?> { ["query"] = query, ["variables"] = variables });
        var r = await _web.PostJsonAsync(_endpoint, body, priority: priority, ct: ct);
        NoteLimits(r);
        var root = r.Error == NetError.None ? JsonRead.Parse(r.Text) : null;
        // AniList responde 404 con {"errors":[{"status":404}],"data":{"Media":null}} cuando la obra no existe.
        if (r.Status == 404 || root.Int("errors.0.status") == 404)
            throw new MetadataException(Provider, MetadataErrorKind.NotFound, "AniList no tiene esa obra.");
        if (r.Status == 429)
        {
            var wait = r.RetryAfterSeconds is > 0 and var s ? s : 60;
            throw new MetadataException(Provider, MetadataErrorKind.RateLimited,
                $"AniList pide esperar {wait} s: se han hecho demasiadas consultas seguidas.");
        }
        if (!r.Ok) throw MetadataException.From(Provider, Name, r);
        if (root is null) throw MetadataException.Unreadable(Provider, Name);
        if (root.At("data") is null && root.Str("errors.0.message") is { } error)
            throw new MetadataException(Provider, MetadataErrorKind.Server, "AniList: " + MetadataText.Clean(error, 200));
        return root;
    }

    /// <summary>Antes de pedir: si AniList avisó de que se acabó el cupo, se espera (en lote) o se avisa (a mano).</summary>
    private async Task WaitAsync(NetPriority priority, CancellationToken ct)
    {
        TimeSpan wait;
        lock (_gate) wait = _pauseUntil - _time.GetUtcNow();
        if (wait <= TimeSpan.Zero) return;
        if (priority == NetPriority.Interactive && wait > InteractiveMaxWait)
        {
            throw new MetadataException(Provider, MetadataErrorKind.RateLimited,
                $"AniList pide esperar {Math.Ceiling(wait.TotalSeconds)} s antes de volver a consultar.");
        }
        await _delay(wait, ct);
    }

    /// <summary>Cabeceras de límite de AniList: con el cupo agotado, las siguientes esperan a que se renueve.</summary>
    private void NoteLimits(WebResponse r)
    {
        var now = _time.GetUtcNow();
        DateTimeOffset? until = null;
        if (r.Status == 429)
        {
            until = now.AddSeconds(Math.Clamp(r.RetryAfterSeconds ?? 60, 1, 120));
        }
        else if (int.TryParse(r.Header("x-ratelimit-remaining"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var remaining) && remaining <= 1)
        {
            until = long.TryParse(r.Header("x-ratelimit-reset"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var reset)
                ? DateTimeOffset.FromUnixTimeSeconds(reset).AddSeconds(1)
                : now.AddSeconds(60);
            // Un reinicio absurdo (reloj del servidor) no deja la app parada más de dos minutos.
            if (until > now.AddMinutes(2)) until = now.AddMinutes(2);
        }
        if (until is null) return;
        lock (_gate)
        {
            if (until > _pauseUntil) _pauseUntil = until.Value;
        }
    }
}
