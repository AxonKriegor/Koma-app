namespace Koma.Contracts.Manga;

// Enumerados del contrato del módulo Manga. Tienen los mismos nombres de valor que los de manga.db, así el módulo los
// convierte por nombre; añadir un valor al final es compatible, renombrarlo o quitarlo obliga a subir ContractInfo.Version.

/// <summary>Raíz de la biblioteca: Mis series (descargas, con sus carpetas adicionales) o Listas.</summary>
public enum MangaRoot { Downloads, Ready }

public enum MangaReadStatus { None, Reading, Planned, OnHold, Dropped, Completed }

public enum MangaKind { Unknown, Manga, Manhwa, Manhua, Novel, OneShot, Doujinshi, Other }

public enum MangaPublication { Unknown, Ongoing, Finished, Paused, Cancelled }

public enum MangaSourceHealth { Ok, Warning, Blocked }

public enum MangaLocalState { Complete, Partial, Damaged }

/// <summary>Estado de un capítulo de la ficha frente a la fuente y las colas (pantalla de la serie).</summary>
public enum MangaChapterStatus { Pending, Downloaded, Incomplete, Queued, Downloading, Failed }

/// <summary>Estado de un capítulo en el catálogo (D-10): se calcula cruzando proveedores, disco y lectura.</summary>
public enum CatalogChapterState { Read, OnDisk, Available, PublishedNotAvailable, Gap }

public enum CatalogProviderStatus { Ok, NotFound, Error, Skipped }

public enum MangaQueueKind { Download, Export, Convert, MoveToReady, ReturnFromReady, Optimize }

/// <summary>Carril del planificador: las tareas de disco no esperan a las descargas.</summary>
public enum MangaQueueLane { Download, Disk }

public enum MangaQueueState { Waiting, Running, Paused, Done, Failed, Cancelled }

public enum MangaQueueItemState { Waiting, Running, Done, AlreadyDone, Partial, Failed, Cancelled }

public enum MangaLogLevel { Info, Success, Warning, Error }

/// <summary>Resultado de una descarga en el historial (los estados de la versión 1.x).</summary>
public enum MangaDownloadStatus { Analyzing, Downloading, Completed, Partial, Failed, Cancelled }

public enum MangaAlertKind { Info, Success, Warning, Error, News }

/// <summary>Orden de Mis series y Listas.</summary>
public enum MangaSeriesSort { Title, Added, LastDownload, LastRead, Pending, Size, Rating, Score }

/// <summary>Qué hacer con páginas de un capítulo en la revisión.</summary>
public enum MangaPageAction
{
    /// <summary>Quitar: se oculta en el lector y al exportar, y no se vuelve a descargar (reversible).</summary>
    Exclude,
    /// <summary>Volver a mostrar las quitadas.</summary>
    Restore,
    /// <summary>Eliminar: además se borra el archivo (el CBZ se reescribe en «.part», se verifica y se sustituye). No se deshace.</summary>
    Delete,
}

/// <summary>Cómo está un número de capítulo en una serie con fuentes fusionadas.</summary>
public enum MangaMergeChapterState { Ready, OnDisk, Incomplete, Queued, ToDownload, Missing }

/// <summary>Qué propone «Continuar» en una serie.</summary>
public enum MangaContinueKind { Start, Resume, Next }
