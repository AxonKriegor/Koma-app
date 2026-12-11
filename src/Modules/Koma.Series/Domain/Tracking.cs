using Koma.Contracts.Series;

namespace Koma.Series.Domain;

// Datos personales. Nunca se modifican al actualizar metadatos ni al desaparecer archivos.

public class SeriesTracking
{
    public int SeriesId { get; set; }
    public Show Series { get; set; } = null!;
    public PersonalStatus Status { get; set; }

    /// <summary>Puntuación personal de 1 a 10, o null si no se ha puntuado.</summary>
    public int? Rating { get; set; }

    public DateOnly? StartedAt { get; set; }
    public DateOnly? FinishedAt { get; set; }
    public string Notes { get; set; } = "";
}

public class EpisodeTracking
{
    public int EpisodeId { get; set; }
    public Episode Episode { get; set; } = null!;

    /// <summary>Momento (UTC) en que se marcó como visto; null si no está visto.</summary>
    public DateTime? WatchedAt { get; set; }

    public string Notes { get; set; } = "";

    /// <summary>Dónde se dejó en el reproductor de Koma (segundos); null si no hay nada a medias.</summary>
    public int? PositionSeconds { get; set; }

    /// <summary>Duración del vídeo según el reproductor (segundos).</summary>
    public int? DurationSeconds { get; set; }

    /// <summary>Cuándo (UTC) se guardó la posición: ordena «Continuar viendo».</summary>
    public DateTime? PositionUpdatedAt { get; set; }
}

public class WatchEvent
{
    public long Id { get; set; }
    public int EpisodeId { get; set; }
    public Episode Episode { get; set; } = null!;
    public WatchEventKind Kind { get; set; }
    public WatchSource Source { get; set; }
    public DateTime OccurredAt { get; set; }
}

public class PlaybackSession
{
    public long Id { get; set; }
    public int EpisodeId { get; set; }
    public Episode Episode { get; set; } = null!;
    public int? MediaFileId { get; set; }
    public MediaFile? MediaFile { get; set; }
    public required string Player { get; set; }
    public DateTime StartedAt { get; set; }

    /// <summary>Cuándo se cerró el proceso del reproductor. No equivale al tiempo visto.</summary>
    public DateTime? PlayerClosedAt { get; set; }

    /// <summary>Segundos reproducidos según el propio reproductor; null si no lo informa.</summary>
    public int? MeasuredSeconds { get; set; }

    public int? LastPositionSeconds { get; set; }
}

public enum WatchEventKind
{
    Watched = 0,
    Unwatched = 1,
}
