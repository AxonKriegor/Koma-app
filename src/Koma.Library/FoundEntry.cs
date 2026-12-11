namespace Koma.Library;

public enum EntryKind
{
    /// <summary>Un archivo (vídeo, CBZ).</summary>
    File,
    /// <summary>Una carpeta de capítulo con sus páginas.</summary>
    ChapterFolder,
}

/// <summary>Algo de la biblioteca encontrado en disco.</summary>
/// <param name="RelativePath">Relativa a la raíz, con «\» (lo que da <see cref="Path.GetRelativePath(string, string)"/>).</param>
/// <param name="Size">Bytes del archivo; en una carpeta de capítulo, la suma de sus páginas.</param>
/// <param name="ModifiedUtc">En una carpeta de capítulo, la fecha más reciente entre la carpeta y sus páginas.</param>
/// <param name="PageCount">Páginas de una carpeta de capítulo (0 en archivos).</param>
/// <param name="Fingerprint">Huella ya conocida sin leer nada más (la de las carpetas sale del listado); si no, null.</param>
public sealed record FoundEntry(
    string RootId, string RelativePath, string FullPath, EntryKind Kind, long Size, DateTime ModifiedUtc, int PageCount = 0, string? Fingerprint = null);

/// <summary>Resultado del recorrido de varias raíces.</summary>
/// <param name="Examined">Archivos vistos (cuenten o no).</param>
/// <param name="Ignored">Archivos con extensión válida descartados por un patrón.</param>
/// <param name="SkippedLinks">Uniones y enlaces simbólicos que no se siguieron (el recorrido no sale de la raíz).</param>
public sealed record EnumerationResult(IReadOnlyList<FoundEntry> Entries, IReadOnlyList<RootStatus> Roots, int Examined, int Ignored, int SkippedLinks);

public enum ScanStage
{
    Enumerating,
    Fingerprinting,
    Comparing,
    Matching,
    Completed,
}

/// <summary>Avance del escaneo (alimenta la vista y las notificaciones IPC).</summary>
/// <param name="Event">Un hecho que conviene mostrar en el registro («No disponible: …», «Movido: …»), o null.</param>
public sealed record ScanProgress(ScanStage Stage, int Examined, int Found, string? Path, string? Event = null);
