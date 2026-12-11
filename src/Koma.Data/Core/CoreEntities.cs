namespace Koma.Data.Core;

/// <summary>Módulos que guardan identificadores locales (valores de <c>Module</c>).</summary>
public static class KomaModules
{
    public const string Manga = "manga";
    public const string Series = "series";
}

/// <summary>Proveedores de identificadores externos (valores de <c>Provider</c>).</summary>
public static class ExternalProviders
{
    public const string AniList = "anilist";
    public const string MyAnimeList = "mal";
    public const string Tmdb = "tmdb";
    public const string MangaDex = "mangadex";
    public const string MangaUpdates = "mangaupdates";
}

/// <summary>A qué apunta un marcador o un reciente.</summary>
public enum ReadingTargetKind
{
    /// <summary>Un archivo externo abierto con el lector (CBZ, PDF, EPUB… fuera de la biblioteca).</summary>
    File,
    /// <summary>Un capítulo de la biblioteca de un módulo (<c>Module</c> + <c>ChapterId</c>).</summary>
    Chapter,
}

/// <summary>A qué se aplican unas preferencias del lector.</summary>
public enum ReaderPreferenceScope
{
    File,
    Series,
}

/// <summary>De dónde sale un tramo de adaptación. Se guarda como «manual» o «importado».</summary>
public enum AdaptationOrigin
{
    Manual,
    Imported,
}

/// <summary>
/// Preferencias del lector para una serie o un archivo concreto; lo que queda en null usa las generales
/// (<c>Settings["reader"]</c>).
/// </summary>
public sealed class ReaderPreference
{
    public long Id { get; set; }
    public ReaderPreferenceScope Scope { get; set; }
    /// <summary>Con <see cref="ReaderPreferenceScope.Series"/>: módulo de la serie (<see cref="KomaModules"/>).</summary>
    public string? Module { get; set; }
    public long? SeriesId { get; set; }
    /// <summary>Con <see cref="ReaderPreferenceScope.File"/>: ruta completa del archivo (sin distinguir mayúsculas).</summary>
    public string? FilePath { get; set; }
    /// <summary>auto | scroll | page | book | webtoon.</summary>
    public string? Mode { get; set; }
    /// <summary>rtl | ltr.</summary>
    public string? Direction { get; set; }
    /// <summary>height | width | original.</summary>
    public string? Fit { get; set; }
    /// <summary>El resto de opciones (filtros, recorte, columna…) como JSON.</summary>
    public string? Extra { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>Una página marcada de un archivo externo o de un capítulo de la biblioteca.</summary>
public sealed class Bookmark
{
    public const int MaxNote = 1000;

    public long Id { get; set; }
    public ReadingTargetKind Kind { get; set; }
    public string? Module { get; set; }
    public long? SeriesId { get; set; }
    public long? ChapterId { get; set; }
    public string? FilePath { get; set; }
    /// <summary>Página marcada, desde 1 (la que se ve en «Página 5»).</summary>
    public int Page { get; set; }
    public string? Note { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>Lo último que se abrió en el lector (archivo externo o capítulo), con la página en la que se dejó.</summary>
public sealed class RecentItem
{
    public long Id { get; set; }
    public ReadingTargetKind Kind { get; set; }
    public string? Module { get; set; }
    public long? SeriesId { get; set; }
    public long? ChapterId { get; set; }
    public string? FilePath { get; set; }
    /// <summary>Lo que se muestra en la lista («Serie · Capítulo 12» o el nombre del archivo).</summary>
    public string Title { get; set; } = "";
    public int? Page { get; set; }
    public int? PageCount { get; set; }
    public DateTime OpenedAt { get; set; }
}

/// <summary>
/// Identificador de una serie local en un servicio externo: <c>("manga", 812, "anilist", "30013")</c>. Si una serie de
/// manga y una de anime comparten el ID de AniList, la interfaz las muestra juntas. Tabla <c>ExternalIds</c>; el valor va
/// en la columna <c>ExternalId</c>.
/// </summary>
public sealed class ExternalIdLink
{
    public long Id { get; set; }
    public required string Module { get; set; }
    public long LocalId { get; set; }
    public required string Provider { get; set; }
    /// <summary>El identificador en el proveedor (columna <c>ExternalId</c>).</summary>
    public required string Value { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// Tramo de capítulos del manga que adapta una temporada o película del anime (D-10). Lo carga el usuario o se importa.
/// </summary>
public sealed class AdaptationRange
{
    public long Id { get; set; }
    /// <summary>ID de AniList del anime (la obra animada a la que pertenece la entrada).</summary>
    public required string AnimeExternalId { get; set; }
    /// <summary>La temporada o película («Temporada 2», «Película: Mugen Train»…).</summary>
    public required string Entry { get; set; }
    public double FromChapter { get; set; }
    /// <summary>Último capítulo adaptado; null si aún está en emisión.</summary>
    public double? ToChapter { get; set; }
    public AdaptationOrigin Origin { get; set; }
    public DateTime UpdatedAt { get; set; }
}
