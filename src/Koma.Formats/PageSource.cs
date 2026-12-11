using Koma.Core.IO;
using Koma.Formats.Pdf;

namespace Koma.Formats;

/// <summary>Qué tipo de origen es un archivo o una carpeta.</summary>
public enum PageSourceKind { Unknown, Zip, Archive, Pdf, Folder }

/// <summary>Ajustes comunes de los orígenes de páginas.</summary>
/// <param name="CacheDirectory">
/// Dónde se extraen las páginas de un RAR sólido o un 7z (que solo se pueden leer en orden): en Koma, <c>Cache\Pages</c>.
/// null = la carpeta temporal del sistema. Cada origen usa una subcarpeta propia y la borra al cerrarse.
/// </param>
/// <param name="PdfEncoder">Cómo se guarda una página de PDF dibujada (null: PNG, sin SkiaSharp). Koma pasa el de Koma.Cbz (WebP/JPEG).</param>
/// <param name="UseDiskGate">Cada lectura del disco pide turno a <see cref="DiskGate"/> (de a una en un disco mecánico).</param>
/// <param name="MaxZipReaders">Lectores abiertos a la vez sobre un mismo ZIP (cada uno con su posición en el archivo).</param>
public sealed record PageSourceOptions(string? CacheDirectory = null, PdfPageEncoder? PdfEncoder = null, bool UseDiskGate = true, int MaxZipReaders = 4)
{
    public static readonly PageSourceOptions Default = new();

    internal string CacheRoot => CacheDirectory ?? Path.Combine(Path.GetTempPath(), "Koma", "Pages");

    /// <summary>Turno de disco para <paramref name="path"/> (o nada, si no se pidió).</summary>
    internal async ValueTask<IDisposable?> GateAsync(string path, CancellationToken ct) => UseDiskGate ? await DiskGate.EnterAsync(path, ct) : null;
}

/// <summary>
/// Abre el origen que corresponde a un archivo o una carpeta. El tipo se decide por los primeros bytes (hay .cbr que en
/// realidad son ZIP y .cbz que son RAR) y, si no se reconocen, por la extensión.
/// </summary>
public static class PageSource
{
    /// <summary>Extensiones que se abren como cómic.</summary>
    public static readonly IReadOnlySet<string> Extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".cbz", ".zip", ".cbr", ".rar", ".cb7", ".7z", ".cbt", ".tar", ".pdf",
    };

    private static readonly byte[] SevenZip = [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C];

    public static async Task<IPageSource> OpenAsync(string path, PageSourceOptions? options = null, CancellationToken ct = default)
    {
        options ??= PageSourceOptions.Default;
        return KindOf(path) switch
        {
            PageSourceKind.Folder => FolderPageSource.Open(path),
            PageSourceKind.Zip => await ZipPageSource.OpenAsync(path, options, ct),
            PageSourceKind.Archive => await ArchivePageSource.OpenAsync(path, options, ct),
            PageSourceKind.Pdf => await PdfPageSource.OpenAsync(path, options, ct),
            _ => throw new InvalidDataException("No es un cómic que se pueda abrir: " + Path.GetFileName(path)),
        };
    }

    public static PageSourceKind KindOf(string path)
    {
        if (Directory.Exists(path)) return PageSourceKind.Folder;
        Span<byte> h = stackalloc byte[8];
        var n = 0;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
            n = fs.ReadAtLeast(h, h.Length, throwOnEndOfStream: false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // se decide por la extensión (y al abrirlo dirá qué pasa)
        }
        var head = h[..n];
        if (head.StartsWith("PK\x03\x04"u8) || head.StartsWith("PK\x05\x06"u8)) return PageSourceKind.Zip;
        if (head.StartsWith("Rar!"u8) || head.StartsWith(SevenZip)) return PageSourceKind.Archive;
        if (head.StartsWith("%PDF"u8)) return PageSourceKind.Pdf;
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".cbz" or ".zip" => PageSourceKind.Zip,
            ".cbr" or ".rar" or ".cb7" or ".7z" or ".cbt" or ".tar" => PageSourceKind.Archive,
            ".pdf" => PageSourceKind.Pdf,
            _ => PageSourceKind.Unknown,
        };
    }
}

/// <summary>Reglas comunes para los nombres que vienen dentro de un archivo.</summary>
internal static class EntryNames
{
    private static readonly HashSet<string> Junk = new(StringComparer.OrdinalIgnoreCase) { "thumbs.db", "desktop.ini", ".ds_store" };

    public const string ComicInfo = "ComicInfo.xml";
    public const string Chapter = "chapter.json";

    /// <summary>
    /// El nombre con «/», o null si hay que descartarlo: rutas absolutas o con «..» (no se sale de la carpeta), basura de
    /// macOS y de Windows.
    /// </summary>
    public static string? Clean(string? key)
    {
        var name = (key ?? "").Replace('\\', '/').TrimStart('/');
        if (name.Length == 0 || name.Contains(':') || name.Split('/').Any(p => p is "" or "." or "..")
            || name.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase) || Junk.Contains(Path.GetFileName(name)))
        {
            return null;
        }
        return name;
    }

    public static bool Is(string name, string file) => name.Equals(file, StringComparison.OrdinalIgnoreCase);

    /// <summary>La carpeta que tienen en común todas (por partes completas: «Tomo 1/Cap 1» y «Tomo 1/Cap 2» → «Tomo 1»).</summary>
    public static string CommonDir(IReadOnlyList<string> dirs)
    {
        if (dirs.Count == 0 || dirs.Any(d => d.Length == 0)) return "";
        var parts = dirs[0].Split('/');
        var n = parts.Length;
        foreach (var d in dirs.Skip(1))
        {
            var p = d.Split('/');
            var k = 0;
            while (k < Math.Min(n, p.Length) && string.Equals(parts[k], p[k], StringComparison.OrdinalIgnoreCase)) k++;
            n = k;
        }
        return string.Join('/', parts.Take(n));
    }
}
