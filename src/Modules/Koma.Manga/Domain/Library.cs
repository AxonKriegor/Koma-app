namespace Koma.Manga.Domain;

/// <summary>Una serie de Mis series (o de Listas): ficha guardada para trabajar sin conexión.</summary>
public class Series
{
    public int Id { get; set; }
    /// <summary>Fuente (zonatmo, mangadex, manhwaweb…) o sitio Madara («madara:3»).</summary>
    public required string SourceId { get; set; }
    /// <summary>Identificador de la serie dentro de la fuente (id de ZonaTMO, UUID de MangaDex…).</summary>
    public required string SourceKey { get; set; }
    public required string Url { get; set; }
    public required string Title { get; set; }
    public string TitleNormalized { get; set; } = "";
    /// <summary>Títulos alternativos separados por saltos de línea.</summary>
    public string? AltTitles { get; set; }
    public MangaType Type { get; set; }
    public string? Demography { get; set; }
    public PublicationStatus PublicationStatus { get; set; }
    public string? Authors { get; set; }
    public string? Artists { get; set; }
    public string? Synopsis { get; set; }
    public string? CoverUrl { get; set; }
    /// <summary>Archivo de portada dentro de la carpeta de la serie (cover.webp, cover.jpg…).</summary>
    public string? CoverFile { get; set; }
    public bool IsAdult { get; set; }
    /// <summary>Nombre de la carpeta de la serie (relativo a la raíz donde esté).</summary>
    public string? FolderName { get; set; }
    /// <summary>Downloads: está en Mis series. Ready: la serie entera está en Listas.</summary>
    public LibraryRoot Root { get; set; }
    public string? PreferredGroup { get; set; }
    public string? ReaderMode { get; set; }
    public string? ReaderDirection { get; set; }
    public DateTime AddedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    /// <summary>Última vez que se leyó la ficha en la fuente.</summary>
    public DateTime? CheckedAt { get; set; }
    /// <summary>Origen de la importación (p. ej. «v1:series:42»), para repetirla sin duplicar.</summary>
    public string? ImportedFrom { get; set; }

    /// <summary>
    /// Unificación: esta serie alimenta a otra (la «base»), que reúne en su carpeta los capítulos de varias fuentes o de
    /// series con otro nombre. Sus capítulos en disco pertenecen a la base y no aparece sola en Mis series.
    /// </summary>
    public int? UnifiedIntoId { get; set; }
    /// <summary>Prioridad dentro de la unificación (1, 2…; la base va siempre primero): quién aporta cada capítulo.</summary>
    public int UnifyOrder { get; set; }
    /// <summary>Solo la base: al terminar cada descarga de la unificación, los capítulos nuevos pasan solos a Listas.</summary>
    public bool AutoReady { get; set; }
    /// <summary>
    /// Portada elegida por el usuario («custom:» + ruta del JPEG en la carpeta de datos). Sustituye a la de la fuente en toda
    /// la app; la de la fuente (<see cref="CoverUrl"/>) se sigue actualizando y vuelve al quitarla.
    /// </summary>
    public string? CustomCover { get; set; }

    // ---------- Datos personales del usuario ----------
    /// <summary>Valoración propia de 1 a 10 (null: sin valorar).</summary>
    public int? Rating { get; set; }
    /// <summary>Nota o reseña propia.</summary>
    public string? UserNote { get; set; }
    public ReadStatus ReadStatus { get; set; }
    /// <summary>Reglas de descarga de la serie en JSON (scan, desde qué capítulo, descargar lo nuevo solo…).</summary>
    public string? Rules { get; set; }

    // ---------- Metadatos externos (AniList / MangaDex), solo informativos ----------
    public int? AniListId { get; set; }
    /// <summary>Puntuación media de AniList (0–100).</summary>
    public int? MetaScore { get; set; }
    public int? MetaYearStart { get; set; }
    public int? MetaYearEnd { get; set; }
    /// <summary>Portada en alta calidad de los metadatos.</summary>
    public string? MetaCoverUrl { get; set; }
    /// <summary>Sinopsis de los metadatos (en español si la hay).</summary>
    public string? MetaSynopsis { get; set; }
    /// <summary>Tomos oficiales en JSON: tomo → números de capítulo («{"1":["1","2"…]}»).</summary>
    public string? VolumeMap { get; set; }
    public DateTime? MetaUpdatedAt { get; set; }

    // ---------- Tomos propios (los arma el usuario; mandan sobre los de la obra) ----------
    /// <summary>Tomos armados a mano en JSON (ver <c>VolumePlanStore</c>); null = sin tomos propios.</summary>
    public string? UserVolumes { get; set; }
    /// <summary>Tomos de tamaño fijo: capítulos por tomo (null = no). Los armados a mano mandan sobre esto.</summary>
    public int? ChaptersPerVolume { get; set; }

    public List<SeriesTag> Tags { get; set; } = [];

    public List<Chapter> Chapters { get; set; } = [];
    public List<SeriesGenre> Genres { get; set; } = [];
}

/// <summary>Etiqueta o colección propia («Favoritas», «Para releer»…).</summary>
public class Tag
{
    public int Id { get; set; }
    public required string Name { get; set; }
    /// <summary>Color en «#RRGGBB» (null: el de acento).</summary>
    public string? Color { get; set; }
    public int Order { get; set; }
    public List<SeriesTag> Series { get; set; } = [];
}

public class SeriesTag
{
    public int SeriesId { get; set; }
    public Series? Series { get; set; }
    public int TagId { get; set; }
    public Tag? Tag { get; set; }
}

/// <summary>Marcador del lector: una página de un capítulo con una nota opcional.</summary>
public class Bookmark
{
    public int Id { get; set; }
    public int LocalChapterId { get; set; }
    public LocalChapter? LocalChapter { get; set; }
    public int Page { get; set; }
    public string? Note { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>Estante personalizado: un mueble con las series que el usuario elige, su material y su iluminación.</summary>
public class Bookcase
{
    public int Id { get; set; }
    public required string Name { get; set; }
    /// <summary>ebano, nogal, roble o blanco.</summary>
    public string Material { get; set; } = "ebano";
    /// <summary>Tira LED en cada balda.</summary>
    public bool Led { get; set; } = true;
    /// <summary>calida, fria o acento (el color de la app).</summary>
    public string LedColor { get; set; } = "calida";
    /// <summary>Capítulos por tomo: cada lomo del estante agrupa estos capítulos.</summary>
    public int ChaptersPerVolume { get; set; } = 10;
    public int Order { get; set; }
    public DateTime CreatedAt { get; set; }
    public List<BookcaseSeries> Items { get; set; } = [];
}

/// <summary>Una serie en un estante, en su posición.</summary>
public class BookcaseSeries
{
    public int BookcaseId { get; set; }
    public Bookcase? Bookcase { get; set; }
    public int SeriesId { get; set; }
    public Series? Series { get; set; }
    public int Order { get; set; }
}

public class Genre
{
    public int Id { get; set; }
    public required string Name { get; set; }
}

public class SeriesGenre
{
    public int SeriesId { get; set; }
    public Series? Series { get; set; }
    public int GenreId { get; set; }
    public Genre? Genre { get; set; }
}

/// <summary>Capítulo de la ficha (un número). Puede tener varias versiones, una por scan o grupo.</summary>
public class Chapter
{
    public int Id { get; set; }
    public int SeriesId { get; set; }
    public Series? Series { get; set; }
    /// <summary>Número tal como lo publica la fuente, normalizado («7», «109.5»).</summary>
    public required string Number { get; set; }
    /// <summary>Clave numérica de orden (<see cref="Library.ChapterNumber.SortKey"/>).</summary>
    public double SortKey { get; set; }
    public string? Title { get; set; }
    public List<ChapterVersion> Versions { get; set; } = [];
}

public class ChapterVersion
{
    public int Id { get; set; }
    public int ChapterId { get; set; }
    public Chapter? Chapter { get; set; }
    /// <summary>Id del capítulo en la fuente: uploadId de ZonaTMO, UUID de MangaDex, «{id}-{cap}_{ver}» de ManhwaWeb…</summary>
    public required string SourceChapterId { get; set; }
    public required string Url { get; set; }
    public string? GroupName { get; set; }
    public DateOnly? PublishedAt { get; set; }
    public int? PageCount { get; set; }
    /// <summary>Retirado en la fuente (p. ej. por licencia): no se puede descargar.</summary>
    public bool IsUnavailable { get; set; }
}

/// <summary>Capítulo que hay en el disco (índice de la biblioteca). El disco es la fuente de verdad.</summary>
public class LocalChapter
{
    public int Id { get; set; }
    public LibraryRoot Root { get; set; }
    /// <summary>Ruta relativa a la raíz, con «/» («Mi Manga/Capitulo 001.cbz»).</summary>
    public required string RelativePath { get; set; }
    public int? SeriesId { get; set; }
    public Series? Series { get; set; }
    public int? ChapterVersionId { get; set; }
    public ChapterVersion? ChapterVersion { get; set; }
    public string? SourceId { get; set; }
    public string? SourceChapterId { get; set; }
    public string? ChapterNumber { get; set; }

    /// <summary>Nombre del capítulo (de su chapter.json o puesto en «Editar páginas y nombre»).</summary>
    public string? Title { get; set; }
    public ChapterFormat Format { get; set; }
    public int PageCount { get; set; }
    public int ValidPages { get; set; }
    /// <summary>Páginas quitadas por el usuario, separadas por comas («1,24»).</summary>
    public string? ExcludedPages { get; set; }
    public long Bytes { get; set; }
    public LocalChapterState State { get; set; }
    public DateTime ModifiedAt { get; set; }
    public DateTime IndexedAt { get; set; }
}

/// <summary>Carpeta de manga indexada: si su fecha no cambia, no se vuelve a leer.</summary>
public class LibraryFolder
{
    public int Id { get; set; }
    public LibraryRoot Root { get; set; }
    public required string Name { get; set; }
    public DateTime ModifiedAt { get; set; }
    /// <summary>
    /// Koma (D-11): carpeta física donde está esta serie, si no es la principal de su raíz (una carpeta adicional de la
    /// biblioteca, como la de la versión anterior en otro disco). null = la principal. Si esa carpeta está sin conexión,
    /// sus capítulos se conservan en el índice.
    /// </summary>
    public string? Location { get; set; }
}

public class ReadingPosition
{
    public int LocalChapterId { get; set; }
    public LocalChapter? LocalChapter { get; set; }
    public int Page { get; set; }
    public int Pages { get; set; }
    public bool Finished { get; set; }
    public DateTime UpdatedAt { get; set; }
    /// <summary>
    /// Última vez que se abrió en el lector (null: solo se marcó a mano). El capítulo con la fecha más reciente es el
    /// «último leído» de la serie.
    /// </summary>
    public DateTime? ViewedAt { get; set; }
}