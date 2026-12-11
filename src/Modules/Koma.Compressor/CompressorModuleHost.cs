using System.Diagnostics;
using System.Runtime;
using Koma.Compressor.Engine;
using Koma.Contracts;
using Koma.Contracts.Compressor;
using Koma.Hosting;
using Koma.Hosting.Ipc;
using Koma.Hosting.Modules;
using Koma.Hosting.Supervision;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Koma.Compressor;

/// <summary>
/// El módulo Compresor en su propio proceso (<c>Koma.exe --module compressor</c>, D-13): la tubería de CBZ con todos los
/// núcleos, pero con prioridad por debajo de lo normal y en modo eficiencia (EcoQoS), así el equipo sigue respondiendo.
/// Los ayudantes <c>--pdf-render</c> se lanzan desde aquí (cuelgan de este proceso y de su Job Object).
/// </summary>
/// <remarks>
/// El supervisor ya lo arranca con esa prioridad, EcoQoS y GC de servidor (<c>ModulePolicy</c>); aquí se vuelve a pedir la
/// prioridad y EcoQoS por si se lanzó a mano. El GC de servidor solo se puede elegir al arrancar el proceso
/// (<c>DOTNET_gcServer=1</c>, lo pone el supervisor): se deja anotado en el registro.
/// </remarks>
public sealed class CompressorModuleHost(CompressorSettings? settings = null) : IModuleHost
{
    public string Id => ModuleIds.Compressor;

    /// <summary>Se cierra solo al terminar la cola y quedar sin clientes (el supervisor usa el mismo valor).</summary>
    public TimeSpan? DefaultIdleTimeout => TimeSpan.FromMinutes(2);

    public void ConfigureServices(IServiceCollection services, AppPaths paths)
    {
        services.AddSingleton(_ => settings ?? CompressorSettings.FromPaths(paths));
        services.AddSingleton(sp => new CompressorEngine(sp.GetRequiredService<CompressorSettings>(), sp.GetService<ModuleWorkTracker>(),
            sp.GetService<ILoggerFactory>()?.CreateLogger("Koma.Compressor")));
        services.AddSingleton(sp => new CompressorService(sp.GetRequiredService<CompressorEngine>(), sp.GetService<ModuleWorkTracker>()));
    }

    public IEnumerable<RpcTarget> CreateRpcTargets(IServiceProvider services) =>
        [RpcTarget.For<ICompressorService>(services.GetRequiredService<CompressorService>())];

    public Task StartAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var engine = services.GetRequiredService<CompressorEngine>();
        // El progreso va a los clientes como notificación (sin esperar: la cola no se frena por un cliente lento).
        if (services.GetService<IModuleNotifier>() is { } notifier) engine.Notified += n => _ = notifier.ProgressAsync(n);
        var log = services.GetService<ILoggerFactory>()?.CreateLogger("Koma.Compressor");
        var (priority, eco) = LowerPriority();
        log?.LogInformation("Compresor: prioridad {Priority}, modo eficiencia {Eco}, GC de servidor {ServerGc}, {Cores} núcleos, ayudante PDF {Helper}",
            priority, eco ? "sí" : "no", GCSettings.IsServerGC ? "sí" : "no", Environment.ProcessorCount, engine.Settings.PdfHelperExe ?? "(en este proceso)");
        return Task.CompletedTask;
    }

    public Task StopAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        services.GetRequiredService<CompressorEngine>().StopAsync(cancellationToken);

    /// <summary>Por debajo de lo normal y EcoQoS (Windows 11); devuelve lo que quedó.</summary>
    internal static (ProcessPriorityClass Priority, bool EcoQoS) LowerPriority()
    {
        using var self = Process.GetCurrentProcess();
        try
        {
            if (self.PriorityClass is ProcessPriorityClass.Normal or ProcessPriorityClass.AboveNormal or ProcessPriorityClass.High)
                self.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // se queda como está
        }
        var eco = ProcessTuning.TryEnableEcoQoS(self);
        return (self.PriorityClass, eco);
    }
}
