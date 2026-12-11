using Koma.Core.Naming;

namespace Koma.Library;

/// <summary>Preferencias del planificador.</summary>
/// <param name="DetectMoved">Calcular huellas para reconocer archivos movidos o renombrados.</param>
/// <param name="AutoAssociateThreshold">Confianza mínima para asociar sin revisión (0,85 por defecto).</param>
/// <param name="ModifiedToleranceSeconds">Diferencia de fecha que no cuenta como cambio (FAT y copias redondean a 2 s).</param>
public sealed record ScanPlanOptions(bool DetectMoved = true, double AutoAssociateThreshold = SeriesMatcher.AutoAssociateThreshold, double ModifiedToleranceSeconds = 2)
{
    public static ScanPlanOptions Default { get; } = new();
}

/// <summary>Algo que no estaba registrado.</summary>
public sealed record NewEntry(FoundEntry Entry, string? Fingerprint);

/// <summary>Algo registrado que sigue (o vuelve a estar) en su ruta.</summary>
/// <param name="Fingerprint">La huella nueva si cambió el contenido; si no, la que ya tenía.</param>
/// <param name="ContentChanged">Cambió el tamaño o la fecha: hay que guardar tamaño, fecha y huella.</param>
/// <param name="WasMissing">Estaba como desaparecido: vuelve a estar presente.</param>
public sealed record KnownChange<T>(T Known, FoundEntry Entry, string? Fingerprint, bool ContentChanged, bool WasMissing) where T : class;

public enum MoveKind
{
    /// <summary>Misma raíz y misma carpeta, otro nombre.</summary>
    Renamed,
    /// <summary>Otra carpeta u otra raíz.</summary>
    Moved,
}

/// <summary>Mismo contenido (tamaño y huella) en otra ruta: se conserva la fila (asociación, historial), con la ruta nueva.</summary>
public sealed record MovedEntry<T>(T Known, FoundEntry Entry, MoveKind Kind, bool WasMissing) where T : class;

public sealed record FileLocation(string RootId, string RelativePath);

/// <summary>Archivos presentes con el mismo contenido en rutas distintas.</summary>
public sealed record DuplicateGroup(string Fingerprint, long Size, IReadOnlyList<FileLocation> Files);

/// <summary>
/// El diff del escaneo: qué hay que añadir, actualizar, mover o marcar como desaparecido. No toca la base: el módulo lo
/// aplica en una sola transacción (si se cancela antes, no se aplica nada).
/// </summary>
public sealed class ScanPlan<T> where T : class
{
    public required IReadOnlyList<RootStatus> Roots { get; init; }
    public required IReadOnlyList<NewEntry> Added { get; init; }

    /// <summary>Presentes y en su ruta, con tamaño o fecha distintos.</summary>
    public required IReadOnlyList<KnownChange<T>> Updated { get; init; }

    /// <summary>Estaban como desaparecidos y vuelven a estar en su ruta.</summary>
    public required IReadOnlyList<KnownChange<T>> Restored { get; init; }

    public required IReadOnlyList<MovedEntry<T>> Moved { get; init; }

    /// <summary>Ya no están en su ruta (en raíces accesibles y dentro de lo recorrido): pasan a desaparecidos.</summary>
    public required IReadOnlyList<T> Missing { get; init; }

    public required IReadOnlyList<DuplicateGroup> Duplicates { get; init; }

    /// <summary>
    /// Emparejamientos de los nuevos y de los pendientes, en el orden en que conviene asociarlos: primero los que no
    /// parecen copias y, entre ellos, los más grandes (así el principal es el original).
    /// </summary>
    public required IReadOnlyList<MatchDecision<T>> Matches { get; init; }

    /// <summary>Registrados que siguen igual.</summary>
    public int Unchanged { get; init; }

    /// <summary>Registrados en raíces sin conexión (u omitidas): se conservan sin cambios.</summary>
    public int KeptOffline { get; init; }

    public int Examined { get; init; }
    public int Ignored { get; init; }
    public int Found { get; init; }

    public int AutoAssociated => Matches.Count(m => m.Kind == MatchKind.Auto);
    public int NeedsReview => Matches.Count(m => m.Kind == MatchKind.NeedsReview);
    public int Unmatched => Matches.Count(m => m.Kind == MatchKind.Unmatched);

    /// <summary>Hay algo que guardar.</summary>
    public bool HasChanges => Added.Count + Updated.Count + Restored.Count + Moved.Count + Missing.Count > 0 || Matches.Any(m => m.Known is not null && m.Kind != MatchKind.Unmatched);
}
