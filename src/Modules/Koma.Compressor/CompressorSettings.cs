using Koma.Contracts.Compressor;
using Koma.Hosting;
using Koma.Hosting.Paths;
using Koma.Compressor.Pipeline;

namespace Koma.Compressor;

/// <summary>
/// Configuración del Compresor en su proceso (el módulo o el modo sin ventana).
/// </summary>
/// <remarks>
/// <para><b>Las carpetas «Por revisar» y «Listos»</b> llegan por las dos vías: el shell, que es quien lee y escribe las
/// rutas de Ajustes › Rutas en core.db (un solo escritor por base), las manda en cada pedido
/// (<see cref="CompressorFolders"/> del contrato); y estas son las del host, para cuando el pedido no trae ninguna (el modo
/// <c>--headless</c>, o un shell viejo): salen de <c>paths.json</c> de la carpeta de datos o, si no hay, de los valores por
/// defecto de D-11 (<c>{raíz}\Compresor\Por revisar</c> y <c>…\Listos</c>). Así un cambio de ruta en Ajustes vale en el
/// siguiente pedido sin reiniciar el módulo, y el módulo nunca abre core.db.</para>
/// </remarks>
public sealed class CompressorSettings
{
    /// <summary>Las carpetas del host (se usan si el pedido no trae otras).</summary>
    public CompressorFolders Folders { get; init; } = new();

    /// <summary>El ejecutable de los ayudantes <c>--pdf-render</c> (Koma.exe); null = los PDF se dibujan en este proceso.</summary>
    public string? PdfHelperExe { get; init; }

    /// <summary>Dónde se extraen las páginas de un RAR sólido o un 7z (<c>Cache\Pages</c>); null = la carpeta temporal.</summary>
    public string? CacheDirectory { get; init; }

    public bool UseDiskGate { get; init; } = true;

    /// <summary>CBZ en marcha a la vez; 0 = la mitad de los hilos, entre 4 y 16 (los discos ponen su propio límite).</summary>
    public int MaxParallelJobs { get; init; }

    /// <summary>Cómo se manda algo a la papelera (las pruebas lo cambian para no tocar la papelera de verdad).</summary>
    public Action<string> Recycle { get; init; } = Recycler.SendToRecycleBin;

    internal int ParallelJobs => MaxParallelJobs > 0 ? MaxParallelJobs : Math.Clamp(Environment.ProcessorCount / 2, 4, 16);

    /// <summary>La del proceso: carpetas de <c>paths.json</c> (o las de D-11), caché de Koma y Koma.exe como ayudante de PDF.</summary>
    public static CompressorSettings FromPaths(AppPaths paths)
    {
        PathSettings saved;
        try
        {
            saved = new JsonFilePathSettingsStore(paths.PathSettingsFile).LoadAsync().GetAwaiter().GetResult();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            saved = new PathSettings(); // los de siempre
        }
        var resolver = new PathResolver(saved, PathEnvironment.For(paths));
        return new CompressorSettings
        {
            Folders = new CompressorFolders(resolver.Get(PathCategory.CompressorReview), resolver.Get(PathCategory.CompressorDone)),
            PdfHelperExe = HelperExe(),
            CacheDirectory = Path.Combine(paths.CacheDirectory, "Pages"),
        };
    }

    /// <summary>Koma.exe, si este proceso lo es (en las pruebas el proceso es otro y no se lanzan ayudantes).</summary>
    public static string? HelperExe() =>
        Environment.ProcessPath is { } exe && Path.GetFileNameWithoutExtension(exe).Equals("Koma", StringComparison.OrdinalIgnoreCase) ? exe : null;
}
