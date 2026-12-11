namespace Koma.Contracts.Manga;

// DTO de las herramientas: Salud, Fusionar fuentes de una serie, Revisar y editar páginas, Copias, metadatos.

// ===================== Salud =====================

public sealed record MangaHealthSeries(int Id, string Title, string SourceId, MangaRoot Root, int Chapters, int OnDisk, long Bytes, string? CoverPath, bool IsAdult);

/// <summary>Una serie con capítulos incompletos.</summary>
public sealed record MangaHealthIncomplete(MangaHealthSeries Series, int Incomplete);

/// <summary>Dos series que parecen la misma obra (para fusionar sus fuentes).</summary>
public sealed record MangaHealthDuplicate(MangaHealthSeries Keep, MangaHealthSeries Other, string Reason, string MatchedTitle, int SharedOnDisk);

/// <summary>Una copia de un capítulo repetido en disco (<see cref="Keep"/>: la que se recomienda conservar).</summary>
public sealed record MangaHealthCopy(int LocalChapterId, string RelativePath, MangaRoot Root, MangaLocalState State, long Bytes, DateTime ModifiedAt,
    string? Group, int Pages, bool Keep);

public sealed record MangaHealthRepeated(int SeriesId, string SeriesTitle, string Number, IReadOnlyList<MangaHealthCopy> Copies);

/// <summary>Una serie con una observación (sin portada, lista para Listas, sin actualizar, rara…).</summary>
public sealed record MangaHealthNote(MangaHealthSeries Series, string Detail, DateTime? At, int Count);

/// <summary>Informe de Salud de la biblioteca (solo lectura: las acciones van aparte).</summary>
public sealed record MangaHealthReport(IReadOnlyList<MangaHealthIncomplete> Incomplete, IReadOnlyList<MangaHealthDuplicate> Duplicates,
    IReadOnlyList<MangaHealthRepeated> Repeated, IReadOnlyList<MangaHealthNote> NoCover, IReadOnlyList<MangaHealthNote> ReadyCandidates,
    IReadOnlyList<MangaHealthNote> Stale, IReadOnlyList<MangaHealthNote> Odd, IReadOnlyList<MangaFolderStatus> Folders, TimeSpan Elapsed);

/// <summary>Resultado de mandar archivos a la papelera.</summary>
public sealed record MangaRecycleResult(int Recycled, IReadOnlyList<string> Problems);

// ===================== Fusionar fuentes de una serie =====================

public sealed record MangaMergeMember(int SeriesId, string Title, string SourceId, int Order, bool IsBase, int Chapters, string? CoverPath, int Provides);

public sealed record MangaMergeChapter(string Number, string? Title, MangaMergeChapterState State, int? ProviderId, string? ProviderSource, int Copies,
    IReadOnlyList<string> Sources, int? LocalChapterId);

/// <summary>Una serie con sus fuentes fusionadas: quién aporta cada capítulo.</summary>
public sealed record MangaMergeDetail(int BaseId, string Title, string? FolderName, bool AutoReady, IReadOnlyList<MangaMergeMember> Members,
    IReadOnlyList<MangaMergeChapter> Chapters);

/// <summary>Una serie que se podría fusionar con la base (por parecido del título).</summary>
/// <summary>La ficha de la fuente de la que salieron los archivos de una serie (<see cref="Chapters"/>: cuántos lo dicen).</summary>
public sealed record MangaSeriesOrigin(string SourceId, string SourceName, string Url, string? Title, int Chapters);

public sealed record MangaMergeCandidate(int SeriesId, string Title, string SourceId, int Chapters, double Score, string? MatchedTitle, MangaRoot Root,
    string? CoverPath, bool IsAdult, bool HasFeeders);

// ===================== Revisar y editar páginas =====================

/// <summary>Una página de un capítulo en la revisión (también las quitadas o las que faltan).</summary>
public sealed record MangaPageDto(int Index, string? File, long Bytes, bool Excluded, bool Deleted, bool Missing, string? Reason);

/// <summary>Las páginas de un capítulo en disco. Las imágenes no viajan: el lector o la vista las lee de <see cref="Path"/>.</summary>
public sealed record MangaChapterPages(int LocalChapterId, string Path, MangaRoot Root, string? Number, string Status, IReadOnlyList<MangaPageDto> Pages,
    string? Title, bool PagesEdited);

public sealed record MangaPagesUpdate(int Changed, int DeletedFiles, IReadOnlyList<int> ExcludedPages, string Status);

public sealed record MangaPagesBulkResult(int Chapters, int Pages, int DeletedFiles);

public sealed record MangaDuplicatePage(int LocalChapterId, string? Number, int Index, string File);

/// <summary>Páginas que se repiten en varios capítulos (créditos, avisos del scan).</summary>
public sealed record MangaDuplicateGroup(string Id, int Chapters, long Bytes, MangaDuplicatePage Sample, IReadOnlyList<MangaDuplicatePage> Pages);

public sealed record MangaDuplicatesResult(IReadOnlyList<MangaDuplicateGroup> Groups, int Chapters, int MinChapters);

/// <summary>Resultado de verificar un capítulo (las líneas son para mostrar tal cual).</summary>
public sealed record MangaVerifyResult(bool Ok, IReadOnlyList<string> Lines);

/// <summary>Resultado de editar un capítulo (número, título, completar).</summary>
/// <summary>Una imagen del equipo para una página (<see cref="Index"/> desde 1).</summary>
public sealed record MangaPageFile(int Index, string File);

/// <summary>Un capítulo agregado desde el equipo: su fila del índice, dónde quedó y cuántas páginas tiene.</summary>
public sealed record MangaChapterImport(int LocalChapterId, string RelativePath, int Pages);

public sealed record MangaChapterEditResult(int LocalChapterId, string RelativePath, string Status, int Pages, int Missing, bool BecameComplete, string? Warning);

// ===================== Copias de seguridad =====================

public sealed record MangaBackupDto(string Path, string FileName, DateTime CreatedAt, long SizeBytes, string Kind, string? SchemaVersion);

/// <summary>Cuándo se hacen las copias automáticas de manga.db y cuántas se conservan.</summary>
/// <param name="Frequency">«Never», «Daily» o «Weekly».</param>
public sealed record MangaBackupPolicy(string Frequency, int Keep, int KeepSafetyCopies, string? MirrorFolder, int MirrorKeep);

// ===================== Metadatos (AniList / MangaDex) =====================

/// <summary>Una obra de AniList candidata para una serie.</summary>
public sealed record MangaAniListCandidate(int Id, string Title, string? Format, string? Status, string? Country, int? YearStart, int? Score, string? CoverUrl,
    double Similarity);

/// <summary>Resultado de buscar o aplicar los metadatos de una serie.</summary>
public sealed record MangaMetadataOutcome(bool Found, string Message, int? AniListId, bool Volumes, string? SynopsisLanguage);

public sealed record MangaMetadataBatch(int Done, int Found, int NotFound, IReadOnlyList<string> Problems, bool Stopped);

/// <summary>Cachés que se pueden vaciar (se rehacen solas).</summary>
public sealed record MangaCacheInfo(long CoversBytes, int CoverFiles, long CatalogBytes, int LibraryChapters);
