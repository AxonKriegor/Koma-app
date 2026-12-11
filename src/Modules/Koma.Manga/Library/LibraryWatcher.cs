using Koma.Library;
using Koma.Manga.Engine;
using Microsoft.Extensions.Logging;
using FsWatcher = Koma.Library.LibraryWatcher;
using LibraryRoot = Koma.Manga.Domain.LibraryRoot;

namespace Koma.Manga.Library;

/// <summary>
/// Mantiene el índice al día sin reescanear: al arrancar relee lo que cambió y después vigila las carpetas de la
/// biblioteca (principal, adicionales y Listas) con el vigilante de Koma.Library, que agrupa los cambios (2 s sin cambios)
/// y avisa cuando una carpeta queda sin conexión o vuelve. Solo se releen las carpetas de serie modificadas; una carpeta
/// sin conexión conserva su índice (D-11).
/// </summary>
public sealed class LibraryWatcher : IDisposable
{
    private readonly LibraryIndexer _indexer;
    private readonly DownloadSettingsService _settings;
    private readonly ILogger<LibraryWatcher> _logger;
    private readonly FsWatcher _fs;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _paused;
    private int _dirty;
    private bool _started;

    public LibraryWatcher(LibraryIndexer indexer, DownloadSettingsService settings, ILogger<LibraryWatcher> logger, LibraryWatcherOptions? options = null)
    {
        _indexer = indexer;
        _settings = settings;
        _logger = logger;
        _fs = new FsWatcher(options);
        _fs.Changed += OnChange;
    }

    /// <summary>El índice cambió (para refrescar Mis series y Listas).</summary>
    public event Action? Changed;

    /// <summary>Una carpeta de la biblioteca quedó sin conexión o volvió (ruta, ¿disponible?).</summary>
    public event Action<string, bool>? AvailabilityChanged;

    /// <summary>
    /// Marca el módulo como ocupado mientras relee (lo pone el host con <c>ModuleWorkTracker.BeginWork</c>): sin esto, el
    /// supervisor lo cerraba por inactividad a mitad de indexar una biblioteca grande en un disco mecánico.
    /// </summary>
    public Func<IDisposable>? BeginWork { get; set; }

    /// <summary>Carpetas de la biblioteca sin conexión ahora mismo.</summary>
    public IReadOnlyCollection<string> OfflineFolders => _fs.OfflineRoots;

    public void Start()
    {
        if (_started) return;
        _started = true;
        _settings.Library.Changed += _ => Restart();
        Restart();
    }

    /// <summary>
    /// Mientras dura una operación que ya actualiza el índice por su cuenta (importar, mover a Listas), el vigilante no
    /// relee; al terminar se relee lo que haya cambiado.
    /// </summary>
    public IDisposable Pause()
    {
        Interlocked.Increment(ref _paused);
        return new Resume(this, _fs.Pause());
    }

    private sealed class Resume(LibraryWatcher owner, IDisposable inner) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 1) return;
            inner.Dispose();
            if (Interlocked.Decrement(ref owner._paused) == 0 && Volatile.Read(ref owner._dirty) == 1) _ = owner.RefreshAsync();
        }
    }

    private static string Id(LibraryRoot root, string path) => (root == LibraryRoot.Ready ? "ready|" : "downloads|") + path;

    private void Restart()
    {
        var lib = _settings.Library;
        _fs.Watch(lib.PhysicalRoots(LibraryRoot.Downloads).Select(p => new Koma.Library.LibraryRoot(Id(LibraryRoot.Downloads, p), p))
            .Concat(lib.PhysicalRoots(LibraryRoot.Ready).Select(p => new Koma.Library.LibraryRoot(Id(LibraryRoot.Ready, p), p))));
        _ = RefreshAsync();
    }

    private void OnChange(LibraryChange change)
    {
        var parts = change.Root.Id.Split('|', 2);
        switch (change.Kind)
        {
            case LibraryChangeKind.Offline:
                _logger.LogWarning("Carpeta de la biblioteca sin conexión: {Path}. Su índice se conserva", change.Root.Path);
                AvailabilityChanged?.Invoke(change.Root.Path, false);
                return;
            case LibraryChangeKind.Online:
                _logger.LogInformation("La carpeta {Path} vuelve a estar disponible: se relee", change.Root.Path);
                AvailabilityChanged?.Invoke(change.Root.Path, true);
                break;
        }
        if (Volatile.Read(ref _paused) > 0)
        {
            Volatile.Write(ref _dirty, 1);
            return;
        }
        var root = parts[0] == "ready" ? LibraryRoot.Ready : LibraryRoot.Downloads;
        _ = RefreshFolderAsync(root, change.Root.Path, change.Kind is LibraryChangeKind.Rescan or LibraryChangeKind.Online);
    }

    private async Task RefreshFolderAsync(LibraryRoot root, string physical, bool full)
    {
        await _gate.WaitAsync();
        using var busy = BeginWork?.Invoke();
        try
        {
            var r = await _indexer.RefreshAsync(root, physical, full);
            if (r.Changed) Changed?.Invoke();
        }
        catch (Exception e)
        {
            _logger.LogError(e, "No se pudo actualizar el índice de {Path}", physical);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Relee las dos raíces (solo lo que cambió, o todo con <paramref name="full"/>).</summary>
    public async Task<IndexResult> RefreshAsync(bool full = false)
    {
        if (Volatile.Read(ref _paused) > 0)
        {
            Volatile.Write(ref _dirty, 1);
            return IndexResult.None;
        }
        await _gate.WaitAsync();
        using var busy = BeginWork?.Invoke();
        try
        {
            Volatile.Write(ref _dirty, 0);
            var a = await _indexer.RefreshAsync(LibraryRoot.Downloads, full);
            var b = await _indexer.RefreshAsync(LibraryRoot.Ready, full);
            if (a.Changed || b.Changed) Changed?.Invoke();
            return a.Add(b);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "No se pudo actualizar el índice de la biblioteca");
            return IndexResult.None;
        }
        finally { _gate.Release(); }
    }

    public void Dispose()
    {
        _fs.Changed -= OnChange;
        _fs.Dispose();
    }
}
