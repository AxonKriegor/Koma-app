using System.IO;
using Koma.Core.Imaging;
using Koma.Core.IO;
using Koma.Core.Text;
using Koma.Formats;

namespace Koma.App.Library;

/// <summary>Qué es una entrada de Mi Biblioteca.</summary>
public enum LibraryItemKind
{
    /// <summary>Una carpeta que contiene otras carpetas o cómics (tipo, serie, tomo…).</summary>
    Folder,
    /// <summary>Una carpeta con imágenes sueltas: un capítulo que se abre en el lector.</summary>
    Chapter,
    /// <summary>Un archivo de cómic (CBZ, CBR, CB7, ZIP, RAR, 7z, TAR o PDF).</summary>
    Comic,
}

/// <summary>Una carpeta raíz de Mi Biblioteca: la biblioteca principal, sus carpetas adicionales y Listas.</summary>
/// <param name="IsMain">La biblioteca principal: su contenido es la portada de Mi Biblioteca.</param>
/// <param name="IsReady">La carpeta Listas (los capítulos terminados).</param>
public sealed record LibraryRoot(string Name, string Path, bool IsMain = false, bool IsReady = false);

/// <summary>Una carpeta o un cómic, tal como está en el disco.</summary>
public sealed record LibraryItem(string Name, string Path, LibraryItemKind Kind, long Bytes, DateTime Modified)
{
    public bool IsFolder => Kind == LibraryItemKind.Folder;

    /// <summary>Se abre en el lector (un cómic o un capítulo de imágenes).</summary>
    public bool IsReadable => Kind != LibraryItemKind.Folder;
}

/// <summary>Resultado de copiar a la biblioteca.</summary>
/// <param name="Copied">Rutas finales (con « (2)» si el nombre ya existía).</param>
/// <param name="Skipped">Lo que no se copió y por qué.</param>
public sealed record LibraryCopyResult(IReadOnlyList<string> Copied, IReadOnlyList<string> Skipped);

/// <summary>
/// Mi Biblioteca sobre carpetas reales: lo que se ve en Koma es lo que hay en el Explorador de Windows. Lista una carpeta
/// (carpetas primero, en orden natural), crea carpetas, copia archivos y carpetas sin pisar nada (« (2)»), renombra y manda
/// a la papelera. Todo se limita a las raíces (<see cref="Roots"/>): nada fuera de ellas se lista ni se toca.
/// </summary>
public sealed class LibraryFolders(Func<IReadOnlyList<LibraryRoot>> roots)
{
    private static readonly HashSet<string> Hidden = new(StringComparer.OrdinalIgnoreCase) { "thumbs.db", "desktop.ini", ".ds_store" };

    public IReadOnlyList<LibraryRoot> Roots => roots();

    /// <summary>La biblioteca principal (donde se crean las carpetas de tipo: Mangas, Comics, Manhwa…).</summary>
    public LibraryRoot? Main => Roots.FirstOrDefault(r => r.IsMain) ?? Roots.FirstOrDefault();

    /// <summary>¿Es una raíz o está dentro de una?</summary>
    public bool IsAllowed(string path) => RootOf(path) is not null;

    /// <summary>La raíz que contiene <paramref name="path"/> (o que es esa ruta), o null.</summary>
    public LibraryRoot? RootOf(string path)
    {
        string full;
        try { full = Path.GetFullPath(path).TrimEnd('\\'); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        return Roots.FirstOrDefault(r => string.Equals(Path.GetFullPath(r.Path).TrimEnd('\\'), full, StringComparison.OrdinalIgnoreCase)
                                         || PathAuthorizer.IsInside(r.Path, full));
    }

    public bool IsRoot(string path) => Roots.Any(r => string.Equals(Path.GetFullPath(r.Path).TrimEnd('\\'), Path.GetFullPath(path).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));

    /// <summary>El contenido de una carpeta: carpetas y capítulos primero, después los cómics; los dos en orden natural.</summary>
    public IReadOnlyList<LibraryItem> List(string folder)
    {
        Require(folder);
        var dir = new DirectoryInfo(folder);
        if (!dir.Exists) return [];
        var folders = new List<LibraryItem>();
        var comics = new List<LibraryItem>();
        foreach (var info in dir.EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System }))
        {
            if (info.Name.StartsWith('.') || Hidden.Contains(info.Name)) continue;
            if (info is DirectoryInfo d)
                folders.Add(new LibraryItem(d.Name, d.FullName, HasImages(d.FullName) ? LibraryItemKind.Chapter : LibraryItemKind.Folder, 0, d.LastWriteTime));
            else if (info is FileInfo f && PageSource.Extensions.Contains(f.Extension))
                comics.Add(new LibraryItem(Path.GetFileNameWithoutExtension(f.Name), f.FullName, LibraryItemKind.Comic, f.Length, f.LastWriteTime));
        }
        return [.. folders.OrderBy(i => i.Name, NaturalComparer.Instance), .. comics.OrderBy(i => i.Name, NaturalComparer.Instance)];
    }

    /// <summary>Una carpeta que tiene imágenes directamente (y no cómics): es un capítulo.</summary>
    public static bool HasImages(string folder)
    {
        try
        {
            return Directory.EnumerateFiles(folder).Any(ImageFormat.IsImageName);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// El primer cómic o capítulo dentro de una carpeta (para su portada), bajando hasta <paramref name="depth"/> niveles
    /// en orden natural; null si no hay.
    /// </summary>
    public static string? FirstReadable(string folder, int depth = 3)
    {
        try
        {
            if (HasImages(folder)) return folder;
            var file = Directory.EnumerateFiles(folder).Where(f => PageSource.Extensions.Contains(Path.GetExtension(f)))
                .OrderBy(Path.GetFileName, NaturalComparer.Instance).FirstOrDefault();
            if (file is not null) return file;
            if (depth <= 0) return null;
            foreach (var sub in Directory.EnumerateDirectories(folder).Where(d => !Path.GetFileName(d).StartsWith('.')).OrderBy(Path.GetFileName, NaturalComparer.Instance))
            {
                if (FirstReadable(sub, depth - 1) is { } found) return found;
            }
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Crea una carpeta; si el nombre existe, « (2)». Devuelve su ruta.</summary>
    /// <exception cref="ArgumentException">Nombre vacío o con caracteres no válidos.</exception>
    public string CreateFolder(string parent, string name)
    {
        Require(parent);
        var clean = ValidName(name);
        var path = Unique(Path.Combine(parent, clean));
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>Renombra una carpeta o un cómic (el cómic conserva su extensión). Devuelve la ruta nueva.</summary>
    /// <exception cref="IOException">Ya hay algo con ese nombre.</exception>
    public string Rename(string path, string newName)
    {
        RequireItem(path);
        var clean = ValidName(newName);
        var isFile = File.Exists(path);
        if (isFile && !Path.HasExtension(clean)) clean += Path.GetExtension(path);
        var target = Path.Combine(Path.GetDirectoryName(path.TrimEnd('\\'))!, clean);
        if (string.Equals(target, path, StringComparison.Ordinal)) return path;
        var sameButCase = string.Equals(target, path, StringComparison.OrdinalIgnoreCase);
        if (!sameButCase && (File.Exists(target) || Directory.Exists(target)))
            throw new IOException($"Ya hay algo llamado «{clean}» en esta carpeta.");
        if (isFile) File.Move(path, target);
        else if (sameButCase)
        {
            // Solo cambia mayúsculas: Windows no deja moverla a sí misma, se pasa por un nombre intermedio.
            var temp = target + ".koma-" + Guid.NewGuid().ToString("N")[..6];
            Directory.Move(path, temp);
            Directory.Move(temp, target);
        }
        else Directory.Move(path, target);
        return target;
    }

    /// <summary>A la papelera de Windows (nunca se borra del todo). Las raíces no se pueden quitar.</summary>
    public void Recycle(string path)
    {
        RequireItem(path);
        Koma.Compressor.Pipeline.Recycler.SendToRecycleBin(path);
    }

    /// <summary>
    /// Copia archivos de cómic y carpetas a <paramref name="target"/> sin pisar nada (« (2)» si el nombre ya existe). Lo que
    /// no es un cómic ni una carpeta se salta; una carpeta no se copia dentro de sí misma.
    /// </summary>
    public async Task<LibraryCopyResult> CopyIntoAsync(IEnumerable<string> sources, string target, IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        Require(target);
        Directory.CreateDirectory(target);
        var copied = new List<string>();
        var skipped = new List<string>();
        foreach (var source in sources)
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(source.TrimEnd('\\'));
            if (Directory.Exists(source))
            {
                var full = Path.GetFullPath(source).TrimEnd('\\');
                var dest = Path.GetFullPath(target).TrimEnd('\\');
                if (string.Equals(full, dest, StringComparison.OrdinalIgnoreCase) || PathAuthorizer.IsInside(full, dest))
                {
                    skipped.Add($"{name}: no se puede copiar una carpeta dentro de sí misma.");
                    continue;
                }
                progress?.Report(name);
                var to = Unique(Path.Combine(target, name));
                await CopyFolderAsync(full, to, ct);
                copied.Add(to);
            }
            else if (File.Exists(source))
            {
                if (!PageSource.Extensions.Contains(Path.GetExtension(source)))
                {
                    skipped.Add($"{name}: no es un cómic (CBZ, CBR, CB7, ZIP, RAR, 7z, TAR o PDF).");
                    continue;
                }
                progress?.Report(name);
                var to = Unique(Path.Combine(target, name));
                await CopyFileAsync(source, to, ct);
                copied.Add(to);
            }
            else
            {
                skipped.Add($"{name}: ya no existe.");
            }
        }
        return new LibraryCopyResult(copied, skipped);
    }

    private static async Task CopyFolderAsync(string from, string to, CancellationToken ct)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from))
        {
            ct.ThrowIfCancellationRequested();
            await CopyFileAsync(file, Path.Combine(to, Path.GetFileName(file)), ct);
        }
        foreach (var dir in Directory.EnumerateDirectories(from))
            await CopyFolderAsync(dir, Path.Combine(to, Path.GetFileName(dir)), ct);
    }

    /// <summary>Copia a un «.part» y lo renombra al final: si se corta, no queda un cómic a medias con su nombre.</summary>
    private static async Task CopyFileAsync(string from, string to, CancellationToken ct)
    {
        var part = to + ".part";
        try
        {
            await using (var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true))
            await using (var output = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
            {
                await input.CopyToAsync(output, ct);
            }
            File.SetLastWriteTime(part, File.GetLastWriteTime(from));
            File.Move(part, to);
        }
        catch
        {
            try { File.Delete(part); } catch (IOException) { }
            throw;
        }
    }

    /// <summary>El nombre libre: el mismo, o « (2)», « (3)»… antes de la extensión de un archivo.</summary>
    public static string Unique(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path)!;
        var isFile = File.Exists(path);
        var stem = isFile ? Path.GetFileNameWithoutExtension(path) : Path.GetFileName(path);
        var ext = isFile ? Path.GetExtension(path) : "";
        for (var i = 2; ; i++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
    }

    /// <summary>Un nombre de archivo o carpeta válido en Windows.</summary>
    /// <exception cref="ArgumentException">Vacío, «.» o «..», con caracteres no válidos o reservado (CON, NUL…).</exception>
    public static string ValidName(string? name)
    {
        var clean = (name ?? "").Trim().TrimEnd('.');
        if (clean.Length == 0 || clean is "." or "..")
            throw new ArgumentException("Escribe un nombre.");
        if (clean.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("El nombre no puede tener \\ / : * ? \" < > |");
        var stem = clean.Split('.')[0].ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && char.IsAsciiDigit(stem[3])))
            throw new ArgumentException($"«{clean}» es un nombre reservado de Windows.");
        return clean;
    }

    private void Require(string folder)
    {
        if (!IsAllowed(folder)) throw new UnauthorizedAccessException("Esa carpeta no es de tu biblioteca.");
    }

    // Un elemento de dentro de una raíz (las raíces mismas no se renombran ni se borran).
    private void RequireItem(string path)
    {
        Require(path);
        if (IsRoot(path)) throw new UnauthorizedAccessException("Las carpetas principales de la biblioteca se cambian en Ajustes › Rutas.");
    }
}
