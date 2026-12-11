namespace Koma.Contracts.Manga;

/// <summary>
/// Descargas del módulo Manga: colas persistentes en dos carriles (descargas, hasta N series a la vez; disco: exportar,
/// convertir, optimizar, mover a Listas, de una en una), horario y ancho de banda, Historial y Configuración › Descargas
/// y Red. Las colas viven en manga.db: si el proceso se cierra o se cae, al volver lo que estaba en marcha sigue solo.
/// El progreso llega como notificación (<see cref="MangaOperations.Download"/>, <see cref="MangaOperations.QueuesChanged"/>).
/// </summary>
public interface IMangaDownloadsService
{
    // ===================== Colas =====================

    /// <summary>Las colas de los dos carriles con el progreso en vivo y la espera (si la hay).</summary>
    Task<MangaDownloadsState> GetQueuesAsync(CancellationToken cancellationToken = default);

    Task<MangaQueueDetail?> GetQueueDetailAsync(int queueId, CancellationToken cancellationToken = default);

    /// <summary>Pone en cola versiones de capítulos de una serie (las ya completas en disco se saltan, salvo <paramref name="force"/>).</summary>
    Task<MangaEnqueueResult> EnqueueAsync(int seriesId, IReadOnlyList<int> versionIds, bool force = false, CancellationToken cancellationToken = default);

    /// <summary>Pone en cola todo lo que falta de una serie (según sus reglas y el scan preferido).</summary>
    Task<MangaEnqueueResult> EnqueueMissingAsync(int seriesId, CancellationToken cancellationToken = default);

    /// <summary>Un capítulo suelto por su URL (Añadir › capítulo), con o sin serie en la biblioteca.</summary>
    Task<MangaEnqueueResult> EnqueueChapterUrlAsync(string url, CancellationToken cancellationToken = default);

    Task PauseQueueAsync(int queueId, CancellationToken cancellationToken = default);

    Task ResumeQueueAsync(int queueId, CancellationToken cancellationToken = default);

    Task CancelQueueAsync(int queueId, CancellationToken cancellationToken = default);

    Task PauseAllQueuesAsync(CancellationToken cancellationToken = default);

    Task ResumeAllQueuesAsync(CancellationToken cancellationToken = default);

    /// <summary>«Descargar primero» (<paramref name="first"/>) o «Mover al final».</summary>
    Task MoveQueueAsync(int queueId, bool first, CancellationToken cancellationToken = default);

    Task RemoveQueueAsync(int queueId, CancellationToken cancellationToken = default);

    /// <summary>Quita de la lista las colas terminadas. Devuelve cuántas.</summary>
    Task<int> CleanFinishedQueuesAsync(CancellationToken cancellationToken = default);

    /// <summary>«Descargar ahora de todos modos»: ignora el horario hasta que se vacíe la cola de descargas.</summary>
    Task RunNowAnywayAsync(CancellationToken cancellationToken = default);

    // ===================== Carril de disco =====================

    /// <summary>Pasa la serie entera (o los capítulos indicados) a Listas.</summary>
    Task<MangaDiskJobResult> MoveToReadyAsync(int seriesId, IReadOnlyList<int>? localChapterIds = null, CancellationToken cancellationToken = default);

    /// <summary>Devuelve la serie de Listas a Mis series.</summary>
    Task<MangaDiskJobResult> ReturnFromReadyAsync(int seriesId, CancellationToken cancellationToken = default);

    /// <summary>Exporta CBZ limpios (sin páginas quitadas; WebP → JPG si se configuró) a la carpeta de exportaciones.</summary>
    Task<MangaDiskJobResult> ExportAsync(int seriesId, IReadOnlyList<int>? localChapterIds = null, CancellationToken cancellationToken = default);

    /// <summary>Convierte a CBZ los capítulos guardados como carpeta (de una serie o de toda la biblioteca).</summary>
    Task<IReadOnlyList<MangaDiskJobResult>> ConvertFoldersAsync(int? seriesId, CancellationToken cancellationToken = default);

    /// <summary>Recomprime a WebP las páginas (regla por serie, D-06; solo si ahorra lo suficiente).</summary>
    Task<IReadOnlyList<MangaDiskJobResult>> OptimizeAsync(int? seriesId, CancellationToken cancellationToken = default);

    // ===================== Historial =====================

    Task<MangaPage<MangaHistoryDto>> GetHistoryAsync(MangaHistoryQuery query, CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<MangaDownloadStatus, int>> GetHistoryCountsAsync(CancellationToken cancellationToken = default);

    Task DeleteHistoryAsync(int id, CancellationToken cancellationToken = default);

    // ===================== Ajustes =====================

    Task<MangaDownloadSettings> GetDownloadSettingsAsync(CancellationToken cancellationToken = default);

    Task<MangaSaveResult> SaveDownloadSettingsAsync(MangaDownloadSettings settings, CancellationToken cancellationToken = default);

    Task<MangaNetworkSettings> GetNetworkSettingsAsync(CancellationToken cancellationToken = default);

    Task<MangaSaveResult> SaveNetworkSettingsAsync(MangaNetworkSettings settings, CancellationToken cancellationToken = default);
}
