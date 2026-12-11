namespace Koma.Manga.Domain;

/// <summary>Estado y ajustes de una fuente integrada.</summary>
public class SourceState
{
    /// <summary>zonatmo, mangadex, manhwaweb, olympus, mangaoni.</summary>
    public required string Id { get; set; }
    public bool Enabled { get; set; } = true;
    public string? DomainOverride { get; set; }
    public string? ApiOverride { get; set; }
    public SourceHealth Health { get; set; }
    public string? HealthDetail { get; set; }
    public DateTime? LastCheckAt { get; set; }
}

/// <summary>Sitio WordPress con el tema Madara añadido por el usuario.</summary>
public class MadaraSite
{
    public int Id { get; set; }
    public required string Name { get; set; }
    public required string BaseUrl { get; set; }
    public bool Enabled { get; set; } = true;
    public SourceHealth Health { get; set; }
    public DateTime AddedAt { get; set; }
}

/// <summary>Una cola: una serie que se descarga, una exportación, una conversión o un movimiento a Listas.</summary>
public class DownloadQueue
{
    public int Id { get; set; }
    public int? SeriesId { get; set; }
    public Series? Series { get; set; }
    public QueueKind Kind { get; set; }
    public QueueLane Lane { get; set; }
    public QueueState State { get; set; }
    /// <summary>Orden de llegada dentro del carril («Descargar primero» la adelanta).</summary>
    public long Position { get; set; }
    public required string Title { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public string? LastError { get; set; }
    public string? ImportedFrom { get; set; }
    public List<QueueItem> Items { get; set; } = [];
}

public class QueueItem
{
    public int Id { get; set; }
    public int QueueId { get; set; }
    public DownloadQueue? Queue { get; set; }
    public int Order { get; set; }
    public int? ChapterVersionId { get; set; }
    public ChapterVersion? ChapterVersion { get; set; }
    public int? LocalChapterId { get; set; }
    public LocalChapter? LocalChapter { get; set; }
    /// <summary>Texto para mostrar aunque la ficha cambie («Capítulo 007.5»).</summary>
    public required string Label { get; set; }
    /// <summary>Fuente y URL del capítulo: para capítulos sueltos sin ficha en la biblioteca (o si la versión se borró).</summary>
    public string? SourceId { get; set; }
    public string? Url { get; set; }
    /// <summary>Volver a descargarlo aunque ya esté completo (reparar o forzar).</summary>
    public bool Force { get; set; }
    /// <summary>Ruta relativa del capítulo en disco al terminar.</summary>
    public string? ResultPath { get; set; }
    public QueueItemState State { get; set; }
    public int PagesDone { get; set; }
    public int PagesTotal { get; set; }
    public long Bytes { get; set; }
    public int Attempts { get; set; }
    public string? Error { get; set; }
}

public class QueueLogEntry
{
    public long Id { get; set; }
    public int QueueId { get; set; }
    public DownloadQueue? Queue { get; set; }
    public DateTime At { get; set; }
    public LogLevelKind Level { get; set; }
    public required string Message { get; set; }
}

/// <summary>Historial de descargas: un registro por capítulo descargado (o intentado).</summary>
public class DownloadRecord
{
    public int Id { get; set; }
    public int? SeriesId { get; set; }
    public Series? Series { get; set; }
    public required string SourceId { get; set; }
    public string? SourceChapterId { get; set; }
    public required string Url { get; set; }
    public string? MangaTitle { get; set; }
    public string? ChapterNumber { get; set; }
    public string? ChapterTitle { get; set; }
    public string? GroupName { get; set; }
    public int PageCount { get; set; }
    public int PagesOk { get; set; }
    public int PagesFailed { get; set; }
    public long Bytes { get; set; }
    public string? Path { get; set; }
    public DownloadStatus Status { get; set; }
    public string? Error { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public string? ImportedFrom { get; set; }
}

public class Alert
{
    public int Id { get; set; }
    public DateTime At { get; set; }
    public AlertKind Kind { get; set; }
    public required string Title { get; set; }
    public string? Detail { get; set; }
    /// <summary>Destino al pulsarla («series:12», «downloads»…).</summary>
    public string? Target { get; set; }
    public bool IsRead { get; set; }
}

/// <summary>Capítulo nuevo detectado en una fuente para una serie de la biblioteca.</summary>
public class NewsEntry
{
    public int Id { get; set; }
    public int SeriesId { get; set; }
    public Series? Series { get; set; }
    public required string Number { get; set; }
    public string? SourceChapterId { get; set; }
    public string? GroupName { get; set; }
    public DateOnly? PublishedAt { get; set; }
    public DateTime DetectedAt { get; set; }
    public DateTime? DismissedAt { get; set; }
}

public class ImportRun
{
    public int Id { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public required string SourcePath { get; set; }
    public bool Succeeded { get; set; }
    /// <summary>Resumen en JSON (cifras y avisos).</summary>
    public string? Summary { get; set; }
}