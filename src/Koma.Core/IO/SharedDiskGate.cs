namespace Koma.Core.IO;

/// <summary>
/// Los turnos de un disco compartidos por todos los procesos de Koma del usuario (R-17): Manga, Series y el Compresor
/// no leen a la vez el mismo disco mecánico aunque cada uno tenga su propio <see cref="DiskGate"/>. Los cupos son los
/// mismos (HDD 1, SSD 8) y las escrituras pasan primero también entre procesos.
/// </summary>
/// <remarks>
/// Funciona como un semáforo con nombre por volumen (<c>Local\Koma.Disk.&lt;volumen&gt;</c>), pero hecho con un mutex con
/// nombre por turno (<c>….0</c>, <c>….1</c>…): un semáforo de Windows no se libera si el proceso que lo tenía se cae, y
/// con un solo turno (disco mecánico) ese disco quedaría bloqueado para todos hasta cerrar Koma entero; un mutex
/// abandonado, en cambio, lo recupera el siguiente que espera. Como un mutex es de un hilo, cada turno tomado vive en un
/// hilo propio del grupo (que se reutiliza y se cierra solo tras un rato sin uso). Las escrituras que esperan se avisan
/// tomando una de las marcas <c>….w0</c>…<c>….w7</c>; los lectores no compiten mientras haya alguna tomada.
/// </remarks>
internal sealed class SharedDiskGate
{
    /// <summary>Marcas de «hay una escritura esperando» (más escrituras a la vez que marcas siguen funcionando, solo sin marca propia).</summary>
    public const int WriterMarks = 8;

    /// <summary>Cada cuánto vuelve a mirar un lector que cedió el paso a una escritura, o que espera turno.</summary>
    private static readonly TimeSpan ReaderRecheck = TimeSpan.FromMilliseconds(40);

    /// <summary>Un hilo del grupo sin trabajo durante este tiempo se cierra.</summary>
    private static readonly TimeSpan IdleLifetime = TimeSpan.FromSeconds(30);

    private readonly Mutex[] _slots;
    private readonly Mutex[] _marks;
    private readonly object _poolLock = new();
    private readonly List<Worker> _idle = [];

    /// <param name="name">Nombre base, p. ej. <c>Local\Koma.Disk.1A2B3C4D</c>.</param>
    /// <param name="slots">Turnos del disco (1 mecánico, 8 SSD).</param>
    public SharedDiskGate(string name, int slots)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(slots, 1);
        Name = name;
        _slots = [.. Enumerable.Range(0, slots).Select(i => new Mutex(false, SlotName(name, i)))];
        _marks = [.. Enumerable.Range(0, WriterMarks).Select(i => new Mutex(false, MarkName(name, i)))];
    }

    public string Name { get; }

    public int Slots => _slots.Length;

    public static string SlotName(string name, int index) => $"{name}.{index}";

    public static string MarkName(string name, int index) => $"{name}.w{index}";

    /// <summary>El turno compartido, o null si el sistema no admite objetos con nombre (o pertenecen a otro usuario o nivel).</summary>
    public static SharedDiskGate? TryCreate(string name, int slots)
    {
        try
        {
            return new SharedDiskGate(name, slots);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException
                                      or PlatformNotSupportedException or ArgumentException)
        {
            return null; // solo dentro del proceso: es lo que había antes
        }
    }

    /// <summary>Espera un turno del disco entre todos los procesos. Se devuelve al desechar el resultado (una sola vez).</summary>
    public Task<IDisposable> EnterAsync(bool write, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var request = new Request(write, ct);
        Worker worker;
        lock (_poolLock)
        {
            if (_idle.Count > 0)
            {
                worker = _idle[^1];
                _idle.RemoveAt(_idle.Count - 1);
            }
            else
            {
                worker = new Worker(this);
            }
        }
        worker.Post(request);
        return request.Acquired.Task;
    }

    /// <summary>¿Hay alguna escritura esperando turno en algún proceso? (Una mirada: puede cambiar enseguida.)</summary>
    internal bool WritersWaiting()
    {
        foreach (var mark in _marks)
        {
            bool free;
            try
            {
                free = mark.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                free = true; // la tenía un proceso que se cayó: ahora es nuestra
            }
            if (!free) return true;
            mark.ReleaseMutex();
        }
        return false;
    }

    /// <summary>En el hilo del turno: lo toma, avisa a quien lo pidió, espera a que lo devuelva y lo suelta.</summary>
    private void Serve(Request request)
    {
        var mark = request.Write ? TryTakeMark() : -1;
        int slot;
        try
        {
            slot = request.Write ? WaitSlot(request.Token, Timeout.InfiniteTimeSpan) : WaitSlotAsReader(request.Token);
        }
        catch (OperationCanceledException)
        {
            request.Acquired.TrySetCanceled(request.Token);
            return;
        }
        finally
        {
            if (mark >= 0) _marks[mark].ReleaseMutex();
        }
        request.Acquired.TrySetResult(new Lease(request));
        request.Released.Wait();
        _slots[slot].ReleaseMutex();
    }

    private int WaitSlotAsReader(CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (WritersWaiting())
            {
                ct.WaitHandle.WaitOne(ReaderRecheck); // cede el paso a la escritura
                continue;
            }
            // Con un tiempo corto: así vuelve a mirar si llegó una escritura mientras esperaba.
            var slot = WaitSlot(ct, ReaderRecheck);
            if (slot >= 0) return slot;
        }
    }

    /// <summary>Índice del turno tomado, o −1 si pasó el tiempo.</summary>
    private int WaitSlot(CancellationToken ct, TimeSpan timeout)
    {
        WaitHandle[] handles = [.. _slots, ct.WaitHandle];
        int index;
        try
        {
            index = WaitHandle.WaitAny(handles, timeout);
        }
        catch (AbandonedMutexException e) when (e.MutexIndex >= 0 && e.MutexIndex < _slots.Length)
        {
            index = e.MutexIndex; // el proceso que lo tenía se cayó: el turno pasa a este hilo
        }
        if (index == WaitHandle.WaitTimeout) return -1;
        if (index == _slots.Length) throw new OperationCanceledException(ct);
        return index;
    }

    private int TryTakeMark()
    {
        try
        {
            var index = WaitHandle.WaitAny(_marks, 0);
            return index == WaitHandle.WaitTimeout ? -1 : index;
        }
        catch (AbandonedMutexException e) when (e.MutexIndex >= 0)
        {
            return e.MutexIndex;
        }
    }

    /// <summary>El hilo vuelve al grupo para el siguiente turno.</summary>
    private void Return(Worker worker)
    {
        lock (_poolLock) _idle.Add(worker);
    }

    /// <summary>El hilo lleva un rato sin trabajo: sale del grupo, salvo que alguien acabe de elegirlo.</summary>
    private bool Retire(Worker worker)
    {
        lock (_poolLock) return _idle.Remove(worker);
    }

    private sealed class Request(bool write, CancellationToken token)
    {
        public bool Write { get; } = write;
        public CancellationToken Token { get; } = token;
        public TaskCompletionSource<IDisposable> Acquired { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Released { get; } = new(false);
    }

    private sealed class Lease(Request request) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) request.Released.Set();
        }
    }

    /// <summary>Hilo que tiene un turno mientras dura (un mutex solo lo suelta el hilo que lo tomó).</summary>
    private sealed class Worker
    {
        private readonly SharedDiskGate _owner;
        private readonly object _sync = new();
        private Request? _request;

        public Worker(SharedDiskGate owner)
        {
            _owner = owner;
            new Thread(Run, 256 * 1024) { IsBackground = true, Name = "Koma.DiskGate" }.Start();
        }

        public void Post(Request request)
        {
            lock (_sync)
            {
                _request = request;
                Monitor.Pulse(_sync);
            }
        }

        private void Run()
        {
            while (true)
            {
                Request request;
                lock (_sync)
                {
                    while (_request is null)
                    {
                        if (!Monitor.Wait(_sync, IdleLifetime) && _request is null && _owner.Retire(this)) return;
                    }
                    request = _request;
                    _request = null;
                }
                try
                {
                    _owner.Serve(request);
                }
                catch (Exception e)
                {
                    request.Acquired.TrySetException(e);
                }
                _owner.Return(this);
            }
        }
    }
}
