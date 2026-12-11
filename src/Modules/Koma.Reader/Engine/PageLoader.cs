using System.IO;
using Koma.Formats;

namespace Koma.Reader.Engine;

/// <summary>Urgencia de una página: lo que se ve primero; la precarga, cuando haya tiempo.</summary>
public enum LoadPriority
{
    /// <summary>Lo que se está mirando: se adelanta a todo lo que espera.</summary>
    Visible = 0,
    /// <summary>La vista siguiente y la otra (N+1, N+2).</summary>
    Prefetch = 1,
    /// <summary>Miniaturas, proporciones, el archivo siguiente.</summary>
    Background = 2,
}

/// <summary>
/// Carga las páginas de un <see cref="IPageSource"/> fuera del hilo de la interfaz: lee la página (el origen pide turno
/// de disco a <c>DiskGate</c> y nunca lee el archivo entero), la decodifica al tamaño pedido y la guarda en la caché.
/// Hay pocos trabajadores (la decodificación usa la CPU; el disco va de a uno) y una cola por urgencia: pasar de página
/// adelanta la nueva a toda la precarga pendiente, y la precarga que ya no hace falta se descarta
/// (<see cref="CancelPending"/>). Dos peticiones de la misma página comparten el trabajo.
/// </summary>
/// <typeparam name="T">Lo que se guarda (en la interfaz, la imagen congelada; en las pruebas, la página decodificada).</typeparam>
public sealed class PageLoader<T> : IAsyncDisposable where T : class
{
    /// <summary>Una petición: página, alto máximo (0 = original) y recorte.</summary>
    public readonly record struct Request(int Index, int MaxHeight, CropMode Crop);

    private sealed class Job(Request request, LoadPriority priority, long seq)
    {
        public Request Request { get; } = request;
        public LoadPriority Priority { get; set; } = priority;
        public long Seq { get; } = seq;
        public TaskCompletionSource<T?> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Started { get; set; }
        public bool Dropped { get; set; }
    }

    private readonly IPageSource _source;
    private readonly string _sourceKey;
    private readonly DecodedPageCache<T> _cache;
    private readonly Func<byte[], Request, T?> _decode;
    private readonly Func<T, long> _cost;
    private readonly Func<T, int> _height;
    private readonly Func<T, bool> _full;
    private readonly object _gate = new();
    private readonly PriorityQueue<Job, (int, long)> _queue = new();
    private readonly Dictionary<(int, CropMode), Job> _pending = [];
    private readonly SemaphoreSlim _signal = new(0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task[] _workers;
    private long _seq;
    private bool _closed;

    /// <param name="sourceKey">Identifica el origen en la caché (la ruta del archivo).</param>
    /// <param name="decode">Bytes de la página → imagen (en un hilo de trabajo); null si no se pudo.</param>
    /// <param name="height">Alto decodificado de una imagen (para saber si basta).</param>
    /// <param name="fullResolution">La imagen ya es la original (basta siempre).</param>
    /// <param name="workers">Decodificaciones a la vez.</param>
    public PageLoader(IPageSource source, string sourceKey, DecodedPageCache<T> cache, Func<byte[], Request, T?> decode, Func<T, long> cost,
        Func<T, int> height, Func<T, bool> fullResolution, int workers = 0)
    {
        _source = source;
        _sourceKey = sourceKey;
        _cache = cache;
        _decode = decode;
        _cost = cost;
        _height = height;
        _full = fullResolution;
        workers = workers > 0 ? workers : Math.Clamp(Environment.ProcessorCount / 2, 2, 4);
        _workers = Enumerable.Range(0, workers).Select(_ => Task.Run(WorkAsync)).ToArray();
    }

    public IPageSource Source => _source;

    public DecodedPageCache<T> Cache => _cache;

    /// <summary>Páginas leídas y decodificadas (para las pruebas de rendimiento).</summary>
    public int Decoded => Volatile.Read(ref _decoded);
    private int _decoded;

    /// <summary>Lo que ya está en la caché y basta para ese alto, sin esperar; null si no.</summary>
    public T? Peek(Request r)
    {
        if (!_cache.TryGet(DecodedPageCache<T>.KeyOf(_sourceKey, r.Index, r.Crop), out var hit)) return null;
        return Enough(hit, r.MaxHeight) ? hit : null;
    }

    /// <summary>
    /// La página, de la caché o decodificada. Cancelar <paramref name="ct"/> solo deja de esperar: el trabajo sigue si otro
    /// lo espera (o termina en la caché).
    /// </summary>
    public Task<T?> GetAsync(Request r, LoadPriority priority = LoadPriority.Visible, CancellationToken ct = default)
    {
        if ((uint)r.Index >= (uint)_source.Count) return Task.FromResult<T?>(null);
        if (Peek(r) is { } hit) return Task.FromResult<T?>(hit);
        Job job;
        lock (_gate)
        {
            if (_closed) return Task.FromResult<T?>(null);
            if (_pending.TryGetValue((r.Index, r.Crop), out var existing) && !existing.Dropped
                && (existing.Request.MaxHeight == 0 ? r.MaxHeight >= 0 : r.MaxHeight > 0 && existing.Request.MaxHeight >= r.MaxHeight))
            {
                // Ya pedida a ese tamaño o mayor: si ahora es más urgente, se adelanta.
                if (!existing.Started && priority < existing.Priority)
                {
                    existing.Priority = priority;
                    _queue.Enqueue(existing, ((int)priority, existing.Seq));
                    _signal.Release();
                }
                job = existing;
            }
            else
            {
                job = new Job(r, priority, ++_seq);
                _pending[(r.Index, r.Crop)] = job;
                _queue.Enqueue(job, ((int)priority, job.Seq));
                _signal.Release();
            }
        }
        return ct.CanBeCanceled ? job.Done.Task.WaitAsync(ct) : job.Done.Task;
    }

    /// <summary>Pide una página para tenerla lista (sin esperarla).</summary>
    public void Prefetch(Request r, LoadPriority priority = LoadPriority.Prefetch) =>
        _ = GetAsync(r, priority).ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);

    /// <summary>Descarta lo que espera en la cola con esta urgencia o menos (la precarga de una vista que ya no toca).</summary>
    public void CancelPending(LoadPriority from = LoadPriority.Prefetch)
    {
        lock (_gate)
        {
            foreach (var (key, job) in _pending.ToList())
            {
                if (job.Started || job.Priority < from) continue;
                job.Dropped = true;
                _pending.Remove(key);
                job.Done.TrySetResult(null);
            }
        }
    }

    private bool Enough(T value, int maxHeight) => _full(value) || maxHeight > 0 && _height(value) >= maxHeight * 0.95;

    private async Task WorkAsync()
    {
        var token = _stop.Token;
        while (true)
        {
            try { await _signal.WaitAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            Job? job = null;
            lock (_gate)
            {
                // La cola puede tener la misma tarea dos veces (se adelantó) o tareas ya descartadas.
                while (_queue.TryDequeue(out var j, out _))
                {
                    if (j.Started || j.Dropped) continue;
                    j.Started = true;
                    job = j;
                    break;
                }
            }
            if (job is null) continue;
            await RunAsync(job, token).ConfigureAwait(false);
        }
    }

    private async Task RunAsync(Job job, CancellationToken token)
    {
        var r = job.Request;
        T? result = null;
        try
        {
            if (Peek(r) is { } hit)
            {
                result = hit;
            }
            else
            {
                byte[] bytes;
                await using (var s = await _source.OpenAsync(r.Index, token).ConfigureAwait(false))
                {
                    bytes = s is MemoryStream ms && ms.TryGetBuffer(out var seg) && seg.Offset == 0 && seg.Count == seg.Array!.Length
                        ? seg.Array
                        : await ReadAllAsync(s, token).ConfigureAwait(false);
                }
                result = _decode(bytes, r);
                Interlocked.Increment(ref _decoded);
                if (result is not null) _cache.Add(DecodedPageCache<T>.KeyOf(_sourceKey, r.Index, r.Crop), result, _cost(result));
            }
            job.Done.TrySetResult(result);
        }
        catch (OperationCanceledException)
        {
            job.Done.TrySetResult(null);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ObjectDisposedException
                                      or FileNotFoundException or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            job.Done.TrySetException(e);
        }
        finally
        {
            lock (_gate)
            {
                if (_pending.TryGetValue((r.Index, r.Crop), out var current) && ReferenceEquals(current, job)) _pending.Remove((r.Index, r.Crop));
            }
        }
    }

    private static async Task<byte[]> ReadAllAsync(Stream s, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        await s.CopyToAsync(ms, ct).ConfigureAwait(false);
        return ms.ToArray();
    }

    /// <summary>Detiene los trabajadores (lo que está a medias termina) y cierra el origen si <paramref name="disposeSource"/>.</summary>
    public async ValueTask DisposeAsync() => await DisposeAsync(disposeSource: true);

    public async ValueTask DisposeAsync(bool disposeSource)
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
        }
        _stop.Cancel();
        CancelPending(LoadPriority.Visible);
        try { await Task.WhenAll(_workers).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
        catch (TimeoutException) { }
        if (disposeSource) await _source.DisposeAsync().ConfigureAwait(false);
        _stop.Dispose();
        _signal.Dispose();
    }
}
