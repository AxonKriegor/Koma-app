using System.IO;
using Koma.Formats;

namespace Koma.Reader.Engine;

/// <summary>Estado de la precarga del archivo (o capítulo) siguiente.</summary>
public enum PrefetchState
{
    /// <summary>No se está preparando nada.</summary>
    Idle,
    /// <summary>Abriendo el archivo o decodificando sus primeras páginas.</summary>
    Running,
    /// <summary>Listo: el archivo está abierto y sus primeras páginas, en la caché.</summary>
    Ready,
    /// <summary>Se canceló (se pidió otro o se cerró el lector).</summary>
    Cancelled,
    /// <summary>No se pudo abrir (se intentará al pasar a él).</summary>
    Failed,
}

/// <summary>
/// Precarga del archivo siguiente mientras se lee el final del actual (a partir de <see cref="Threshold"/>), sin
/// leer el archivo entero a RAM: lo abre (solo su índice) y decodifica
/// sus primeras páginas a la caché compartida, así «siguiente» se abre al instante. Lo abierto se entrega una sola vez
/// (<see cref="Take"/>); pedir otro archivo o cancelar cierra lo que hubiera.
/// </summary>
public sealed class NextFilePrefetcher<T>(
    Func<string, CancellationToken, Task<IPageSource>> open,
    Func<IPageSource, string, PageLoader<T>> createLoader) : IAsyncDisposable where T : class
{
    /// <summary>Parte leída a partir de la cual se prepara el siguiente.</summary>
    public const double Threshold = 0.7;
    /// <summary>Páginas del siguiente que se dejan decodificadas.</summary>
    public const int FirstPages = 3;

    private sealed class Run
    {
        public CancellationTokenSource Cts { get; } = new();
        public IPageSource? Source { get; set; }
    }

    private readonly object _gate = new();
    private Run? _run;
    private string? _path;
    private IPageSource? _ready;

    public PrefetchState State { get; private set; }

    /// <summary>Archivo que se está preparando o ya está listo.</summary>
    public string? Path
    {
        get
        {
            lock (_gate) return _path;
        }
    }

    /// <summary>Termina cuando acaba la precarga en marcha (para las pruebas y para no dejar trabajo suelto).</summary>
    public Task Completion { get; private set; } = Task.CompletedTask;

    /// <summary>¿Toca preparar el siguiente? Solo si lo hay y ya se leyó <see cref="Threshold"/> del actual.</summary>
    public static bool ShouldStart(double progress, bool hasNext) => hasNext && progress >= Threshold;

    /// <summary>
    /// Prepara <paramref name="path"/> (si no está ya en marcha o listo): lo abre y decodifica sus primeras páginas con
    /// <paramref name="request"/>. Devuelve si se empezó.
    /// </summary>
    public bool Request(string path, Func<int, PageLoader<T>.Request> request)
    {
        Run run;
        lock (_gate)
        {
            if (string.Equals(_path, path, StringComparison.OrdinalIgnoreCase) && State is PrefetchState.Running or PrefetchState.Ready or PrefetchState.Failed)
                return false;
            CancelLocked();
            _path = path;
            run = _run = new Run();
            State = PrefetchState.Running;
        }
        Completion = Task.Run(() => RunAsync(run, path, request));
        return true;
    }

    /// <summary>El archivo ya abierto (quien lo recibe lo cierra), o null si no es el preparado o aún no está listo.</summary>
    public IPageSource? Take(string path)
    {
        lock (_gate)
        {
            if (State != PrefetchState.Ready || !string.Equals(_path, path, StringComparison.OrdinalIgnoreCase)) return null;
            var source = _ready;
            _ready = null;
            _path = null;
            _run = null;
            State = PrefetchState.Idle;
            return source;
        }
    }

    /// <summary>Cancela lo que esté en marcha y cierra lo preparado (al pasar a otro archivo o cerrar el lector).</summary>
    public void Cancel()
    {
        lock (_gate) CancelLocked();
    }

    private void CancelLocked()
    {
        var had = State is PrefetchState.Running or PrefetchState.Ready;
        _run?.Cts.Cancel();
        _run = null;
        _path = null;
        if (_ready is { } ready)
        {
            _ready = null;
            _ = ready.DisposeAsync().AsTask();
        }
        State = had ? PrefetchState.Cancelled : PrefetchState.Idle;
    }

    private async Task RunAsync(Run run, string path, Func<int, PageLoader<T>.Request> request)
    {
        var token = run.Cts.Token;
        IPageSource? source = null;
        try
        {
            source = await open(path, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var loader = createLoader(source, path);
            try
            {
                var tasks = Enumerable.Range(0, Math.Min(FirstPages, source.Count))
                    .Select(i => loader.GetAsync(request(i), LoadPriority.Background, token));
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            finally
            {
                await loader.DisposeAsync(disposeSource: false).ConfigureAwait(false);
            }
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                _ready = source;
                source = null;
                State = PrefetchState.Ready;
            }
        }
        catch (OperationCanceledException)
        {
            // se pidió otro o se cerró: lo abierto se cierra abajo
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
        {
            lock (_gate)
            {
                if (ReferenceEquals(_run, run)) State = PrefetchState.Failed;
            }
        }
        finally
        {
            if (source is not null) await source.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Cancel();
        try { await Completion.ConfigureAwait(false); }
        catch (Exception e) when (e is OperationCanceledException or IOException) { }
    }
}
