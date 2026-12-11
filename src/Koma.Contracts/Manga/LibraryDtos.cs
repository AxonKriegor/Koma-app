namespace Koma.Contracts.Manga;

/// <summary>Opciones de la biblioteca de manga.</summary>
/// <param name="AutoLocalSeries">Cada carpeta de manga sin ficha (copiada a mano, de otro programa) recibe una al indexarse.</param>
public sealed record MangaLibraryOptions(bool AutoLocalSeries);

/// <summary>Series «de tu biblioteca»: las que no vienen de ninguna fuente (una por carpeta de manga sin ficha).</summary>
public static class MangaLocalSeries
{
    /// <summary>Su <c>SourceId</c>.</summary>
    public const string SourceId = "local";

    public static bool IsLocal(string? sourceId) => string.Equals(sourceId, SourceId, StringComparison.Ordinal);
}

// DTO de la biblioteca (Mis series, Listas, ficha, catálogo, lectura). Pequeños y paginados (riesgo R-16: 1.778 series):
// las portadas no viajan por la tubería; llega la ruta del archivo en caché o en la carpeta de la serie y la vista la lee.

/// <summary>Una página de resultados.</summary>
/// <param name="Offset">Posición del primer elemento de <paramref name="Items"/> en el total.</param>
public sealed record MangaPage<T>(IReadOnlyList<T> Items, int Total, int Offset)
{
    public bool HasMore => Offset + Items.Count < Total;
}

/// <summary>Qué tarjetas pedir de Mis series o de Listas.</summary>
/// <param name="Search">Texto en el título o en los alternativos (sin tildes ni mayúsculas).</param>
/// <param name="OnlyPending">Solo las que tienen capítulos sin descargar o nuevos sin juntar.</param>
/// <param name="ShowAdult">Incluir las +18.</param>
public sealed record MangaSeriesQuery(
    MangaRoot Root = MangaRoot.Downloads,
    string? Search = null,
    MangaSeriesSort Sort = MangaSeriesSort.Title,
    bool Descending = false,
    int? TagId = null,
    int? GenreId = null,
    MangaReadStatus? ReadStatus = null,
    MangaKind? Kind = null,
    bool OnlyPending = false,
    bool ShowAdult = true,
    int Offset = 0,
    int Count = 60);

/// <summary>Una tarjeta de Mis series o Listas.</summary>
/// <param name="CoverPath">Portada en disco (la elegida por el usuario, la de la carpeta o la de la caché), o null.</param>
/// <param name="Feeders">Series que le aportan capítulos (fusión de fuentes).</param>
/// <param name="Volumes">Tomos de la serie (propios o de la obra) con algún capítulo en disco: los lomos del estante; null = sin tomos.</param>
public sealed record MangaSeriesCard(
    int Id, string Title, string SourceId, MangaKind Kind, MangaPublication Status, string? CoverPath, string? CoverUrl,
    int Chapters, int Downloaded, int Incomplete, int Unread, long Bytes, DateTime AddedAt, DateTime? LastDownloadAt,
    int? QueueId, MangaQueueState? QueueState, int QueueDone, int QueueTotal, MangaRoot Root, int NewInDownloads, bool Moving,
    bool IsAdult, string? LastRead, DateTime? LastReadAt, int Feeders, int? Rating, MangaReadStatus ReadStatus, int? MetaScore,
    IReadOnlyList<int> TagIds, int? Volumes = null)
{
    public int Pending => Math.Max(0, Chapters - Downloaded);
}

/// <summary>Una versión (scan o grupo) de un capítulo de la ficha.</summary>
public sealed record MangaVersionDto(int Id, string SourceChapterId, string Url, string? Group, DateOnly? PublishedAt);

/// <summary>Un capítulo de la ficha con su estado (en disco, en cola…) y su lectura.</summary>
public sealed record MangaChapterDto(
    int ChapterId, string Number, double SortKey, string? Title, IReadOnlyList<MangaVersionDto> Versions, MangaChapterStatus Status,
    int? DownloadedVersionId, int? LocalChapterId, MangaRoot? LocalRoot, int? Pages, long Bytes, string? Error,
    int? ReadPage, int? ReadPages, bool ReadFinished, DateTime? ViewedAt, int? MissingPages = null);

/// <summary>La ficha de una serie (sin los capítulos: van paginados aparte).</summary>
public sealed record MangaSeriesDetail(
    int Id, string Title, string? AltTitles, string SourceId, string SourceName, string Url, MangaKind Kind, string? Demography,
    MangaPublication Status, string? Authors, string? Artists, string? Synopsis, string? CoverPath, string? CoverUrl, bool IsAdult,
    string? FolderName, MangaRoot Root, string? PreferredGroup, string? ReaderMode, string? ReaderDirection, DateTime AddedAt,
    DateTime? CheckedAt, IReadOnlyList<string> Genres, IReadOnlyList<int> TagIds, int? Rating, string? UserNote, MangaReadStatus ReadStatus,
    int? AniListId, int? MetaScore, int? MetaYearStart, int? MetaYearEnd, string? MetaSynopsis, int Chapters, int Downloaded,
    int InDownloads, int InReady, int? QueueId, MangaQueueState? QueueState, int? MoveQueueId, int Feeders, string? MergedIntoTitle,
    MangaRulesDto Rules, MangaContinueDto? Continue);

/// <summary>«Continuar»: qué capítulo abrir y por qué.</summary>
public sealed record MangaContinueDto(MangaContinueKind Kind, int? LocalChapterId, string Number, int? Page);

/// <summary>Reglas de descarga de una serie.</summary>
/// <param name="FromChapter">Descargar solo desde este número.</param>
/// <param name="AutoDownload">Lo nuevo que detecte Novedades se pone en cola solo.</param>
/// <param name="MoveToReadyWhenDone">Al terminar la descarga, la serie pasa a Listas.</param>
/// <param name="MaxPages">Capítulos con más páginas no se descargan (null = sin límite).</param>
/// <param name="SkipEmpty">Capítulos sin páginas no se descargan.</param>
/// <param name="OptimizeAfterDownload">
/// Taller por serie (D-06): al terminar cada capítulo descargado se pone en el carril de disco su optimización a WebP
/// (solo se cambia si ahorra lo suficiente y respetando su chapter.json).
/// </param>
/// <param name="OptimizeQuality">Calidad WebP de la serie (50–100); null = la general de Descargas.</param>
public sealed record MangaRulesDto(string? PreferredGroup = null, string? FromChapter = null, bool AutoDownload = false,
    bool MoveToReadyWhenDone = false, int? MaxPages = null, bool SkipEmpty = false, bool OptimizeAfterDownload = false,
    int? OptimizeQuality = null);

/// <summary>Datos propios del usuario de una serie.</summary>
public sealed record MangaPersonalDto(int? Rating, string? Note, MangaReadStatus ReadStatus);

/// <summary>Un capítulo en disco (para revisar, mover a Listas o elegir qué abrir).</summary>
public sealed record MangaLocalChapterDto(int Id, string? Number, string RelativePath, MangaRoot Root, int PageCount, int ValidPages, int Excluded,
    long Bytes, MangaLocalState State, bool Online);

// ===================== Catálogo de capítulos (D-10) =====================

/// <summary>Un capítulo del catálogo con su estado y quién lo informa.</summary>
public sealed record CatalogChapterDto(string Number, CatalogChapterState State, string? Volume, bool OnDisk, bool Read, bool InSource,
    IReadOnlyList<string> Providers, DateTimeOffset? PublishedAt);

/// <summary>Un grupo de la vista por tomos: un tomo de MangaDex o un bloque de 10 («Capítulos 381–390»).</summary>
public sealed record CatalogGroupDto(string Label, string? Volume, string From, string To, int Read, int OnDisk, int Available, int PublishedNotAvailable, int Gaps);

/// <summary>Cómo quedó un proveedor del catálogo para la serie.</summary>
public sealed record CatalogProviderDto(string Provider, CatalogProviderStatus Status, string? LatestNumber, DateTime? LastSyncAt, string? ExternalId, string? Detail);

/// <summary>
/// El catálogo de una serie: capítulos con su estado (paginados con <c>Offset</c>/<c>Count</c> de la petición), tomos,
/// huecos, faltantes y si la fuente va atrasada respecto de lo publicado.
/// </summary>
public sealed record MangaCatalogDto(
    int SeriesId, MangaPage<CatalogChapterDto> Chapters, IReadOnlyList<CatalogGroupDto> Groups, bool GroupedByVolume,
    IReadOnlyList<string> Gaps, IReadOnlyList<string> Missing, IReadOnlyList<string> PublishedNotAvailable, string? LatestInSource,
    string? LatestPublished, decimal SourceBehindBy, int Read, int OnDisk, int Available, IReadOnlyList<CatalogProviderDto> Providers)
{
    public bool SourceBehind => SourceBehindBy > 0;
}

// ===================== Tomos propios =====================

/// <summary>Un tomo de la serie: un tramo de capítulos (desde–hasta) o, si trae <paramref name="Chapters"/>, esa lista.</summary>
public sealed record MangaVolumeDto(int Number, string? Label, string? From, string? To, IReadOnlyList<string>? Chapters = null);

/// <summary>Los tomos propios de una serie y lo que necesita el editor.</summary>
/// <param name="Volumes">Los armados a mano (vacío: ninguno).</param>
/// <param name="ChaptersPerVolume">Tomos de tamaño fijo (null: no). Los armados a mano mandan.</param>
/// <param name="WorkVolumes">Los tomos de la obra (MangaDex o metadatos) como tramos, para copiarlos.</param>
/// <param name="Chapters">Los capítulos que conoce Koma, en orden (para repartir y para avisar de los que quedan sin tomo).</param>
public sealed record MangaVolumePlanDto(IReadOnlyList<MangaVolumeDto> Volumes, int? ChaptersPerVolume, IReadOnlyList<MangaVolumeDto> WorkVolumes,
    IReadOnlyList<string> Chapters);

/// <summary>Resultado de comprobar o guardar tomos: lo que está mal (no se guarda) y los capítulos que quedan sin tomo (aviso).</summary>
public sealed record MangaVolumeCheck(bool Saved, IReadOnlyList<string> Problems, IReadOnlyList<string> Uncovered);

/// <summary>Un capítulo en disco de un tomo: su número y su archivo o carpeta.</summary>
public sealed record MangaVolumeChapterFile(string Number, string Path);

/// <summary>Un tomo listo para hacer su CBZ: los capítulos en disco en orden y los que faltan.</summary>
public sealed record MangaVolumeFiles(int Number, string Title, string? Label, IReadOnlyList<MangaVolumeChapterFile> OnDisk, IReadOnlyList<string> Missing);

/// <summary>Lo necesario para crear los CBZ de los tomos de una serie.</summary>
/// <param name="DefaultFolder">Carpeta propuesta («&lt;carpeta de la serie&gt;\Tomos»), o null si la serie no tiene carpeta.</param>
public sealed record MangaVolumeBuildInfo(int SeriesId, string SeriesTitle, string? DefaultFolder, IReadOnlyList<MangaVolumeFiles> Volumes,
    string? Writer = null, string? Genre = null, bool RightToLeft = false);

// ===================== Lectura (para el lector, que corre en su propio proceso) =====================

/// <summary>Otro capítulo de la misma serie (anterior, siguiente y la lista del lector).</summary>
public sealed record MangaReaderLink(int LocalChapterId, string Label);

/// <summary>
/// Un capítulo de la biblioteca resuelto a su archivo, listo para que el lector lo abra (el lector lee el CBZ o la carpeta
/// por su cuenta). <paramref name="StartPage"/> es la página (desde 1) en la que conviene abrir.
/// </summary>
public sealed record MangaReadTarget(
    int LocalChapterId, int? SeriesId, string SeriesTitle, MangaKind Kind, string? Number, string? Title, string? Scan, string Path,
    int PageCount, MangaReaderLink? Previous, MangaReaderLink? Next, IReadOnlyList<MangaReaderLink> Chapters, int? SavedPage,
    int? SavedPages, bool Finished, int StartPage, string? SeriesMode, string? SeriesDirection, string? NextPath);

/// <summary>Un capítulo del historial de lectura.</summary>
public sealed record MangaReadingEntry(int LocalChapterId, int? SeriesId, string Series, string Label, int Page, int Pages, bool Finished, DateTime ViewedAt);

/// <summary>Historial de lectura con sus estadísticas (semanas, rachas).</summary>
public sealed record MangaReadingOverview(IReadOnlyList<MangaReadingEntry> Recent, IReadOnlyList<MangaWeekCount> Weeks,
    int SeriesInProgress, int CurrentStreak, int BestStreak, bool ReadToday);

/// <summary>Capítulos terminados en la semana que empieza el lunes <paramref name="Start"/>.</summary>
public sealed record MangaWeekCount(DateOnly Start, int Chapters);

/// <summary>Un marcador del lector.</summary>
public sealed record MangaBookmarkDto(int Id, int LocalChapterId, string ChapterLabel, int Page, string? Note, DateTime CreatedAt);

// ===================== Organización =====================

/// <summary>Una etiqueta o colección propia.</summary>
public sealed record MangaTagDto(int Id, string Name, string? Color, int Order, int Count);

/// <summary>Un estante personalizado (mueble, material, luz y sus series).</summary>
public sealed record MangaBookcaseDto(int Id, string Name, string Material, bool Led, string LedColor, int ChaptersPerVolume, int Order, IReadOnlyList<int> SeriesIds);

/// <summary>Búsqueda global (Ctrl+K): series y capítulos.</summary>
public sealed record MangaSearchResults(string Query, IReadOnlyList<MangaSearchSeriesHit> Series, IReadOnlyList<MangaSearchChapterHit> Chapters);

public sealed record MangaSearchSeriesHit(int Id, string Title, string? Matched, string SourceId, MangaRoot Root, string? CoverPath, bool IsAdult, double Score);

public sealed record MangaSearchChapterHit(int SeriesId, string SeriesTitle, string Number, string? ChapterTitle, int? LocalChapterId, MangaRoot Root, bool IsRead);

/// <summary>Una barra de las estadísticas.</summary>
public sealed record MangaStatBar(string Key, string Label, long Value, int Series, int Chapters);

public sealed record MangaLibraryStats(int Series, int ChaptersOnDisk, long Bytes, int Rated, double? AverageRating, int WithAniList,
    IReadOnlyList<MangaStatBar> BySource, IReadOnlyList<MangaStatBar> ByKind, IReadOnlyList<MangaStatBar> Largest, IReadOnlyList<MangaStatBar> ByMonth,
    IReadOnlyList<MangaStatBar> ByReadStatus, IReadOnlyList<MangaStatBar> ByTag);

/// <summary>Cifras generales (Inicio, barra lateral).</summary>
public sealed record MangaOverview(int MySeries, int ReadySeries, int LocalChapters, long Bytes, int ActiveQueues, int HistoryRecords, int UnreadAlerts, int NewChapters);

// ===================== Rutas (D-11) =====================

/// <summary>
/// Carpetas de contenido del módulo: las de Ajustes › Rutas que le tocan. El shell las manda al conectar y cada vez que se
/// guardan; el módulo guarda la última para poder arrancar solo.
/// </summary>
/// <param name="Manga">Biblioteca principal (<c>paths.manga</c>): ahí van las series nuevas.</param>
/// <param name="Extra">Carpetas adicionales de la biblioteca (se indexan sin moverlas).</param>
/// <param name="Ready">Listas (<c>paths.mangaReady</c>).</param>
/// <param name="Work">Descargas en curso (<c>paths.work</c>).</param>
/// <param name="Exports">Exportaciones (<c>paths.exports</c>).</param>
public sealed record MangaPathsDto(string Manga, IReadOnlyList<string> Extra, string Ready, string Work, string Exports);

/// <summary>Una carpeta de la biblioteca y si responde (un disco desconectado no: su índice se conserva).</summary>
public sealed record MangaFolderStatus(string Path, MangaRoot Root, bool IsMain, bool Online, int Series, int Chapters);
