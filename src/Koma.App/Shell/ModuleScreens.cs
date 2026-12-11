using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using Koma.App.Settings;
using Koma.Compressor.Views;
using Koma.Compressor.Views.ViewModels;
using Koma.Contracts;
using Koma.Contracts.Compressor;
using Koma.Contracts.Manga;
using Koma.Contracts.Series;
using Koma.Contracts.Server;
using Koma.Data;
using Koma.Data.Core;
using Koma.Hosting;
using Koma.Hosting.Paths;
using Koma.Hosting.Supervision;
using Koma.Manga.Views;
using Koma.Series.Views;
using Koma.UI.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Koma.App.Shell;

/// <summary>
/// Las pantallas de los módulos (Manga, Series, Compresor, Lector y Compartir) sobre el supervisor: un cliente que se
/// reconecta por módulo (<see cref="ReconnectingModuleClient"/>: el proxy sobrevive a una caída, a un reinicio pedido en
/// Procesos y al cierre por inactividad, y arranca el módulo bajo demanda), las vistas registradas en la navegación, el
/// progreso del módulo hacia sus ViewModels y lo que el shell guarda por ellos en core.db (identificadores externos,
/// tramos de adaptación y opciones de Comprimir). También decide qué módulos arrancan al abrir Koma.
/// </summary>
internal sealed class ModuleScreens : IAsyncDisposable
{
    private readonly Supervisor _supervisor;
    private readonly IToastService _toasts;
    private readonly IReaderLauncher _reader;
    private readonly PathSettingsService _paths;
    private readonly AppPaths _appPaths;
    private readonly ILogger _log;
    private readonly CompressorOptionsSync _compressorOptions;

    public ModuleScreens(Supervisor supervisor, NavigationService navigation, DialogService dialogs, ToastService toasts, PathSettingsService paths,
        ISettingsStore settings, IDbContextFactory<CoreDbContext> core, IReaderLauncher reader, PathsSettingsViewModel pathsScreen,
        AppPaths appPaths, ILogger<ModuleScreens> log, IVideoPlayerLauncher? player = null, SeparateReaderLauncher? separateReader = null)
    {
        _supervisor = supervisor;
        _toasts = toasts;
        _reader = reader;
        _paths = paths;
        _appPaths = appPaths;
        _log = log;
        Navigation = navigation;
        var dispatcher = Dispatcher.CurrentDispatcher;
        bool HasSeriesData() => File.Exists(Path.Combine(appPaths.DataDirectory, "series.db")); // SeriesDbContext.FileName

        // Series: proxy que pide el cliente actual en cada llamada; la ficha es «series.ficha» con el id de parámetro.
        SeriesClient = new ReconnectingModuleClient(supervisor, ModuleIds.Series);
        Series = SeriesClient.GetService<ISeriesService>();
        // El modo cine reproduce dentro de su pantalla (el reproductor de Koma en este proceso); la ficha usa la ventana.
        _playerLibrary = new Koma.App.Player.SeriesPlayerLibrary();
        _thumbnails = new Koma.App.Player.EpisodeThumbnails(Path.Combine(appPaths.CacheDirectory, "Miniaturas"), log);
        SeriesViews = Koma.Series.Views.SeriesViews.Register(navigation, Series, dialogs, toasts, new CoreSeriesExternalIds(core), player: player,
            inlinePlayer: () => new Koma.App.Player.InlineSeriesPlayer(_playerLibrary, () => supervisor.StartAsync(ModuleIds.Series)),
            thumbnails: _thumbnails);
        SeriesClient.Progress += (_, n) => SeriesViews.Progress.Publish(n);

        // Manga: los cuatro contratos sobre la misma conexión, el lado anime (core.db + Series) y el lector de la biblioteca.
        MangaClient = new ReconnectingModuleClient(supervisor, ModuleIds.Manga);
        MangaService = MangaClient.GetService<IMangaService>();
        MangaDownloads = MangaClient.GetService<IMangaDownloadsService>();
        AnimeLinks = new CoreAnimeLinks(core, Series, MangaService, navigation, HasSeriesData, log);
        // El Compresor hace el CBZ de cada tomo («Crear CBZ del tomo» en la ficha de la serie).
        CompressorClient = new ReconnectingModuleClient(supervisor, ModuleIds.Compressor);
        // Mi Biblioteca copia lo que se agrega desde el disco a la carpeta de la biblioteca (el módulo lo indexa solo).
        var libraryFiles = new Koma.App.Library.MangaLibraryFiles(new Koma.App.Library.LibraryFolders(() => LibraryRoots(paths.Current)), log);
        Manga = MangaViews.Register(navigation, MangaService, MangaDownloads, MangaClient.GetService<IMangaDiscoverService>(),
            MangaClient.GetService<IMangaToolsService>(), dialogs, toasts, reader, AnimeLinks, compressor: CompressorClient.GetService<ICompressorService>(),
            files: libraryFiles);
        MangaClient.Progress += (_, n) => Manga.OnProgress(n);
        // Se restauró manga.db: el módulo tiene que volver a abrirla.
        Manga.RestartRequested += (_, _) => _ = RestartMangaAsync();
        // Inicio común: el Inicio de Manga con la viñeta de Series («Continuar viendo» y sus estrenos).
        HomeCompanion = new SeriesHomeCompanion(Series, navigation, toasts, HasSeriesData, log);
        // «Recientes» de Inicio: los archivos sueltos que abrió el lector (los capítulos los da el módulo Manga).
        var homeRecent = new HomeRecentFiles(Path.Combine(Koma.Reader.ReaderApp.DataDirectory(appPaths), "reading.json"), OpenInReaderAsync);
        object Home()
        {
            var home = Manga.Home;
            home.Companion ??= HomeCompanion;
            home.RecentFiles ??= homeRecent;
            return home;
        }
        navigation.Register(ScreenKeys.Home, Home);
        navigation.Register(MangaViews.HomeKey, Home);
        // Al conectar con un proceso nuevo del módulo, sus rutas (D-11): las de Ajustes › Rutas.
        supervisor.ModuleStarted += OnModuleStarted;
        supervisor.ModuleRestarted += OnModuleStarted;

        // Compartir: la vista del shell sobre el ViewModel del módulo (sin WPF).
        ServerClient = new ReconnectingModuleClient(supervisor, ModuleIds.Server);
        Share = new ShareScreen(ServerClient.GetService<IShareService>(), new ShareDialogs(dialogs, toasts), supervisor, log);
        ServerClient.Progress += (_, n) => Share.OnProgress(n);
        navigation.Register(ScreenKeys.Share, () => Share);

        // Diagnóstico (solo lee archivos y el estado del supervisor).
        Diagnostics = new DiagnosticsScreen(appPaths, paths, supervisor, navigation, toasts);
        navigation.Register(ScreenKeys.Diagnostics, () => Diagnostics);

        // Preguntas frecuentes (texto fijo).
        var help = new HelpScreen();
        navigation.Register(ScreenKeys.Help, () => help);

        // Compresor: carpetas de Ajustes › Rutas en cada pedido y «Abrir en el lector» en el editor y en Revisar.
        Compressor = CompressorUi.Register(navigation, CompressorClient.GetService<ICompressorService>(), dialogs, toasts,
            () => new CompressorFolders(paths.Current.Get(PathCategory.CompressorReview), paths.Current.Get(PathCategory.CompressorDone)),
            path => _ = OpenInReaderAsync(path));
        CompressorClient.Progress += (_, n) => dispatcher.InvokeAsync(() => Compressor.OnProgress(n));
        _compressorOptions = new CompressorOptionsSync(Compressor.Compress, settings, log);

        // «biblioteca» (la vista por carpetas hasta la 0.8) y «lector» (--page y versiones anteriores) llevan a Mi Biblioteca.
        navigation.Register(ScreenKeys.Library, () => Manga.MySeries);
        navigation.Register(ScreenKeys.Reader, () => Manga.MySeries);

        // El lector dentro de Koma (el panel central): lo mismo que la ventana del lector, en este proceso, con sus mismos
        // ajustes y posiciones (Reader\settings.json y reading.json) y la biblioteca por IPC del módulo Manga.
        var readerData = Koma.Reader.ReaderApp.DataDirectory(appPaths);
        Directory.CreateDirectory(readerData);
        _readerLibrary = new Koma.App.Reader.MangaReaderLibrary();
        var sourceOptions = Koma.Reader.ReaderApp.SourceOptions(appPaths);
        ReaderScreen = new ReaderScreen(
            () => new Koma.Reader.ViewModels.ReaderViewModel(
                new Koma.Reader.Settings.JsonReaderSettingsStore(Path.Combine(readerData, "settings.json")),
                new Koma.Reader.Library.JsonReadingStore(Path.Combine(readerData, "reading.json")), _readerLibrary,
                (path, ct) => Koma.Formats.PageSource.OpenAsync(path, sourceOptions, ct)),
            separateReader ?? new SeparateReaderLauncher(reader), navigation, toasts, log);
        navigation.Register(ReaderScreen.Key, () => ReaderScreen);
        Recent = new RecentScreen(MangaService, reader, OpenInReaderAsync, Path.Combine(Koma.Reader.ReaderApp.DataDirectory(appPaths), "reading.json"), toasts, log);
        navigation.Register(ScreenKeys.Recent, () => Recent);

        // Tras guardar Ajustes › Rutas: Series vuelve a leer sus carpetas de video y Manga recibe las suyas (si están en
        // marcha; si no, las leen al arrancar).
        pathsScreen.Saved += (_, _) =>
        {
            _ = ReloadSeriesFoldersAsync();
            if (IsRunning(ModuleIds.Manga)) _ = SendMangaPathsAsync();
        };
    }

    public INavigationService Navigation { get; }

    public ReconnectingModuleClient SeriesClient { get; }
    public ReconnectingModuleClient CompressorClient { get; }
    public ReconnectingModuleClient MangaClient { get; }
    public ReconnectingModuleClient ServerClient { get; }

    /// <summary>El servicio de Series (proxy que se reconecta).</summary>
    public ISeriesService Series { get; }

    /// <summary>Los contratos de Manga (proxies que se reconectan).</summary>
    public IMangaService MangaService { get; }
    public IMangaDownloadsService MangaDownloads { get; }

    public SeriesViewsContext SeriesViews { get; }
    public CompressorViews Compressor { get; }
    public MangaViewsHost Manga { get; }
    public CoreAnimeLinks AnimeLinks { get; }
    public SeriesHomeCompanion HomeCompanion { get; }

    /// <summary>El lector en el panel de Koma.</summary>
    public ReaderScreen ReaderScreen { get; }

    private readonly Koma.App.Reader.MangaReaderLibrary _readerLibrary;
    private readonly Koma.App.Player.SeriesPlayerLibrary _playerLibrary;
    private readonly Koma.App.Player.EpisodeThumbnails _thumbnails;

    /// <summary>
    /// Las raíces de Mi Biblioteca: la biblioteca de manga, sus carpetas adicionales y Listas (si no está ya dentro de
    /// alguna de ellas, para no mostrarla dos veces).
    /// </summary>
    internal static IReadOnlyList<Koma.App.Library.LibraryRoot> LibraryRoots(PathResolver paths)
    {
        var all = paths.GetAll(PathCategory.Manga);
        var roots = new List<Koma.App.Library.LibraryRoot> { new("Biblioteca", all[0], IsMain: true) };
        roots.AddRange(all.Skip(1).Select(p => new Koma.App.Library.LibraryRoot(Path.GetFileName(p.TrimEnd('\\')), p)));
        var ready = paths.Get(PathCategory.MangaReady);
        if (!roots.Any(r => string.Equals(r.Path, ready, StringComparison.OrdinalIgnoreCase) || Koma.Core.IO.PathAuthorizer.IsInside(r.Path, ready)))
            roots.Add(new Koma.App.Library.LibraryRoot("Listas", ready, IsReady: true));
        return roots;
    }
    public RecentScreen Recent { get; }
    public ShareScreen Share { get; }
    public DiagnosticsScreen Diagnostics { get; }

    /// <summary>
    /// Política de arranque (al abrir Koma, sin esperar a que el usuario entre): Manga si en manga.db quedan colas en
    /// espera o en marcha, o si Compartir está encendido; Compartir si está encendido, y después de Manga (sirve su
    /// biblioteca). El resto arranca al entrar a sus pantallas.
    /// </summary>
    public async Task StartAtLaunchAsync()
    {
        var share = StartupChecks.IsShareEnabled(_appPaths.DataDirectory);
        var queues = await Task.Run(() => StartupChecks.HasPendingQueues(Path.Combine(_appPaths.DataDirectory, "manga.db")));
        if (queues || share)
        {
            _log.LogInformation("Al abrir: se arranca Manga ({Reason})", queues ? "hay colas pendientes" : "Compartir está encendido");
            await TryStartAsync(ModuleIds.Manga);
        }
        if (share)
        {
            _log.LogInformation("Al abrir: se arranca Compartir (estaba encendido)");
            if (await TryStartAsync(ModuleIds.Server)) await Share.Vm.RefreshAsync();
        }
    }

    private async Task<bool> TryStartAsync(string moduleId)
    {
        try
        {
            await _supervisor.StartAsync(moduleId);
            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.LogWarning(e, "No se pudo arrancar el módulo {Module} al abrir Koma", moduleId);
            return false;
        }
    }

    private void OnModuleStarted(object? sender, ModuleEvent e)
    {
        // El supervisor avisa con el módulo aún bloqueado: las rutas se mandan aparte.
        if (e.ModuleId == ModuleIds.Manga) _ = Task.Run(SendMangaPathsAsync);
    }

    /// <summary>Las rutas de Ajustes › Rutas que le tocan a Manga (la biblioteca y sus carpetas extra, Listas, trabajo y exportaciones).</summary>
    private async Task SendMangaPathsAsync()
    {
        try
        {
            var r = _paths.Current;
            var dto = new MangaPathsDto(r.Get(PathCategory.Manga), [.. r.GetAll(PathCategory.Manga).Skip(1)], r.Get(PathCategory.MangaReady),
                r.Get(PathCategory.Work), r.Get(PathCategory.Exports));
            var result = await MangaService.SetPathsAsync(dto);
            if (result.Errors.Count > 0) _log.LogWarning("Manga no aceptó las rutas: {Errors}", string.Join(" ", result.Errors));
            else _log.LogInformation("Rutas enviadas a Manga: {Manga} (+{Extra}), Listas {Ready}", dto.Manga, dto.Extra.Count, dto.Ready);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.LogWarning(e, "No se pudieron mandar las rutas a Manga");
        }
    }

    private async Task RestartMangaAsync()
    {
        try
        {
            await _supervisor.RestartAsync(ModuleIds.Manga);
            _toasts.Show("Manga se reinició con la base nueva.", ToastKind.Success);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.LogWarning(e, "No se pudo reiniciar Manga");
            _toasts.ShowError("No se pudo reiniciar el módulo Manga: hazlo en Ajustes › Procesos.");
        }
    }

    /// <summary>Lee las opciones de Comprimir guardadas (antes de mostrar la ventana).</summary>
    public Task LoadAsync() => _compressorOptions.LoadAsync();

    /// <summary>¿Está el módulo arrancado ahora? (para no arrancarlo solo por un aviso).</summary>
    public bool IsRunning(string moduleId) => _supervisor.GetSnapshot(moduleId).State == ModuleState.Running;

    /// <summary>
    /// Abre un archivo o una carpeta en el lector (el panel de Koma). Si es un capítulo de la biblioteca, se abre como tal:
    /// sigue en la página donde se dejó (aunque se haya leído desde la ficha) y con sus capítulos vecinos.
    /// </summary>
    public async Task<bool> OpenInReaderAsync(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            _toasts.ShowError($"No existe «{path}».");
            return false;
        }
        try
        {
            await _reader.OpenAsync(await ReadRequestForAsync(path));
            return true;
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException)
        {
            _log.LogWarning(e, "No se pudo abrir el lector con {Path}", path);
            _toasts.ShowError("No se pudo abrir el lector. Los detalles están en el registro.");
            return false;
        }
    }

    /// <summary>
    /// Lo que se pide al lector para una ruta: dentro de la biblioteca de manga, el capítulo del índice en su página
    /// guardada (desde el principio si se terminó); si no lo es (o Manga no responde), el archivo tal cual.
    /// </summary>
    private async Task<ReadRequest> ReadRequestForAsync(string path)
    {
        var fallback = ReadRequest.ForFile(path);
        if (!LibraryRoots(_paths.Current).Any(r => Koma.Core.IO.PathAuthorizer.IsInside(r.Path, path))) return fallback;
        try
        {
            await _supervisor.StartAsync(ModuleIds.Manga);
            if (await MangaService.ResolvePathAsync(path).WaitAsync(TimeSpan.FromSeconds(8)) is not { } target) return fallback;
            int? page = target.Finished ? null : target.StartPage > 1 ? target.StartPage : null;
            return target.SeriesId is { } id
                ? ReadRequest.ForChapter(id.ToString(CultureInfo.InvariantCulture), Koma.App.Reader.MangaReaderLibrary.ChapterKey(target), page)
                : ReadRequest.ForFile(target.Path, page);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.LogInformation(e, "No se pudo ubicar {Path} en la biblioteca: se abre como archivo", path);
            return fallback;
        }
    }

    /// <summary>Abre un capítulo de la biblioteca ya resuelto (<c>--reader serie:capítulo[:página]</c>, o el archivo si no es de una serie).</summary>
    public Task OpenTargetAsync(MangaReadTarget target, int? page) =>
        _reader.OpenAsync(target.SeriesId is { } id
            ? ReadRequest.ForChapter(id.ToString(CultureInfo.InvariantCulture), Koma.App.Reader.MangaReaderLibrary.ChapterKey(target), page)
            : ReadRequest.ForFile(target.Path, page));

    /// <summary>
    /// Argumentos de Koma.exe para el shell (al arrancar o desde una segunda instancia): <c>--compress</c>, <c>--each</c>,
    /// <c>--chapters</c> (comprimir las rutas), <c>--edit &lt;cbz&gt;</c> (editor) o rutas sueltas (lector).
    /// </summary>
    public async Task HandleArgumentsAsync(Koma.Hosting.LaunchOptions options, INavigationService navigation)
    {
        var flags = options.Extra.Select(a => a.ToLowerInvariant()).ToHashSet();
        var files = options.OpenFiles;
        if (files.Count == 0) return;
        try
        {
            if (flags.Contains("--edit"))
            {
                navigation.NavigateTo(CompressorUi.EditorKey, files[0]);
                return;
            }
            CompressMode? mode = flags.Contains("--chapters") ? CompressMode.Chapters : flags.Contains("--each") ? CompressMode.EachFolder : null;
            if (mode is not null || flags.Contains("--compress"))
            {
                navigation.NavigateTo(CompressorUi.CompressKey);
                // Sin esperar: antes se pregunta cómo comprimir y el arranque de los demás módulos no espera esa respuesta.
                _ = CompressFromArgumentsAsync(files, mode, options);
                return;
            }
            foreach (var file in files) await OpenInReaderAsync(file);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.LogWarning(e, "No se pudieron atender los argumentos {Args}", string.Join(' ', options.Raw));
            _toasts.ShowError("No se pudo hacer lo pedido al abrir Koma. Los detalles están en el registro.");
        }
    }

    private async Task CompressFromArgumentsAsync(IReadOnlyList<string> files, CompressMode? mode, Koma.Hosting.LaunchOptions options)
    {
        try
        {
            await Compressor.CompressAsync(files, mode);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.LogWarning(e, "No se pudieron comprimir las rutas de {Args}", string.Join(' ', options.Raw));
            _toasts.ShowError("No se pudo empezar a comprimir. Los detalles están en el registro.");
        }
    }

    private async Task ReloadSeriesFoldersAsync()
    {
        if (!IsRunning(ModuleIds.Series)) return;
        try
        {
            var folders = await Series.ReloadConfiguredFoldersAsync();
            _log.LogInformation("Series volvió a leer sus carpetas de video: {Count}", folders.Count);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.LogWarning(e, "Series no pudo volver a leer las carpetas de Ajustes › Rutas");
        }
    }

    public async ValueTask DisposeAsync()
    {
        _compressorOptions.Dispose();
        await ReaderScreen.CloseAsync();
        await _readerLibrary.DisposeAsync();
        await _playerLibrary.DisposeAsync();
        _thumbnails.Dispose();
        _supervisor.ModuleStarted -= OnModuleStarted;
        _supervisor.ModuleRestarted -= OnModuleStarted;
        await SeriesClient.DisposeAsync();
        await CompressorClient.DisposeAsync();
        await MangaClient.DisposeAsync();
        await ServerClient.DisposeAsync();
    }
}

/// <summary>
/// core.db › ExternalIds para las vistas de Series (D-02: el shell es el único que escribe core.db). Una fila por serie y
/// proveedor: <c>("series", id, "anilist", "101922")</c>.
/// </summary>
internal sealed class CoreSeriesExternalIds(IDbContextFactory<CoreDbContext> factory) : ISeriesExternalIds
{
    public async Task<IReadOnlyList<AniListLink>> GetAniListLinksAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var rows = await db.ExternalIds.AsNoTracking()
            .Where(x => x.Module == SeriesModule.ExternalIdModule && x.Provider == SeriesModule.AniListProvider)
            .Select(x => new { x.LocalId, x.Value })
            .ToListAsync(ct);
        var links = new List<AniListLink>(rows.Count);
        foreach (var r in rows)
        {
            if (r.LocalId is > 0 and <= int.MaxValue && int.TryParse(r.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                links.Add(new AniListLink((int)r.LocalId, id));
        }
        return links;
    }

    public async Task SaveAsync(ExternalIdRecord record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        await using var db = await factory.CreateDbContextAsync(ct);
        var row = await db.ExternalIds.FirstOrDefaultAsync(x => x.Module == record.Module && x.LocalId == record.LocalId && x.Provider == record.Provider, ct);
        if (row is null)
        {
            db.ExternalIds.Add(new ExternalIdLink
            {
                Module = record.Module, LocalId = record.LocalId, Provider = record.Provider, Value = record.ExternalId, UpdatedAt = DateTime.UtcNow,
            });
        }
        else
        {
            row.Value = record.ExternalId;
            row.UpdatedAt = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);
    }
}

/// <summary>
/// Las opciones de la pantalla Comprimir en <c>core.db › Settings["compressor"]</c>: se aplican al arrancar y se guardan
/// (medio segundo después del último cambio) cada vez que el usuario toca una. Las claves que no conoce se conservan
/// tal cual.
/// </summary>
internal sealed class CompressorOptionsSync : IDisposable
{
    /// <summary>Clave de las opciones en <c>core.db › Settings</c>.</summary>
    public const string Key = "compressor";

    private static readonly string[] Watched =
    [
        nameof(CompressViewModel.Mode), nameof(CompressViewModel.Webp), nameof(CompressViewModel.Destination), nameof(CompressViewModel.OutputFolder),
        nameof(CompressViewModel.Existing), nameof(CompressViewModel.RecycleOriginals), nameof(CompressViewModel.WebpForChapters),
        nameof(CompressViewModel.RenameBySeries), nameof(CompressViewModel.SplitStrips), nameof(CompressViewModel.GuessInfo), nameof(CompressViewModel.Store),
        nameof(CompressViewModel.OptimizePng), nameof(CompressViewModel.Renumber), nameof(CompressViewModel.LiveOpen),
        nameof(CompressViewModel.AskBeforeStart),
    ];

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private readonly CompressViewModel _vm;
    private readonly ISettingsStore _settings;
    private readonly ILogger _log;
    private readonly SemaphoreSlim _saving = new(1, 1);
    private bool _applying;

    public CompressorOptionsSync(CompressViewModel vm, ISettingsStore settings, ILogger log)
    {
        _vm = vm;
        _settings = settings;
        _log = log;
        _vm.PropertyChanged += OnChanged;
    }

    public async Task LoadAsync()
    {
        try
        {
            var json = await _settings.GetJsonAsync(Key);
            if (json is null) return; // primera vez: los valores por defecto de la pantalla
            var saved = JsonSerializer.Deserialize<StoredOptions>(json, Json);
            if (saved is not null) Apply(saved);
        }
        catch (Exception e) when (e is JsonException or IOException or InvalidOperationException)
        {
            _log.LogWarning(e, "No se pudieron leer las opciones del Compresor: se usan las de por defecto");
        }
    }

    private void Apply(StoredOptions o)
    {
        _applying = true;
        try
        {
            // La carpeta antes que el destino: «Otra carpeta…» sin carpeta abriría el selector.
            _vm.OutputFolder = o.OutputDir ?? "";
            var destination = Enum.TryParse<CompressDestination>(o.Destination, true, out var d) ? d : CompressDestination.Review;
            if (destination == CompressDestination.Folder && _vm.OutputFolder.Length == 0) destination = CompressDestination.Review;
            _vm.Destination = _vm.Destinations.FirstOrDefault(c => c.Value == destination) ?? _vm.Destinations[0];
            _vm.Mode = _vm.Modes.First(c => c.Value == (o.EachFolder ? CompressMode.EachFolder : CompressMode.Chapters));
            int? quality = o.Webp ? o.WebpQuality : null;
            _vm.Webp = _vm.WebpChoices.FirstOrDefault(c => c.Value == quality) ?? _vm.WebpChoices.First(c => c.Value == 80);
            if (Enum.TryParse<ExistingFileMode>(o.Existing, true, out var existing))
                _vm.Existing = _vm.ExistingChoices.FirstOrDefault(c => c.Value == existing) ?? _vm.ExistingChoices[0];
            _vm.RecycleOriginals = o.RecycleOriginals;
            _vm.WebpForChapters = o.WebpForChapters;
            _vm.RenameBySeries = o.RenameBySeries;
            _vm.SplitStrips = o.SplitStrips;
            _vm.GuessInfo = o.GuessInfo;
            _vm.Store = o.Store;
            _vm.OptimizePng = o.OptimizePng;
            _vm.Renumber = o.Renumber;
            _vm.LiveOpen = o.Live;
            _vm.AskBeforeStart = o.Ask;
        }
        finally
        {
            _applying = false;
        }
    }

    private void OnChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_applying || e.PropertyName is null || !Watched.Contains(e.PropertyName)) return;
        // Se toman los valores ya (en el hilo de la interfaz) y se guardan en orden, uno detrás de otro.
        _ = SaveAsync(_vm.Options, _vm.OutputFolder, _vm.LiveOpen, _vm.AskBeforeStart);
    }

    private async Task SaveAsync(CompressOptions o, string outputFolder, bool liveOpen, bool ask)
    {
        await _saving.WaitAsync();
        try
        {
            var json = await _settings.GetJsonAsync(Key);
            var node = (json is null ? null : JsonNode.Parse(json, new JsonNodeOptions { PropertyNameCaseInsensitive = true }) as JsonObject)
                       ?? new JsonObject(new JsonNodeOptions { PropertyNameCaseInsensitive = true });
            node["Store"] = o.Store;
            node["Webp"] = o.WebpQuality is not null;
            if (o.WebpQuality is { } q) node["WebpQuality"] = q;
            node["SplitStrips"] = o.SplitStrips;
            node["GuessInfo"] = o.GuessInfo;
            node["RenameBySeries"] = o.RenameBySeries;
            node["OutputDir"] = outputFolder;
            node["Existing"] = o.Existing.ToString();
            node["RecycleOriginals"] = o.RecycleOriginals;
            node["EachFolder"] = o.Mode != CompressMode.Chapters;
            node["Destination"] = o.Destination.ToString();
            node["WebpForChapters"] = o.WebpForChapters;
            node["OptimizePng"] = o.OptimizePng;
            node["Renumber"] = o.Renumber;
            node["Live"] = liveOpen;
            node["Ask"] = ask;
            await _settings.SetJsonAsync(Key, node.ToJsonString());
        }
        catch (Exception e) when (e is JsonException or IOException or InvalidOperationException or DbUpdateException or ObjectDisposedException)
        {
            _log.LogWarning(e, "No se pudieron guardar las opciones del Compresor");
        }
        finally
        {
            _saving.Release();
        }
    }

    public void Dispose() => _vm.PropertyChanged -= OnChanged;

    /// <summary>Lo guardado.</summary>
    private sealed record StoredOptions
    {
        public bool Store { get; init; }
        public bool Webp { get; init; } = true;
        public int WebpQuality { get; init; } = 80;
        public bool SplitStrips { get; init; } = true;
        public bool GuessInfo { get; init; } = true;
        public bool RenameBySeries { get; init; }
        public string? OutputDir { get; init; }
        public string? Existing { get; init; }
        public bool RecycleOriginals { get; init; }
        public bool EachFolder { get; init; } = true;
        public string? Destination { get; init; }
        public bool WebpForChapters { get; init; }
        public bool OptimizePng { get; init; } = true;
        public bool Renumber { get; init; } = true;
        public bool Live { get; init; } = true;
        public bool Ask { get; init; } = true;
    }
}
