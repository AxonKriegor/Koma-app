using System.Reflection;
using Serilog;
using Serilog.Events;
using Serilog.Extensions.Logging;

namespace Koma.Hosting;

/// <summary>
/// Serilog con un archivo por proceso: <c>Logs\shell-AAAAMMDD.log</c>, <c>Logs\manga-…</c>, <c>Logs\echo-…</c>. 14 días.
/// Modo compartido: varios lectores (o ayudantes) escriben en el mismo archivo sin pisarse.
/// </summary>
public static class KomaLogging
{
    public static void Configure(AppPaths paths, string processName)
    {
        Directory.CreateDirectory(paths.LogsDirectory);
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .MinimumLevel.Override("StreamJsonRpc", LogEventLevel.Warning)
            // «OsPid» y no «Pid»: muchos mensajes ya llevan un {Pid} propio (el del módulo) y el enriquecedor no lo pisa.
            .Enrich.WithProperty("OsPid", Environment.ProcessId)
            .Enrich.WithProperty("SourceContext", "Koma." + processName)
            .WriteTo.File(paths.LogFileTemplate(processName),
                rollingInterval: RollingInterval.Day, retainedFileCountLimit: 14, shared: true,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] [{OsPid}] {SourceContext}: {Message:lj}{NewLine}{Exception}")
            .CreateLogger();

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Log.Fatal(e.ExceptionObject as Exception, "Excepción no controlada en {Process}", processName);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Error(e.Exception, "Excepción no observada en una tarea");
            e.SetObserved();
        };
    }

    /// <summary>Fábrica de <see cref="Microsoft.Extensions.Logging.ILogger"/> sobre el Serilog global.</summary>
    public static Microsoft.Extensions.Logging.ILoggerFactory CreateLoggerFactory() => new SerilogLoggerFactory(Log.Logger, dispose: false);
}

/// <summary>Versión de la app (la de Directory.Build.props), para el estado de los módulos y Acerca de.</summary>
public static class KomaVersion
{
    public static string Current { get; } =
        typeof(KomaVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? typeof(KomaVersion).Assembly.GetName().Version?.ToString() ?? "0.0.0";
}

/// <summary>Códigos de salida de los procesos de Koma. El supervisor reinicia todo lo que no sea <see cref="Ok"/>.</summary>
public static class ExitCodes
{
    public const int Ok = 0;
    public const int Error = 1;
    public const int BadArguments = 2;

    /// <summary>Ya hay otro proceso de ese módulo (mutex <c>Koma.Module.&lt;id&gt;</c>).</summary>
    public const int AlreadyRunning = 3;

    /// <summary>El modo o el módulo pedido todavía no existe en esta versión.</summary>
    public const int NotAvailable = 4;
}
