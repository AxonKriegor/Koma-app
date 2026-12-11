namespace Koma.Contracts.Manga;

// DTO de Descargas (dos carriles: descargas y disco), Historial y Configuración › Descargas / Red.

/// <summary>Una cola (una serie que se descarga, una exportación, una conversión, un paso a Listas…).</summary>
public sealed record MangaQueueDto(
    int Id, int? SeriesId, string Title, string? SourceId, MangaQueueKind Kind, MangaQueueLane Lane, MangaQueueState State, long Position,
    DateTime CreatedAt, DateTime? FinishedAt, string? LastError, int Total, int Done, int Problems, bool IsAdult);

/// <summary>Progreso en vivo de una cola en marcha (no se guarda).</summary>
/// <param name="IsMove">Es un movimiento a o desde Listas (<paramref name="PagesDone"/>/<paramref name="PagesTotal"/> cuentan capítulos).</param>
public sealed record MangaLiveProgress(int QueueId, string? CurrentLabel, int PagesDone, int PagesTotal, long Bytes, long SpeedBps, DateTime At, bool IsMove);

/// <summary>Por qué esperan las descargas.</summary>
/// <param name="Schedule">Esperan por el horario: se puede «Descargar ahora de todos modos».</param>
public sealed record MangaHoldDto(string Reason, bool Schedule);

/// <summary>Lo que se ve en Descargas: las colas de los dos carriles, el progreso en vivo y la espera.</summary>
public sealed record MangaDownloadsState(IReadOnlyList<MangaQueueDto> Queues, IReadOnlyList<MangaLiveProgress> Live, MangaHoldDto? Hold,
    bool IgnoringSchedule, long SpeedBps, long SpeedLimitBps);

public sealed record MangaQueueItemDto(int Id, string Label, MangaQueueItemState State, int PagesDone, int PagesTotal, string? Error);

public sealed record MangaQueueLogDto(DateTime At, MangaLogLevel Level, string Message);

/// <summary>Detalle de una cola: sus capítulos y su registro (el más reciente al final).</summary>
public sealed record MangaQueueDetail(int QueueId, IReadOnlyList<MangaQueueItemDto> Items, IReadOnlyList<MangaQueueLogDto> Log);

/// <summary>Resultado de poner capítulos en cola.</summary>
/// <param name="SkippedByRules">No se pusieron por las reglas de la serie (desde qué capítulo, scan…).</param>
public sealed record MangaEnqueueResult(int QueueId, int Added, int AlreadyQueued, int AlreadyDownloaded, bool NewQueue, int SkippedByRules);

/// <summary>Resultado de una tarea del carril de disco (exportar, convertir, optimizar, mover a Listas).</summary>
public sealed record MangaDiskJobResult(int? QueueId, int Added, int AlreadyQueued);

/// <summary>Un registro del historial de descargas.</summary>
public sealed record MangaHistoryDto(
    int Id, int? SeriesId, string SourceId, string Url, string? MangaTitle, string? ChapterNumber, string? ChapterTitle, string? Group,
    int PageCount, int PagesOk, int PagesFailed, long Bytes, string? Path, MangaDownloadStatus Status, string? Error, DateTime StartedAt,
    DateTime? CompletedAt);

/// <summary>Qué historial pedir.</summary>
public sealed record MangaHistoryQuery(MangaDownloadStatus? Status = null, string? Search = null, int Offset = 0, int Count = 100);

/// <summary>Una franja del horario de descargas.</summary>
/// <param name="Days">Bit 0 = lunes … bit 6 = domingo (127: todos).</param>
/// <param name="From">«HH:mm».</param>
/// <param name="To">«HH:mm» (si es menor que <paramref name="From"/>, la franja pasa la medianoche).</param>
/// <param name="LimitKBps">Límite de velocidad dentro de la franja (0 = sin límite).</param>
public sealed record MangaScheduleWindow(int Days, string From, string To, int LimitKBps);

/// <summary>Configuración › Descargas (las carpetas no van aquí: son de Ajustes › Rutas).</summary>
public sealed record MangaDownloadSettings(
    string Format, string FolderPattern, int ChapterPadding, int MaxParallelQueues, int PagesAtOnce, bool VerifyExisting, bool OverwriteFiles,
    int MinImageBytes, string PreferredGroup, bool SaveHistory, int MinFreeGb, bool ScheduleEnabled, IReadOnlyList<MangaScheduleWindow> Schedule,
    int SpeedLimitKBps, int OptimizeQuality, bool ExportWebpToJpg);

/// <summary>Configuración › Red y ritmo.</summary>
public sealed record MangaNetworkSettings(double RequestsPerSecond, int DelayBetweenMs, int MaxRetries, int RetryBackoffMs, int TimeoutSeconds,
    int ConnectTimeoutSeconds, string UserAgent, string AcceptLanguage, int CacheSeconds);

/// <summary>Resultado de guardar unos ajustes: vacío si se guardaron; si no, los errores para el usuario.</summary>
public sealed record MangaSaveResult(IReadOnlyList<string> Errors)
{
    public bool Ok => Errors.Count == 0;

    public static MangaSaveResult Success { get; } = new([]);
}
