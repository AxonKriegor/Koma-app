namespace Koma.Metadata.AniList;

public enum AniListMediaType { Anime, Manga }

/// <summary>Relación con otra obra (manga ↔ anime, secuelas…). <see cref="RelationType"/> es el de AniList (version 2).</summary>
public sealed record AniListRelation(string RelationType, int Id, AniListMediaType Type, string? Format, string? Status, string Title)
{
    /// <summary>El anime que adapta este manga (o la obra adaptada de este anime).</summary>
    public bool IsAdaptation => RelationType == "ADAPTATION";

    /// <summary>La obra original de este anime.</summary>
    public bool IsSource => RelationType == "SOURCE";
}

/// <summary>Un episodio en el calendario de emisión.</summary>
public sealed record AniListAiring(int Episode, DateTimeOffset AiringAt);

/// <summary>
/// Una obra de AniList (manga o anime). La búsqueda trae los datos básicos; la ficha (<see cref="AniListClient.GetAsync"/>)
/// añade relaciones y calendario.
/// </summary>
public sealed record AniListMedia
{
    public required int Id { get; init; }
    public required AniListMediaType Type { get; init; }
    public required string Romaji { get; init; }
    public string? English { get; init; }
    public string? Native { get; init; }
    public IReadOnlyList<string> Synonyms { get; init; } = [];
    public int? MalId { get; init; }
    /// <summary>MANGA, NOVEL, ONE_SHOT, TV, TV_SHORT, MOVIE, OVA, ONA, SPECIAL…</summary>
    public string? Format { get; init; }
    /// <summary>FINISHED, RELEASING, NOT_YET_RELEASED, CANCELLED, HIATUS.</summary>
    public string? Status { get; init; }
    public string? Country { get; init; }
    public bool IsAdult { get; init; }
    public DateOnly? StartDate { get; init; }
    public DateOnly? EndDate { get; init; }
    public int? YearStart { get; init; }
    public int? YearEnd { get; init; }
    /// <summary>WINTER, SPRING, SUMMER, FALL (anime).</summary>
    public string? Season { get; init; }
    public int? SeasonYear { get; init; }
    /// <summary>Puntuación 0–100 (media ponderada o, si no hay, la media simple).</summary>
    public int? Score { get; init; }
    public IReadOnlyList<string> Genres { get; init; } = [];
    public string? CoverUrl { get; init; }
    public string? CoverThumb { get; init; }
    public string? BannerUrl { get; init; }
    /// <summary>Sinopsis en texto (en inglés casi siempre).</summary>
    public string? Description { get; init; }
    public string? SiteUrl { get; init; }
    /// <summary>Episodios previstos (anime); AniList los da también en emisión si se conocen.</summary>
    public int? Episodes { get; init; }
    /// <summary>Minutos por episodio.</summary>
    public int? Duration { get; init; }
    /// <summary>Capítulos según AniList tal cual (en obras en curso suele faltar). Usa <see cref="TotalChapters"/>.</summary>
    public int? Chapters { get; init; }
    public int? Volumes { get; init; }
    public AniListAiring? NextAiring { get; init; }
    /// <summary>Próximas emisiones (las que faltan), en orden.</summary>
    public IReadOnlyList<AniListAiring> AiringSchedule { get; init; } = [];
    public IReadOnlyList<AniListRelation> Relations { get; init; } = [];
    /// <summary>Nombre de cada episodio por número (de las plataformas donde se emite; en inglés). Solo en el detalle.</summary>
    public IReadOnlyDictionary<int, string> EpisodeTitles { get; init; } = new Dictionary<int, string>();

    public bool IsFinished => Status == "FINISHED";

    /// <summary>Total de capítulos: solo si la obra terminó (en curso el dato de AniList no es fiable).</summary>
    public int? TotalChapters => IsFinished && Chapters > 0 ? Chapters : null;

    /// <summary>Total de tomos: solo si la obra terminó.</summary>
    public int? TotalVolumes => IsFinished && Volumes > 0 ? Volumes : null;

    /// <summary>Episodios ya emitidos: los anteriores al próximo, o todos si terminó.</summary>
    public int? AiredEpisodes => NextAiring is { } next ? Math.Max(0, next.Episode - 1) : IsFinished ? Episodes : null;

    /// <summary>Títulos con los que se compara (romanizado, inglés, nativo y sinónimos).</summary>
    public IEnumerable<string> Titles => new[] { Romaji, English, Native }.Concat(Synonyms).OfType<string>().Where(t => t.Length > 0);

    public string DisplayTitle => string.IsNullOrWhiteSpace(English) || string.Equals(English, Romaji, StringComparison.OrdinalIgnoreCase) ? Romaji : $"{Romaji} ({English})";

    /// <summary>Anime que adaptan este manga (para enlazar la franquicia por ExternalId).</summary>
    public IEnumerable<AniListRelation> AnimeAdaptations => Relations.Where(r => r.Type == AniListMediaType.Anime && r.IsAdaptation);

    /// <summary>El manga original de este anime (relación SOURCE), o null.</summary>
    public AniListRelation? SourceManga => Relations.FirstOrDefault(r => r.IsSource && r.Type == AniListMediaType.Manga);
}

/// <summary>La obra elegida y su parecido con la serie (0–1, con los pequeños ajustes de año, país y formato).</summary>
public sealed record AniListMatch(AniListMedia Media, double Score, double Similarity);
