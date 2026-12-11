using Koma.Core.Text;

namespace Koma.Core.Imaging;

/// <summary>
/// Orden de las páginas como las ven los lectores (y como las escribe Koma): primero las sueltas, luego cada carpeta
/// (capítulo) en orden natural y, dentro, sus imágenes en orden natural. La primera es la portada.
/// </summary>
/// <remarks>
/// Es la única copia de esta regla. Trabaja con nombres de entrada relativos («Cap 2/001.jpg»): para
/// archivos en disco, <see cref="OfFiles"/> los convierte a partir de la carpeta raíz.
/// </remarks>
public static class PageOrder
{
    /// <summary>Ordena cualquier cosa que tenga nombre de entrada (entradas de ZIP, páginas en memoria…).</summary>
    public static IOrderedEnumerable<T> Sort<T>(IEnumerable<T> items, Func<T, string> name) => items
        .OrderBy(i => FolderOf(name(i)).Length == 0 ? 0 : 1)
        .ThenBy(i => FolderOf(name(i)), NaturalComparer.Instance)
        .ThenBy(i => FileOf(name(i)), NaturalComparer.Instance);

    /// <summary>Los nombres de entrada en orden de páginas.</summary>
    public static List<string> Sort(IEnumerable<string> names) => Sort(names, n => n).ToList();

    /// <summary>Archivos de disco bajo <paramref name="root"/> (un tomo con una subcarpeta por capítulo) en orden de páginas.</summary>
    public static List<string> OfFiles(string root, IEnumerable<string> files) =>
        Sort(files, f => Path.GetRelativePath(root, f)).ToList();

    /// <summary>
    /// Carpeta (capítulo) de una entrada: «Cap 2/001.jpg» → «Cap 2»; «001.jpg» → «». Acepta «\» además de «/» (hay ZIP
    /// hechos con herramientas viejas de Windows que la usan) y devuelve siempre «/».
    /// </summary>
    public static string FolderOf(string name)
    {
        var i = name.LastIndexOfAny(['/', '\\']);
        return i >= 0 ? name[..i].Replace('\\', '/') : "";
    }

    private static string FileOf(string name) => name[(name.LastIndexOfAny(['/', '\\']) + 1)..];
}
