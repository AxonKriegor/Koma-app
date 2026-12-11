using Koma.Core;
using Koma.Data;
using Koma.Manga.Catalog;
using Koma.Manga.Engine;
using Koma.Manga.Library;
using Koma.Manga.Persistence;
using Koma.Manga.Persistence.CompiledModel;
using Koma.Manga.Reading;
using Koma.Manga.Services;
using Koma.Manga.Sources;
using Koma.Metadata;
using Koma.Metadata.AniList;
using Koma.Metadata.MangaDex;
using Koma.Metadata.MangaUpdates;
using Koma.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Koma.Manga;

/// <summary>Lo que se puede cambiar al armar el módulo (las pruebas: red y fuentes simuladas, sin bucles de fondo).</summary>
public sealed class MangaModuleOptions
{
    /// <summary>Rutas de la biblioteca con las que arranca si manga.db no tiene guardadas otras (las manda el shell; D-11).</summary>
    public MangaLibraryPaths? InitialPaths { get; init; }

    /// <summary>Acceso a la red por fuente (null = <see cref="SourceNetwork"/> real). Las pruebas pasan uno simulado.</summary>
    public IFetcherProvider? Fetchers { get; init; }

    /// <summary>Fuentes fijas (null = las integradas, según Configuración › Fuentes). Las pruebas pasan una de prueba.</summary>
    public IReadOnlyList<IMangaSource>? Sources { get; init; }

    /// <summary>Arrancar las tareas de fondo (novedades, vigilancia de fuentes, catálogo, copias). false en las pruebas.</summary>
    public bool BackgroundTasks { get; init; } = true;

    /// <summary>Identificación ante MangaDex y AniList (piden una de la app, no la de un navegador).</summary>
    public string UserAgent { get; init; } = SourceFactory.MangaDexUserAgent;

    /// <summary>
    /// Sin red: ningún dominio se resuelve, así que fuentes, AniList, MangaDex y MangaUpdates fallan sin abrir conexiones
    /// (pruebas en seco de la migración sobre datos reales).
    /// </summary>
    public bool Offline { get; init; }

    /// <summary>Variable de entorno que activa <see cref="Offline"/> (y apaga las tareas de fondo) en el proceso del módulo.</summary>
    public const string OfflineVariable = "KOMA_OFFLINE";

    /// <summary>Las del proceso del módulo: las normales, o sin red ni tareas de fondo si <see cref="OfflineVariable"/> vale 1.</summary>
    public static MangaModuleOptions FromEnvironment() =>
        Environment.GetEnvironmentVariable(OfflineVariable) is "1" or "true" ? new MangaModuleOptions { Offline = true, BackgroundTasks = false } : new MangaModuleOptions();
}

/// <summary>
/// Registro de los servicios del módulo Manga (sin el lector ni rutas fijas).
/// manga.db va con Koma.Data (<see cref="ServiceCollectionExtensions.AddKomaDatabase{TContext}"/>,
/// convenciones comunes y modelo compilado).
/// </summary>
public static class MangaServices
{
    public static IServiceCollection AddMangaModule(this IServiceCollection services, MangaPaths paths, MangaModuleOptions? options = null)
    {
        options ??= new MangaModuleOptions();
        services.AddSingleton(options);
        services.AddSingleton(paths);
        services.AddSingleton(paths.Library);
        services.TryAddSingleton<IClock, SystemClock>();
        services.TryAddSingleton(TimeProvider.System);
        // Fábrica de contextos (un contexto corto por operación) con el modelo precompilado (Persistence/CompiledModel,
        // «dotnet ef dbcontext optimize»): si se cambia el modelo hay que regenerarlo; una prueba lo comprueba.
        services.AddKomaDatabase<MangaDbContext>(paths.Database, b => b.UseModel(MangaDbContextModel.Instance));
        services.AddSingleton<MangaDatabase>();
        services.AddSingleton<SettingsService>();
        services.AddSingleton<OverviewService>();

        // Red: un acceso por fuente con su ritmo; los ajustes guardados se leen al crear la red. Los bloqueos se guardan
        // en manga.db al avisarlos (SourceBlockTracker).
        services.AddSingleton<NetworkSettingsService>();
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<NetworkSettingsService>();
            var network = new SourceNetwork(settings.Current.ToOptions(), MetadataNetworks.Profiles(options.UserAgent), sp.GetService<ILogger<SourceNetwork>>(),
                options.Offline ? new UrlGuard(resolver: _ => []) : null);
            settings.Attach(network);
            return network;
        });
        services.AddSingleton<IFetcherProvider>(sp => options.Fetchers ?? sp.GetRequiredService<SourceNetwork>());
        services.AddSingleton(sp => new SourceFactoryOptions(paths.SourceOverridesDirectory, paths.CacheDirectory, sp.GetRequiredService<NetworkSettingsService>().CacheTtl));
        services.AddSingleton(sp => options.Sources is { } fixedSources
            ? new SourceRegistry(fixedSources)
            : SourceFactory.Create(sp.GetRequiredService<SourceNetwork>(), sp.GetRequiredService<SourceFactoryOptions>(),
                sp.GetService<ILoggerFactory>()?.CreateLogger("Fuentes")));
        services.AddSingleton<SourceBlockTracker>();
        services.AddSingleton<SourcesService>();
        services.AddSingleton<SeriesService>();
        services.AddSingleton<AnalysisService>();
        services.AddSingleton<CoverService>();

        // Metadatos y catálogo de capítulos (Koma.Metadata), cada proveedor por su red con su ritmo.
        services.AddSingleton(sp => new AniListClient(sp.GetRequiredService<IFetcherProvider>().For(MetadataNetworks.AniList), sp.GetService<TimeProvider>()));
        services.AddSingleton(sp => new MangaDexClient(sp.GetRequiredService<IFetcherProvider>().For(SourceCatalog.MangaDex)));
        services.AddSingleton(sp => new MangaUpdatesClient(sp.GetRequiredService<IFetcherProvider>().For(MetadataNetworks.MangaUpdates)));
        services.AddSingleton(sp => new Koma.Metadata.Translation.Translator(sp.GetRequiredService<IFetcherProvider>().For(MetadataNetworks.Translate)));
        services.AddSingleton<MetadataService>();
        services.AddSingleton<LocalSeriesMetadata>();
        services.AddSingleton<ChapterCatalogService>();
        services.AddSingleton<VolumeService>();
        services.AddSingleton<CatalogScheduler>();

        // Biblioteca y motor de descargas.
        services.AddSingleton<LibraryOptionsService>();
        services.AddSingleton<LibraryPathsService>();
        services.AddSingleton<LibraryIndexer>();
        services.AddSingleton<LibraryWatcher>();
        services.AddSingleton<DownloadSettingsService>();
        services.AddSingleton<DownloadEngine>();
        services.AddSingleton<QueueService>();
        services.AddSingleton<ReadyService>();
        services.AddSingleton<DiskJobsService>();
        services.AddSingleton<UnificationService>();
        services.AddSingleton<BookcaseService>();

        // Explorar, Novedades y avisos.
        services.AddSingleton<ExploreService>();
        services.AddSingleton<NewsService>();
        services.AddSingleton<NewsTracker>();
        services.AddSingleton<AlertService>();

        // Copias de seguridad, rendimiento y mantenimiento.
        services.AddSingleton<MangaBackupService>();
        services.AddSingleton<PerformanceService>();
        services.AddSingleton<MaintenanceService>();

        // Lectura (el lector corre en su proceso) y revisión de páginas.
        services.AddSingleton(_ => new ChapterCache());
        services.AddSingleton<ReaderService>();
        services.AddSingleton<BookmarkService>();
        services.AddSingleton<ChapterPagesService>();
        services.AddSingleton<ChapterEditService>();
        services.AddSingleton<ChapterImportService>();
        services.AddSingleton<SeriesOriginService>();
        services.AddSingleton<LibrarySidecarService>();
        services.AddSingleton<LibraryQueries>();
        services.AddSingleton<LibraryHealthService>();
        services.AddLibraryExtras(); // etiquetas, datos propios, búsqueda global y estadísticas
        services.AddMngAutomation(); // horario, reglas por serie, fuente de respaldo, vigilancia de fuentes y optimizar imágenes
        return services;
    }
}
