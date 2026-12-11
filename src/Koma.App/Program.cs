using System.Globalization;
using System.IO;
using Koma.Hosting;
using Koma.Hosting.Modules;
using Koma.App.Shell;
using Serilog;

namespace Koma.App;

/// <summary>
/// Un solo <c>Koma.exe</c>, un proceso por módulo (D-13). El modo lo decide el argumento: los
/// modos internos (<c>--module</c>, <c>--selftest</c>…) terminan sin cargar la ventana, y una segunda instancia del
/// shell le pasa sus argumentos a la primera y sale antes de tocar WPF, así que casi no cuesta.
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (!LaunchOptions.TryParse(args, out var parsed, out var error) || parsed is null)
        {
            ReportBadArguments(error);
            return ExitCodes.BadArguments;
        }
        var options = parsed;

        // Fechas y números en español en todos los procesos.
        var spanish = new CultureInfo("es-ES");
        CultureInfo.DefaultThreadCurrentCulture = spanish;
        CultureInfo.DefaultThreadCurrentUICulture = spanish;
        CultureInfo.CurrentCulture = spanish;
        CultureInfo.CurrentUICulture = spanish;

        var paths = new AppPaths(options.DataDirectory);
        return options.Mode switch
        {
            LaunchMode.Module => RunModule(options, paths),
            LaunchMode.SelfTest => SelfTest.Run(paths),
            LaunchMode.Shell => RunShell(options, paths, args),
            LaunchMode.Reader => RunReader(options, paths),
            LaunchMode.Player => RunPlayer(options, paths),
            LaunchMode.Headless => Koma.Compressor.CompressorHeadless.Run(args, paths),
            LaunchMode.PdfRender => Koma.Compressor.CompressorPdfHelper.Run(),
            // Menú de Windows 11 (lo arranca COM al hacer clic derecho): sin ventana, termina solo.
            LaunchMode.MenuServer => Explorer.MenuServer.RunFromArgs(options.HelperArgs),
            // «Empezar de cero»: borra la carpeta de datos cuando el shell ya se cerró (no abre su registro allí).
            LaunchMode.Setup when options.HelperArgs is [Setup.DataReset.Action, ..] => Setup.DataReset.Run(options.HelperArgs, options, paths),
            // Pasos del instalador: sin ventana y sin consola (Koma.exe es una app de ventana).
            LaunchMode.Setup => Setup.SetupCommands.Run(options.HelperArgs, paths),
            _ => NotAvailable(options, paths),
        };
    }

    private static int RunModule(LaunchOptions options, AppPaths paths)
    {
        var id = options.ModuleId!;
        paths.EnsureCreated();
        KomaLogging.Configure(paths, id);
        try
        {
            var host = ModuleCatalog.Create(id);
            if (host is null)
            {
                Log.Warning("El módulo {Module} todavía no existe en esta versión", id);
                return ExitCodes.NotAvailable;
            }
            return ModuleHostRunner.Run(host, paths, options);
        }
        finally
        {
            Log.CloseAndFlush();
        }
    }

    /// <summary>
    /// Una ventana del lector. Con <c>--reader &lt;serie&gt;:&lt;cap&gt;</c> lleva la biblioteca (cliente IPC del módulo Manga)
    /// para abrir el capítulo, pasar al siguiente y guardar la posición en manga.db. Un archivo suelto se abre sin ella
    /// (su posición va a <c>Reader\reading.json</c> y el anterior o siguiente sale de su carpeta).
    /// </summary>
    private static int RunReader(LaunchOptions options, AppPaths paths)
    {
        // El icono de Koma en la ventana del lector (Koma.Reader no lo pone).
        Shell.KomaIcon.ApplyToAllWindows();
        if (options.Reader is { IsFile: false })
        {
            var library = new Reader.MangaReaderLibrary();
            try { return Koma.Reader.ReaderApp.Run(options, paths, library); }
            finally { library.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2)); }
        }
        return Koma.Reader.ReaderApp.Run(options, paths);
    }

    /// <summary>
    /// Una ventana del reproductor de Series (D-17) con el episodio de <c>--player</c>: cliente IPC del módulo Series para
    /// abrirlo, guardar la posición y pasar al siguiente.
    /// </summary>
    private static int RunPlayer(LaunchOptions options, AppPaths paths)
    {
        Shell.KomaIcon.ApplyToAllWindows();
        var library = new Player.SeriesPlayerLibrary();
        try { return Koma.Player.PlayerApp.Run(options, paths, library); }
        finally { library.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2)); }
    }

    private static int RunShell(LaunchOptions options, AppPaths paths, string[] args)
    {
        var instance = new SingleInstance();
        if (!instance.IsFirst && SingleInstance.Send(args.Length > 0 ? args : ["--show"]))
        {
            instance.Dispose();
            return ExitCodes.Ok;
        }
        paths.EnsureCreated();
        KomaLogging.Configure(paths, "shell");
        try
        {
            var app = new ShellApp(options, paths, instance);
            return app.Run();
        }
        finally
        {
            Log.CloseAndFlush();
        }
    }

    private static int NotAvailable(LaunchOptions options, AppPaths paths)
    {
        paths.EnsureCreated();
        KomaLogging.Configure(paths, options.Mode.ToString().ToLowerInvariant());
        Log.Warning("El modo {Mode} todavía no está disponible ({Args})", options.Mode, string.Join(' ', options.Raw));
        Log.CloseAndFlush();
        return ExitCodes.NotAvailable;
    }

    private static void ReportBadArguments(string? error)
    {
        try
        {
            var paths = new AppPaths();
            paths.EnsureCreated();
            KomaLogging.Configure(paths, "shell");
            Log.Error("Argumentos inválidos: {Error}", error);
            Log.CloseAndFlush();
        }
        catch (IOException)
        {
            // sin registro: no hay dónde avisar
        }
    }
}

/// <summary>Los módulos de Koma: cada uno corre en su propio proceso (<c>Koma.exe --module &lt;id&gt;</c>, D-13).</summary>
internal static class ModuleCatalog
{
    public static IModuleHost? Create(string moduleId) => moduleId switch
    {
        Contracts.ModuleIds.Echo => new EchoModuleHost(),
        Contracts.ModuleIds.Manga => new Koma.Manga.MangaModuleHost(),
        Contracts.ModuleIds.Series => new Koma.Series.SeriesModuleHost(),
        Contracts.ModuleIds.Compressor => new Koma.Compressor.CompressorModuleHost(),
        Contracts.ModuleIds.Server => new Koma.Server.ServerModuleHost(),
        _ => null,
    };

    /// <summary>Los que el shell registra en el supervisor (en el orden de la pantalla Procesos).</summary>
    public static IReadOnlyList<string> Available { get; } =
        [Contracts.ModuleIds.Manga, Contracts.ModuleIds.Series, Contracts.ModuleIds.Compressor, Contracts.ModuleIds.Server, Contracts.ModuleIds.Echo];
}
