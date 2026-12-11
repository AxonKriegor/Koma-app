using Koma.Contracts.Series;

namespace Koma.Series.Domain;

// Metadatos del catálogo. Pueden reemplazarse al actualizar desde una fuente externa;
// el seguimiento personal vive en entidades separadas (ver Tracking.cs).
// La serie se llama Show en el código (no Series) para no chocar con el espacio de nombres Koma.Series; la tabla sigue
// siendo «Series» (la da el DbSet).

public class Show
{
    public int Id { get; set; }
    public int? TmdbId { get; set; }
    public required string Title { get; set; }
    public string? OriginalTitle { get; set; }

    /// <summary>Título sin acentos, en minúsculas y sin puntuación; se usa para evitar duplicados.</summary>
    public string TitleNormalized { get; set; } = "";

    public string? Overview { get; set; }
    public int? FirstAirYear { get; set; }
    public int? LastAirYear { get; set; }
    public string? OriginCountry { get; set; }
    public string? OriginalLanguage { get; set; }
    public AirStatus AirStatus { get; set; }

    /// <summary>Duración usada para el tiempo estimado de los episodios sin duración propia.</summary>
    public int? DefaultRuntimeMinutes { get; set; }

    public string? PosterPath { get; set; }
    public string? BackdropPath { get; set; }
    public SeriesSource Source { get; set; }

    /// <summary>Campos corregidos a mano que una actualización externa no debe sobrescribir (separados por comas).</summary>
    public string LockedFields { get; set; } = "";

    public DateTime AddedAt { get; set; }
    public DateTime? MetadataUpdatedAt { get; set; }

    public List<Season> Seasons { get; set; } = [];
    public List<SeriesGenre> Genres { get; set; } = [];
    public SeriesTracking? Tracking { get; set; }
}

public class Season
{
    public int Id { get; set; }
    public int SeriesId { get; set; }
    public Show Series { get; set; } = null!;
    public int Number { get; set; }
    public string? Name { get; set; }
    public DateOnly? AirDate { get; set; }
    public List<Episode> Episodes { get; set; } = [];
}

public class Episode
{
    public int Id { get; set; }
    public int SeasonId { get; set; }
    public Season Season { get; set; } = null!;
    public int Number { get; set; }
    public string Title { get; set; } = "";
    public string? Overview { get; set; }
    public DateOnly? AirDate { get; set; }
    public bool AirDateProvisional { get; set; }
    public int? RuntimeMinutes { get; set; }
    public int? TmdbId { get; set; }

    /// <summary>El episodio ya no figura en la fuente de metadatos, pero se conserva por el historial.</summary>
    public bool IsOrphaned { get; set; }

    public EpisodeTracking? Tracking { get; set; }
    public List<EpisodeFile> Files { get; set; } = [];
}

public class Genre
{
    public int Id { get; set; }
    public required string Name { get; set; }
    public int? TmdbId { get; set; }
}

public class SeriesGenre
{
    public int SeriesId { get; set; }
    public Show Series { get; set; } = null!;
    public int GenreId { get; set; }
    public Genre Genre { get; set; } = null!;
}
