using Koma.Manga.Domain;

namespace Koma.Manga.Services;

/// <summary>
/// Filtros avanzados de Mis series y Listas (el panel «Filtros» y los chips de etiquetas). Todos se combinan entre sí y
/// con la búsqueda, el orden y los chips de estado de la página. Se guarda como preferencia (JSON).
/// </summary>
public sealed record LibraryFilter
{
    public const string LibraryKey = "library.filters";
    public const string ReadyKey = "ready.filters";

    public int? GenreId { get; init; }
    public string? Demography { get; init; }
    public MangaType? Type { get; init; }
    public string? SourceId { get; init; }
    /// <summary>+18: true solo las marcadas, false solo las demás, null todas.</summary>
    public bool? Adult { get; init; }
    /// <summary>Estado de lectura (None = «sin estado»); null = cualquiera.</summary>
    public ReadStatus? ReadStatus { get; init; }
    /// <summary>Valoración mínima en la escala guardada (1–10; 0 = sin mínimo). Exige estar valorada.</summary>
    public int MinRating { get; init; }
    /// <summary>Con capítulos completos en disco sin leer.</summary>
    public bool Unread { get; init; }
    /// <summary>Publicación en curso (la fuente dice «publicándose»).</summary>
    public bool Ongoing { get; init; }
    /// <summary>Etiquetas elegidas en los chips: la serie tiene que llevarlas todas.</summary>
    public IReadOnlyList<int> TagIds { get; init; } = [];

    public static readonly LibraryFilter Empty = new();

    /// <summary>Filtros activos del panel (el contador del botón «Filtros»; las etiquetas van aparte, en sus chips).</summary>
    public int Count =>
        (GenreId is null ? 0 : 1) + (string.IsNullOrEmpty(Demography) ? 0 : 1) + (Type is null ? 0 : 1) + (string.IsNullOrEmpty(SourceId) ? 0 : 1)
        + (Adult is null ? 0 : 1) + (ReadStatus is null ? 0 : 1) + (MinRating > 0 ? 1 : 0) + (Unread ? 1 : 0) + (Ongoing ? 1 : 0);

    public bool IsEmpty => Count == 0 && TagIds.Count == 0;

    /// <summary>El panel sin tocar las etiquetas («Quitar filtros»).</summary>
    public LibraryFilter ClearPanel() => Empty with { TagIds = TagIds };

    public bool Matches(SeriesCard c)
    {
        var f = c.Facets;
        if (GenreId is { } g && !f.Genres.Contains(g)) return false;
        if (!string.IsNullOrEmpty(Demography) && !string.Equals(c.Demography?.Trim(), Demography, StringComparison.OrdinalIgnoreCase)) return false;
        if (Type is { } t && c.Type != t) return false;
        if (!string.IsNullOrEmpty(SourceId) && !SourceMatches(c, SourceId)) return false;
        if (Adult is { } adult && c.IsAdult != adult) return false;
        if (ReadStatus is { } rs && f.ReadStatus != rs) return false;
        if (MinRating > 0 && (f.Rating ?? 0) < MinRating) return false;
        if (Unread && f.Unread <= 0) return false;
        if (Ongoing && c.Status != PublicationStatus.Ongoing) return false;
        foreach (var tag in TagIds)
            if (!f.Tags.Contains(tag)) return false;
        return true;
    }

    /// <summary>La fuente de la serie o, en una unificada, la de cualquiera de las series que la alimentan.</summary>
    private static bool SourceMatches(SeriesCard c, string sourceId) =>
        string.Equals(c.SourceId, sourceId, StringComparison.Ordinal) || (c.FeederSources?.Contains(sourceId) ?? false);

    /// <summary>
    /// Órdenes nuevos (valoración, última lectura y puntuación de AniList); las series sin el dato van al final, por
    /// título. Devuelve null si la clave no es de las nuevas (la ordena la página como antes).
    /// </summary>
    public static IOrderedEnumerable<T>? Sort<T>(IEnumerable<T> items, string? key, Func<T, SeriesCard> card) => key switch
    {
        "valoracion" => items.OrderBy(x => card(x).Facets.Rating is null).ThenByDescending(x => card(x).Facets.Rating ?? 0)
            .ThenBy(x => card(x).Title, StringComparer.CurrentCultureIgnoreCase),
        "lectura" => items.OrderBy(x => card(x).LastReadAt is null).ThenByDescending(x => card(x).LastReadAt ?? DateTime.MinValue)
            .ThenBy(x => card(x).Title, StringComparer.CurrentCultureIgnoreCase),
        "anilist" => items.OrderBy(x => card(x).Facets.MetaScore is null).ThenByDescending(x => card(x).Facets.MetaScore ?? 0)
            .ThenBy(x => card(x).Title, StringComparer.CurrentCultureIgnoreCase),
        _ => null,
    };
}
