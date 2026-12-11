using System.IO;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Threading;
using Koma.App.Settings;
using Koma.Contracts;
using Koma.Data;
using Koma.Data.Core;
using Koma.Hosting;
using Koma.Hosting.Paths;
using Koma.Hosting.Supervision;
using Koma.UI;
using Koma.UI.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;

namespace Koma.App.Shell;

/// <summary>
/// El shell (arranque de arquitectura.md): tema de Koma.UI, <c>core.db</c> (el shell es su único escritor: se copia si hay
/// migraciones y se migra al arrancar), rutas y apariencia guardadas en ella, la ventana con su menú y su barra de estado,
/// la bandeja y el supervisor de los módulos.
/// </summary>
internal sealed class ShellApp : Application
{
    private readonly LaunchOptions _options;
    private readonly AppPaths _paths;
    private readonly SingleInstance _instance;
    private readonly CancellationTokenSource _shutdown = new();
    private ILoggerFactory? _loggerFactory;
    private JobObject? _job;
    private ServiceProvider? _services;
    private TrayIcon? _tray;
    private MainWindow? _window;

    public ShellApp(LaunchOptions options, AppPaths paths, SingleInstance instance)
    {
        _options = options;
        _paths = paths;
        _instance = instance;
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement),
            new FrameworkPropertyMetadata(XmlLanguage.GetLanguage("es-ES")));
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        _loggerFactory = KomaLogging.CreateLoggerFactory();

        // 1. Sistema de diseño (antes de crear cualquier ventana) y las plantillas de las vistas de los módulos.
        KomaTheme.Load(Resources);
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = Koma.Series.Views.SeriesViews.TemplatesSource });
        Koma.Compressor.Views.CompressorUi.LoadTemplates(Resources);
        Koma.Manga.Views.MangaViews.LoadTemplates(Resources);

        // 2. core.db, rutas y apariencia. Una carpeta de datos nueva (sin core.db ni rutas de antes) pide la primera
        // configuración: recién instalado o después de «Empezar de cero».
        var freshData = !File.Exists(_paths.CoreDatabasePath) && !File.Exists(_paths.PathSettingsFile);
        try
        {
            _services = BuildServices();
            var status = _services.GetRequiredService<DatabaseInitializer<CoreDbContext>>().Initialize();
            Log.Information("core.db lista: {Path}, esquema {Schema}{Backup}", status.DatabasePath, status.SchemaVersion,
                status.PreMigrationBackupPath is { } b ? $", copia previa {b}" : "");
            var pathService = _services.GetRequiredService<PathSettingsService>();
            Task.Run(() => pathService.LoadAsync()).GetAwaiter().GetResult();
            var settings = _services.GetRequiredService<ISettingsStore>();
            var shellState = _services.GetRequiredService<ShellState>();
            shellState.Preferences =
                Task.Run(() => settings.GetAsync<ShellPreferences>(ShellPreferences.Key, SettingsJson.Options)).GetAwaiter().GetResult() ?? new();
            shellState.DataDirectoryArgument = _options.DataDirectory;
            shellState.Exit = ExitApp;
            _services.GetRequiredService<ThemeService>().LoadAndApply();
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "No se pudo preparar core.db");
            MessageBox.Show($"Koma no pudo abrir su base de ajustes (core.db):\n\n{ex.Message}\n\nLos detalles están en el registro de {_paths.LogsDirectory}.",
                "Koma", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(ExitCodes.Error);
            return;
        }

        // 3. Ventana.
        var shell = _services.GetRequiredService<ShellViewModel>();
        _window = new MainWindow(shell);
        MainWindow = _window;
        _services.GetRequiredService<ThemeService>().Attach(_window);
        var state = _services.GetRequiredService<ShellState>();
        _window.HideOnClose = () => state.Preferences.CloseToTray && _tray is not null;
        _window.HiddenToTray += (_, _) => _tray?.OnHidden();
        _window.Closed += (_, _) => Shutdown(ExitCodes.Ok);

        try
        {
            _tray = new TrayIcon(() => _window.BringToFront(), () => { _window.BringToFront(); shell.Open("procesos"); }, ExitApp);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log.Warning(ex, "Sin icono en la bandeja");
        }

        // Con la primera configuración pendiente no se abre ninguna pantalla (Inicio arrancaría Manga y leería la carpeta de
        // por defecto antes de que se elija la buena): se abre al terminarla.
        if (!freshData) shell.Open(_options.Page, _options.PageParameter);
        var modules = _services.GetRequiredService<ModuleScreens>();
        _ = StartModulesAsync(modules, _options);
        // --minimized: arranca en la bandeja (si no hay bandeja, minimizada).
        if (_options.Minimized && _tray is not null)
        {
            _window.WindowState = WindowState.Normal;
        }
        else
        {
            if (_options.Minimized) _window.WindowState = WindowState.Minimized;
            _window.Show();
        }

        // Una segunda instancia nos pasa sus argumentos: se muestra la ventana y se atiende --page.
        _instance.Listen(args => Dispatcher.InvokeAsync(() =>
        {
            _window.BringToFront();
            if (!LaunchOptions.TryParse(args, out var o, out _) || o is null) return;
            if (o.Page is { } page) shell.Open(page, o.PageParameter);
            _ = modules.HandleArgumentsAsync(o, shell.Navigation);
        }));

        // 4. Con la ventana ya a la vista: el aviso de «Empezar de cero» (si quedó alguno) y la primera configuración.
        _window.Dispatcher.InvokeAsync(() => ShowStartupDialogsAsync(freshData), DispatcherPriority.ApplicationIdle);

        // 5. Copia programada de core.db, un rato después de arrancar (no compite con la primera pantalla).
        _ = RunScheduledBackupAsync(_shutdown.Token);

        // 6. ¿Hay una versión nueva? Un rato después de arrancar y solo con la carpeta de datos de siempre (una copia de
        // prueba con --data-dir no avisa).
        if (_options.DataDirectory is null) _ = CheckUpdatesAsync(shell, _shutdown.Token);
        Log.Information("Shell abierto (pid {Pid}, datos {Data})", Environment.ProcessId, _paths.DataDirectory);
    }

    private ServiceProvider BuildServices()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_loggerFactory!);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddSingleton(_paths);
        services.AddSingleton(TimeProvider.System);

        // core.db: las copias van donde diga paths.backups (se lee antes de abrir la base; un cambio se aplica al reiniciar).
        var environment = PathEnvironment.For(_paths);
        var stored = CorePathSettingsStore.ReadBeforeStartup(_paths.CoreDatabasePath, _paths.PathSettingsFile) ?? new PathSettings();
        var backups = new PathResolver(stored, environment).Get(PathCategory.Backups);
        try
        {
            Directory.CreateDirectory(backups);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            Log.Warning(ex, "La carpeta de copias {Folder} no está disponible: se usa la de los datos", backups);
            backups = _paths.BackupsDirectory;
        }
        services.AddKomaDatabase<CoreDbContext>(CoreDatabase.Options(_paths.DataDirectory, backups));
        services.AddSingleton<ISettingsStore>(sp => sp.GetRequiredService<SettingsStore<CoreDbContext>>());
        services.AddSingleton<IAppearanceStore, CoreAppearanceStore>();
        services.AddSingleton<IPathSettingsStore>(sp => new CorePathSettingsStore(sp.GetRequiredService<ISettingsStore>(), _paths.PathSettingsFile,
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("Koma.Paths")));
        services.AddSingleton(sp => new PathSettingsService(sp.GetRequiredService<IPathSettingsStore>(), environment));
        services.AddSingleton<ShellState>();

        // Interfaz.
        services.AddSingleton(sp => new ThemeService(sp.GetRequiredService<IAppearanceStore>()));
        services.AddSingleton<NavigationService>();
        services.AddSingleton<INavigationService>(sp => sp.GetRequiredService<NavigationService>());
        services.AddSingleton<DialogService>();
        services.AddSingleton<IDialogService>(sp => sp.GetRequiredService<DialogService>());
        services.AddSingleton(sp =>
        {
            var toasts = new ToastService();
            toasts.ActionFailed += (label, ex) => Log.Warning(ex, "Falló la acción «{Action}» de un aviso", label);
            return toasts;
        });
        services.AddSingleton<IToastService>(sp => sp.GetRequiredService<ToastService>());

        // Supervisor de los módulos (D-13) y el lector: una ventana por proceso, dentro del mismo Job Object. Para abrir un
        // capítulo de la biblioteca el módulo Manga tiene que estar en marcha (el lector solo se conecta a él).
        services.AddSingleton(sp => CreateSupervisor(sp.GetRequiredService<ILoggerFactory>().CreateLogger("Koma.Supervisor")));
        // Lo que se abre para leer va al panel de Koma; «Ventana aparte» usa la ventana de siempre (un proceso por cómic).
        services.AddSingleton(sp =>
        {
            var supervisor = sp.GetRequiredService<Supervisor>(); // crea el Job Object
            var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Koma.Reader");
            var processes = new ReaderProcessLauncher(Environment.ProcessPath ?? throw new InvalidOperationException("No se sabe la ruta del exe."),
                _options.DataDirectory, _job, log);
            return new SeparateReaderLauncher(new MangaAwareReaderLauncher(processes, supervisor, log));
        });
        services.AddSingleton<IReaderLauncher>(sp => new InAppReaderLauncher(() => sp.GetRequiredService<ModuleScreens>().ReaderScreen,
            sp.GetRequiredService<Supervisor>(), sp.GetRequiredService<ILoggerFactory>().CreateLogger("Koma.Reader")));
        // El reproductor de Series (D-17), igual: su proceso solo se conecta al módulo Series.
        services.AddSingleton<IVideoPlayerLauncher>(sp =>
        {
            var supervisor = sp.GetRequiredService<Supervisor>();
            var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Koma.Player");
            var processes = new PlayerProcessLauncher(Environment.ProcessPath ?? throw new InvalidOperationException("No se sabe la ruta del exe."),
                _options.DataDirectory, _job, log);
            return new Player.SeriesAwarePlayerLauncher(processes, supervisor, log);
        });
        services.AddSingleton<ModuleScreens>();

        // Pantallas.
        services.AddSingleton<PathsSettingsViewModel>();
        services.AddSingleton<ProcessesViewModel>();
        services.AddSingleton<AppearanceSettingsViewModel>();
        services.AddSingleton<BackupsSettingsViewModel>();
        services.AddSingleton<Updates.UpdateService>();
        services.AddSingleton<Updates.UpdatesViewModel>();
        services.AddSingleton<AboutViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<Func<SettingsViewModel>>(sp => () => sp.GetRequiredService<SettingsViewModel>());
        services.AddSingleton<ShellViewModel>();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
    }

    private Supervisor CreateSupervisor(Microsoft.Extensions.Logging.ILogger log)
    {
        try
        {
            _job = new JobObject();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Log.Warning(ex, "Sin Job Object: los módulos podrían quedar huérfanos si el shell se cae");
        }
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("No se sabe la ruta del exe.");
        // --data-dir se hereda: los módulos usan la misma carpeta de datos que el shell.
        var launcher = new ProcessModuleLauncher(exe, _options.DataDirectory, _job, log);
        var supervisor = new Supervisor(launcher, new PipeModuleConnector(), new SupervisorOptions(), log);
        // Políticas de arquitectura.md: Manga y Series se cierran tras 10 min sin trabajo ni otros clientes; Compartir se
        // reinicia si se cae (AutoRestart) y no se cierra por inactividad mientras el shell lo use.
        foreach (var id in ModuleCatalog.Available) supervisor.Register(ModulePolicy.Default(id));
        supervisor.ModuleEvent += (_, ev) => Log.Information("Supervisor: {Kind} {Module} pid {Pid} {Reason}", ev.Kind.ToString(), ev.ModuleId, ev.ProcessId, ev.Reason ?? "");
        supervisor.ModuleCrashed += (_, ev) => Dispatcher.InvokeAsync(() =>
            _services?.GetService<ToastService>()?.Show($"El módulo «{supervisor.GetPolicy(ev.ModuleId).DisplayName}» se cerró inesperadamente. " +
                                                        "La ventana y los demás módulos siguen; el supervisor lo reinicia.", ToastKind.Warning));
        return supervisor;
    }

    /// <summary>
    /// Opciones guardadas de Comprimir, lo que pidan los argumentos (<c>--compress</c>, <c>--edit</c>, rutas para el lector)
    /// y la política de arranque del supervisor (Manga con colas pendientes, Compartir si quedó encendido).
    /// </summary>
    private async Task StartModulesAsync(ModuleScreens modules, LaunchOptions options)
    {
        try
        {
            await modules.LoadAsync();
            await modules.HandleArgumentsAsync(options, modules.Navigation);
            await modules.StartAtLaunchAsync();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Al preparar las pantallas de los módulos");
        }
    }

    /// <summary>
    /// Lo que «Empezar de cero» no pudo hacer (lo deja escrito en la carpeta de datos) y la primera configuración, solo
    /// con una carpeta de datos nueva. Quien ya usaba Koma queda marcado como configurado sin verla.
    /// </summary>
    private async Task ShowStartupDialogsAsync(bool freshData)
    {
        if (_services is null) return;
        var dialogs = _services.GetRequiredService<IDialogService>();
        var settings = _services.GetRequiredService<ISettingsStore>();
        var log = _services.GetRequiredService<ILoggerFactory>().CreateLogger("Koma.FirstRun");
        try
        {
            var notice = Path.Combine(_paths.DataDirectory, Setup.DataReset.NoticeFile);
            if (File.Exists(notice))
            {
                var text = await File.ReadAllTextAsync(notice);
                File.Delete(notice);
                await dialogs.MessageAsync("Empezar de cero", text, DialogKind.Warning);
            }

            var saved = await settings.GetAsync<FirstRunState>(FirstRunState.Key, SettingsJson.Options);
            if (FirstRunState.ShouldShow(freshData, saved))
            {
                var wizard = new FirstRunDialogViewModel(_services.GetRequiredService<PathSettingsService>(), dialogs,
                    _services.GetRequiredService<ThemeService>(), settings, () => _services.GetRequiredService<PathsSettingsViewModel>().NotifySaved(), log);
                await dialogs.ShowAsync<bool>(wizard);
            }
            // Cerrado con Esc, o Koma ya estaba configurado de antes: no se vuelve a preguntar.
            if (saved is not { Done: true }) await FirstRunDialogViewModel.MarkDoneAsync(settings);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Al mostrar la primera configuración");
        }
        finally
        {
            // Ahora sí, la pantalla de arranque (con las carpetas ya elegidas).
            if (freshData) _services.GetRequiredService<ShellViewModel>().Open(_options.Page, _options.PageParameter);
        }
    }

    private async Task CheckUpdatesAsync(ShellViewModel shell, CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            if (_services is null) return;
            var updates = _services.GetRequiredService<Updates.UpdatesViewModel>();
            await await Dispatcher.InvokeAsync(() => updates.StartupCheckAsync(() => shell.Open(SettingsSections.About)));
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task RunScheduledBackupAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(45), ct);
            if (_services is null) return;
            var settings = _services.GetRequiredService<ISettingsStore>();
            var policy = await settings.GetAsync<BackupPolicy>(BackupPolicy.Key, SettingsJson.Options, ct) ?? BackupPolicy.Default;
            var backups = _services.GetRequiredService<BackupManager<CoreDbContext>>();
            var created = await backups.RunScheduledAsync(policy, ct);
            await Task.Run(() => backups.Tidy(policy), ct);
            if (created is not null) Log.Information("Copia automática de core.db: {File}", created.FileName);
        }
        catch (OperationCanceledException)
        {
            // se cerró Koma antes
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "La copia automática de core.db falló");
        }
    }

    /// <summary>Salir de verdad (bandeja › Salir).</summary>
    private void ExitApp()
    {
        if (_window is not null)
        {
            _window.IsExiting = true;
            _window.Close();
        }
        else
        {
            Shutdown(ExitCodes.Ok);
        }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        if (_window is not null) _window.IsExiting = true;
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _shutdown.Cancel();
        _tray?.Dispose();
        if (_services is not null)
        {
            try
            {
                // Detiene los módulos de forma ordenada (Supervisor.DisposeAsync) y suelta el resto de servicios.
                var services = _services;
                Task.Run(async () => await services.DisposeAsync()).Wait(TimeSpan.FromSeconds(15));
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Al detener los módulos");
            }
        }
        // Lo que no se haya cerrado, lo mata el Job Object.
        _job?.Dispose();
        _loggerFactory?.Dispose();
        _instance.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Log.Information("Shell cerrado");
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error(e.Exception, "Error no controlado en la interfaz");
        var toasts = _services?.GetService<ToastService>();
        if (toasts is not null && _window is { IsVisible: true })
            toasts.ShowError("Se produjo un error inesperado. Koma sigue funcionando; los detalles están en el registro.");
        else
            MessageBox.Show("Se ha producido un error inesperado. Koma puede seguir funcionando; los detalles se han guardado en el registro.",
                "Koma", MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }
}
