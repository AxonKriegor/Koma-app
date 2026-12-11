using Koma.Contracts;
using Koma.Contracts.Server;
using Koma.Core;
using Koma.Hosting;
using Koma.Hosting.Ipc;
using Koma.Hosting.Modules;
using Koma.Hosting.Paths;
using Koma.Server.Epub;
using Koma.Server.Library;
using Koma.Server.Progress;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Koma.Server;

/// <summary>
/// El módulo Compartir en su propio proceso (<c>Koma.exe --module server</c>, D-13): Kestrel en la red local, exportaciones
/// y progreso. No tiene base: lee la biblioteca por IPC del módulo Manga y guarda sus ajustes en <c>share.json</c>. Con el
/// servidor encendido el módulo está «ocupado» y no se cierra; apagado, se cierra tras <see cref="DefaultIdleTimeout"/> sin
/// clientes.
/// </summary>
public sealed class ServerModuleHost : IModuleHost
{
    public string Id => ModuleIds.Server;

    /// <summary>Solo cuenta con el servidor apagado (encendido, el módulo está ocupado).</summary>
    public TimeSpan? DefaultIdleTimeout => TimeSpan.FromMinutes(2);

    public void ConfigureServices(IServiceCollection services, AppPaths paths) => services.AddKomaShare(paths);

    public IEnumerable<RpcTarget> CreateRpcTargets(IServiceProvider services) =>
        [RpcTarget.For<IShareService>(services.GetRequiredService<ShareService>())];

    public Task StartAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        services.GetRequiredService<ShareService>().StartIfEnabledAsync();

    public async Task StopAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        await services.GetRequiredService<ShareService>().StopServerAsync();
        await services.GetRequiredService<MangaModuleConnection>().DisposeAsync();
    }
}

public static class ShareServiceCollectionExtensions
{
    /// <summary>
    /// Compartir: ajustes (<c>share.json</c> en la carpeta de datos), conexión con el módulo Manga, lectura del disco,
    /// servidor, EPUB y progreso. Necesita <see cref="ModuleWorkTracker"/> e <see cref="IModuleNotifier"/> (los pone
    /// <see cref="ModuleHostRunner"/>).
    /// </summary>
    public static IServiceCollection AddKomaShare(this IServiceCollection services, AppPaths paths)
    {
        services.AddSingleton<IClock, SystemClock>();
        services.AddSingleton<IShareSettingsStore>(_ => new JsonShareSettingsStore(Path.Combine(paths.DataDirectory, ShareSettings.FileName)));
        services.AddSingleton<ShareSettingsService>();
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<ShareSettingsService>();
            return new ShareAuth(() => settings.Current);
        });
        services.AddSingleton<ShareDevices>();
        services.AddSingleton(sp => new MangaModuleConnection(sp.GetRequiredService<ILogger<MangaModuleConnection>>()));
        services.AddSingleton<IShareLibrary>(sp => new MangaShareLibrary(sp.GetRequiredService<MangaModuleConnection>().Manga,
            sp.GetRequiredService<ILogger<MangaShareLibrary>>()));
        // Portadas: además de la biblioteca, la carpeta de datos (caché de portadas y portadas propias del módulo Manga).
        services.AddSingleton(new ShareContentOptions([paths.DataDirectory]));
        services.AddSingleton<ShareContent>();
        services.AddSingleton<ShareHandler>();
        services.AddSingleton<ShareServer>();
        services.AddSingleton(PathEnvironment.For(paths));
        services.AddSingleton<ShareExportFolder>();
        services.AddSingleton<EpubExportService>();
        services.AddSingleton<ProgressTransferService>();
        services.AddSingleton<ShareService>();
        return services;
    }
}
