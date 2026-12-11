namespace Koma.Hosting;

/// <summary>
/// Carpeta de los datos internos (bases, caché, registros). Por defecto, %LOCALAPPDATA%\Koma: fuera de la carpeta
/// de instalación, para que actualizar o reinstalar no los borre. <c>--data-dir</c> la reemplaza entera (pruebas).
/// Las carpetas de contenido del usuario (biblioteca, descargas…) no van aquí: son <see cref="Paths.PathSettings"/>.
/// </summary>
public sealed class AppPaths
{
    public AppPaths(string? dataDirectory = null)
    {
        DataDirectory = Path.GetFullPath(dataDirectory ?? DefaultDataDirectory);
    }

    public static string DefaultDataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Koma");

    /// <summary>Carpeta del exe; ninguna ruta de datos ni de contenido puede quedar dentro (D-11).</summary>
    public static string InstallDirectory => Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);

    public string DataDirectory { get; }
    public string LogsDirectory => Path.Combine(DataDirectory, "Logs");
    public string CacheDirectory => Path.Combine(DataDirectory, "Cache");
    public string WorkDirectory => Path.Combine(DataDirectory, "Work");
    public string BackupsDirectory => Path.Combine(DataDirectory, "Backups");
    public string SourcesDirectory => Path.Combine(DataDirectory, "sources");

    public string CoreDatabasePath => Path.Combine(DataDirectory, "core.db");

    /// <summary>Rutas de la biblioteca (D-11) de antes de <c>core.db</c>: el shell las importa una vez a <c>Settings["paths"]</c>.</summary>
    public string PathSettingsFile => Path.Combine(DataDirectory, "paths.json");

    /// <summary>Plantilla de Serilog del registro de un proceso: <c>Logs\shell-.log</c>, <c>Logs\manga-.log</c>…</summary>
    public string LogFileTemplate(string processName) => Path.Combine(LogsDirectory, processName + "-.log");

    public void EnsureCreated()
    {
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(LogsDirectory);
        Directory.CreateDirectory(CacheDirectory);
        Directory.CreateDirectory(WorkDirectory);
        Directory.CreateDirectory(BackupsDirectory);
        Directory.CreateDirectory(SourcesDirectory);
    }
}
