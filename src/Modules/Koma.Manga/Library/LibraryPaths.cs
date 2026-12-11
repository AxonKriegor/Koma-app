using System.Collections.Concurrent;
using Koma.Core.IO;
using Koma.Hosting.Paths;
using Koma.Manga.Domain;

namespace Koma.Manga.Library;

/// <summary>
/// Carpetas de contenido del módulo Manga (D-11). Ninguna es fija: salen de Ajustes › Rutas del shell
/// (<see cref="PathResolver"/>) y llegan al módulo por el contrato; el módulo guarda la última en manga.db para poder
/// arrancar solo (colas pendientes) antes de que el shell conecte.
/// </summary>
/// <param name="Manga">Biblioteca de manga principal (<c>paths.manga</c>): ahí van las series nuevas.</param>
/// <param name="Extra">Carpetas adicionales de la biblioteca (la de la versión anterior en otro disco…): se indexan sin moverlas.</param>
/// <param name="Ready">Listas (<c>paths.mangaReady</c>).</param>
/// <param name="Work">Descargas en curso (<c>paths.work</c>), con los .part.</param>
/// <param name="Exports">Exportaciones: CBZ limpios y EPUB (<c>paths.exports</c>).</param>
public sealed record MangaLibraryPaths(string Manga, IReadOnlyList<string> Extra, string Ready, string Work, string Exports)
{
    /// <summary>Settings de manga.db con la última configuración recibida.</summary>
    public const string SettingKey = "koma.paths";

    /// <summary>Las de Ajustes › Rutas (lo que eligió el usuario o el valor por defecto heredado de la raíz).</summary>
    public static MangaLibraryPaths From(PathResolver resolver) => new(
        resolver.Get(PathCategory.Manga),
        [.. resolver.GetAll(PathCategory.Manga).Skip(1)],
        resolver.Get(PathCategory.MangaReady),
        resolver.Get(PathCategory.Work),
        resolver.Get(PathCategory.Exports));

    /// <summary>Todas dentro de una raíz, con los nombres por defecto de D-11 (pruebas y primer arranque sin shell).</summary>
    public static MangaLibraryPaths Under(string root) => new(
        Path.Combine(root, "Manga"), [], Path.Combine(root, "Listas"), Path.Combine(root, "Descargas", ".trabajo"), Path.Combine(root, "Exportaciones"));

    /// <summary>Rutas completas, sin separador final y sin repetidas.</summary>
    public MangaLibraryPaths Normalized()
    {
        static string N(string p) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(Environment.ExpandEnvironmentVariables(p.Trim())));
        var main = N(Manga);
        var extra = (Extra ?? []).Where(e => !string.IsNullOrWhiteSpace(e)).Select(N)
            .Where(e => !string.Equals(e, main, StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new MangaLibraryPaths(main, extra, N(Ready), N(Work), N(Exports));
    }

    /// <summary>Errores (mensajes para el usuario). La validación completa (permisos, instalación, espacio) la hace el shell.</summary>
    public IReadOnlyList<string> Validate()
    {
        var e = new List<string>();
        foreach (var (name, path) in new[] { ("La biblioteca de manga", Manga), ("Listas", Ready), ("Descargas en curso", Work), ("Exportaciones", Exports) })
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) e.Add($"{name}: tiene que ser una ruta completa (p. ej. D:\\Mangas).");
        }
        foreach (var x in Extra ?? [])
        {
            if (string.IsNullOrWhiteSpace(x) || !Path.IsPathFullyQualified(x)) e.Add($"Carpeta adicional «{x}»: tiene que ser una ruta completa.");
        }
        if (e.Count > 0) return e;
        var n = Normalized();
        var libraries = new[] { n.Manga }.Concat(n.Extra).ToList();
        foreach (var lib in libraries)
        {
            if (Same(lib, n.Ready) || PathAuthorizer.IsInside(lib, n.Ready) || PathAuthorizer.IsInside(n.Ready, lib))
                e.Add("La carpeta de Listas tiene que estar fuera de la biblioteca de manga (y al revés).");
            if (Same(lib, n.Work) || PathAuthorizer.IsInside(n.Work, lib) || PathAuthorizer.IsInside(lib, n.Work))
                e.Add("La carpeta de descargas en curso tiene que estar fuera de la biblioteca de manga (y al revés).");
        }
        foreach (var a in libraries)
        {
            foreach (var b in libraries.Where(b => !ReferenceEquals(a, b)))
            {
                if (PathAuthorizer.IsInside(a, b)) e.Add($"La carpeta {b} está dentro de {a}: se indexaría dos veces.");
            }
        }
        if (Same(n.Ready, n.Work) || PathAuthorizer.IsInside(n.Ready, n.Work) || PathAuthorizer.IsInside(n.Work, n.Ready))
            e.Add("La carpeta de descargas en curso tiene que estar fuera de Listas.");
        if (PathAuthorizer.IsInside(n.Ready, n.Exports) || Same(n.Ready, n.Exports))
            e.Add("La carpeta de exportación no puede estar dentro de la de Listas.");
        return e.Distinct().ToList();
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Rutas vigentes de la biblioteca y dónde está cada serie. La raíz <see cref="LibraryRoot.Downloads"/> («Mis series») es
/// la unión de la carpeta principal y las adicionales: los capítulos se guardan en el índice relativos a su carpeta
/// física (<c>Serie/Capitulo 001.cbz</c>), y la carpeta de cada serie se recuerda en <c>LibraryFolders.Location</c>.
/// Una serie nueva va a la principal; una que ya existe en una adicional sigue bajando allí.
/// </summary>
public sealed class LibraryPaths
{
    private readonly ConcurrentDictionary<(LibraryRoot, string), string> _locations = new();
    private volatile MangaLibraryPaths _current;

    public LibraryPaths(MangaLibraryPaths initial) => _current = initial.Normalized();

    public MangaLibraryPaths Current => _current;

    /// <summary>Cambiaron las rutas (el motor y el vigilante se reajustan).</summary>
    public event Action<MangaLibraryPaths>? Changed;

    public void Set(MangaLibraryPaths value)
    {
        var normalized = value.Normalized();
        var old = _current;
        if (normalized.Manga == old.Manga && normalized.Ready == old.Ready && normalized.Work == old.Work && normalized.Exports == old.Exports
            && normalized.Extra.SequenceEqual(old.Extra)) return;
        _current = normalized;
        Changed?.Invoke(normalized);
    }

    /// <summary>Carpeta principal de una raíz (donde se crean las series nuevas).</summary>
    public string RootPath(LibraryRoot root) => root == LibraryRoot.Ready ? _current.Ready : _current.Manga;

    /// <summary>Carpetas físicas de una raíz: la principal primero y después las adicionales (solo «Mis series»).</summary>
    public IReadOnlyList<string> PhysicalRoots(LibraryRoot root) => root == LibraryRoot.Ready ? [_current.Ready] : [_current.Manga, .. _current.Extra];

    /// <summary>¿Es una de las carpetas configuradas de esa raíz? (las que se quitaron de Ajustes ya no cuentan).</summary>
    public bool IsConfigured(LibraryRoot root, string? location) =>
        location is null || PhysicalRoots(root).Contains(location, StringComparer.OrdinalIgnoreCase);

    /// <summary>Lo que dice el índice (al arrancar y en cada relectura): carpeta de serie → su carpeta física (null = principal).</summary>
    public void Remember(LibraryRoot root, string folderName, string? location)
    {
        if (location is null || string.Equals(location, RootPath(root), StringComparison.OrdinalIgnoreCase)) _locations.TryRemove((root, Key(folderName)), out _);
        else _locations[(root, Key(folderName))] = location;
    }

    public void Forget(LibraryRoot root, string folderName) => _locations.TryRemove((root, Key(folderName)), out _);

    /// <summary>Carpeta física donde está (o irá) la carpeta de una serie.</summary>
    public string SeriesRoot(LibraryRoot root, string? folderName)
    {
        if (string.IsNullOrEmpty(folderName)) return RootPath(root);
        if (_locations.TryGetValue((root, Key(folderName)), out var known) && IsConfigured(root, known)) return known;
        foreach (var physical in PhysicalRoots(root).Skip(1))
        {
            try
            {
                if (Directory.Exists(Path.Combine(physical, folderName))) return physical;
            }
            catch (Exception e) when (e is ArgumentException or IOException) { }
        }
        return RootPath(root);
    }

    /// <summary>Ruta completa de un capítulo del índice (relativa con «/», p. ej. «Mi Manga/Capitulo 001.cbz»).</summary>
    public string FullPath(LibraryRoot root, string relativePath)
    {
        var folder = relativePath.Split('/', 2)[0];
        return Path.Combine(SeriesRoot(root, folder), relativePath.Replace('/', '\\'));
    }

    /// <summary>
    /// La carpeta física que contiene esta ruta y su raíz, o null si no está en la biblioteca.
    /// </summary>
    public (LibraryRoot Root, string Physical)? Locate(string fullPath)
    {
        foreach (var root in new[] { LibraryRoot.Downloads, LibraryRoot.Ready })
        {
            foreach (var physical in PhysicalRoots(root))
            {
                if (PathAuthorizer.IsInside(physical, fullPath)) return (root, physical);
            }
        }
        return null;
    }

    /// <summary>¿Está <paramref name="path"/> dentro de <paramref name="root"/>? (ruta primero, raíz después).</summary>
    public static bool IsInside(string path, string root) => PathAuthorizer.IsInside(root, path);

    /// <summary>¿Responde la carpeta? (un disco externo desconectado no).</summary>
    public static bool IsOnline(string path)
    {
        try { return Directory.Exists(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    private static string Key(string folderName) => folderName.ToUpperInvariant();
}
