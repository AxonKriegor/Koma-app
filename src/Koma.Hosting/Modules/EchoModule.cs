using Koma.Contracts;
using Koma.Hosting.Ipc;
using Microsoft.Extensions.DependencyInjection;

namespace Koma.Hosting.Modules;

/// <summary>
/// Módulo de prueba (<c>--module echo</c>): demuestra el modelo de procesos sin depender de ningún módulo real. Lo
/// usan el selftest, la pantalla Procesos («Simular caída») y las pruebas de IPC.
/// </summary>
public sealed class EchoModuleHost : IModuleHost
{
    public string Id => ModuleIds.Echo;

    public TimeSpan? DefaultIdleTimeout => null;

    public void ConfigureServices(IServiceCollection services, AppPaths paths) => services.AddSingleton<EchoService>();

    public IEnumerable<RpcTarget> CreateRpcTargets(IServiceProvider services) =>
        [RpcTarget.For<IEchoService>(services.GetRequiredService<EchoService>())];

    public Task StartAsync(IServiceProvider services, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(IServiceProvider services, CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed class EchoService(ModuleWorkTracker work, IModuleNotifier notifier) : IEchoService
{
    public Task<string> EchoAsync(string text, CancellationToken cancellationToken = default) => Task.FromResult(text);

    public async Task<int> CountAsync(int count, int delayMilliseconds, CancellationToken cancellationToken = default)
    {
        using var _ = work.BeginWork($"contando hasta {count}");
        var done = 0;
        for (var i = 1; i <= count; i++)
        {
            if (delayMilliseconds > 0) await Task.Delay(delayMilliseconds, cancellationToken);
            done = i;
            await notifier.ProgressAsync(new ProgressNotification(ModuleIds.Echo, "cuenta", null, i, count, $"{i} de {count}"));
        }
        return done;
    }
}
