namespace Koma.Contracts.Manga;

/// <summary>
/// Herramientas del módulo Manga: Salud de la biblioteca, Fusionar fuentes de una serie (antes «Unificar», riesgo R-11),
/// Revisar y editar páginas, metadatos de AniList/MangaDex, copias de seguridad
/// de manga.db y mantenimiento. Lo destructivo (borrar páginas, mandar copias a la papelera, restaurar) solo se llama tras
/// confirmarlo el usuario.
/// </summary>
public interface IMangaToolsService
{
    // ===================== Salud =====================

    Task<MangaHealthReport> AnalyzeHealthAsync(CancellationToken cancellationToken = default);

    /// <summary>Vuelve a poner en cola los capítulos incompletos de estas series. Devuelve capítulos y series.</summary>
    Task<MangaDiskJobResult> RetryIncompleteAsync(IReadOnlyList<int> seriesIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// De qué fuente vienen los archivos de una serie de la biblioteca, según sus chapter.json (los
    /// descargados lo dicen): la ficha en esa fuente, para compararla con ella. null si no lo dicen o la fuente no está activa.
    /// </summary>
    Task<MangaSeriesOrigin?> GetSeriesOriginAsync(int seriesId, CancellationToken cancellationToken = default);

    /// <summary>Manda a la papelera estas copias repetidas de capítulos (nunca las borra del todo).</summary>
    Task<MangaRecycleResult> RecycleCopiesAsync(IReadOnlyList<int> localChapterIds, CancellationToken cancellationToken = default);

    // ===================== Fusionar fuentes de una serie =====================

    /// <summary>La fusión a la que pertenece la serie (o null si no está fusionada con ninguna).</summary>
    Task<MangaMergeDetail?> GetMergeAsync(int seriesId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MangaMergeCandidate>> GetMergeCandidatesAsync(int baseId, string? search = null, CancellationToken cancellationToken = default);

    /// <summary>Hace que <paramref name="memberId"/> aporte sus capítulos a <paramref name="baseId"/> (que reúne todo en su carpeta).</summary>
    Task AddToMergeAsync(int baseId, int memberId, CancellationToken cancellationToken = default);

    Task RemoveFromMergeAsync(int memberId, CancellationToken cancellationToken = default);

    /// <summary>Cambia la prioridad de una fuente dentro de la fusión (quién aporta cada capítulo).</summary>
    Task MoveInMergeAsync(int memberId, int delta, CancellationToken cancellationToken = default);

    Task SetMergeAutoReadyAsync(int baseId, bool value, CancellationToken cancellationToken = default);

    /// <summary>Pone en cola, de la fuente que toque, lo que le falta a la serie fusionada.</summary>
    Task<MangaDiskJobResult> DownloadMergeMissingAsync(int seriesId, CancellationToken cancellationToken = default);

    // ===================== Revisar y editar páginas =====================

    Task<MangaChapterPages> GetChapterPagesAsync(int localChapterId, CancellationToken cancellationToken = default);

    Task<MangaVerifyResult> VerifyChapterAsync(int localChapterId, CancellationToken cancellationToken = default);

    Task<MangaPagesUpdate> UpdatePagesAsync(int localChapterId, IReadOnlyList<int> pages, MangaPageAction action, CancellationToken cancellationToken = default);

    /// <summary>«Quitar las primeras/últimas N páginas» de todos los capítulos de una serie.</summary>
    Task<MangaPagesBulkResult> BulkPagesAsync(int seriesId, bool first, int count, MangaPageAction action, CancellationToken cancellationToken = default);

    Task<MangaDuplicatesResult> FindDuplicatePagesAsync(int seriesId, CancellationToken cancellationToken = default);

    Task<MangaPagesBulkResult> ApplyDuplicatePagesAsync(IReadOnlyList<MangaDuplicatePage> pages, MangaPageAction action, CancellationToken cancellationToken = default);

    /// <summary>Cambia número y título (y el nombre del archivo según el patrón).</summary>
    Task<MangaChapterEditResult> SetChapterInfoAsync(int localChapterId, string number, string? title, CancellationToken cancellationToken = default);

    /// <summary>Da por completo un capítulo al que le faltan páginas que el sitio ya no tiene.</summary>
    Task<MangaChapterEditResult> MarkChapterCompleteAsync(int localChapterId, CancellationToken cancellationToken = default);

    Task<MangaChapterEditResult> ReorderPagesAsync(int localChapterId, IReadOnlyList<int> order, CancellationToken cancellationToken = default);

    /// <summary>Pone imágenes del equipo en páginas concretas: rellena las que faltan o sustituye las que hay.</summary>
    Task<MangaChapterEditResult> PutPagesAsync(int localChapterId, IReadOnlyList<MangaPageFile> pages, CancellationToken cancellationToken = default);

    /// <summary>Inserta imágenes del equipo delante de la página <paramref name="before"/> (páginas + 1 = al final).</summary>
    Task<MangaChapterEditResult> InsertPagesAsync(int localChapterId, int before, IReadOnlyList<string> files, CancellationToken cancellationToken = default);

    /// <summary>Agrega un capítulo desde un cómic o una carpeta de imágenes del equipo (se copia a la carpeta de la serie).</summary>
    Task<MangaChapterImport> ImportChapterAsync(int seriesId, string number, string sourcePath, CancellationToken cancellationToken = default);

    /// <summary>Manda capítulos a la papelera de Windows y los quita del índice.</summary>
    Task<MangaRecycleResult> RecycleChaptersAsync(IReadOnlyList<int> localChapterIds, CancellationToken cancellationToken = default);

    // ===================== Metadatos =====================

    Task<MangaMetadataOutcome> LookupMetadataAsync(int seriesId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MangaAniListCandidate>> GetAniListCandidatesAsync(int seriesId, string? text = null, CancellationToken cancellationToken = default);

    Task<MangaMetadataOutcome> ApplyAniListAsync(int seriesId, int aniListId, CancellationToken cancellationToken = default);

    Task ClearMetadataAsync(int seriesId, CancellationToken cancellationToken = default);

    /// <summary>Completa los datos de las series que nunca se buscaron (progreso por <see cref="MangaOperations.Metadata"/>).</summary>
    Task<MangaMetadataBatch> FillMetadataAsync(CancellationToken cancellationToken = default);

    // ===================== Copias de seguridad y mantenimiento =====================

    Task<IReadOnlyList<MangaBackupDto>> GetBackupsAsync(CancellationToken cancellationToken = default);

    Task<MangaBackupDto> CreateBackupAsync(CancellationToken cancellationToken = default);

    /// <summary>Restaura una copia (antes guarda la actual). Detiene el motor: el shell reinicia el módulo después.</summary>
    Task<MangaBackupDto?> RestoreBackupAsync(string path, CancellationToken cancellationToken = default);

    Task DeleteBackupAsync(string path, CancellationToken cancellationToken = default);

    Task<MangaBackupPolicy> GetBackupPolicyAsync(CancellationToken cancellationToken = default);

    Task<MangaSaveResult> SaveBackupPolicyAsync(MangaBackupPolicy policy, CancellationToken cancellationToken = default);

    /// <summary>Relee entera la biblioteca (normalmente no hace falta: los cambios se detectan solos).</summary>
    Task<int> ReindexLibraryAsync(CancellationToken cancellationToken = default);

    Task<MangaCacheInfo> GetCacheInfoAsync(CancellationToken cancellationToken = default);

    /// <summary>Vacía la caché de portadas y la de los catálogos de las fuentes (se rehacen solas).</summary>
    Task ClearCacheAsync(CancellationToken cancellationToken = default);
}
