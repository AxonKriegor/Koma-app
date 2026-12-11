namespace Koma.Manga.Domain;

/// <summary>Raíz de la biblioteca donde está un capítulo o una serie.</summary>
public enum LibraryRoot
{
    /// <summary>Carpeta de descargas (Mis series).</summary>
    Downloads,
    /// <summary>Carpeta de las series listas, aparte de la de descargas.</summary>
    Ready,
}

/// <summary>Estado de lectura que el usuario da a una serie.</summary>
public enum ReadStatus { None, Reading, Planned, OnHold, Dropped, Completed }

public enum MangaType { Unknown, Manga, Manhwa, Manhua, Novel, OneShot, Doujinshi, Other }

public enum PublicationStatus { Unknown, Ongoing, Finished, Paused, Cancelled }

public enum SourceHealth
{
    Ok,
    /// <summary>Funciona, pero hay señales de que puede bloquearse (p. ej. el dominio nuevo pide verificación).</summary>
    Warning,
    /// <summary>El sitio pidió una verificación anti-bot: no se descarga ni se reintenta.</summary>
    Blocked,
}

/// <summary>Cómo está guardado un capítulo: CBZ, carpeta de páginas u otro archivo de cómic (RAR/CBR, 7z, TAR, ZIP o PDF, de
/// otro programa: se lee, pero sus páginas no se editan).</summary>
public enum ChapterFormat { Cbz, Folder, Archive }

/// <summary>Estado de un capítulo en el disco.</summary>
public enum LocalChapterState { Complete, Partial, Damaged }

/// <summary>Optimize: recomprimir las páginas a WebP (carril de disco). Se guarda como texto: añadir valores no requiere migración.</summary>
public enum QueueKind { Download, Export, Convert, MoveToReady, ReturnFromReady, Optimize }

/// <summary>Carril del planificador: las tareas de disco no esperan a las descargas.</summary>
public enum QueueLane { Download, Disk }

public enum QueueState { Waiting, Running, Paused, Done, Failed, Cancelled }

public enum QueueItemState { Waiting, Running, Done, AlreadyDone, Partial, Failed, Cancelled }

/// <summary>Resultado de una descarga (mismos estados que la versión 1.x).</summary>
public enum DownloadStatus { Analyzing, Downloading, Completed, Partial, Failed, Cancelled }

public enum AlertKind { Info, Success, Warning, Error, News }

public enum LogLevelKind { Info, Success, Warning, Error }