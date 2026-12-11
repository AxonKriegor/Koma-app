using System.IO;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Threading;
using Koma.Cbz.Optimize;
using Koma.Contracts;
using Koma.Formats;
using Koma.Hosting;
using Koma.Reader.Library;
using Koma.Reader.Settings;
using Koma.Reader.ViewModels;
using Koma.Reader.Views;
using Koma.UI;
using Serilog;

namespace Koma.Reader;

/// <summary>
/// El proceso del lector (<c>Koma.exe --reader &lt;archivo&gt;</c> o <c>--reader &lt;serie&gt;:&lt;cap&gt;[:&lt;pág&gt;]</c>): una
/// ventana por proceso, sin límite de instancias (un CBZ dañado tumba solo esa ventana). Lo llama <c>Program.Main</c> de
/// Koma.App con el modo <see cref="LaunchMode.Reader"/>; termina al cerrar la ventana.
/// </summary>
public sealed class ReaderApp : Application
{
    private readonly LaunchOptions _options;
    private readonly AppPaths _paths;
    private readonly IReaderLibrary _library;
    private readonly IReadingStore _store;
    private readonly IReaderSettingsStore _settings;

    private ReaderApp(LaunchOptions options, AppPaths paths, IReaderLibrary library, IReadingStore store, IReaderSettingsStore settings)
    {
        _options = options;
        _paths = paths;
        _library = library;
        _store = store;
        _settings = settings;
        ShutdownMode = ShutdownMode.OnMainWindowClose;
    }

    /// <summary>Carpeta de los datos del lector: <c>&lt;datos&gt;\Reader</c>.</summary>
    public static string DataDirectory(AppPaths paths) => Path.Combine(paths.DataDirectory, "Reader");

    /// <summary>Dónde se extraen las páginas de un RAR sólido o un 7z: <c>&lt;datos&gt;\Cache\Pages</c>.</summary>
    public static string PageCacheDirectory(AppPaths paths) => Path.Combine(paths.CacheDirectory, "Pages");

    /// <summary>
    /// Opciones de los orígenes en Koma: caché de páginas propia, turno de disco y las páginas de PDF dibujadas guardadas
    /// con el codificador de Koma.Cbz (WebP/JPEG) en vez de PNG.
    /// </summary>
    public static PageSourceOptions SourceOptions(AppPaths paths) => new(
        CacheDirectory: PageCacheDirectory(paths),
        PdfEncoder: (p, q) => WebpEncoder.EncodeBgra(p.Width, p.Height, p.Stride, p.Bgra, q),
        UseDiskGate: true);

    /// <summary>
    /// Abre la ventana del lector y espera a que se cierre. Devuelve el código de salida del proceso. Sin
    /// <paramref name="library"/> (el módulo Manga aún no la da por IPC), <c>--reader &lt;serie&gt;:&lt;cap&gt;</c> avisa y no
    /// abre nada; sin <paramref name="store"/>, el progreso y los marcadores van a <c>&lt;datos&gt;\Reader\reading.json</c>.
    /// </summary>
    public static int Run(LaunchOptions options, AppPaths paths, IReaderLibrary? library = null, IReadingStore? store = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(paths);
        var request = options.Reader ?? options.OpenFiles.Select(f => ReadRequest.ForFile(f)).FirstOrDefault();
        if (request is null) return ExitCodes.BadArguments;
        paths.EnsureCreated();
        KomaLogging.Configure(paths, "reader");
        try
        {
            var dir = DataDirectory(paths);
            var app = new ReaderApp(options, paths, library ?? NoReaderLibrary.Instance,
                store ?? new JsonReadingStore(Path.Combine(dir, "reading.json")),
                new JsonReaderSettingsStore(Path.Combine(dir, "settings.json")));
            return app.Start(request);
        }
        catch (Exception e)
        {
            Log.Fatal(e, "El lector se cerró por un error");
            return ExitCodes.Error;
        }
        finally
        {
            Log.CloseAndFlush();
        }
    }

    private int Start(ReadRequest request)
    {
        FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement),
            new FrameworkPropertyMetadata(XmlLanguage.GetLanguage("es-ES")));
        DispatcherUnhandledException += OnUnhandled;
        KomaTheme.Load(Resources);

        var settings = _settings.Load();
        var options = SourceOptions(_paths);
        var vm = new ReaderViewModel(_settings, _store, _library, (path, ct) => PageSource.OpenAsync(path, options, ct));
        var window = new ReaderWindow(vm);
        MainWindow = window;
        window.Show();
        if (settings.Fullscreen) window.ToggleFullscreen();
        Log.Information("Lector abierto (pid {Pid}): {Request}", Environment.ProcessId, request);
        // Dentro del bucle de la ventana: las continuaciones vuelven al hilo de la interfaz (antes de Run no hay contexto).
        Dispatcher.BeginInvoke(() => _ = OpenAsync(vm, request));
        var code = Run();
        Log.Information("Lector cerrado (pid {Pid})", Environment.ProcessId);
        return code;
    }

    private static async Task OpenAsync(ReaderViewModel vm, ReadRequest request)
    {
        var ok = request.FilePath is { } file
            ? await vm.OpenAsync(file, request.Page)
            : await vm.OpenChapterAsync(request.SeriesId!, request.Chapter!, request.Page);
        if (ok) Log.Information("Abierto {Title}: {Pages} páginas, primera página en {Ms} ms", vm.Title, vm.PageCount, vm.FirstPageTime?.TotalMilliseconds);
        else Log.Warning("No se pudo abrir {Request}: {Error}", request, vm.Error);
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error(e.Exception, "Error no controlado en el lector");
        // Una página dañada no debe cerrar la ventana: se avisa y se sigue.
        if (MainWindow?.DataContext is ReaderViewModel vm) vm.ShowToast("Error inesperado: " + e.Exception.Message);
        e.Handled = true;
    }
}
