namespace Koma.Contracts.Manga;

// DTO de Añadir (analizar una URL), Explorar (catálogo e índice de cada fuente), Novedades, Fuentes y avisos.

/// <summary>Un capítulo de una ficha analizada (sin guardar todavía).</summary>
public sealed record MangaRemoteChapter(string Number, string? Title, IReadOnlyList<MangaRemoteVersion> Versions);

public sealed record MangaRemoteVersion(string UploadId, string Url, string? Group, string? Date);

/// <summary>
/// Resultado de analizar una URL en Añadir: una ficha (<see cref="Series"/>), un capítulo suelto (<see cref="Chapter"/>) o
/// un error (<see cref="Error"/>; <see cref="Blocked"/> si el sitio pidió una verificación anti-bot, que no se evade).
/// </summary>
public sealed record MangaAnalysis(string Url, string? SourceId, string? SourceName, MangaRemoteSeries? Series, MangaRemoteChapterInfo? Chapter,
    int? ExistingSeriesId, string? Error, bool Blocked, IReadOnlyList<string> Diagnostics);

/// <summary>Una ficha leída de la fuente.</summary>
public sealed record MangaRemoteSeries(string Url, string? Key, string? Title, string? Type, string? CoverUrl, string? Description, string? Status,
    string? Demography, IReadOnlyList<string> Genres, IReadOnlyList<string> Authors, bool IsAdult, IReadOnlyList<MangaRemoteChapter> Chapters);

/// <summary>Un capítulo leído de la fuente (con sus páginas contadas).</summary>
public sealed record MangaRemoteChapterInfo(string Url, string? UploadId, string? MangaTitle, string? MangaUrl, string? Number, string? Title,
    string? Scan, int Pages, IReadOnlyList<string> Hosts, IReadOnlyList<string> Warnings);

/// <summary>Resultado de guardar una ficha en Mis series.</summary>
public sealed record MangaAddResult(int SeriesId, bool IsNew, int NewChapters, int NewVersions);

/// <summary>Una fuente en Explorar.</summary>
public sealed record MangaExploreSource(string Id, string Name, string Domain, bool Search, bool ExcludeGenres, bool Latest, int PageSize,
    string? Note, bool HasIndex, string? Unavailable);

public sealed record MangaFilterChoice(string Value, string Label);

/// <summary>Filtros del catálogo de una fuente (desplegables y géneros).</summary>
public sealed record MangaExploreFilters(IReadOnlyDictionary<string, IReadOnlyList<MangaFilterChoice>> Selects, IReadOnlyList<MangaFilterChoice> Genres);

/// <summary>Una búsqueda en el catálogo de una fuente.</summary>
public sealed record MangaExploreQuery(string? Title = null, string? FilterBy = null, string? Type = null, string? Demography = null, string? Status = null,
    string? OrderItem = null, string? OrderDir = null, IReadOnlyList<string>? Genres = null, IReadOnlyList<string>? ExcludeGenres = null, int Page = 1,
    string? Adult = null);

/// <summary>Una obra del catálogo; <see cref="SeriesId"/> si ya está en la biblioteca.</summary>
public sealed record MangaExploreItem(string? Key, string Url, string Title, string? Cover, string? Type, string? Score, string? Status, int? Chapters,
    string? Demography, bool Mature, int? SeriesId);

public sealed record MangaExplorePage(int Page, IReadOnlyList<MangaExploreItem> Items, bool HasNext);

/// <summary>Estado del índice completo de una fuente (ZonaTMO: sitemap en caché).</summary>
public sealed record MangaIndexInfo(int Count, DateTimeOffset? FetchedAt);

public sealed record MangaIndexHit(string Id, string Type, string Title, string Url, int? SeriesId);

/// <summary>Una serie con capítulos nuevos en Novedades.</summary>
public sealed record MangaNewsSeries(int SeriesId, string Title, string SourceId, MangaKind Kind, string? CoverPath, MangaRoot Root, string? LastLocal,
    IReadOnlyList<MangaNewsItem> Items, bool IsAdult);

public sealed record MangaNewsItem(int Id, string Number, string? Group, DateOnly? PublishedAt, DateTime DetectedAt);

/// <summary>Configuración de Novedades: «notify» (avisar), «download» (poner en cola solo) u «off»; cada cuántas horas.</summary>
public sealed record MangaNewsSettings(string Mode, int Hours);

/// <summary>Resultado de buscar novedades.</summary>
public sealed record MangaNewsCheck(int NewChapters, int Series, int Uploads, IReadOnlyList<string> Problems, int Queued, DateTime? LastCheck);

/// <summary>Una fuente en Configuración › Fuentes.</summary>
public sealed record MangaSourceDto(string Id, string Name, string Domain, string DefaultDomain, bool DomainEditable, bool Enabled,
    MangaSourceHealth Health, string? HealthDetail, DateTime? LastCheckAt, string Family, string Rate, string Images, bool IsMadara, string? BaseUrl,
    bool Blocked);

/// <summary>Resultado de «Probar» una fuente.</summary>
public sealed record MangaSourceTest(MangaSourceHealth Health, string Message);

/// <summary>Un aviso de la campana.</summary>
/// <param name="Target">Adónde lleva al pulsarlo («series:12», «downloads»…).</param>
public sealed record MangaAlertDto(int Id, DateTime At, MangaAlertKind Kind, string Title, string? Detail, string? Target, bool IsRead);
