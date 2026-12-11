using Koma.Contracts;
using Koma.Hosting.Ipc;
using Microsoft.Extensions.DependencyInjection;

namespace Koma.Hosting.Modules;

/// <summary>
/// Lo que aporta un módulo a su propio proceso (<c>Koma.exe --module &lt;id&gt;</c>): sus servicios, el objeto que
/// atiende su contrato y el arranque del motor. El contrato base (<see cref="IModuleService"/>: latido, estado,
/// cierre) lo pone <see cref="ModuleHostRunner"/>; el módulo solo informa si tiene trabajo con
/// <see cref="ModuleWorkTracker"/>. Las bases (<c>IModuleDatabase</c>) llegan con Koma.Data.
/// </summary>
public interface IModuleHost
{
    string Id { get; }

    /// <summary>Cierre por inactividad si no se pasa <c>--idle-timeout</c> (null = nunca por su cuenta).</summary>
    TimeSpan? DefaultIdleTimeout { get; }

    /// <summary>Registra sus servicios. Ya están <see cref="AppPaths"/>, <see cref="ModuleWorkTracker"/>,
    /// <see cref="IModuleNotifier"/> y el registro.</summary>
    void ConfigureServices(IServiceCollection services, AppPaths paths);

    /// <summary>Las interfaces de <c>Koma.Contracts</c> que expone por el pipe, con quién las atiende.</summary>
    IEnumerable<RpcTarget> CreateRpcTargets(IServiceProvider services);

    /// <summary>Motor, watcher, tareas programadas. Se llama con el pipe ya abierto.</summary>
    Task StartAsync(IServiceProvider services, CancellationToken cancellationToken);

    /// <summary>Termina lo que tenga a medias (deja las colas en la base).</summary>
    Task StopAsync(IServiceProvider services, CancellationToken cancellationToken);
}

/// <summary>Notificaciones del módulo hacia sus clientes (el shell).</summary>
public interface IModuleNotifier
{
    Task ProgressAsync(ProgressNotification progress);

    Task NotifyAsync(string method, object? argument);
}

/// <summary>
/// Cuánto trabajo tiene el módulo. Cada operación larga hace <c>using (activity.BeginWork("…"))</c>; sin ninguna
/// en curso el módulo está inactivo, y tras un rato así el supervisor (o él mismo, sin clientes) lo cierra.
/// </summary>
public sealed class ModuleWorkTracker(TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _lock = new();
    private int _busy;
    private DateTimeOffset? _idleSince = (time ?? TimeProvider.System).GetUtcNow();
    private string? _detail;

    public bool IsIdle
    {
        get { lock (_lock) return _busy == 0; }
    }

    public DateTimeOffset? IdleSince
    {
        get { lock (_lock) return _idleSince; }
    }

    /// <summary>Qué está haciendo (la última operación empezada), para la pantalla Procesos.</summary>
    public string? Detail
    {
        get { lock (_lock) return _detail; }
    }

    public event EventHandler? Changed;

    public IDisposable BeginWork(string? detail = null)
    {
        lock (_lock)
        {
            _busy++;
            _idleSince = null;
            _detail = detail;
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return new Work(this);
    }

    private void End()
    {
        lock (_lock)
        {
            if (--_busy > 0) return;
            _busy = 0;
            _idleSince = _time.GetUtcNow();
            _detail = null;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private sealed class Work(ModuleWorkTracker owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.End();
        }
    }
}
