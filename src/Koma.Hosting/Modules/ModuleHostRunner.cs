using Koma.Contracts;
using Koma.Hosting.Ipc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;

namespace Koma.Hosting.Modules;

/// <summary>
/// Proceso de módulo (<c>Koma.exe --module &lt;id&gt;</c>), sin ventana: toma el mutex <c>Koma.Module.&lt;id&gt;</c> (si ya
/// hay otro, sale con <see cref="ExitCodes.AlreadyRunning"/>), arma sus servicios, abre su pipe con el contrato base
/// más el del módulo, arranca el motor y espera a que le pidan cerrar (<see cref="IModuleService.ShutdownAsync"/>) o a
/// quedarse inactivo y sin clientes el tiempo de <c>--idle-timeout</c>.
/// </summary>
public static class ModuleHostRunner
{
    public static string MutexName(string moduleId) => @"Local\Koma.Module." + moduleId;

    /// <summary>
    /// Bloquea hasta que el módulo termina; devuelve el código de salida. Se llama desde el hilo principal: el mutex
    /// se toma y se suelta en el mismo hilo.
    /// </summary>
    public static int Run(IModuleHost host, AppPaths paths, LaunchOptions options, CancellationToken cancellationToken = default)
    {
        using var mutex = new Mutex(initiallyOwned: true, MutexName(host.Id), out var first);
        if (!first)
        {
            Log.Warning("Ya hay un proceso del módulo {Module}; este se cierra", host.Id);
            return ExitCodes.AlreadyRunning;
        }
        try
        {
            return RunCoreAsync(host, paths, options.IdleTimeout ?? host.DefaultIdleTimeout, cancellationToken).GetAwaiter().GetResult();
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    private static async Task<int> RunCoreAsync(IModuleHost host, AppPaths paths, TimeSpan? idleTimeout, CancellationToken ct)
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders().AddSerilog(dispose: false));
        services.AddSingleton(paths);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<ModuleWorkTracker>();
        services.AddSingleton<ModuleNotifier>();
        services.AddSingleton<IModuleNotifier>(sp => sp.GetRequiredService<ModuleNotifier>());
        host.ConfigureServices(services, paths);

        await using var provider = services.BuildServiceProvider();
        var log = provider.GetRequiredService<ILoggerFactory>().CreateLogger("Koma.Module." + host.Id);
        var work = provider.GetRequiredService<ModuleWorkTracker>();
        var shutdown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedAt = DateTimeOffset.UtcNow;

        RpcServer? server = null;
        var baseTarget = new ModuleServiceTarget(host.Id, work, () => server?.ConnectionCount ?? 0, startedAt, () => shutdown.TrySetResult());
        try
        {
            server = new RpcServer(PipeNames.ForModule(host.Id), host.Id,
                [RpcTarget.For<IModuleService>(baseTarget), .. host.CreateRpcTargets(provider)], log);
            var lastClientChange = DateTimeOffset.UtcNow;
            server.ConnectionsChanged += (_, _) => lastClientChange = DateTimeOffset.UtcNow;
            provider.GetRequiredService<ModuleNotifier>().Attach(server);
            server.Start();
            await host.StartAsync(provider, ct);
            log.LogInformation("Módulo {Module} listo (pid {Pid}, contrato {Contract}, pipe {Pipe}, inactividad {Idle})",
                host.Id, Environment.ProcessId, ContractInfo.Version, server.PipeName, idleTimeout?.ToString() ?? "sin límite");

            var reason = await WaitForEndAsync(shutdown.Task, work, server, () => lastClientChange, idleTimeout, ct);
            log.LogInformation("Módulo {Module} se cierra: {Reason}", host.Id, reason);

            using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await host.StopAsync(provider, stopCts.Token); }
            catch (Exception e) { log.LogWarning(e, "Al detener el módulo {Module}", host.Id); }
            // Que la respuesta a ShutdownAsync llegue antes de cortar el pipe.
            await Task.Delay(150, CancellationToken.None);
            return ExitCodes.Ok;
        }
        catch (Exception e)
        {
            log.LogCritical(e, "El módulo {Module} falló", host.Id);
            return ExitCodes.Error;
        }
        finally
        {
            if (server is not null) await server.DisposeAsync();
        }
    }

    private static async Task<string> WaitForEndAsync(Task shutdown, ModuleWorkTracker work, RpcServer server,
        Func<DateTimeOffset> lastClientChange, TimeSpan? idleTimeout, CancellationToken ct)
    {
        var tick = idleTimeout is { } t ? TimeSpan.FromMilliseconds(Math.Clamp(t.TotalMilliseconds / 4, 100, 5000)) : Timeout.InfiniteTimeSpan;
        while (true)
        {
            var done = await Task.WhenAny(shutdown, Task.Delay(tick, ct));
            if (done == shutdown) return "lo pidió un cliente";
            if (ct.IsCancellationRequested) return "cancelado";
            if (idleTimeout is not { } idle || !work.IsIdle || server.ConnectionCount > 0) continue;
            var since = work.IdleSince ?? DateTimeOffset.UtcNow;
            var last = lastClientChange();
            if (last > since) since = last;
            if (DateTimeOffset.UtcNow - since >= idle) return $"inactivo y sin clientes durante {idle}";
        }
    }
}

/// <summary>El contrato base que atiende todo módulo.</summary>
internal sealed class ModuleServiceTarget(string moduleId, ModuleWorkTracker work, Func<int> connections, DateTimeOffset startedAt,
    Action requestShutdown) : IModuleService
{
    public Task<PingReply> PingAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new PingReply(moduleId, Environment.ProcessId, DateTimeOffset.UtcNow));

    public Task<ModuleStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new ModuleStatus(moduleId, Environment.ProcessId, work.IsIdle ? ModuleActivity.Idle : ModuleActivity.Busy,
            work.IdleSince, ContractInfo.Version, KomaVersion.Current, startedAt, connections(), work.Detail));

    public Task ShutdownAsync(CancellationToken cancellationToken = default)
    {
        requestShutdown();
        return Task.CompletedTask;
    }
}

/// <summary><see cref="IModuleNotifier"/> sobre el <see cref="RpcServer"/> del proceso.</summary>
internal sealed class ModuleNotifier : IModuleNotifier
{
    private RpcServer? _server;

    public void Attach(RpcServer server) => _server = server;

    public Task ProgressAsync(ProgressNotification progress) => _server?.NotifyProgressAsync(progress) ?? Task.CompletedTask;

    public Task NotifyAsync(string method, object? argument) => _server?.NotifyAsync(method, argument) ?? Task.CompletedTask;
}
