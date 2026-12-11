using System.Globalization;
using Koma.Contracts.Series;
using Koma.Library;

namespace Koma.Series.Domain;

// Biblioteca local: carpetas autorizadas, archivos detectados y su asociación con episodios.

public class MediaFolder
{
    public int Id { get; set; }

    /// <summary>Ruta absoluta canónica, sin barra final.</summary>
    public required string CanonicalPath { get; set; }

    public string Label { get; set; } = "";
    public bool IsEnabled { get; set; } = true;
    public DateTime? LastScanAt { get; set; }
    public List<MediaFile> Files { get; set; } = [];

    /// <summary>La raíz para <see cref="FolderEnumerator"/>: el id de la carpeta es el <see cref="LibraryRoot.Id"/>.</summary>
    public LibraryRoot ToRoot() => new(Id.ToString(CultureInfo.InvariantCulture), CanonicalPath);
}

/// <summary>
/// Un archivo de vídeo registrado. Es lo que <see cref="ScanPlanner"/> compara con el disco (<see cref="IKnownFile"/>,
/// implementado de forma explícita para que EF no lo mapee).
/// </summary>
public class MediaFile : IKnownFile
{
    public int Id { get; set; }
    public int FolderId { get; set; }
    public MediaFolder Folder { get; set; } = null!;

    /// <summary>Ruta relativa a la carpeta autorizada.</summary>
    public required string RelativePath { get; set; }

    public string Extension { get; set; } = "";
    public long SizeBytes { get; set; }
    public DateTime ModifiedAt { get; set; }

    /// <summary>Huella SHA-256 de los primeros y últimos 64 KB, para detectar movidos y duplicados.</summary>
    public string? PartialHash { get; set; }

    public FileStatus Status { get; set; }
    public ReviewState ReviewState { get; set; }
    public int? SuggestedEpisodeId { get; set; }
    public Episode? SuggestedEpisode { get; set; }
    public DateTime FirstSeenAt { get; set; }
    public DateTime LastSeenAt { get; set; }
    public EpisodeFile? Association { get; set; }

    // ---------- IKnownFile ----------

    string IKnownFile.RootId => FolderId.ToString(CultureInfo.InvariantCulture);
    string IKnownFile.RelativePath => RelativePath;
    long IKnownFile.Size => SizeBytes;
    DateTime IKnownFile.ModifiedUtc => ModifiedAt;
    string? IKnownFile.Fingerprint => PartialHash;

    KnownFileStatus IKnownFile.Status => Status switch
    {
        FileStatus.Missing => KnownFileStatus.Missing,
        FileStatus.Ignored => KnownFileStatus.Ignored,
        _ => KnownFileStatus.Present,
    };

    /// <summary>Sin asociar y pendiente de revisión: se vuelve a emparejar (puede haber series nuevas en el catálogo).</summary>
    bool IKnownFile.NeedsMatch => Association is null && ReviewState != ReviewState.None;
}

public class EpisodeFile
{
    public int Id { get; set; }
    public int EpisodeId { get; set; }
    public Episode Episode { get; set; } = null!;
    public int MediaFileId { get; set; }
    public MediaFile MediaFile { get; set; } = null!;

    /// <summary>Archivo que se usa para reproducir. Los demás asociados al mismo episodio son duplicados.</summary>
    public bool IsPrimary { get; set; }

    public MatchMethod Method { get; set; }

    /// <summary>Confianza de la asociación automática, entre 0 y 1.</summary>
    public double Confidence { get; set; }

    public DateTime CreatedAt { get; set; }
}

public class ScanRun
{
    public int Id { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public ScanOutcome Outcome { get; set; }
    public int FilesExamined { get; set; }
    public int FilesAdded { get; set; }
    public int FilesMoved { get; set; }
    public int FilesMissing { get; set; }
    public int FilesNeedingReview { get; set; }
}

public enum MatchMethod
{
    Auto = 0,
    Manual = 1,
}
