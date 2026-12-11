namespace Koma.Contracts.Series;

// Enumerados del módulo Series. Los valores son fijos: series.db los guarda como números
// (la migración Inicial los creó INTEGER) y los ajustes JSON también, así que no se pueden reordenar.

/// <summary>Estado personal de seguimiento de una serie.</summary>
public enum PersonalStatus
{
    Pending = 0,
    Watching = 1,
    Paused = 2,
    Completed = 3,
    Dropped = 4,
}

/// <summary>Estado de emisión de la serie según sus metadatos.</summary>
public enum AirStatus
{
    Unknown = 0,
    Airing = 1,
    Ended = 2,
    Canceled = 3,
}

/// <summary>Origen del registro de la serie.</summary>
public enum SeriesSource
{
    Manual = 0,
    Folder = 1,
    Tmdb = 2,
}

/// <summary>Presencia del archivo en disco según el último escaneo.</summary>
public enum FileStatus
{
    Present = 0,
    Missing = 1,
    Ignored = 2,
}

/// <summary>Estado de revisión de un archivo que no se asoció automáticamente.</summary>
public enum ReviewState
{
    None = 0,
    NeedsReview = 1,
    Unmatched = 2,
}

/// <summary>De dónde vino una marca de visto.</summary>
public enum WatchSource
{
    Manual = 0,
    Season = 1,
    Import = 2,
    /// <summary>El reproductor de Koma, al pasar el 90 % del vídeo.</summary>
    Player = 3,
}

public enum ScanOutcome
{
    Running = 0,
    Completed = 1,
    Canceled = 2,
    Failed = 3,
}

/// <summary>Frecuencia para generar las fechas de una carga de episodios.</summary>
public enum AirInterval
{
    /// <summary>No se generan fechas.</summary>
    None = 0,
    Weekly = 1,
    Daily = 2,
    /// <summary>Todos los episodios el mismo día (estreno completo de temporada).</summary>
    SameDay = 3,
}

public enum PlayerKind
{
    Vlc = 0,
    MpcHc = 1,
    Custom = 2,
}

public enum HistoryKind
{
    Watched,
    Unwatched,
    Playback,
}

public enum PlaybackError
{
    /// <summary>El episodio no tiene ningún archivo asociado.</summary>
    NoFile,
    /// <summary>La carpeta del archivo no está accesible (p. ej. disco desconectado).</summary>
    FolderUnavailable,
    /// <summary>El archivo ya no está en su ruta.</summary>
    FileMissing,
    /// <summary>No hay reproductor configurado ni detectado.</summary>
    PlayerNotConfigured,
    /// <summary>El ejecutable configurado no existe.</summary>
    PlayerNotFound,
    /// <summary>Windows no ha podido iniciar el reproductor.</summary>
    StartFailed,
}
