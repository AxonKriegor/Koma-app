using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using Koma.Core.Imaging;

namespace Koma.Formats;

/// <summary>
/// Un CBZ o ZIP por streaming: al abrirlo solo se lee su índice (el directorio central) y cada página se descomprime
/// cuando se pide, directo del archivo; nunca se carga el archivo entero (el Compresor lo hacía con <c>ReadAll</c>). Admite
/// guardado y Deflate, nombres UTF-8 y ZIP64 (lo que lee System.IO.Compression).
/// </summary>
/// <remarks>
/// Un <see cref="ZipArchive"/> tiene una sola posición en el archivo, así que hay unos pocos abiertos
/// (<see cref="PageSourceOptions.MaxZipReaders"/>) y cada lectura usa uno libre: la precarga del lector puede pedir varias
/// páginas a la vez. Lo que devuelve <see cref="OpenAsync"/> es la página ya leída a memoria (una página, no el archivo):
/// así el turno de disco se suelta enseguida y no depende de que quien la recibe cierre el flujo a tiempo.
/// </remarks>
public sealed class ZipPageSource : IPageSource
{
    private readonly string _path;
    private readonly PageSourceOptions _options;
    private readonly ConcurrentBag<ZipArchive> _idle = [];
    private readonly ConcurrentBag<ZipArchive> _all = [];
    private readonly SemaphoreSlim _slots;
    private readonly List<string> _keys;
    private bool _disposed;

    private ZipPageSource(string path, PageSourceOptions options, ZipArchive first, List<(string Key, PageEntry Entry)> pages, SourceMetadata? metadata)
    {
        _path = path;
        _options = options;
        _slots = new SemaphoreSlim(Math.Max(1, options.MaxZipReaders));
        _idle.Add(first);
        _all.Add(first);
        _keys = pages.Select(p => p.Key).ToList();
        Pages = pages.Select(p => p.Entry).ToList();
        Metadata = metadata;
        Title = Path.GetFileNameWithoutExtension(path);
    }

    public string Title { get; }
    public int Count => Pages.Count;
    public IReadOnlyList<PageEntry> Pages { get; }
    public SourceMetadata? Metadata { get; }

    /// <exception cref="InvalidDataException">No es un ZIP o está dañado.</exception>
    public static async Task<ZipPageSource> OpenAsync(string path, PageSourceOptions? options = null, CancellationToken ct = default)
    {
        options ??= PageSourceOptions.Default;
        using var gate = await options.GateAsync(path, ct);
        var zip = OpenZip(path);
        try
        {
            var pages = new List<(string Key, PageEntry Entry)>();
            string? info = null, chapter = null;
            foreach (var e in zip.Entries)
            {
                if (e.FullName.EndsWith('/') || EntryNames.Clean(e.FullName) is not { } name) continue;
                if (EntryNames.Is(name, EntryNames.ComicInfo)) info = Text(e);
                else if (EntryNames.Is(name, EntryNames.Chapter)) chapter = Text(e);
                else if (ImageFormat.IsImageName(name)) pages.Add((e.FullName, new PageEntry(name, e.Length, e.LastWriteTime.DateTime)));
            }
            var metadata = info is null && chapter is null ? null : new SourceMetadata(info, chapter);
            return new ZipPageSource(path, options, zip, PageOrder.Sort(pages, p => p.Entry.Name).ToList(), metadata);
        }
        catch
        {
            zip.Dispose();
            throw;
        }
    }

    private static ZipArchive OpenZip(string path)
    {
        var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.RandomAccess);
        try
        {
            return new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }

    private static string Text(ZipArchiveEntry e)
    {
        using var r = new StreamReader(e.Open(), Encoding.UTF8);
        return r.ReadToEnd();
    }

    public async ValueTask<PageInfo> InfoAsync(int index, CancellationToken ct = default)
    {
        var entry = Pages[index];
        var (format, w, h) = await ReadAsync(index, s => ImageHeader.ReadAsync(s, ct), ct);
        return new PageInfo(index, entry.Name, entry.Bytes, format, w, h);
    }

    public async ValueTask<Stream> OpenAsync(int index, CancellationToken ct = default)
    {
        var length = Pages[index].Bytes;
        return await ReadAsync<Stream>(index, async s =>
        {
            var ms = new MemoryStream(length is > 0 and < int.MaxValue ? (int)length : 0);
            await s.CopyToAsync(ms, ct);
            ms.Position = 0;
            return ms;
        }, ct);
    }

    /// <summary>Toma un lector libre (o abre otro), con turno de disco, y le pasa el flujo de la entrada.</summary>
    private async ValueTask<T> ReadAsync<T>(int index, Func<Stream, ValueTask<T>> read, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var key = _keys[index];
        await _slots.WaitAsync(ct);
        ZipArchive? zip = null;
        try
        {
            using var gate = await _options.GateAsync(_path, ct);
            if (!_idle.TryTake(out zip))
            {
                zip = OpenZip(_path);
                _all.Add(zip);
            }
            var entry = zip.GetEntry(key) ?? throw new FileNotFoundException("La página ya no está en el archivo: " + key);
            await using var s = entry.Open();
            return await read(s);
        }
        finally
        {
            if (zip is not null) _idle.Add(zip);
            _slots.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed) return ValueTask.CompletedTask;
        _disposed = true;
        foreach (var z in _all) z.Dispose();
        _slots.Dispose();
        return ValueTask.CompletedTask;
    }
}
