namespace Koma.Contracts.Manga;

/// <summary>
/// Contrato principal del módulo Manga (<c>Koma.exe --module manga</c>): biblioteca (Mis series y Listas), ficha, catálogo
/// de capítulos (D-10), lectura y rutas. Lo atiende el proceso del módulo, único escritor de manga.db; las vistas del shell
/// lo usan a través del proxy IPC (<c>IModuleClient.GetService&lt;IMangaService&gt;()</c>). Las descargas, el
/// descubrimiento y las herramientas tienen su propio contrato (<see cref="IMangaDownloadsService"/>,
/// <see cref="IMangaDiscoverService"/>, <see cref="IMangaToolsService"/>) sobre la misma conexión.
/// <list type="bullet">
/// <item>Los errores de datos del usuario llegan como excepción con un mensaje que se puede mostrar tal cual.</item>
/// <item>Las listas grandes van paginadas (<see cref="MangaPage{T}"/>); las portadas llegan como ruta de archivo.</item>
/// <item>Los cambios (índice, colas, progreso) llegan como notificación (<see cref="MangaOperations"/>).</item>
/// <item>«El disco manda»: ningún método de este contrato borra archivos de la biblioteca.</item>
/// <item>Los nombres no coinciden con los de los otros contratos ni con <see cref="IModuleService"/> (comparten conexión).</item>
/// </list>
/// </summary>
public interface IMangaService
{
    // ===================== Rutas (D-11) =====================

    /// <summary>Las carpetas vigentes del módulo.</summary>
    Task<MangaPathsDto> GetPathsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// El shell manda las rutas de Ajustes › Rutas (al conectar y al guardarlas). El módulo las valida (lo básico: rutas
    /// completas y sin solapes), las guarda, vuelve a vigilar las carpetas y relee lo que cambió. Una carpeta sin conexión
    /// conserva su índice.
    /// </summary>
    Task<MangaSaveResult> SetPathsAsync(MangaPathsDto paths, CancellationToken cancellationToken = default);

    /// <summary>Cada carpeta de la biblioteca con lo indexado en ella y si responde.</summary>
    Task<IReadOnlyList<MangaFolderStatus>> GetFoldersAsync(CancellationToken cancellationToken = default);

    // ===================== Mis series y Listas =====================

    /// <summary>Tarjetas de Mis series o Listas, filtradas, ordenadas y paginadas.</summary>
    Task<MangaPage<MangaSeriesCard>> GetSeriesPageAsync(MangaSeriesQuery query, CancellationToken cancellationToken = default);

    /// <summary>Cifras generales (Inicio, barra lateral).</summary>
    Task<MangaOverview> GetOverviewAsync(CancellationToken cancellationToken = default);

    /// <summary>Nombres de los géneros por id (filtro de género).</summary>
    Task<IReadOnlyDictionary<int, string>> GetGenresAsync(CancellationToken cancellationToken = default);

    /// <summary>La ficha de una serie, o null si no existe.</summary>
    Task<MangaSeriesDetail?> GetSeriesDetailAsync(int seriesId, CancellationToken cancellationToken = default);

    /// <summary>Capítulos de la ficha con su estado, del más reciente al primero, paginados.</summary>
    Task<MangaPage<MangaChapterDto>> GetChaptersAsync(int seriesId, int offset = 0, int count = 200, CancellationToken cancellationToken = default);

    /// <summary>Capítulos en disco de una serie (las dos raíces), en orden de lectura.</summary>
    Task<IReadOnlyList<MangaLocalChapterDto>> GetLocalChaptersAsync(int seriesId, CancellationToken cancellationToken = default);

    /// <summary>Quita la serie de la biblioteca (solo tras confirmarlo el usuario). Los archivos y el índice del disco se conservan.</summary>
    Task RemoveSeriesAsync(int seriesId, CancellationToken cancellationToken = default);

    /// <summary>Vuelve a leer la ficha en la fuente y guarda capítulos y versiones nuevos (no borra nada).</summary>
    Task<MangaAddResult> RefreshSeriesAsync(int seriesId, CancellationToken cancellationToken = default);

    // ===================== Datos propios, reglas y organización =====================

    Task SetPersonalAsync(int seriesId, MangaPersonalDto data, CancellationToken cancellationToken = default);

    Task SetRulesAsync(int seriesId, MangaRulesDto rules, CancellationToken cancellationToken = default);

    Task SetAdultAsync(int seriesId, bool adult, CancellationToken cancellationToken = default);

    /// <summary>Portada propia (se copia el archivo elegido; null = volver a la de la fuente). Devuelve la ruta nueva.</summary>
    Task<string?> SetCustomCoverAsync(int seriesId, string? imageFile, CancellationToken cancellationToken = default);

    /// <summary>
    /// «Traducir»: pasa al español la sinopsis que muestra la ficha (la de la fuente o, si no hay, la de AniList) y la
    /// guarda. Una sinopsis en español ya no se cambia por otra en inglés al actualizar. Devuelve la traducción.
    /// </summary>
    Task<string> TranslateSynopsisAsync(int seriesId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MangaTagDto>> GetTagsAsync(CancellationToken cancellationToken = default);

    Task<MangaTagDto> CreateTagAsync(string name, string? color, CancellationToken cancellationToken = default);

    Task UpdateTagAsync(int tagId, string name, string? color, CancellationToken cancellationToken = default);

    Task DeleteTagAsync(int tagId, CancellationToken cancellationToken = default);

    Task SetSeriesTagAsync(int seriesId, int tagId, bool on, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MangaBookcaseDto>> GetBookcasesAsync(CancellationToken cancellationToken = default);

    Task<MangaBookcaseDto> SaveBookcaseAsync(MangaBookcaseDto bookcase, CancellationToken cancellationToken = default);

    Task DeleteBookcaseAsync(int bookcaseId, CancellationToken cancellationToken = default);

    /// <summary>Búsqueda global (Ctrl+K) en series y capítulos.</summary>
    Task<MangaSearchResults> SearchAsync(string text, int take = 8, CancellationToken cancellationToken = default);

    Task<MangaLibraryStats> GetStatsAsync(CancellationToken cancellationToken = default);

    // ===================== Catálogo de capítulos (D-10) =====================

    /// <summary>
    /// El catálogo de una serie con lo ya guardado (sin consultar a nadie): estado de cada capítulo (Leído, En disco,
    /// Disponible, Publicado no disponible, Hueco), tomos, huecos, faltantes y si la fuente va atrasada.
    /// </summary>
    Task<MangaCatalogDto?> GetCatalogAsync(int seriesId, int offset = 0, int count = 500, CancellationToken cancellationToken = default);

    /// <summary>Consulta ahora los proveedores (fuente, MangaDex, MangaUpdates, AniList) con su ritmo y devuelve el catálogo nuevo.</summary>
    Task<MangaCatalogDto?> SyncCatalogAsync(int seriesId, CancellationToken cancellationToken = default);

    // ===================== Tomos propios =====================

    /// <summary>Los tomos propios de la serie, los de la obra (para copiarlos) y los capítulos que conoce Koma; null si no existe.</summary>
    Task<MangaVolumePlanDto?> GetVolumePlanAsync(int seriesId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Comprueba y, si no hay problemas y <paramref name="save"/> es true, guarda los tomos armados a mano (vacío: ninguno) y
    /// el tamaño fijo (null: no). Los capítulos que quedan sin tomo no impiden guardar: se avisan.
    /// </summary>
    Task<MangaVolumeCheck> SaveVolumePlanAsync(int seriesId, IReadOnlyList<MangaVolumeDto> volumes, int? chaptersPerVolume, bool save = true,
        CancellationToken cancellationToken = default);

    /// <summary>Los capítulos en disco de cada tomo (todos, o solo <paramref name="volume"/>), para crear su CBZ; null si la serie no existe.</summary>
    Task<MangaVolumeBuildInfo?> GetVolumeFilesAsync(int seriesId, int? volume = null, CancellationToken cancellationToken = default);

    // ===================== Lectura =====================

    /// <summary>Resuelve un capítulo del índice a su archivo, con sus vecinos y la posición guardada.</summary>
    Task<MangaReadTarget> ResolveChapterAsync(int localChapterId, CancellationToken cancellationToken = default);

    /// <summary>Lo mismo por serie y número («--reader serie:capítulo»); null si ese capítulo no está en disco.</summary>
    Task<MangaReadTarget?> ResolveSeriesChapterAsync(int seriesId, string number, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lo mismo por la ruta del archivo o la carpeta (Mi Biblioteca): null si no es un capítulo del índice. Así se sigue en la
    /// página guardada aunque se abra desde las carpetas y no desde la ficha.
    /// </summary>
    Task<MangaReadTarget?> ResolvePathAsync(string path, CancellationToken cancellationToken = default);

    // ===================== Biblioteca: fichas de los mangas copiados a mano =====================

    Task<MangaLibraryOptions> GetLibraryOptionsAsync(CancellationToken cancellationToken = default);

    /// <summary>Guarda las opciones; al encender las fichas automáticas, crea las que faltan. Devuelve cuántas creó.</summary>
    Task<int> SetLibraryOptionsAsync(MangaLibraryOptions options, CancellationToken cancellationToken = default);

    /// <summary>La ficha de la serie que está en esa carpeta (o la contiene), o null (Biblioteca › Carpetas › «Abrir la ficha»).</summary>
    Task<int?> GetSeriesIdForFolderAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>«Continuar» de una serie: el capítulo a medias, el siguiente sin leer o el primero; null si no hay ninguno en disco.</summary>
    Task<MangaReadTarget?> ResolveContinueAsync(int seriesId, CancellationToken cancellationToken = default);

    /// <summary>Guarda la página (desde 1) y la fecha de lectura; llegar a la última lo marca como terminado.</summary>
    Task SaveReadingPositionAsync(int localChapterId, int page, int pages, bool finished, CancellationToken cancellationToken = default);

    /// <summary>Marca como leídos o como no leídos (se olvida la posición). Devuelve cuántos cambiaron.</summary>
    Task<int> MarkReadAsync(IReadOnlyList<int> localChapterIds, bool read, CancellationToken cancellationToken = default);

    /// <summary>Modo y sentido que recuerda una serie (null en los dos: usar las preferencias generales del lector).</summary>
    Task SaveSeriesReaderPrefsAsync(int seriesId, string? mode, string? direction, CancellationToken cancellationToken = default);

    Task<MangaReadingOverview> GetReadingOverviewAsync(int take = 60, int weeks = 12, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MangaBookmarkDto>> GetBookmarksAsync(int localChapterId, CancellationToken cancellationToken = default);

    /// <summary>Añade o quita el marcador de una página; devuelve el marcador si quedó puesto.</summary>
    Task<MangaBookmarkDto?> ToggleBookmarkAsync(int localChapterId, int page, CancellationToken cancellationToken = default);
}
