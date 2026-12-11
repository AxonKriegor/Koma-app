using System.Globalization;
using System.Text.Json.Nodes;
using Koma.Core.Naming;
using Koma.Net;

namespace Koma.Metadata.MangaDex;

/// <summary>Un tomo del agregado de MangaDex. <see cref="Volume"/> null = capítulos sin tomo («none»).</summary>
public sealed record MangaDexVolume(string? Volume, IReadOnlyList<ChapterNumber> Chapters);

/// <summary>Tomos y números de capítulo publicados según MangaDex (GET /manga/{id}/aggregate).</summary>
public sealed record MangaDexAggregate(IReadOnlyList<MangaDexVolume> Volumes)
{
    /// <summary>Todos los capítulos numerados, sin repetir y en orden.</summary>
    public IReadOnlyList<ChapterNumber> Chapters => Volumes.SelectMany(v => v.Chapters).Distinct().Order().ToList();

    /// <summary>¿Hay al menos un tomo numerado? (si no, el agregado no sirve para agrupar).</summary>
    public bool HasVolumes => Volumes.Any(v => v.Volume is not null && v.Chapters.Count > 0);

    /// <summary>Tomo de cada capítulo (solo los que tienen tomo).</summary>
    public IReadOnlyDictionary<ChapterNumber, string> VolumeMap =>
        Volumes.Where(v => v.Volume is not null).SelectMany(v => v.Chapters.Select(c => (c, v.Volume!)))
            .GroupBy(x => x.c).ToDictionary(g => g.Key, g => g.First().Item2);

    /// <summary>Lo que se pasa a <see cref="ChapterCatalog"/> como proveedor «mangadex».</summary>
    public ProviderReport ToReport() => new(CatalogProvider.MangaDex,
        Volumes.SelectMany(v => v.Chapters.Select(c => new CatalogEntry(c, v.Volume))).ToList());
}

/// <summary>Una obra de MangaDex (de /manga/{id} o de su búsqueda).</summary>
/// <param name="AniListId">Enlace «al» de la ficha.</param>
/// <param name="MangaUpdatesSlug">Enlace «mu» de la ficha (el identificador corto de la web de MangaUpdates).</param>
/// <param name="LastChapter">Último capítulo según la ficha (solo lo rellenan en obras terminadas).</param>
public sealed record MangaDexManga(string Id, IReadOnlyList<string> Titles, string? Spanish, string? English, int? AniListId,
    string? MangaUpdatesSlug, string? Status, string? LastChapter, string? LastVolume, int? Year);

/// <summary>
/// MangaDex como proveedor de metadatos: tomos y números publicados (agregado) y la obra por título. Va por la red de
/// la fuente MangaDex (User-Agent propio, ≤ 5 peticiones por segundo).
/// </summary>
public sealed class MangaDexClient(IHttpFetcher web, string api = MangaDexClient.Api)
{
    public const string Provider = "mangadex";
    public const string Api = "https://api.mangadex.org";
    private const string Name = "MangaDex";

    private const string ContentRatings = "contentRating[]=safe&contentRating[]=suggestive&contentRating[]=erotica&contentRating[]=pornographic";

    /// <summary>Idiomas del agregado por defecto (los de la app; sin filtro saldrían todos los idiomas).</summary>
    public static IReadOnlyList<string> DefaultLanguages { get; } = ["es", "es-la", "en"];

    /// <summary>
    /// Tomos y capítulos publicados. <paramref name="languages"/> vacío = todos los idiomas (lo publicado en cualquier
    /// traducción, que es lo que interesa para saber qué existe). null si MangaDex no tiene la obra.
    /// </summary>
    public async Task<MangaDexAggregate?> GetAggregateAsync(string mangaId, IReadOnlyList<string>? languages = null, NetPriority priority = NetPriority.Background,
        CancellationToken ct = default)
    {
        if (!Guid.TryParse(mangaId, out var id)) throw new ArgumentException("El identificador de MangaDex no es válido.", nameof(mangaId));
        var query = string.Join('&', (languages ?? DefaultLanguages).Select(l => "translatedLanguage[]=" + Uri.EscapeDataString(l)));
        var root = await JsonAsync($"{api}/manga/{id:D}/aggregate" + (query.Length > 0 ? "?" + query : ""), priority, ct);
        return root is null ? null : ParseAggregate(root);
    }

    /// <summary>La ficha de una obra; null si no existe.</summary>
    public async Task<MangaDexManga?> GetMangaAsync(string mangaId, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default)
    {
        if (!Guid.TryParse(mangaId, out var id)) throw new ArgumentException("El identificador de MangaDex no es válido.", nameof(mangaId));
        var root = await JsonAsync($"{api}/manga/{id:D}", priority, ct);
        return ParseManga(root.At("data"));
    }

    /// <summary>Búsqueda por título (hasta 10, por relevancia).</summary>
    public async Task<IReadOnlyList<MangaDexManga>> SearchAsync(string title, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(title)) return [];
        var root = await JsonAsync($"{api}/manga?title={Uri.EscapeDataString(title.Trim())}&limit=10&{ContentRatings}&order[relevance]=desc", priority, ct);
        return root.Items("data").Select(ParseManga).OfType<MangaDexManga>().ToList();
    }

    /// <summary>
    /// La obra de MangaDex de una serie: la que enlaza a la misma obra de AniList o, sin enlace, la de título
    /// prácticamente igual (nunca una que enlace a otra obra de AniList). Una búsqueda, con el primer título.
    /// </summary>
    public async Task<MangaDexManga?> FindAsync(IReadOnlyList<string> titles, int? aniListId, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default)
    {
        if (titles.Count == 0) return null;
        return PickBest(await SearchAsync(titles[0], priority, ct), titles, aniListId);
    }

    /// <summary>La elección de <see cref="FindAsync"/> sobre una lista ya buscada.</summary>
    public static MangaDexManga? PickBest(IReadOnlyList<MangaDexManga> found, IReadOnlyList<string> titles, int? aniListId)
    {
        MangaDexManga? chosen = null;
        double best = 0;
        foreach (var item in found)
        {
            if (aniListId is not null && item.AniListId == aniListId) return item;
            if (aniListId is not null && item.AniListId is not null) continue;
            var similarity = MetadataText.BestSimilarity(titles, item.Titles);
            if (similarity >= 0.95 && similarity > best) (best, chosen) = (similarity, item);
        }
        return chosen;
    }

    // ===================== Lectura =====================

    /// <summary>Tomos de una respuesta de /aggregate. Un capítulo cuenta en un solo tomo (el primero que lo trae).</summary>
    public static MangaDexAggregate ParseAggregate(JsonNode? root)
    {
        var volumes = new List<(string? Volume, List<ChapterNumber> Chapters)>();
        var seen = new HashSet<ChapterNumber>();
        // «volumes» y «chapters» son objetos (o listas vacías cuando no hay nada).
        foreach (var v in root.Items("volumes"))
        {
            var raw = v.Str("volume");
            var volume = raw is null || raw == "none" || !ChapterNumber.TryParse(raw, out var vn) ? null : vn.Text;
            var chapters = new List<ChapterNumber>();
            foreach (var c in v.Items("chapters"))
            {
                if (ChapterNumber.TryParse(c.Str("chapter"), out var n) && seen.Add(n)) chapters.Add(n);
            }
            var existing = volumes.FindIndex(e => e.Volume == volume);
            if (existing >= 0) volumes[existing].Chapters.AddRange(chapters);
            else volumes.Add((volume, chapters));
        }
        return new MangaDexAggregate(volumes
            .Select(v => new MangaDexVolume(v.Volume, v.Chapters.Order().ToList()))
            .Where(v => v.Chapters.Count > 0)
            .OrderBy(v => v.Volume is null ? 1 : 0)
            .ThenBy(v => v.Volume is null ? 0m : ChapterNumber.Parse(v.Volume).Value)
            .ToList());
    }

    /// <summary>Una obra (data de /manga o un elemento de su búsqueda); null sin id.</summary>
    public static MangaDexManga? ParseManga(JsonNode? data)
    {
        if (data.Str("id") is not { } id || !Guid.TryParse(id, out _)) return null;
        var a = data.At("attributes");
        var titles = new List<string>();
        if (a.At("title") is JsonObject t) titles.AddRange(t.Select(kv => kv.Value.Str()).OfType<string>());
        foreach (var alt in a.Items("altTitles"))
        {
            if (alt is JsonObject o) titles.AddRange(o.Select(kv => kv.Value.Str()).OfType<string>());
        }
        var al = int.TryParse(a.Str("links.al"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var alId) ? alId : (int?)null;
        return new MangaDexManga(id, titles.Distinct(StringComparer.Ordinal).ToList(),
            MetadataText.CleanMarkdown(a.Str("description.es-la")) ?? MetadataText.CleanMarkdown(a.Str("description.es")),
            MetadataText.CleanMarkdown(a.Str("description.en")), al, a.Str("links.mu"), a.Str("status"), a.Str("lastChapter"), a.Str("lastVolume"),
            a.Int("year"));
    }

    private async Task<JsonNode?> JsonAsync(string url, NetPriority priority, CancellationToken ct)
    {
        var r = await web.GetAsync(url, accept: "application/json", priority: priority, ct: ct);
        if (r.Error == NetError.None && r.Status == 404) return null;
        if (!r.Ok) throw MetadataException.From(Provider, Name, r);
        return JsonRead.Parse(r.Text) ?? throw MetadataException.Unreadable(Provider, Name);
    }
}
