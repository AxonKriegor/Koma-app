namespace Koma.Library;

/// <summary>
/// Una carpeta raíz de la biblioteca (Ajustes › Rutas admite varias por categoría). <paramref name="Id"/> es la clave
/// con la que el módulo la guarda en su base (el id de <c>MediaFolders</c> en Series; «downloads», «ready» o el id de la
/// carpeta adicional en Manga): los archivos se registran por raíz y ruta relativa, así una raíz se puede mover de disco.
/// </summary>
public sealed record LibraryRoot(string Id, string Path);

public enum RootState
{
    /// <summary>Se recorrió (entera o la parte pedida).</summary>
    Available,
    /// <summary>No existe o dejó de responder (disco desconectado): su índice se conserva tal cual.</summary>
    Offline,
    /// <summary>Está dentro de otra raíz de la misma lista: no se recorre dos veces.</summary>
    Overlapping,
}

/// <summary>Cómo quedó una raíz tras el recorrido.</summary>
/// <param name="Scope">Las carpetas (relativas) que se recorrieron, o null si se recorrió entera.</param>
/// <param name="Unreadable">
/// Subcarpetas (relativas) que no se pudieron leer (permisos, en uso): lo registrado debajo no se da por desaparecido.
/// </param>
public sealed record RootStatus(LibraryRoot Root, RootState State, IReadOnlyList<string>? Scope, IReadOnlyList<string> Unreadable)
{
    public bool Accessible => State == RootState.Available;
}
