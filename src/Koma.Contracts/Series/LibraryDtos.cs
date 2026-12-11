namespace Koma.Contracts.Series;

// Biblioteca de video: carpetas, archivos, escaneo y propuestas.

/// <param name="IsConfigured">
/// Sale de Ajustes › Rutas (<c>paths.video</c> y sus carpetas adicionales, D-11): se cambia allí, no desde la biblioteca.
/// Las que no lo son se importaron o se añadieron a mano.
/// </param>
public sealed record FolderInfo(int Id, string Path, string Label, bool IsEnabled, bool IsAccessible, DateTime? LastScanAt, int FileCount, long TotalBytes,
    bool IsConfigured = false);

/// <summary>Episodio al que está asociado (o se sugiere asociar) un archivo.</summary>
public sealed record EpisodeRef(int EpisodeId, int SeriesId, string SeriesTitle, int Season, int Number, string Title);

public sealed record MediaFileRow(
    int Id,
    int FolderId,
    string FolderPath,
    string RelativePath,
    string FullPath,
    string Extension,
    long SizeBytes,
    DateTime ModifiedAt,
    FileStatus Status,
    ReviewState ReviewState,
    EpisodeRef? Episode,
    bool IsPrimary,
    EpisodeRef? Suggested,
    string? Quality)
{
    public string FileName => System.IO.Path.GetFileName(RelativePath);
    public bool IsDuplicate => Episode is not null && !IsPrimary;
}

public sealed record MissingEpisodeRow(int SeriesId, string SeriesTitle, PersonalStatus SeriesStatus, int EpisodeId, int Season, int Number,
    string Title, DateOnly? AirDate, bool Watched, bool FileMissingOnDisk);

public sealed record FileSuggestion(EpisodeRef Episode, double Confidence, string Reason);

public sealed record ProposalSeason(int Season, int EpisodeCount, int FileCount);

/// <summary>Serie propuesta a partir de archivos sin asociar agrupados por carpeta o nombre.</summary>
public sealed record FolderProposal(
    string Key,
    string SuggestedTitle,
    int? Year,
    int? ExistingSeriesId,
    string? ExistingTitle,
    IReadOnlyList<ProposalSeason> Seasons,
    IReadOnlyList<int> FileIds,
    string SampleFile)
{
    public int EpisodeCount => Seasons.Sum(s => s.EpisodeCount);
}

public sealed record ProposalResult(int SeriesId, bool Created, int EpisodesAdded, int FilesAssociated);

// ---------- Escaneo ----------

/// <summary>Preferencias del escáner (se guardan en series.db › Settings["scan"]).</summary>
/// <param name="Extensions">Extensiones de vídeo sin punto, en minúsculas.</param>
/// <param name="IgnorePatterns">Textos que, si aparecen en el nombre del archivo, hacen que se ignore.</param>
/// <param name="Recursive">Buscar en subcarpetas.</param>
/// <param name="DetectMoved">Calcular huellas para reconocer archivos movidos o renombrados.</param>
public sealed record ScanSettings(IReadOnlyList<string> Extensions, IReadOnlyList<string> IgnorePatterns, bool Recursive, bool DetectMoved)
{
    public static ScanSettings Default { get; } = new(["mkv", "mp4", "avi", "mov", "wmv", "m4v", "ts"], ["sample", "trailer"], true, true);
}

/// <param name="FolderIds">Solo esas carpetas; null = todas las habilitadas.</param>
public sealed record ScanRequest(IReadOnlyList<int>? FolderIds = null);

public sealed record ScanFolderResult(int FolderId, string Path, bool Accessible);

public sealed record ScanSummary(
    ScanOutcome Outcome,
    int Examined,
    int Videos,
    int Added,
    int AutoAssociated,
    int NeedsReview,
    int Unmatched,
    int Moved,
    int Updated,
    int Missing,
    int Restored,
    int Ignored,
    int Duplicates,
    IReadOnlyList<ScanFolderResult> Folders,
    TimeSpan Duration);

/// <summary>Un escaneo registrado (tabla ScanRuns), para «Último escaneo».</summary>
public sealed record ScanRunInfo(int Id, DateTime StartedAt, DateTime? FinishedAt, ScanOutcome Outcome, int FilesExamined, int FilesAdded,
    int FilesMoved, int FilesMissing, int FilesNeedingReview);
