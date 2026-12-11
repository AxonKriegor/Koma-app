namespace Koma.Manga.Views;

/// <summary>
/// Un tramo de adaptación (D-10): qué capítulos del manga adapta una entrada del anime. Ningún servicio fiable lo da, así
/// que lo carga el usuario; el shell lo guarda en <c>core.db › AdaptationRanges</c>.
/// </summary>
/// <param name="Entry">Entrada del anime («T1», «Película», «Arco del tren»…).</param>
/// <param name="Origin">De dónde salió: «usuario», «importado»…</param>
public sealed record AdaptationRange(string Entry, decimal FromChapter, decimal ToChapter, string Origin = "usuario");

/// <summary>Cómo va el usuario con una entrada del anime (para la pestaña Anime de la ficha).</summary>
public sealed record AnimeEntryProgress(string Entry, int Watched, int Aired, int Total);

/// <summary>
/// El anime enlazado con una serie de manga (franquicia de AniList) y lo que el shell sabe de él: los tramos que adapta,
/// hasta dónde lo vio el usuario y si sigue en emisión. Lo arma el shell con core.db (ExternalIds, AdaptationRanges) y el
/// módulo Series; el módulo Manga no sabe nada del anime.
/// </summary>
/// <param name="AnimeExternalId">Id del anime en AniList (clave de <c>AdaptationRanges</c>).</param>
/// <param name="AnimeSeriesId">Id de la serie en el módulo Series (para «Abrir en Series»), o null.</param>
/// <param name="WatchedToChapter">Capítulo del manga hasta el que llega lo visto (según los tramos), o null.</param>
/// <param name="WatchedLabel">Lo último visto («T2E12»), o null.</param>
public sealed record MangaAnimeLink(
    int MangaSeriesId, string AnimeExternalId, string AnimeTitle, int? AnimeSeriesId, IReadOnlyList<AdaptationRange> Ranges,
    decimal? WatchedToChapter, string? WatchedLabel, bool Airing, IReadOnlyList<AnimeEntryProgress> Entries)
{
    /// <summary>Último capítulo que adapta el anime (el final del último tramo), o null sin tramos.</summary>
    public decimal? AdaptedTo => Ranges.Count == 0 ? null : Ranges.Max(r => r.ToChapter);

    /// <summary>«¿Dónde sigue el anime?»: el capítulo siguiente al último adaptado.</summary>
    public decimal? NextChapter => AdaptedTo is { } to ? Math.Floor(to) + 1 : null;

    /// <summary>Visto entero: lo visto llega al final del último tramo.</summary>
    public bool WatchedAll => AdaptedTo is { } to && WatchedToChapter >= to;
}

/// <summary>
/// Puente con el lado anime para «¿Dónde sigue el anime?» y la línea de la historia. Lo implementa el shell con core.db
/// (ExternalIds + AdaptationRanges) y el contrato de Series; las vistas de Manga solo lo leen y le piden guardar tramos.
/// </summary>
public interface IAnimeLinkProvider
{
    /// <summary>Todos los enlaces manga ↔ anime (Inicio y la insignia «+anime» de Mis series).</summary>
    Task<IReadOnlyList<MangaAnimeLink>> GetLinksAsync(CancellationToken cancellationToken = default);

    /// <summary>El enlace de una serie de manga, o null. <paramref name="aniListMangaId"/> ayuda a buscar la franquicia.</summary>
    Task<MangaAnimeLink?> GetLinkAsync(int mangaSeriesId, int? aniListMangaId, CancellationToken cancellationToken = default);

    /// <summary>Sustituye los tramos de adaptación de un anime.</summary>
    Task SaveRangesAsync(string animeExternalId, IReadOnlyList<AdaptationRange> ranges, CancellationToken cancellationToken = default);

    /// <summary>Abre el anime en sus pantallas (módulo Series). El shell decide cómo.</summary>
    void OpenAnime(MangaAnimeLink link);
}

/// <summary>Sin lado anime (pruebas o mientras el shell no lo conecte): no hay enlaces y no se guarda nada.</summary>
public sealed class NoAnimeLinks : IAnimeLinkProvider
{
    public static NoAnimeLinks Instance { get; } = new();

    public Task<IReadOnlyList<MangaAnimeLink>> GetLinksAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<MangaAnimeLink>>([]);

    public Task<MangaAnimeLink?> GetLinkAsync(int mangaSeriesId, int? aniListMangaId, CancellationToken cancellationToken = default) =>
        Task.FromResult<MangaAnimeLink?>(null);

    public Task SaveRangesAsync(string animeExternalId, IReadOnlyList<AdaptationRange> ranges, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public void OpenAnime(MangaAnimeLink link) { }
}
