using System.Windows;
using System.Windows.Markup;
using System.Windows.Threading;
using Koma.Hosting;
using Koma.Player.Engine;
using Koma.Player.ViewModels;
using Koma.Player.Views;
using Koma.UI;
using Serilog;

namespace Koma.Player;

/// <summary>
/// El proceso del reproductor (<c>Koma.exe --player &lt;episodio&gt;</c>, D-17): una ventana por proceso, como el lector (un
/// vídeo dañado tumba solo esa ventana). Lo llama <c>Program.Main</c> de Koma.App con el modo <see cref="LaunchMode.Player"/>
/// y la biblioteca (cliente IPC del módulo Series); termina al cerrar la ventana.
/// </summary>
public sealed class PlayerApp : Application
{
    private readonly IPlayerLibrary _library;

    private PlayerApp(IPlayerLibrary library)
    {
        _library = library;
        ShutdownMode = ShutdownMode.OnMainWindowClose;
    }

    public static int Run(LaunchOptions options, AppPaths paths, IPlayerLibrary library)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(paths);
        if (options.PlayerEpisodeId is not { } episodeId) return ExitCodes.BadArguments;
        paths.EnsureCreated();
        KomaLogging.Configure(paths, "player");
        try
        {
            return new PlayerApp(library).Start(episodeId);
        }
        catch (Exception e)
        {
            Log.Fatal(e, "El reproductor se cerró por un error");
            return ExitCodes.Error;
        }
        finally
        {
            Log.CloseAndFlush();
        }
    }

    private int Start(int episodeId)
    {
        FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement),
            new FrameworkPropertyMetadata(XmlLanguage.GetLanguage("es-ES")));
        DispatcherUnhandledException += OnUnhandled;
        KomaTheme.Load(Resources);

        var vm = new PlayerViewModel(new VlcMediaEngine(), _library);
        var window = new PlayerWindow(vm);
        MainWindow = window;
        window.Show();
        Log.Information("Reproductor abierto (pid {Pid}): episodio {Episode}", Environment.ProcessId, episodeId);
        // Dentro del bucle de la ventana (y con el VideoView ya cargado): las continuaciones vuelven al hilo de la interfaz.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => _ = OpenAsync(vm, episodeId));
        var code = Run();
        Log.Information("Reproductor cerrado (pid {Pid})", Environment.ProcessId);
        return code;
    }

    private static async Task OpenAsync(PlayerViewModel vm, int episodeId)
    {
        if (await vm.OpenAsync(episodeId)) Log.Information("Reproduciendo {Title}", vm.Title);
        else Log.Warning("No se pudo abrir el episodio {Episode}: {Error}", episodeId, vm.Error);
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error(e.Exception, "Error no controlado en el reproductor");
        e.Handled = true;
    }
}
