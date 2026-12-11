using Koma.Contracts.Series;
using Koma.Core;
using Koma.Data;
using Koma.Data.Secrets;
using Koma.Hosting;
using Koma.Hosting.Ipc;
using Koma.Hosting.Modules;
using Koma.Hosting.Paths;
using Koma.Metadata;
using Koma.Metadata.AniList;
using Koma.Metadata.Tmdb;
using Koma.Net;
using Koma.Series.Persistence;
using Koma.Series.Playback;
using Koma.Series.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Koma.Series;

/// <summary>
/// Dónde vive todo lo del módulo y qué piezas se pueden sustituir (las pruebas ponen carpetas temporales, red simulada y
/// un lanzador de procesos falso). Lo arma <see cref="SeriesModuleHost"/> a partir de <see cref="AppPaths"/> y de
/// Ajustes › Rutas; nada aquí tiene rutas fijas.
/// </summary>
/// <param name="DataDirectory">Carpeta de datos (series.db y secrets.bin).</param>
/// <param name="BackupsDirectory">Copias de seguridad (D-11: <c>paths.backups</c>).</param>
/// <param name="PostersDirectory">Caché de carátulas (<c>paths.cache</c>\Posters).</param>
public sealed record SeriesModuleOptions(string DataDirectory, string BackupsDirectory, string PostersDirectory)
{
    /// <summary>Carpetas de video de Ajustes › Rutas; null = ninguna (solo las de MediaFolders).</summary>
    public IVideoRootsProvider? VideoRoots { get; init; }

    /// <summary>Red de los metadatos; null = una <see cref="SourceNetwork"/> real con los perfiles de <see cref="MetadataNetworks"/>.</summary>
    public IFetcherProvider? Network { get; init; }

    /// <summary>Secretos (clave de TMDB); null = <c>secrets.bin</c> cifrado con DPAPI en <see cref="DataDirectory"/>.</summary>
    public ISecretStore? Secrets { get; init; }

    public IClock? Clock { get; init; }
    public PlayerLocator? PlayerLocator { get; init; }
    public IProcessLauncher? ProcessLauncher { get; init; }

    /// <summary>Espera de AniList cuando pide pausa (null = real); las pruebas la anulan.</summary>
    public Func<TimeSpan, CancellationToken, Task>? AniListDelay { get; init; }

    public string SecretsFile => Path.Combine(DataDirectory, "secrets.bin");
}

public static class SeriesServiceCollectionExtensions
{
    /// <summary>
    /// Registra series.db (Koma.Data: fábrica de contextos, inicializador, copias y ajustes), los servicios del
    /// módulo y <see cref="SeriesService"/>. Quien llama pone el registro, <see cref="ModuleWorkTracker"/> e
    /// <see cref="IModuleNotifier"/> (en el proceso del módulo, <see cref="ModuleHostRunner"/>).
    /// </summary>
    public static IServiceCollection AddSeriesModule(this IServiceCollection services, SeriesModuleOptions options)
    {
        services.AddSingleton(options);
        services.AddKomaDatabase<SeriesDbContext>(SeriesDatabase.Options(options.DataDirectory, options.BackupsDirectory));
        services.AddSingleton(options.Clock ?? new SystemClock());
        services.AddSingleton(sp => new PosterStore(options.PostersDirectory, sp.GetRequiredService<IClock>()));
        services.AddSingleton(sp => new SeriesSettings(sp.GetRequiredService<SettingsStore<SeriesDbContext>>()));
        services.AddSingleton(options.VideoRoots ?? NoVideoRoots.Instance);
        services.AddSingleton(sp => new CatalogService(sp.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<SeriesDbContext>>(),
            sp.GetRequiredService<PosterStore>(), sp.GetRequiredService<IClock>(), sp.GetRequiredService<SeriesSettings>()));
        services.AddSingleton<TrackingService>();
        services.AddSingleton<PlaybackPositionService>();
        services.AddSingleton(sp => new LibraryService(sp.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<SeriesDbContext>>(),
            sp.GetRequiredService<IClock>(), sp.GetRequiredService<IVideoRootsProvider>(), Logger<LibraryService>(sp)));
        services.AddSingleton(sp => new ScanService(sp.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<SeriesDbContext>>(),
            sp.GetRequiredService<SeriesSettings>(), sp.GetRequiredService<IClock>(), Logger<ScanService>(sp)));
        services.AddSingleton(options.PlayerLocator ?? new PlayerLocator());
        services.AddSingleton(options.ProcessLauncher ?? new ProcessLauncher());
        services.AddSingleton(sp => new PlaybackService(sp.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<SeriesDbContext>>(),
            sp.GetRequiredService<SeriesSettings>(), sp.GetRequiredService<PlayerLocator>(), sp.GetRequiredService<IProcessLauncher>(),
            sp.GetRequiredService<IClock>(), Logger<PlaybackService>(sp), sp.GetService<ModuleWorkTracker>()));
        services.AddSingleton<HistoryService>();
        services.AddSingleton<InsightsService>();

        // Red y metadatos: TMDB (series) y AniList (anime), con el ritmo de cada uno.
        if (options.Network is { } network) services.AddSingleton(network);
        else services.AddSingleton<IFetcherProvider>(sp => new SourceNetwork(NetworkOptions.Default, MetadataNetworks.Profiles($"Koma/{KomaVersion.Current}"),
            sp.GetService<ILoggerFactory>()?.CreateLogger<SourceNetwork>()));
        services.AddSingleton(sp =>
        {
            var net = sp.GetRequiredService<IFetcherProvider>();
            return new TmdbClient(net.For(MetadataNetworks.Tmdb), net.For(MetadataNetworks.TmdbImages));
        });
        services.AddSingleton(sp => new AniListClient(sp.GetRequiredService<IFetcherProvider>().For(MetadataNetworks.AniList),
            sp.GetService<TimeProvider>(), options.AniListDelay));
        services.AddSingleton(options.Secrets ?? new DpapiSecretStore(options.SecretsFile));
        services.AddSingleton(sp => new MetadataService(sp.GetRequiredService<TmdbClient>(), sp.GetRequiredService<ISecretStore>(),
            sp.GetRequiredService<SeriesSettings>(), sp.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<SeriesDbContext>>(),
            sp.GetRequiredService<PosterStore>(), sp.GetRequiredService<IClock>(), Logger<MetadataService>(sp)));
        services.AddSingleton(sp => new AniListService(sp.GetRequiredService<AniListClient>(),
            sp.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<SeriesDbContext>>(), sp.GetRequiredService<IClock>(),
            Logger<AniListService>(sp), sp.GetRequiredService<PosterStore>(), sp.GetRequiredService<IFetcherProvider>().For(MetadataNetworks.AniListImages)));

        services.AddSingleton(sp => new SeriesService(
            sp.GetRequiredService<DatabaseInitializer<SeriesDbContext>>(), sp.GetRequiredService<BackupManager<SeriesDbContext>>(),
            sp.GetRequiredService<SeriesSettings>(), sp.GetRequiredService<CatalogService>(), sp.GetRequiredService<TrackingService>(),
            sp.GetRequiredService<LibraryService>(), sp.GetRequiredService<ScanService>(), sp.GetRequiredService<PlaybackService>(),
            sp.GetRequiredService<PlaybackPositionService>(), sp.GetRequiredService<HistoryService>(), sp.GetRequiredService<InsightsService>(), sp.GetRequiredService<MetadataService>(),
            sp.GetRequiredService<AniListService>(), sp.GetRequiredService<ModuleWorkTracker>(), sp.GetRequiredService<IModuleNotifier>(),
            Logger<SeriesService>(sp),
            new Koma.Metadata.Translation.Translator(sp.GetRequiredService<IFetcherProvider>().For(MetadataNetworks.Translate))));
        services.AddSingleton<ISeriesService>(sp => sp.GetRequiredService<SeriesService>());
        return services;
    }

    private static ILogger<T> Logger<T>(IServiceProvider sp) => sp.GetService<ILoggerFactory>()?.CreateLogger<T>() ?? NullLogger<T>.Instance;
}

/// <summary>
/// Las carpetas de video de Ajustes › Rutas (D-11): <c>paths.video</c> y sus adicionales, leídas del archivo de rutas
/// que escribe el shell (<see cref="AppPaths.PathSettingsFile"/>; más adelante, core.db). Se leen en cada consulta, así
/// un cambio guardado en el shell vale en el siguiente escaneo (o al llamar a <c>ReloadConfiguredFoldersAsync</c>).
/// </summary>
public sealed class PathSettingsVideoRoots(IPathSettingsStore store, PathEnvironment environment) : IVideoRootsProvider
{
    public async Task<IReadOnlyList<string>> GetVideoRootsAsync(CancellationToken ct = default)
    {
        var settings = await store.LoadAsync(ct);
        return new PathResolver(settings, environment).GetAll(PathCategory.Video);
    }
}

/// <summary>
/// El módulo Series en su propio proceso (<c>Koma.exe --module series</c>, D-13): único escritor de series.db. Expone
/// <see cref="ISeriesService"/> por su pipe; al arrancar prepara la base (copia previa, migración, WAL), registra las
/// carpetas de Ajustes › Rutas y hace la copia programada. Se cierra tras 10 min sin trabajo ni clientes.
/// </summary>
public sealed class SeriesModuleHost : IModuleHost
{
    public string Id => SeriesModule.Id;

    public TimeSpan? DefaultIdleTimeout => TimeSpan.FromMinutes(10);

    public void ConfigureServices(IServiceCollection services, AppPaths paths) => services.AddSeriesModule(CreateOptions(paths));

    /// <summary>
    /// Opciones a partir de la carpeta de datos y de Ajustes › Rutas: copias en <c>paths.backups</c>, carátulas en
    /// <c>paths.cache</c>\Posters y las carpetas de video de <c>paths.video</c>.
    /// </summary>
    public static SeriesModuleOptions CreateOptions(AppPaths paths)
    {
        var store = new JsonFilePathSettingsStore(paths.PathSettingsFile);
        var environment = PathEnvironment.For(paths);
        PathSettings settings;
        try { settings = store.LoadAsync().GetAwaiter().GetResult(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            settings = new PathSettings(); // archivo dañado: valores por defecto (el shell avisará al abrir Ajustes › Rutas)
        }
        var resolver = new PathResolver(settings, environment);
        return new SeriesModuleOptions(paths.DataDirectory, Rooted(resolver.Get(PathCategory.Backups), paths.BackupsDirectory),
            Path.Combine(Rooted(resolver.Get(PathCategory.Cache), paths.CacheDirectory), "Posters"))
        {
            VideoRoots = new PathSettingsVideoRoots(store, environment),
        };
    }

    /// <summary>Una ruta de Ajustes que no es completa (dañada) no se usa: se toma la de la carpeta de datos.</summary>
    private static string Rooted(string path, string fallback) => Path.IsPathFullyQualified(path) ? path : fallback;

    public IEnumerable<RpcTarget> CreateRpcTargets(IServiceProvider services) =>
        [RpcTarget.For<ISeriesService>(services.GetRequiredService<SeriesService>())];

    public async Task StartAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var series = services.GetRequiredService<SeriesService>();
        var log = services.GetService<ILoggerFactory>()?.CreateLogger<SeriesModuleHost>() ?? NullLogger<SeriesModuleHost>.Instance;
        using (services.GetRequiredService<ModuleWorkTracker>().BeginWork("preparando series.db"))
            await series.InitializeAsync();
        // La copia programada no retrasa el arranque.
        _ = Task.Run(async () =>
        {
            try { await series.RunScheduledBackupAsync(cancellationToken); }
            catch (Exception e) when (e is not OperationCanceledException) { log.LogWarning(e, "No se pudo hacer la copia programada de series.db"); }
        }, CancellationToken.None);
    }

    public Task StopAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        services.GetRequiredService<SeriesService>().CancelWork();
        return Task.CompletedTask;
    }
}
