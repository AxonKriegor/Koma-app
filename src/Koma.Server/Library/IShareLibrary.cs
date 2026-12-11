using Koma.Contracts.Manga;

namespace Koma.Server.Library;

/// <summary>Una serie con capítulos en el disco.</summary>
public sealed record ShareSeries(int Id, string Title, string? Authors, string? Synopsis, MangaKind Kind, MangaRoot Root, int Chapters, DateTime Updated,
    bool IsAdult, string? LastRead = null, DateTime? LastReadAt = null);

/// <summary>Un capítulo del disco con su lectura. <paramref name="Pages"/> son las páginas que muestra el lector (sin las quitadas).</summary>
public sealed record ShareChapter(int Id, int? SeriesId, string SeriesTitle, string? Number, string Label, string? Title, int Pages, DateTime Modified,
    int? ReadPage, int? ReadPages, bool Finished, DateTime? ViewedAt, double SortKey);

/// <summary>Por dónde seguir (lo mismo que «Continuar» en el escritorio). <paramref name="StartIndex"/> es la página (desde 0).</summary>
public sealed record ShareContinue(ShareChapter Chapter, MangaContinueKind Kind, int StartIndex);

/// <summary>Ficha de una serie para Compartir: sus capítulos del disco en orden de lectura y por dónde seguir.</summary>
/// <param name="ReaderDirection">La que recuerda el lector para la serie («rtl», «ltr» o null).</param>
/// <param name="FolderName">Carpeta de la serie (para el nombre de la carpeta del EPUB).</param>
public sealed record ShareSeriesDetail(ShareSeries Series, IReadOnlyList<ShareChapter> Chapters, ShareContinue? Continue, IReadOnlyList<string> Genres,
    string? Artists = null, string? ReaderDirection = null, string? FolderName = null);

/// <summary>Una serie de «Seguir leyendo» con su capítulo.</summary>
public sealed record ShareContinueItem(ShareSeries Series, ShareContinue Continue);

public sealed record ShareTag(int Id, string Name, string? Color, int Series);

/// <summary>Otro capítulo de la misma serie (anterior o siguiente).</summary>
public sealed record ShareLink(int Id, string Label);

/// <summary>
/// Un capítulo resuelto a su archivo (.cbz o carpeta), con sus vecinos y la posición guardada (siempre la recién leída).
/// <paramref name="StartPage"/> es la página (desde 1) en la que conviene abrir.
/// </summary>
public sealed record ShareChapterFile(int Id, int? SeriesId, string SeriesTitle, string Label, string? Title, string Path,
    ShareLink? Prev, ShareLink? Next, int? SavedPage, int? SavedPages, bool Finished, int StartPage);

/// <summary>Carpetas de la biblioteca (lo único que se puede servir) y la de exportaciones (D-11).</summary>
public sealed record ShareRoots(IReadOnlyList<string> Library, string? Exports);

/// <summary>Lo que hace falta de una serie para reconocerla en un archivo de progreso.</summary>
public sealed record ShareSeriesKey(int Id, string Title, IReadOnlyList<string> AltTitles, string? SourceId, string? Url);

/// <summary>Un capítulo del disco y su lectura, para exportar o importar el progreso.</summary>
/// <param name="Number">Número del capítulo, o el nombre del archivo si no tiene.</param>
/// <param name="RawPages">Páginas del capítulo según el índice (con las quitadas).</param>
/// <param name="ReaderPages">Páginas que muestra el lector (sin las quitadas).</param>
/// <param name="Page">Página guardada (desde 1), o null si no hay lectura.</param>
public sealed record ShareReading(int LocalChapterId, int SeriesId, string SeriesTitle, string? SourceId, string? Url, string Number,
    int RawPages, int ReaderPages, int? Page, int? Pages, bool Finished, DateTime? ViewedAt, DateTime? UpdatedAt);

/// <summary>Lectura que hay que guardar al importar (siempre hacia delante).</summary>
/// <param name="ViewedAt">Fecha de lectura que trae el archivo (decide el «último leído»).</param>
/// <param name="Stamp">Fecha de la lectura importada (para no pisar una más reciente).</param>
public sealed record ShareReadingChange(int LocalChapterId, int Page, int Pages, bool Finished, DateTime? ViewedAt, DateTime Stamp);

/// <summary>
/// La biblioteca vista desde Compartir. El servidor no abre <c>manga.db</c> (arquitectura, «un solo escritor por
/// base»): la implementación real (<see cref="MangaShareLibrary"/>) lo pide todo por IPC al módulo Manga; las pruebas usan
/// una falsa. Solo ids y datos: las páginas y portadas las lee <see cref="ShareContent"/> del disco. Lo único que escribe
/// es la lectura (posición desde el lector web o las apps OPDS, y el progreso importado).
/// </summary>
public interface IShareLibrary
{
    /// <summary>¿Responde la biblioteca? (el módulo Manga en marcha y con el mismo contrato).</summary>
    Task<bool> PingAsync(CancellationToken ct = default);

    Task<ShareRoots> RootsAsync(CancellationToken ct = default);

    /// <summary>
    /// Series con capítulos en el disco: de Mis series (<see cref="MangaRoot.Downloads"/>), de Listas, de una etiqueta o
    /// que coinciden con la búsqueda (título o títulos alternativos, sin acentos), por título.
    /// </summary>
    Task<IReadOnlyList<ShareSeries>> SeriesAsync(MangaRoot? root = null, int? tagId = null, string? search = null, CancellationToken ct = default);

    Task<IReadOnlyList<ShareTag>> TagsAsync(CancellationToken ct = default);

    /// <summary>
    /// Ficha de una serie: sus capítulos del disco en orden de lectura (si un número está dos veces, uno solo, como en el
    /// lector) con su lectura, y por dónde seguir con la regla del escritorio. Null si no existe.
    /// </summary>
    Task<ShareSeriesDetail?> SeriesDetailAsync(int seriesId, CancellationToken ct = default);

    /// <summary>Los últimos capítulos que llegaron al disco.</summary>
    Task<IReadOnlyList<ShareChapter>> LatestAsync(int take, CancellationToken ct = default);

    /// <summary>Series leídas hace poco con algo por seguir (la más reciente primero) y su capítulo de «Continuar».</summary>
    Task<IReadOnlyList<ShareContinueItem>> ContinueAsync(int take, CancellationToken ct = default);

    /// <summary>El capítulo resuelto a su archivo, o null si no existe o no está en el disco.</summary>
    Task<ShareChapterFile?> ChapterAsync(int localChapterId, CancellationToken ct = default);

    /// <summary>Portada de la serie en disco (la elegida, la de la carpeta o la de la caché), o null.</summary>
    Task<string?> CoverFileAsync(int seriesId, CancellationToken ct = default);

    /// <summary>Guarda la posición como el lector de escritorio (página desde 1). False si el capítulo ya no está.</summary>
    Task<bool> SaveProgressAsync(int localChapterId, int page, int pages, bool finished, CancellationToken ct = default);

    // ---------- exportar/importar el progreso ----------

    Task<IReadOnlyList<ShareSeriesKey>> SeriesKeysAsync(CancellationToken ct = default);

    /// <summary>Capítulos del disco con su lectura de esas series (null = todas las que tienen algo leído).</summary>
    Task<IReadOnlyList<ShareReading>> ReadingsAsync(IReadOnlyCollection<int>? seriesIds, CancellationToken ct = default);

    Task ApplyReadingsAsync(IReadOnlyList<ShareReadingChange> changes, CancellationToken ct = default);
}
