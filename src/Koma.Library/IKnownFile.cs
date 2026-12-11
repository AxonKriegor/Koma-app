namespace Koma.Library;

public enum KnownFileStatus
{
    Present,
    /// <summary>No estaba en su ruta en el último escaneo; su asociación y su historial se conservan.</summary>
    Missing,
    /// <summary>El usuario lo descartó: no se marca como desaparecido ni se vuelve a emparejar.</summary>
    Ignored,
}

/// <summary>
/// Lo que el módulo tiene registrado de un archivo o capítulo (una fila de <c>MediaFiles</c> en series.db o de
/// <c>LocalChapters</c> en manga.db). El planificador solo lee estas propiedades; el módulo aplica el resultado.
/// </summary>
public interface IKnownFile
{
    /// <summary>El <see cref="LibraryRoot.Id"/> de su carpeta raíz.</summary>
    string RootId { get; }

    /// <summary>Relativa a la raíz; da igual «\» o «/» y las mayúsculas.</summary>
    string RelativePath { get; }

    long Size { get; }
    DateTime ModifiedUtc { get; }

    /// <summary>La de <see cref="FileFingerprint"/>, o null si no se calculó (sin ella no se reconoce un movimiento).</summary>
    string? Fingerprint { get; }

    KnownFileStatus Status { get; }

    /// <summary>
    /// Sin asociar o pendiente de revisión: se vuelve a emparejar en cada escaneo (puede haber series nuevas en el catálogo).
    /// </summary>
    bool NeedsMatch => false;
}
