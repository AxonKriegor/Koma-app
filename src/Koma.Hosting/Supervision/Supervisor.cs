using Koma.Contracts;
using Koma.Hosting.Ipc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Koma.Hosting.Supervision;

public enum ModuleState
{
    Stopped,
    Starting,
    Running,

    /// <summary>Se cayó y espera para volver a lanzarlo.</summary>
    Restarting,
    Stopping,

    /// <summary>No arrancó o se cayó sin reinicio automático.</summary>
    Failed,
}

public enum ModuleEventKind
{
    Started,
    Crashed,
    Restarted,
    Stopped,
}

/// <param name="Attempt">Con Restarted/Crashed: intento de reinicio desde la última racha estable.</param>
/// <param name="Delay">Con Restarted: cuánto se esperó antes de relanzar.</param>
public sealed record ModuleEvent(string ModuleId, ModuleEventKind Kind, int? ProcessId, int? ExitCode, int Attempt, TimeSpan? Delay, string? Reason);

/// <summary>Una fila de la pantalla Procesos.</summary>
public sealed record ModuleSnapshot(
    string ModuleId,
    string DisplayName,
    ModuleState State,
    int? ProcessId,
    double? CpuPercent,
    long? MemoryBytes,
    string Priority,
    int Restarts,
    DateTimeOffset? StartedAt,
    ModuleActivity? Activity,
    string? Detail,
    string? LastError);

public sealed class SupervisorOptions
{
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan HeartbeatTimeout { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Latidos perdidos seguidos tras los que se da por colgado y se mata (para reiniciarlo).</summary>
    public int MissedHeartbeatsBeforeKill { get; init; } = 2;

    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan StopTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Si corrió al menos esto antes de caerse, la espera vuelve a empezar en 1 s.</summary>
    public TimeSpan StableRunTime { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>La espera entre reinicios (las pruebas la sustituyen para no esperar de verdad).</summary>
    public Func<TimeSpan, CancellationToken, Task> RestartDelay { get; init; } = Task.Delay;

    public TimeProvider Time { get; init; } = TimeProvider.System;
}

/// <summary>
/// El supervisor del shell (D-13): arranca los módulos bajo demanda, les toma el pulso cada 5 s (Ping + estado), los
/// reinicia con espera creciente (1, 2, 4… máx. 30 s) si se caen o dejan de responder, y los detiene cuando llevan
/// un rato inactivos. Un módulo que sale con código 0 se cerró por su cuenta y no se reinicia. El lanzamiento real
/// (mismo exe, Job Object, prioridad, EcoQoS) es de <see cref="IModuleProcessLauncher"/>.
/// </summary>
public sealed class Supervisor : IAsyncDisposable, IModuleClientSource
{
    private readonly IModuleProcessLauncher _launcher;
    private readonly IModuleConnector _connector;
    private readonly SupervisorOptions _options;
    private readonly ILogger _log;
    private readonly Dictionary<string, Slot> _slots = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _cts = new();
    private bool _disposed;

    public Supervisor(IModuleProcessLauncher launcher, IModuleConnector connector, SupervisorOptions? options = null, ILogger? logger = null)
    {
        _launcher = launcher;
        _connector = connector;
        _options = options ?? new SupervisorOptions();
        _log = logger ?? NullLogger.Instance;
    }

    public event EventHandler<ModuleEvent>? ModuleStarted;
    public event EventHandler<ModuleEvent>? ModuleCrashed;
    public event EventHandler<ModuleEvent>? ModuleRestarted;
    public event EventHandler<ModuleEvent>? ModuleStopped;

    /// <summary>Cualquiera de los cuatro anteriores.</summary>
    public event EventHandler<ModuleEvent>? ModuleEvent;

    /// <summary>Cambió el estado de un módulo (para refrescar la pantalla Procesos).</summary>
    public event EventHandler<string>? StateChanged;

    public IReadOnlyList<string> Modules
    {
        get { lock (_slots) return [.. _slots.Keys]; }
    }

    public void Register(ModulePolicy policy)
    {
        lock (_slots)
        {
            if (_slots.ContainsKey(policy.ModuleId)) throw new InvalidOperationException($"El módulo {policy.ModuleId} ya está registrado.");
            _slots[policy.ModuleId] = new Slot(policy, new RestartBackoff(_options.InitialBackoff, _options.MaxBackoff));
        }
    }

    public ModulePolicy GetPolicy(string moduleId) => Get(moduleId).Policy;

    /// <summary>
    /// El cliente del módulo, arrancándolo si hace falta (bajo demanda). Si está esperando para reiniciarse, adelanta
    /// el reinicio. Cuenta como uso para el cierre por inactividad.
    /// </summary>
    public async Task<IModuleClient> GetClientAsync(string moduleId, CancellationToken cancellationToken = default)
    {
        var slot = Get(moduleId);
        slot.LastUsed = Now;
        while (true)
        {
            Task signal;
            await slot.Gate.WaitAsync(cancellationToken);
            try
            {
                ThrowIfDisposed();
                if (slot.State == ModuleState.Running && slot.Client is { IsConnected: true } ready) return ready;
                if (slot.State is ModuleState.Stopped or ModuleState.Failed)
                {
                    await LaunchLockedAsync(slot, isRestart: false, cancellationToken);
                    return slot.Client!;
                }
                if (slot.State == ModuleState.Restarting) slot.Wake?.Cancel();
                signal = slot.Signal.Task;
            }
            finally
            {
                slot.Gate.Release();
            }
            await signal.WaitAsync(cancellationToken);
        }
    }

    public async Task StartAsync(string moduleId, CancellationToken cancellationToken = default) =>
        await GetClientAsync(moduleId, cancellationToken);

    /// <summary>Lo detiene de forma ordenada (ShutdownAsync; si no sale a tiempo, lo mata). No se reinicia.</summary>
    public Task StopAsync(string moduleId, string reason = "detenido por el usuario", CancellationToken cancellationToken = default) =>
        StopCoreAsync(Get(moduleId), reason, raise: true, cancellationToken);

    /// <summary>Reiniciar desde la pantalla Procesos: detiene y vuelve a lanzar sin espera.</summary>
    public async Task RestartAsync(string moduleId, CancellationToken cancellationToken = default)
    {
        var slot = Get(moduleId);
        await StopCoreAsync(slot, "reinicio pedido", raise: false, cancellationToken);
        await slot.Gate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfDisposed();
            await LaunchLockedAsync(slot, isRestart: true, cancellationToken);
            slot.Restarts++;
            Raise(new ModuleEvent(slot.Policy.ModuleId, ModuleEventKind.Restarted, slot.Process?.Id, null, 0, TimeSpan.Zero, "reinicio pedido"));
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    /// <summary>«Simular caída»: mata el proceso como si hubiera fallado (el supervisor lo reinicia). false si no corría.</summary>
    public bool Kill(string moduleId)
    {
        var process = Get(moduleId).Process;
        if (process is null || process.HasExited) return false;
        _log.LogWarning("Se mata el módulo {Module} (pid {Pid}) a propósito", moduleId, process.Id);
        process.Kill();
        return true;
    }

    public ModuleSnapshot GetSnapshot(string moduleId) => Snapshot(Get(moduleId));

    public IReadOnlyList<ModuleSnapshot> GetSnapshots()
    {
        Slot[] slots;
        lock (_slots) slots = [.. _slots.Values];
        return [.. slots.Select(Snapshot)];
    }

    // ---- Lanzamiento y vigilancia ----

    /// <summary>Con <see cref="Slot.Gate"/> tomado: lanza, conecta y deja un vigilante para ese proceso.</summary>
    private async Task LaunchLockedAsync(Slot slot, bool isRestart, CancellationToken cancellationToken)
    {
        var id = slot.Policy.ModuleId;
        SetState(slot, ModuleState.Starting);
        IModuleProcess? process = null;
        try
        {
            process = _launcher.Start(slot.Policy);
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
            connectCts.CancelAfter(_options.StartTimeout);
            IModuleClient client;
            try
            {
                client = await _connector.ConnectAsync(slot.Policy, process, connectCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_cts.IsCancellationRequested)
            {
                throw new ModuleStartException($"El módulo {id} no abrió su pipe en {_options.StartTimeout.TotalSeconds:0} s.");
            }
            var watchCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            lock (slot.Sync)
            {
                slot.Process = process;
                slot.Client = client;
                slot.StartedAt = Now;
                slot.LastError = null;
                slot.LastStatus = null;
                slot.Cpu.Reset();
                slot.WatchCts = watchCts;
            }
            SetState(slot, ModuleState.Running);
            slot.WatchTask = Task.Run(() => WatchAsync(slot, process, client, watchCts.Token), CancellationToken.None);
            _log.LogInformation("Módulo {Module} en marcha (pid {Pid})", id, process.Id);
            if (!isRestart) Raise(new ModuleEvent(id, ModuleEventKind.Started, process.Id, null, 0, null, null));
        }
        catch (Exception e)
        {
            if (process is not null)
            {
                process.Kill();
                process.Dispose();
            }
            lock (slot.Sync) slot.LastError = e.Message;
            SetState(slot, ModuleState.Failed);
            _log.LogError(e, "No se pudo arrancar el módulo {Module}", id);
            throw;
        }
    }

    /// <summary>Vigila un proceso: latidos e inactividad mientras vive; si se cae, lo reinicia con espera creciente.</summary>
    private async Task WatchAsync(Slot slot, IModuleProcess process, IModuleClient client, CancellationToken ct)
    {
        var id = slot.Policy.ModuleId;
        var exited = process.WaitForExitAsync(CancellationToken.None);
        var missed = 0;
        while (true)
        {
            await Task.WhenAny(exited, Task.Delay(_options.HeartbeatInterval, ct));
            if (ct.IsCancellationRequested) return; // lo está deteniendo StopAsync
            if (exited.IsCompleted) break;
            try
            {
                using var hb = CancellationTokenSource.CreateLinkedTokenSource(ct);
                hb.CancelAfter(_options.HeartbeatTimeout);
                await client.Module.PingAsync(hb.Token).WaitAsync(hb.Token);
                var status = await client.Module.GetStatusAsync(hb.Token).WaitAsync(hb.Token);
                missed = 0;
                lock (slot.Sync) slot.LastStatus = status;
                if (IsIdleTooLong(slot, status))
                {
                    _log.LogInformation("Módulo {Module} inactivo desde {Since}: se detiene", id, status.IdleSince);
                    _ = Task.Run(() => StopCoreAsync(slot, "inactivo", raise: true, CancellationToken.None), CancellationToken.None);
                    return;
                }
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                if (exited.IsCompleted) break;
                missed++;
                _log.LogWarning("Módulo {Module} sin latido ({Missed}/{Max}): {Error}", id, missed, _options.MissedHeartbeatsBeforeKill, e.Message);
                if (missed >= _options.MissedHeartbeatsBeforeKill)
                {
                    _log.LogError("Módulo {Module} (pid {Pid}) no responde: se mata para reiniciarlo", id, process.Id);
                    process.Kill();
                }
            }
        }

        // Se cerró sin que nadie lo pidiera.
        var exitCode = process.ExitCode;
        var ranFor = Now - (slot.StartedAt ?? Now);
        await client.DisposeAsync();
        try
        {
            await slot.Gate.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        try
        {
            if (ct.IsCancellationRequested) return;
            lock (slot.Sync)
            {
                slot.Process = null;
                slot.Client = null;
                slot.LastStatus = null;
            }
            process.Dispose();
            if (exitCode == ExitCodes.Ok)
            {
                _log.LogInformation("Módulo {Module} se cerró por su cuenta", id);
                SetState(slot, ModuleState.Stopped);
                Raise(new ModuleEvent(id, ModuleEventKind.Stopped, process.Id, exitCode, 0, null, "se cerró por su cuenta"));
                return;
            }
            if (ranFor >= _options.StableRunTime) slot.Backoff.Reset();
            lock (slot.Sync) slot.LastError = $"se cayó (código {exitCode})";
            _log.LogError("Módulo {Module} (pid {Pid}) se cayó con código {Code} tras {RanFor}", id, process.Id, exitCode, ranFor);
            SetState(slot, slot.Policy.AutoRestart ? ModuleState.Restarting : ModuleState.Failed);
            Raise(new ModuleEvent(id, ModuleEventKind.Crashed, process.Id, exitCode, slot.Backoff.Attempt, null, "se cayó"));
            if (!slot.Policy.AutoRestart) return;
        }
        finally
        {
            slot.Gate.Release();
        }

        while (true)
        {
            var delay = slot.Backoff.Next();
            var attempt = slot.Backoff.Attempt;
            using (var wake = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                slot.Wake = wake;
                _log.LogInformation("Módulo {Module}: reinicio {Attempt} en {Delay}", id, attempt, delay);
                try
                {
                    await _options.RestartDelay(delay, wake.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // alguien lo pidió (GetClientAsync): se adelanta
                }
                finally
                {
                    slot.Wake = null;
                }
            }
            if (ct.IsCancellationRequested) return;
            await slot.Gate.WaitAsync(ct);
            try
            {
                if (ct.IsCancellationRequested || slot.State is not (ModuleState.Restarting or ModuleState.Failed)) return;
                try
                {
                    await LaunchLockedAsync(slot, isRestart: true, ct);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    SetState(slot, ModuleState.Restarting);
                    continue;
                }
                slot.Restarts++;
                Raise(new ModuleEvent(id, ModuleEventKind.Restarted, slot.Process?.Id, null, attempt, delay, "reiniciado por el supervisor"));
                return;
            }
            finally
            {
                slot.Gate.Release();
            }
        }
    }

    private bool IsIdleTooLong(Slot slot, ModuleStatus status)
    {
        if (slot.Policy.IdleTimeout is not { } idle || status.Activity != ModuleActivity.Idle) return false;
        // Otros clientes además del shell (Compartir leyendo la biblioteca, un lector guardando su posición): no está inactivo.
        if (status.Connections > 1) return false;
        var since = status.IdleSince ?? Now;
        if (slot.LastUsed > since) since = slot.LastUsed;
        return Now - since >= idle;
    }

    private async Task StopCoreAsync(Slot slot, string reason, bool raise, CancellationToken cancellationToken)
    {
        var id = slot.Policy.ModuleId;
        // Primero el vigilante: así no toma el cerrojo ni reinicia nada mientras se detiene.
        CancellationTokenSource? watchCts;
        Task? watchTask;
        lock (slot.Sync)
        {
            watchCts = slot.WatchCts;
            watchTask = slot.WatchTask;
            slot.WatchCts = null;
            slot.WatchTask = null;
        }
        if (watchCts is not null) await watchCts.CancelAsync();
        if (watchTask is not null)
        {
            try { await watchTask; }
            catch (OperationCanceledException) { }
            catch (Exception e) { _log.LogDebug(e, "Vigilante de {Module}", id); }
        }
        watchCts?.Dispose();

        await slot.Gate.WaitAsync(cancellationToken);
        try
        {
            // Un lanzamiento que tenía el cerrojo pudo dejar otro vigilante: se cancela sin esperarlo (lo primero
            // que hace al despertar es pedir el cerrojo, y con el token cancelado se va).
            CancellationTokenSource? late;
            lock (slot.Sync)
            {
                late = slot.WatchCts;
                slot.WatchCts = null;
                slot.WatchTask = null;
            }
            if (late is not null) await late.CancelAsync();

            var process = slot.Process;
            var client = slot.Client;
            if (process is null)
            {
                if (slot.State != ModuleState.Stopped) SetState(slot, ModuleState.Stopped);
                return;
            }
            SetState(slot, ModuleState.Stopping);
            if (client is not null)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await client.Module.ShutdownAsync(cts.Token).WaitAsync(cts.Token);
                }
                catch (Exception e)
                {
                    _log.LogDebug(e, "{Module} no atendió ShutdownAsync", id);
                }
            }
            try
            {
                await process.WaitForExitAsync(CancellationToken.None).WaitAsync(_options.StopTimeout, CancellationToken.None);
            }
            catch (TimeoutException)
            {
                _log.LogWarning("Módulo {Module} no se cerró en {Timeout}: se mata", id, _options.StopTimeout);
                process.Kill();
                try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3), CancellationToken.None); }
                catch (TimeoutException) { }
            }
            if (client is not null) await client.DisposeAsync();
            lock (slot.Sync)
            {
                slot.Process = null;
                slot.Client = null;
                slot.LastStatus = null;
            }
            var pid = process.Id;
            var code = process.ExitCode;
            process.Dispose();
            slot.Backoff.Reset();
            SetState(slot, ModuleState.Stopped);
            _log.LogInformation("Módulo {Module} detenido ({Reason})", id, reason);
            if (raise) Raise(new ModuleEvent(id, ModuleEventKind.Stopped, pid, code, 0, null, reason));
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    // ---- Estado ----

    private ModuleSnapshot Snapshot(Slot slot)
    {
        lock (slot.Sync)
        {
            var sample = slot.State == ModuleState.Running ? slot.Process?.Sample() : null;
            var cpu = sample is { } s ? slot.Cpu.Update(s.TotalProcessorTime, Now) : null;
            return new ModuleSnapshot(slot.Policy.ModuleId, slot.Policy.DisplayName, slot.State, slot.Process?.Id, cpu,
                sample?.PrivateBytes, slot.Policy.PriorityText, slot.Restarts, slot.StartedAt, slot.LastStatus?.Activity,
                slot.LastStatus?.Detail, slot.LastError);
        }
    }

    private void SetState(Slot slot, ModuleState state)
    {
        TaskCompletionSource previous;
        lock (slot.Sync)
        {
            if (slot.State == state) return;
            slot.State = state;
            previous = slot.Signal;
            slot.Signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        previous.TrySetResult();
        try { StateChanged?.Invoke(this, slot.Policy.ModuleId); }
        catch (Exception e) { _log.LogWarning(e, "Error en un manejador de StateChanged"); }
    }

    private void Raise(ModuleEvent e)
    {
        var specific = e.Kind switch
        {
            ModuleEventKind.Started => ModuleStarted,
            ModuleEventKind.Crashed => ModuleCrashed,
            ModuleEventKind.Restarted => ModuleRestarted,
            _ => ModuleStopped,
        };
        try
        {
            specific?.Invoke(this, e);
            ModuleEvent?.Invoke(this, e);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Error en un manejador de eventos del supervisor");
        }
    }

    private Slot Get(string moduleId)
    {
        lock (_slots)
        {
            return _slots.TryGetValue(moduleId, out var slot)
                ? slot
                : throw new ArgumentException($"Módulo no registrado: «{moduleId}».", nameof(moduleId));
        }
    }

    private DateTimeOffset Now => _options.Time.GetUtcNow();

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    /// <summary>Detiene todos los módulos de forma ordenada (en paralelo). Lo que quede lo mata el Job Object al cerrarse.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        // Primero se cancelan los vigilantes (ningún reinicio más) y después se cierra cada módulo.
        await _cts.CancelAsync();
        Slot[] slots;
        lock (_slots) slots = [.. _slots.Values];
        await Task.WhenAll(slots.Select(s => StopCoreAsync(s, "cierre de Koma", raise: true, CancellationToken.None)));
        _cts.Dispose();
    }

    private sealed class Slot(ModulePolicy policy, RestartBackoff backoff)
    {
        public ModulePolicy Policy { get; } = policy;
        public RestartBackoff Backoff { get; } = backoff;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public Lock Sync { get; } = new();
        public CpuMeter Cpu { get; } = new();

        public ModuleState State { get; set; } = ModuleState.Stopped;
        public TaskCompletionSource Signal { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IModuleProcess? Process { get; set; }
        public IModuleClient? Client { get; set; }
        public CancellationTokenSource? WatchCts { get; set; }
        public Task? WatchTask { get; set; }
        public CancellationTokenSource? Wake { get; set; }
        public int Restarts { get; set; }
        public DateTimeOffset? StartedAt { get; set; }
        public DateTimeOffset LastUsed { get; set; }
        public ModuleStatus? LastStatus { get; set; }
        public string? LastError { get; set; }
    }
}
