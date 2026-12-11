using Koma.Core.Imaging;
using SharpCompress.Archives;
using SharpCompress.Common;

namespace Koma.Formats;

/// <summary>
/// Un .rar/.cbr, .7z/.cb7 o .tar/.cbt (también un .zip con otra extensión) leído por la app misma con SharpCompress, sin
/// programas instalados.
/// </summary>
/// <remarks>
/// <para>Dos maneras de leer, según el archivo:</para>
/// <list type="bullet">
/// <item><b>Directa</b> (RAR no sólido, TAR, ZIP): cada página se lee de su entrada cuando se pide, de a una (el archivo
/// tiene una sola posición).</item>
/// <item><b>Por caché</b> (RAR sólido y 7z, donde cada entrada sigue a la anterior y leer una del medio obliga a
/// descomprimir todo lo de antes): se extrae todo en orden, en segundo plano, a una subcarpeta de
/// <see cref="PageSourceOptions.CacheDirectory"/>; cada página se puede abrir en cuanto llega, y la carpeta se borra al
/// cerrar.</item>
/// </list>
/// <para>Los nombres raros (rutas absolutas, «..») se descartan. Si trae otros comprimidos adentro (un tomo armado con un
/// .rar por capítulo), cada uno entra como un capítulo, en su carpeta: para eso se extrae todo al abrir (hasta no abrirlos
/// no se sabe cuántas páginas hay). Con contraseña no se abre.</para>
/// </remarks>
public sealed class ArchivePageSource : IPageSource
{
    /// <summary>Comprimidos que pueden venir dentro de otro (un capítulo por archivo).</summary>
    private static readonly HashSet<string> NestedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".rar", ".cbr", ".zip", ".cbz", ".7z", ".cb7", ".tar", ".cbt",
    };

    /// <summary>Marca de los errores con mensaje propio (no se envuelven en el genérico).</summary>
    private const string Own = "Koma.Formats";

    private readonly string _path;
    private readonly PageSourceOptions _options;
    private IArchive? _archive;

    // Directa: la entrada de cada página.
    private readonly IArchiveEntry[]? _entries;
    private readonly SemaphoreSlim _lock = new(1);

    // Por caché: el archivo extraído de cada página, cuando llega.
    private readonly string? _cacheDir;
    private readonly TaskCompletionSource<string>[]? _ready;
    private readonly CancellationTokenSource _stop = new();
    private Task? _extraction;

    private string? _comicInfo;
    private string? _chapter;
    private bool _disposed;

    private ArchivePageSource(string path, PageSourceOptions options, IArchive? archive, List<PageEntry> pages, IArchiveEntry[]? entries, string? cacheDir)
    {
        _path = path;
        _options = options;
        _archive = archive;
        _entries = entries;
        _cacheDir = cacheDir;
        Pages = pages;
        Title = Path.GetFileNameWithoutExtension(path);
        if (cacheDir is not null)
        {
            _ready = pages.Select(_ => new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        }
    }

    public string Title { get; }
    public int Count => Pages.Count;
    public IReadOnlyList<PageEntry> Pages { get; }

    /// <summary>¿Se lee por caché? (RAR sólido, 7z o con comprimidos adentro).</summary>
    public bool Cached => _cacheDir is not null;

    /// <summary>
    /// Termina cuando ya no queda nada por extraer (en seguida si no se lee por caché). Si falla, falla igual que las
    /// páginas que faltaban.
    /// </summary>
    public Task Extracted => _extraction ?? Task.CompletedTask;

    /// <summary>
    /// En un archivo que se lee por caché, el ComicInfo.xml aparece cuando la extracción llega a él (en un 7z suele ir al
    /// final): para tenerlo seguro, esperar <see cref="Extracted"/>.
    /// </summary>
    public SourceMetadata? Metadata => _comicInfo is null && _chapter is null ? null : new SourceMetadata(Volatile.Read(ref _comicInfo), Volatile.Read(ref _chapter));

    /// <exception cref="InvalidDataException">Dañado, con contraseña o no es un archivo que se pueda leer.</exception>
    public static async Task<ArchivePageSource> OpenAsync(string path, PageSourceOptions? options = null, CancellationToken ct = default)
    {
        options ??= PageSourceOptions.Default;
        IArchive archive;
        using (await options.GateAsync(path, ct))
        {
            try
            {
                archive = ArchiveFactory.OpenArchive(path);
            }
            catch (Exception e) when (ShouldWrap(e))
            {
                throw Unreadable(e);
            }
        }
        try
        {
            var images = new List<(IArchiveEntry Entry, string Name)>();
            IArchiveEntry? info = null, chapter = null;
            var nested = false;
            foreach (var e in archive.Entries)
            {
                if (e.IsDirectory) continue;
                if (e.IsEncrypted) throw Encrypted();
                if (EntryNames.Clean(e.Key) is not { } name) continue;
                if (EntryNames.Is(name, EntryNames.ComicInfo)) info = e;
                else if (EntryNames.Is(name, EntryNames.Chapter)) chapter = e;
                else if (NestedExtensions.Contains(Path.GetExtension(name))) nested = true;
                else if (ImageFormat.IsImageName(name)) images.Add((e, name));
            }
            var solid = archive.IsSolid || archive.Type == ArchiveType.SevenZip;
            if (!solid && !nested)
            {
                var ordered = PageOrder.Sort(images, i => i.Name).ToList();
                var direct = new ArchivePageSource(path, options, archive, ordered.Select(i => Entry(i.Name, i.Entry)).ToList(), [.. ordered.Select(i => i.Entry)], null);
                using (await options.GateAsync(path, ct))
                {
                    direct._comicInfo = info is null ? null : ReadText(info.OpenEntryStream);
                    direct._chapter = chapter is null ? null : ReadText(chapter.OpenEntryStream);
                }
                return direct;
            }
            var cache = Path.Combine(options.CacheRoot, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(cache);
            if (!nested)
            {
                // Se sabe qué páginas hay (los nombres están en las cabeceras): se abre ya y se extrae en segundo plano.
                var ordered = PageOrder.Sort(images, i => i.Name).ToList();
                var source = new ArchivePageSource(path, options, archive, ordered.Select(i => Entry(i.Name, i.Entry)).ToList(), null, cache);
                var index = ordered.Select((p, i) => (p.Name, i)).ToDictionary(x => x.Name, x => x.i, StringComparer.Ordinal);
                source._extraction = Task.Run(() => source.ExtractInBackground(index), CancellationToken.None);
                return source;
            }
            // Con comprimidos adentro: todo al abrir.
            var found = await Task.Run(() => ExtractNested(archive, cache, options, ct), ct);
            archive.Dispose();
            var pages = PageOrder.Sort(found.Pages, p => p.Entry.Name).ToList();
            var full = new ArchivePageSource(path, options, null, pages.Select(p => p.Entry).ToList(), null, cache)
            {
                _comicInfo = found.ComicInfo,
                _chapter = found.Chapter,
            };
            for (var i = 0; i < pages.Count; i++) full._ready![i].SetResult(pages[i].File);
            return full;
        }
        catch (Exception e)
        {
            archive.Dispose();
            if (ShouldWrap(e)) throw Unreadable(e);
            throw;
        }
    }

    private static PageEntry Entry(string name, IEntry e) => new(name, e.Size, e.LastModifiedTime ?? DateTime.MinValue);

    private static string ReadText(Func<Stream> open)
    {
        using var r = new StreamReader(open(), System.Text.Encoding.UTF8);
        return r.ReadToEnd();
    }

    // ------------------------------------------------------------ extracción por caché

    /// <summary>De a una entrada y en orden: en un archivo «sólido» es la única forma rápida (cada una sigue a la anterior).</summary>
    private async Task ExtractInBackground(Dictionary<string, int> index)
    {
        var ct = _stop.Token;
        try
        {
            using var reader = _archive!.ExtractAllEntries();
            var n = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                using var gate = await _options.GateAsync(_path, ct);
                if (!reader.MoveToNextEntry()) break;
                var e = reader.Entry;
                if (e.IsDirectory || EntryNames.Clean(e.Key) is not { } name) continue;
                if (e.IsEncrypted) throw Encrypted();
                if (EntryNames.Is(name, EntryNames.ComicInfo)) Volatile.Write(ref _comicInfo, ReadText(reader.OpenEntryStream));
                else if (EntryNames.Is(name, EntryNames.Chapter)) Volatile.Write(ref _chapter, ReadText(reader.OpenEntryStream));
                else if (index.TryGetValue(name, out var i) && !_ready![i].Task.IsCompleted)
                {
                    var file = Path.Combine(_cacheDir!, (n++).ToString("000000") + ".page");
                    using (var to = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
                    using (var from = reader.OpenEntryStream())
                    {
                        from.CopyTo(to);
                    }
                    _ready[i].TrySetResult(file);
                }
            }
            var missing = _ready!.Where(t => !t.Task.IsCompleted).ToList();
            foreach (var t in missing) t.TrySetException(new InvalidDataException("No se pudo leer el archivo: falta una página que figuraba en el índice."));
        }
        catch (Exception e)
        {
            var error = e is OperationCanceledException ? e : ShouldWrap(e) ? Unreadable(e) : e;
            foreach (var t in _ready!) t.TrySetException(error);
        }
        finally
        {
            _archive?.Dispose();
            _archive = null;
        }
    }

    private sealed record Found(List<(PageEntry Entry, string File)> Pages, string? ComicInfo, string? Chapter);

    /// <summary>Todo el archivo a la caché, entrando una vez en los comprimidos de adentro (un capítulo por cada uno).</summary>
    private static Found ExtractNested(IArchive archive, string cache, PageSourceOptions options, CancellationToken ct)
    {
        var pages = new List<(PageEntry Entry, string File)>();
        string? info = null, chapter = null;
        var n = 0;
        Walk(archive, "", 0);
        return new Found(pages, info, chapter);

        // depth 0: el archivo; 1: un comprimido dentro (no se baja más).
        void Walk(IArchive a, string prefix, int depth)
        {
            if (a.IsSolid || a.Type == ArchiveType.SevenZip)
            {
                using var reader = a.ExtractAllEntries();
                while (reader.MoveToNextEntry()) Take(reader.Entry, reader.OpenEntryStream, prefix, depth);
            }
            else
            {
                foreach (var e in a.Entries) Take(e, e.OpenEntryStream, prefix, depth);
            }
        }

        void Take(IEntry e, Func<Stream> open, string prefix, int depth)
        {
            ct.ThrowIfCancellationRequested();
            if (e.IsDirectory) return;
            if (e.IsEncrypted) throw Encrypted();
            if (EntryNames.Clean(e.Key) is not { } name) return;
            var isInfo = EntryNames.Is(name, EntryNames.ComicInfo);
            var isChapter = EntryNames.Is(name, EntryNames.Chapter);
            var isArchive = depth == 0 && NestedExtensions.Contains(Path.GetExtension(name));
            if (!isInfo && !isChapter && !isArchive && !ImageFormat.IsImageName(name)) return;
            if (isInfo || isChapter)
            {
                if (depth > 0) return;
                var text = ReadText(open);
                if (isInfo) info = text;
                else chapter = text;
                return;
            }
            if (isArchive)
            {
                // Un capítulo dentro del tomo: sus páginas en una carpeta con su nombre (sin la carpeta que traiga adentro).
                using var ms = new MemoryStream(e.Size is > 0 and < int.MaxValue ? (int)e.Size : 0);
                using (var s = open()) s.CopyTo(ms);
                ms.Position = 0;
                var first = pages.Count;
                var folder = Path.ChangeExtension(name, null);
                using (var inner = ArchiveFactory.OpenArchive(ms))
                {
                    Walk(inner, folder + "/", 1);
                }
                var added = pages.GetRange(first, pages.Count - first);
                var common = EntryNames.CommonDir(added.Select(p => PageOrder.FolderOf(p.Entry.Name[(folder.Length + 1)..])).Distinct().ToList());
                if (common.Length > 0)
                {
                    for (var i = first; i < pages.Count; i++)
                    {
                        var p = pages[i];
                        pages[i] = (p.Entry with { Name = folder + "/" + p.Entry.Name[(folder.Length + common.Length + 2)..] }, p.File);
                    }
                }
                return;
            }
            var file = Path.Combine(cache, (n++).ToString("000000") + ".page");
            using (var to = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
            using (var from = open())
            {
                from.CopyTo(to);
            }
            pages.Add((new PageEntry(prefix + name, new FileInfo(file).Length, e.LastModifiedTime ?? DateTime.MinValue), file));
        }
    }

    // ------------------------------------------------------------ páginas

    public async ValueTask<PageInfo> InfoAsync(int index, CancellationToken ct = default)
    {
        await using var s = await OpenAsync(index, ct);
        var (format, w, h) = await ImageHeader.ReadAsync(s, ct);
        return new PageInfo(index, Pages[index].Name, s.Length, format, w, h);
    }

    public async ValueTask<Stream> OpenAsync(int index, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_ready is not null)
        {
            var file = await _ready[index].Task.WaitAsync(ct);
            return new MemoryStream(await File.ReadAllBytesAsync(file, ct), writable: false);
        }
        await _lock.WaitAsync(ct);
        try
        {
            using var gate = await _options.GateAsync(_path, ct);
            var e = _entries![index];
            var ms = new MemoryStream(e.Size is > 0 and < int.MaxValue ? (int)e.Size : 0);
            try
            {
                await using (var s = e.OpenEntryStream()) await s.CopyToAsync(ms, ct);
            }
            catch (Exception x) when (ShouldWrap(x))
            {
                throw Unreadable(x);
            }
            ms.Position = 0;
            return ms;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _stop.CancelAsync();
        if (_extraction is not null)
        {
            try { await _extraction; } catch (Exception e) when (e is OperationCanceledException or InvalidDataException or IOException) { }
        }
        _archive?.Dispose();
        _stop.Dispose();
        _lock.Dispose();
        if (_cacheDir is not null)
        {
            try { Directory.Delete(_cacheDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    // ------------------------------------------------------------ errores

    private static InvalidDataException Encrypted() => new("El archivo tiene contraseña: no se abre.") { Data = { [Own] = true } };

    /// <summary>Lo que diga el lector (en inglés y técnico) queda como detalle.</summary>
    private static InvalidDataException Unreadable(Exception e) => new("No se pudo leer el archivo (¿dañado o con contraseña?).", e) { Data = { [Own] = true } };

    /// <summary>Los de acceso al archivo (en uso, sin permiso) quedan como son; lo demás es que no se pudo leer su contenido.</summary>
    private static bool ShouldWrap(Exception e) =>
        e is not (OperationCanceledException or OutOfMemoryException or UnauthorizedAccessException or FileNotFoundException or DirectoryNotFoundException)
        && e.GetType() != typeof(IOException) && !e.Data.Contains(Own);
}
