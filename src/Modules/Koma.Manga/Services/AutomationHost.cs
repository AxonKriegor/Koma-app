using Microsoft.Extensions.DependencyInjection;
using Koma.Manga.Engine;
using Koma.Net;
using Koma.Manga.Services;

namespace Koma.Manga.Services;

/// <summary>
/// Descargas y mantenimiento automáticos: horario y límite de velocidad, reglas por serie, fuente de respaldo, vigilancia de
/// las fuentes (el aviso de versión nueva es del shell en Koma). Se arranca una vez, antes que las colas del motor.
/// </summary>
public sealed class AutomationHost(DownloadAutomation automation, DownloadEngine engine, SourceNetwork network, SourceWatchService watch)
{
    private int _started;

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        automation.Attach();
        // El límite de velocidad lo decide el motor: el de la franja del horario o el general.
        network.Bandwidth.SetSource(() => engine.SpeedLimitBps);
        watch.Start();
    }
}

public static class AutomationRegistration
{
    /// <summary>Servicios de descargas y mantenimiento automáticos (una línea en <see cref="MangaServices"/>).</summary>
    public static IServiceCollection AddMngAutomation(this IServiceCollection services)
    {
        services.AddSingleton<DownloadAutomation>();
        services.AddSingleton<SourceWatchService>();
        services.AddSingleton<OptimizeService>();
        services.AddSingleton<SeriesRulesService>();
        services.AddSingleton<AutomationHost>();
        return services;
    }
}
