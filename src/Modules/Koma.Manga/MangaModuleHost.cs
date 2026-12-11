using Koma.Contracts;
using Koma.Contracts.Manga;
using Koma.Hosting;
using Koma.Hosting.Ipc;
using Koma.Hosting.Modules;
using Koma.Hosting.Paths;
using Koma.Manga.Catalog;
using Koma.Manga.Domain;
using Koma.Manga.Engine;
using Koma.Manga.Library;
using Koma.Manga.Persistence;
using Koma.Manga.Reading;
using Koma.Manga.Rpc;
using Koma.Manga.Services;
using Koma.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Koma.Manga;

/// <summary>
/// El módulo Manga en su proceso (<c>Koma.exe --module manga</c>, D-13): único escritor de manga.db. Arma los servicios
/// del módulo, inicializa la base (copia antes de migrar), arranca el motor de descargas (las colas que
/// quedaron a medias siguen solas), el vigilante de la biblioteca y las tareas de fondo (novedades, vigilancia de fuentes,
/// catálogo de capítulos, copias), y expone por el pipe <see cref="IMangaService"/>, <see cref="IMangaDownloadsService"/>,
/// <see cref="IMangaDiscoverService"/> e <see cref="IMangaToolsService"/>. Mientras hay colas pendientes el módulo está
/// ocupado (<see cref="ModuleWorkTracker"/>) y no se cierra por inactividad.
/// </summary>
public sealed class MangaModuleHost(MangaModuleOptions? options = null) : IModuleHost
{
    private readonly MangaModuleOptions _options = options ?? MangaModuleOptions.FromEnvironment();
    private readonly Lock _workLock = new();
    private IDisposable? _queuesWork;
    private bool _stopped;

    public string Id => MangaModule.Id;

    /// <summary>Como el resto de módulos: tras 10 minutos sin trabajo ni clientes (arquitectura, «Modelo de procesos»).</summary>
    public TimeSpan? DefaultIdleTimeout => TimeSpan.FromMinutes(10);

    public void ConfigureServices(IServiceCollection services, AppPaths paths)
    {
        var library = new LibraryPaths(_options.InitialPaths ?? InitialPaths(paths));
        var manga = MangaPaths.From(paths, library);
        services.AddMangaModule(manga, _options);
        services.AddSingleton<CoverPaths>();
        services.AddSingleton<MangaRuntime>();
        services.AddSingleton<MangaServiceTarget>();
        services.AddSingleton<MangaDownloadsTarget>();
        services.AddSingleton<MangaDiscoverTarget>();
        services.AddSingleton<MangaToolsTarget>();
    }

    /// <summary>
    /// Rutas de partida si manga.db aún no tiene otras: las de Ajustes › Rutas que el shell dejó en paths.json (si lo
    /// hay) o los valores por defecto de D-11. En cuanto el shell conecta manda las suyas (<see cref="IMangaService.SetPathsAsync"/>).
    /// </summary>
    private static MangaLibraryPaths InitialPaths(AppPaths paths)
    {
        PathSettings settings;
        try { settings = new JsonFilePathSettingsStore(paths.PathSettingsFile).LoadAsync().GetAwaiter().GetResult(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { settings = new PathSettings(); }
        return MangaLibraryPaths.From(new PathResolver(settings, PathEnvironment.For(paths)));
    }

    /// <summary>
    /// Los objetos del contrato leen ajustes de manga.db al crearse, y el runner los pide antes de <see cref="StartAsync"/>
    /// (abre el pipe primero): la base se prepara aquí, una sola vez (copia antes de migrar, migraciones, WAL).
    /// </summary>
    private void EnsureDatabase(IServiceProvider services)
    {
        if (Interlocked.Exchange(ref _databaseReady, 1) == 1) return;
        var log = services.GetRequiredService<ILoggerFactory>().CreateLogger<MangaModuleHost>();
        services.GetRequiredService<MangaPaths>().EnsureCreated();
        if (_options.Offline) log.LogWarning("Módulo Manga sin red ({Variable}=1) y sin tareas de fondo", MangaModuleOptions.OfflineVariable);
        var status = services.GetRequiredService<MangaDatabase>().Initialize(markAdult: false);
        log.LogInformation("manga.db lista: {Migrations} migraciones (última {Schema})", status.AppliedMigrations, status.SchemaVersion);
    }

    private int _databaseReady;

    public IEnumerable<RpcTarget> CreateRpcTargets(IServiceProvider services)
    {
        EnsureDatabase(services);
        return CreateTargets(services);
    }

    private static IEnumerable<RpcTarget> CreateTargets(IServiceProvider services) =>
    [
        RpcTarget.For<IMangaService>(services.GetRequiredService<MangaServiceTarget>()),
        RpcTarget.For<IMangaDownloadsService>(services.GetRequiredService<MangaDownloadsTarget>()),
        RpcTarget.For<IMangaDiscoverService>(services.GetRequiredService<MangaDiscoverTarget>()),
        RpcTarget.For<IMangaToolsService>(services.GetRequiredService<MangaToolsTarget>()),
    ];

    public async Task StartAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var log = services.GetRequiredService<ILoggerFactory>().CreateLogger<MangaModuleHost>();
        var work = services.GetRequiredService<ModuleWorkTracker>();
        var notifier = services.GetRequiredService<IModuleNotifier>();
        using (work.BeginWork("preparando manga.db"))
        {
            EnsureDatabase(services);
            await services.GetRequiredService<LibraryPathsService>().LoadAsync(cancellationToken);
            await services.GetRequiredService<LibraryIndexer>().LoadLocationsAsync(cancellationToken);
            await services.GetRequiredService<SourceBlockTracker>().StartAsync(cancellationToken);
            if (_options.Sources is null) await services.GetRequiredService<SourcesService>().ApplyAsync(cancellationToken);
            await services.GetRequiredService<PerformanceService>().LoadAsync(cancellationToken);
        }

        void Notify(string operation, string? key = null, long done = 0, long total = 0, string? message = null) =>
            _ = notifier.ProgressAsync(new ProgressNotification(MangaModule.Id, operation, key, done, total, message));

        var engine = services.GetRequiredService<DownloadEngine>();
        var watcher = services.GetRequiredService<LibraryWatcher>();
        var contextFactory = services.GetRequiredService<IDbContextFactory<MangaDbContext>>();
        engine.QueuesChanged += () =>
        {
            Notify(MangaOperations.QueuesChanged);
            _ = UpdateQueuesWorkAsync(contextFactory, work);
        };
        engine.Progress += p => Notify(MangaOperations.Download, p.QueueId.ToString(System.Globalization.CultureInfo.InvariantCulture), p.PagesDone, p.PagesTotal,
            p.SpeedBps > 0 ? $"{p.CurrentLabel} · {p.SpeedBps / 1024.0:0} KB/s" : p.CurrentLabel);
        engine.HoldChanged += h => Notify(MangaOperations.Hold, null, 0, h?.Schedule == true ? 1 : 0, h?.Reason);
        engine.ChapterFinished += id => Notify(MangaOperations.ChapterFinished, id?.ToString(System.Globalization.CultureInfo.InvariantCulture));
        engine.QueueFinished += f => Notify(MangaOperations.QueueFinished, f.QueueId.ToString(System.Globalization.CultureInfo.InvariantCulture), 0, 0, f.State.ToString());
        watcher.Changed += () => Notify(MangaOperations.LibraryChanged);
        services.GetRequiredService<ReaderService>().PositionSaved += id => Notify(MangaOperations.Reading, id?.ToString(System.Globalization.CultureInfo.InvariantCulture));
        watcher.BeginWork = () => work.BeginWork("indexando la biblioteca");
        watcher.AvailabilityChanged += (path, online) => Notify(MangaOperations.FolderAvailability, path, online ? 1 : 0, 1, null);
        services.GetRequiredService<SourceBlockTracker>().Changed += c => Notify(MangaOperations.SourceBlock, c.SourceId, c.Blocked ? 1 : 0, 1, c.Message);
        services.GetRequiredService<NewsService>().Changed += () => Notify(MangaOperations.News);
        var catalog = services.GetRequiredService<CatalogScheduler>();
        catalog.BeginWork = () => work.BeginWork("catálogo de capítulos");
        catalog.Progress += p => Notify(MangaOperations.Catalog, null, p.Done, p.Total, p.Title);

        // Para restaurar o importar una copia: se para todo lo que escribe en la base.
        services.GetRequiredService<MangaRuntime>().StopForDatabaseSwap = () => StopWorkAsync(services);

        // Automatización (reglas por serie, fuente de respaldo, horario y límite de velocidad) antes que las colas.
        services.GetRequiredService<DownloadAutomation>().Attach();
        services.GetRequiredService<UnificationService>().Attach();
        services.GetRequiredService<SourceNetwork>().Bandwidth.SetSource(() => engine.SpeedLimitBps);
        await engine.StartAsync();
        // Los datos de la biblioteca junto a los mangas (.koma): se recuperan al leer por primera vez una carpeta de serie y
        // se guardan cuando algo de la serie cambia.
        var sidecar = services.GetRequiredService<LibrarySidecarService>();
        services.GetRequiredService<LibraryIndexer>().FolderAdded = sidecar.ImportAsync;
        services.GetRequiredService<ReaderService>().PositionSaved += id =>
        {
            if (id is { } seriesId) sidecar.Touch(seriesId);
        };
        watcher.Start();
        if (_options.BackgroundTasks)
        {
            services.GetRequiredService<SourceWatchService>().Start();
            services.GetRequiredService<NewsTracker>().Start();
            catalog.Start();
            services.GetRequiredService<MangaBackupService>().Start();
            // Los mangas copiados a mano buscan su carátula y sus datos en AniList.
            var localMetadata = services.GetRequiredService<LocalSeriesMetadata>();
            localMetadata.Found += () => Notify(MangaOperations.LibraryChanged);
            localMetadata.Found += sidecar.RequestExport;
            watcher.Changed += localMetadata.Request;
            localMetadata.Request();
            sidecar.Start(TimeSpan.FromMinutes(1));
        }
        await UpdateQueuesWorkAsync(contextFactory, work);
    }

    /// <summary>Mientras haya colas en espera o en marcha, el módulo cuenta como ocupado (el supervisor no lo cierra).</summary>
    private async Task UpdateQueuesWorkAsync(IDbContextFactory<MangaDbContext> contextFactory, ModuleWorkTracker work)
    {
        int pending;
        try
        {
            await using var db = await contextFactory.CreateDbContextAsync();
            pending = await db.Queues.CountAsync(q => q.State == QueueState.Waiting || q.State == QueueState.Running);
        }
        catch (Exception e) when (e is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException)
        {
            return;
        }
        lock (_workLock)
        {
            if (pending > 0 && _queuesWork is null && !_stopped) _queuesWork = work.BeginWork($"{pending} colas de descarga");
            else if (pending == 0 && _queuesWork is not null)
            {
                _queuesWork.Dispose();
                _queuesWork = null;
            }
        }
    }

    public async Task StopAsync(IServiceProvider services, CancellationToken cancellationToken) => await StopWorkAsync(services);

    /// <summary>Detiene motor, vigilante y tareas de fondo; lo que estaba en marcha queda en espera en la base.</summary>
    private async Task StopWorkAsync(IServiceProvider services)
    {
        lock (_workLock)
        {
            if (_stopped) return;
            _stopped = true;
            _queuesWork?.Dispose();
            _queuesWork = null;
        }
        services.GetRequiredService<LocalSeriesMetadata>().Stop();
        await services.GetRequiredService<LibrarySidecarService>().StopAsync();
        await services.GetRequiredService<DownloadEngine>().DisposeAsync();
        services.GetRequiredService<LibraryWatcher>().Dispose();
        await services.GetRequiredService<NewsTracker>().DisposeAsync();
        await services.GetRequiredService<CatalogScheduler>().DisposeAsync();
        await services.GetRequiredService<SourceWatchService>().DisposeAsync();
        await services.GetRequiredService<MangaBackupService>().DisposeAsync();
    }
}
