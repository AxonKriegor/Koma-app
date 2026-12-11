using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Koma.Library;

public enum LibraryChangeKind
{
    /// <summary>Cambió algo dentro de las carpetas de <see cref="LibraryChange.Folders"/>: releerlas.</summary>
    Changed,
    /// <summary>Se perdieron avisos (búfer lleno, error del vigilante): releer la raíz entera.</summary>
    Rescan,
    /// <summary>La raíz desapareció (disco desconectado): marcarla «sin conexión» sin tocar su índice.</summary>
    Offline,
    /// <summary>La raíz volvió: releerla entera.</summary>
    Online,
}

/// <summary>Un aviso agrupado del vigilante, por raíz.</summary>
/// <param name="Folders">
/// Con <see cref="LibraryChangeKind.Changed"/>, las entradas de primer nivel que cambiaron (la carpeta de la serie, o el
/// archivo si está suelto en la raíz), listas para <see cref="FolderEnumerator.EnumerateAsync"/> como ámbito.
/// </param>
public sealed record LibraryChange(LibraryRoot Root, LibraryChangeKind Kind, IReadOnlyList<string> Folders);

/// <param name="Debounce">Silencio que se espera antes de avisar.</param>
/// <param name="AvailabilityInterval">Cada cuánto se comprueba si las raíces sin conexión volvieron (y si las demás siguen).</param>
/// <param name="IgnoredSuffixes">Archivos temporales que no cuentan (las descargas en curso).</param>
public sealed record LibraryWatcherOptions(TimeSpan Debounce, TimeSpan AvailabilityInterval, IReadOnlyList<string> IgnoredSuffixes)
{
    public static LibraryWatcherOptions Default { get; } = new(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(30), [".part", ".tmp"]);
}

/// <summary>
/// Vigila las carpetas raíz con FileSystemWatcher (sin EF ni ajustes): los cambios se agrupan por raíz
/// y por carpeta de primer nivel y se avisan tras <see cref="LibraryWatcherOptions.Debounce"/> sin cambios, por
/// <see cref="Changes"/> y por <see cref="Changed"/>. Una raíz que no existe o desaparece queda «sin conexión» (se avisa
/// una vez) y se vuelve a vigilar sola cuando reaparece. Quien escucha (el módulo) relee y aplica en su base.
/// </summary>
public sealed class LibraryWatcher : IDisposable
{
    private readonly LibraryWatcherOptions _options;
    private readonly ILogger _logger;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, RootWatch> _roots = new(StringComparer.Ordinal);
    private readonly Channel<LibraryChange> _channel = Channel.CreateUnbounded<LibraryChange>(new UnboundedChannelOptions { SingleReader = false });
    private readonly Timer _debounce;
    private readonly Timer _availability;
    private int _paused;
    private bool _disposed;

    public LibraryWatcher(LibraryWatcherOptions? options = null, ILogger<LibraryWatcher>? logger = null)
    {
        _options = options ?? LibraryWatcherOptions.Default;
        _logger = logger ?? (ILogger)NullLogger.Instance;
        _debounce = new Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
        _availability = new Timer(_ => CheckAvailability(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>Avisos agrupados (para el bucle del módulo). También llegan por <see cref="Changed"/>.</summary>
    public ChannelReader<LibraryChange> Changes => _channel.Reader;

    public event Action<LibraryChange>? Changed;

    /// <summary>Ids de las raíces que ahora están sin conexión.</summary>
    public IReadOnlyCollection<string> OfflineRoots
    {
        get { lock (_lock) return _roots.Values.Where(r => r.Offline).Select(r => r.Root.Id).ToList(); }
    }

    private sealed class RootWatch(LibraryRoot root)
    {
        public LibraryRoot Root { get; } = root;
        public FileSystemWatcher? Watcher { get; set; }
        public bool Offline { get; set; }
        public HashSet<string> Pending { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool Rescan { get; set; }
    }

    /// <summary>Vigila estas raíces (sustituye a las anteriores; las que siguen igual no se reinician).</summary>
    public void Watch(IEnumerable<LibraryRoot> roots)
    {
        var events = new List<LibraryChange>();
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var wanted = roots.GroupBy(r => r.Id).Select(g => g.Last()).ToDictionary(r => r.Id, StringComparer.Ordinal);
            foreach (var old in _roots.Values.Where(r => !wanted.TryGetValue(r.Root.Id, out var w) || w != r.Root).ToList())
            {
                old.Watcher?.Dispose();
                _roots.Remove(old.Root.Id);
            }
            foreach (var root in wanted.Values.Where(r => !_roots.ContainsKey(r.Id)))
            {
                var rw = new RootWatch(root);
                _roots[root.Id] = rw;
                if (!Start(rw))
                {
                    rw.Offline = true;
                    events.Add(new LibraryChange(root, LibraryChangeKind.Offline, []));
                }
            }
            _availability.Change(_options.AvailabilityInterval, _options.AvailabilityInterval);
        }
        Publish(events);
    }

    /// <summary>
    /// Mientras dura una operación que ya actualiza el índice por su cuenta (importar, mover a Listas), el vigilante no
    /// avisa; al terminar se avisa de lo que haya cambiado.
    /// </summary>
    public IDisposable Pause()
    {
        Interlocked.Increment(ref _paused);
        return new Resume(this);
    }

    private sealed class Resume(LibraryWatcher owner) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 1) return;
            if (Interlocked.Decrement(ref owner._paused) == 0) owner.Schedule();
        }
    }

    /// <summary>
    /// Comprueba las raíces: las que desaparecieron pasan a sin conexión y las que volvieron se vigilan de nuevo (y se
    /// avisa <see cref="LibraryChangeKind.Online"/>). Lo hace solo cada <see cref="LibraryWatcherOptions.AvailabilityInterval"/>.
    /// </summary>
    public void CheckAvailability()
    {
        var events = new List<LibraryChange>();
        lock (_lock)
        {
            if (_disposed) return;
            foreach (var rw in _roots.Values)
            {
                var exists = Directory.Exists(rw.Root.Path);
                if (rw.Offline && exists && Start(rw))
                {
                    rw.Offline = false;
                    _logger.LogInformation("La carpeta {Root} volvió a estar disponible", rw.Root.Path);
                    events.Add(new LibraryChange(rw.Root, LibraryChangeKind.Online, []));
                }
                else if (!rw.Offline && !exists)
                {
                    events.Add(GoOffline(rw));
                }
            }
        }
        Publish(events);
    }

    /// <summary>Crea el FileSystemWatcher de una raíz; false si no existe o no se puede vigilar.</summary>
    private bool Start(RootWatch rw)
    {
        rw.Watcher?.Dispose();
        rw.Watcher = null;
        var root = rw.Root;
        if (string.IsNullOrWhiteSpace(root.Path) || !Directory.Exists(root.Path)) return false;
        try
        {
            var watcher = new FileSystemWatcher(root.Path)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.DirectoryName | NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                InternalBufferSize = 64 * 1024,
            };
            watcher.Created += (_, e) => Notify(root.Id, e.FullPath);
            watcher.Deleted += (_, e) => Notify(root.Id, e.FullPath);
            watcher.Changed += (_, e) => Notify(root.Id, e.FullPath);
            watcher.Renamed += (_, e) => Notify(root.Id, e.FullPath, e.OldFullPath);
            watcher.Error += (_, e) => NotifyError(root.Id, e.GetException());
            watcher.EnableRaisingEvents = true;
            rw.Watcher = watcher;
            return true;
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("No se puede vigilar {Root}: {Message}", root.Path, e.Message);
            return false;
        }
    }

    private LibraryChange GoOffline(RootWatch rw)
    {
        rw.Watcher?.Dispose();
        rw.Watcher = null;
        rw.Offline = true;
        rw.Pending.Clear(); // lo que quedaba por avisar ya no se puede leer
        rw.Rescan = false;
        _logger.LogWarning("La carpeta {Root} no está disponible; su índice se conserva", rw.Root.Path);
        return new LibraryChange(rw.Root, LibraryChangeKind.Offline, []);
    }

    /// <summary>Un cambio en disco (o dos rutas, si es un renombrado).</summary>
    internal void Notify(string rootId, string fullPath, string? oldFullPath = null)
    {
        if (IsIgnored(fullPath) && (oldFullPath is null || IsIgnored(oldFullPath))) return;
        lock (_lock)
        {
            if (!_roots.TryGetValue(rootId, out var rw) || rw.Offline) return;
            var any = Add(rw, fullPath) | (oldFullPath is not null && Add(rw, oldFullPath));
            if (!any) return;
        }
        Schedule();
    }

    internal void NotifyError(string rootId, Exception? error)
    {
        LibraryChange? offline = null;
        lock (_lock)
        {
            if (!_roots.TryGetValue(rootId, out var rw) || rw.Offline) return;
            if (!Directory.Exists(rw.Root.Path))
            {
                offline = GoOffline(rw);
            }
            else
            {
                // Búfer desbordado u otro fallo: se perdieron avisos. Se relee todo y, si el vigilante murió, se recrea.
                _logger.LogWarning(error, "El vigilante de {Root} falló; se relee entera", rw.Root.Path);
                rw.Rescan = true;
                if (error is not InternalBufferOverflowException && !Start(rw)) offline = GoOffline(rw);
            }
        }
        if (offline is not null) Publish([offline]);
        else Schedule();
    }

    private static bool Add(RootWatch rw, string fullPath)
    {
        string relative;
        try { relative = Path.GetRelativePath(rw.Root.Path, fullPath); }
        catch (ArgumentException) { return false; }
        if (relative == "." || relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative)) return false;
        var top = relative.Split(['\\', '/'], 2)[0];
        // Las carpetas que empiezan por punto no son series («.koma» guarda los datos de la biblioteca; «.trabajo», las
        // descargas en curso): escribir en ellas no tiene que provocar una relectura.
        return top.Length > 0 && !top.StartsWith('.') && rw.Pending.Add(top);
    }

    private bool IsIgnored(string path) => _options.IgnoredSuffixes.Any(s => path.EndsWith(s, StringComparison.OrdinalIgnoreCase));

    private void Schedule()
    {
        lock (_lock)
        {
            if (!_disposed) _debounce.Change(_options.Debounce, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Avisa lo acumulado (lo llama el antirrebote; las pruebas, directamente).</summary>
    internal void Flush()
    {
        if (Volatile.Read(ref _paused) > 0) return; // al reanudar se vuelve a programar
        var events = new List<LibraryChange>();
        lock (_lock)
        {
            foreach (var rw in _roots.Values.Where(r => !r.Offline))
            {
                if (rw.Rescan) events.Add(new LibraryChange(rw.Root, LibraryChangeKind.Rescan, []));
                else if (rw.Pending.Count > 0) events.Add(new LibraryChange(rw.Root, LibraryChangeKind.Changed, rw.Pending.Order(StringComparer.OrdinalIgnoreCase).ToList()));
                rw.Pending.Clear();
                rw.Rescan = false;
            }
        }
        Publish(events);
    }

    private void Publish(IEnumerable<LibraryChange> events)
    {
        foreach (var change in events)
        {
            _channel.Writer.TryWrite(change);
            try
            {
                Changed?.Invoke(change);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Falló quien escucha los cambios de {Root}", change.Root.Path);
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var rw in _roots.Values) rw.Watcher?.Dispose();
            _roots.Clear();
        }
        _debounce.Dispose();
        _availability.Dispose();
        _channel.Writer.TryComplete();
    }
}
