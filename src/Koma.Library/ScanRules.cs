using Koma.Core.Imaging;

namespace Koma.Library;

/// <summary>Qué se busca en una biblioteca: vídeos sueltos o capítulos de manga (CBZ y carpetas de páginas).</summary>
public enum LibraryKind
{
    Video,
    Manga,
}

/// <summary>
/// Reglas del recorrido de una biblioteca. Extensiones y patrones ignorados y
/// lo que cuenta como capítulo (CBZ, carpetas con páginas, ni ocultas ni «Exportados»).
/// </summary>
/// <param name="Extensions">Extensiones de los archivos que cuentan, sin punto y en minúsculas.</param>
/// <param name="IgnorePatterns">Textos que, si aparecen en el nombre del archivo (sin extensión), hacen que se ignore.</param>
/// <param name="Recursive">Buscar en subcarpetas.</param>
/// <param name="ChapterFolders">Una carpeta con páginas (o con su chapter.json) cuenta como un capítulo.</param>
/// <param name="SkipHidden">No entrar en carpetas ni archivos ocultos, ni en los que empiezan por punto («.trabajo»).</param>
/// <param name="IgnoredFolders">Nombres de carpeta en los que no se entra (sin distinguir mayúsculas).</param>
public sealed record ScanRules(
    LibraryKind Kind,
    IReadOnlyList<string> Extensions,
    IReadOnlyList<string> IgnorePatterns,
    bool Recursive = true,
    bool ChapterFolders = false,
    bool SkipHidden = false,
    IReadOnlyList<string>? IgnoredFolders = null)
{
    /// <summary>El manifiesto de cada capítulo descargado (en carpetas y dentro del CBZ).</summary>
    public const string ManifestFileName = "chapter.json";

    /// <summary>Los vídeos habituales, sin muestras ni avances.</summary>
    public static ScanRules Video { get; } = new(LibraryKind.Video, ["mkv", "mp4", "avi", "mov", "wmv", "m4v", "ts"], ["sample", "trailer"]);

    /// <summary>
    /// CBZ y carpetas de capítulo, y también los demás cómics que se copian a mano (CBR/RAR, CB7/7z, CBT/TAR, ZIP y PDF);
    /// ni ocultas ni la carpeta de exportados.
    /// </summary>
    public static ScanRules Manga { get; } = new(LibraryKind.Manga, ["cbz", "cbr", "rar", "cb7", "7z", "cbt", "tar", "zip", "pdf"], [],
        ChapterFolders: true, SkipHidden: true, IgnoredFolders: ["Exportados"]);

    /// <summary>Las imágenes que no son páginas: la portada de la serie no convierte su carpeta en un capítulo.</summary>
    private static readonly HashSet<string> NotPages = new(StringComparer.OrdinalIgnoreCase) { "cover", "cover.original", "folder", "poster", "thumb" };

    public bool IsMediaFile(string fileName)
    {
        var ext = Path.GetExtension(fileName).TrimStart('.');
        return ext.Length > 0 && Extensions.Contains(ext, StringComparer.OrdinalIgnoreCase);
    }

    public bool IsIgnored(string fileName)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);
        return IgnorePatterns.Any(p => p.Length > 0 && name.Contains(p, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>¿Se entra en esta carpeta? (las ocultas y las ignoradas, no).</summary>
    public bool IsIgnoredFolder(string name) =>
        (SkipHidden && name.StartsWith('.')) || (IgnoredFolders?.Contains(name, StringComparer.OrdinalIgnoreCase) ?? false);

    /// <summary>¿Este archivo es una página de una carpeta de capítulo? (la portada de la serie no).</summary>
    public static bool IsPage(string fileName) =>
        ImageFormat.IsImageName(fileName) && !NotPages.Contains(Path.GetFileNameWithoutExtension(fileName));

    /// <summary>Normaliza una extensión escrita por el usuario («.MKV» → «mkv») o devuelve null si no es válida.</summary>
    public static string? NormalizeExtension(string? input)
    {
        var e = (input ?? "").Trim().TrimStart('.').ToLowerInvariant();
        return e.Length is >= 2 and <= 5 && e.All(char.IsAsciiLetterOrDigit) ? e : null;
    }
}
