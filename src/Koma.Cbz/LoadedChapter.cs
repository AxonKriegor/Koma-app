using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Koma.Cbz;

/// <summary>
/// Un capítulo (.cbz o carpeta) leído ENTERO a memoria: manifiesto y bytes de cada página. Un CBZ se lee de una sola vez
/// (lectura secuencial, lo más rápido en un disco mecánico) y después las páginas se sirven desde RAM. Solo se toman
/// entradas con nombre plano de página («001.webp»): nada de rutas dentro del ZIP.
/// </summary>
/// <remarks>
/// Es lo que necesitan la verificación y la optimización, que miran todas las páginas. Para leer o mostrar unas pocas
/// páginas sin cargar el archivo entero está <see cref="CbzReader"/> (y, en el lector, <c>ZipPageSource</c>).
/// </remarks>
public sealed partial class LoadedChapter
{
    [GeneratedRegex(@"^\d+\.[a-z]+\.part$|^\d+\.part$", RegexOptions.IgnoreCase)]
    private static partial Regex PartName();

    private LoadedChapter(string path, bool isArchive, long stamp)
    {
        FilePath = path;
        IsArchive = isArchive;
        Stamp = stamp;
    }

    public string FilePath { get; }
    public bool IsArchive { get; }
    /// <summary>Fecha y tamaño en disco cuando se leyó (si cambian, se vuelve a leer).</summary>
    public long Stamp { get; }
    public JsonObject? Manifest { get; private set; }
    /// <summary>Índice de página → archivos (normalmente uno; varios si hay duplicados con otra extensión).</summary>
    public SortedDictionary<int, List<string>> Pages { get; } = [];
    /// <summary>Archivos .part de descargas interrumpidas (solo en carpetas).</summary>
    public List<string> Partials { get; } = [];
    public long MemoryBytes { get; private set; }

    private readonly Dictionary<string, byte[]> _files = new(StringComparer.OrdinalIgnoreCase);

    public byte[]? Page(string name) => _files.GetValueOrDefault(Path.GetFileName(name));

    public static long StampOf(string path)
    {
        if (path.EndsWith(".cbz", StringComparison.OrdinalIgnoreCase))
        {
            var fi = new FileInfo(path);
            return fi.Exists ? fi.LastWriteTimeUtc.Ticks ^ (fi.Length << 1) : 0;
        }
        var dir = new DirectoryInfo(path);
        var manifest = new FileInfo(Path.Combine(path, ChapterManifest.FileName));
        return dir.Exists ? dir.LastWriteTimeUtc.Ticks ^ (manifest.Exists ? manifest.LastWriteTimeUtc.Ticks ^ manifest.Length : 0) : 0;
    }

    public static LoadedChapter Load(string path)
    {
        var isArchive = path.EndsWith(".cbz", StringComparison.OrdinalIgnoreCase);
        var chapter = new LoadedChapter(path, isArchive, StampOf(path));
        if (isArchive)
        {
            chapter.LoadArchive();
        }
        else
        {
            chapter.LoadFolder();
        }
        foreach (var list in chapter.Pages.Values)
        {
            list.Sort(StringComparer.OrdinalIgnoreCase);
        }
        return chapter;
    }

    private void LoadArchive()
    {
        byte[] data;
        using (var fs = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20))
        {
            data = new byte[fs.Length];
            fs.ReadExactly(data);
        }
        using var zip = new ZipArchive(new MemoryStream(data, writable: false), ZipArchiveMode.Read);
        foreach (var e in zip.Entries)
        {
            if (e.FullName == ChapterManifest.FileName)
            {
                using var s = e.Open();
                Manifest = ParseManifest(s);
            }
            else if (ChapterArchive.PageName().Match(e.FullName) is { Success: true } m)
            {
                var bytes = new byte[e.Length];
                using (var s = e.Open())
                {
                    s.ReadExactly(bytes);
                }
                Add(int.Parse(m.Groups[1].ValueSpan), e.FullName, bytes);
            }
        }
    }

    private void LoadFolder()
    {
        foreach (var file in Directory.EnumerateFiles(FilePath))
        {
            var name = Path.GetFileName(file);
            if (name.Equals(ChapterManifest.FileName, StringComparison.OrdinalIgnoreCase))
            {
                using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                Manifest = ParseManifest(fs);
            }
            else if (ChapterArchive.PageName().Match(name) is { Success: true } m)
            {
                Add(int.Parse(m.Groups[1].ValueSpan), name, File.ReadAllBytes(file));
            }
            else if (PartName().IsMatch(name))
            {
                Partials.Add(name);
            }
        }
    }

    private void Add(int index, string name, byte[] bytes)
    {
        if (!Pages.TryGetValue(index, out var list))
        {
            Pages[index] = list = [];
        }
        list.Add(name);
        _files[name] = bytes;
        MemoryBytes += bytes.Length;
    }

    private static JsonObject? ParseManifest(Stream s)
    {
        try
        {
            return JsonNode.Parse(s) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------ manifiesto (como ChapterManifest de PHP)

    public int? PageCount => Manifest is null ? null
        : Manifest["pageCount"] is JsonValue v && ChapterManifest.TryInt(v, out var n) ? n
        : (Manifest["pages"] as JsonArray)?.Count ?? 0;

    public IReadOnlySet<int> ExcludedPages()
    {
        var set = new SortedSet<int>();
        if (Manifest?["excludedPages"] is JsonArray arr)
        {
            foreach (var x in arr)
            {
                if (x is JsonValue v && ChapterManifest.TryInt(v, out var i))
                {
                    set.Add(i);
                }
            }
        }
        return set;
    }

    /// <summary>Índice → nombre de archivo registrado en el manifiesto.</summary>
    public Dictionary<int, string> RecordedNames() => ChapterManifest.RecordedNames(Manifest);

    public int? Padding => Manifest?["padding"] is JsonValue v && ChapterManifest.TryInt(v, out var p) ? p : null;
}
