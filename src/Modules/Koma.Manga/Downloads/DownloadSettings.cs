using System.Text.Json.Serialization;

namespace Koma.Manga.Downloads;

/// <summary>
/// Configuración › Descargas. Valores por defecto como en la versión 1.x. En Koma las carpetas (biblioteca, Listas,
/// exportación) no se guardan aquí ni tienen valor fijo: llegan de Ajustes › Rutas (<see cref="Library.LibraryPaths"/>, D-11)
/// y <see cref="Engine.DownloadSettingsService"/> las pone en cada lectura.
/// </summary>
public sealed record DownloadSettings
{
    public const string Key = "downloads";

    /// <summary>Biblioteca de manga principal (de <c>paths.manga</c>; no se guarda con los ajustes).</summary>
    [JsonIgnore] public string DownloadsRoot { get; init; } = "";
    /// <summary>Listas (de <c>paths.mangaReady</c>; no se guarda con los ajustes).</summary>
    [JsonIgnore] public string ReadyRoot { get; init; } = "";
    /// <summary>Carpeta de los CBZ exportados (de <c>paths.exports</c>); vacía: «Exportados» dentro de la carpeta de mangas.</summary>
    [JsonIgnore] public string ExportRoot { get; init; } = "";
    /// <summary>Al exportar, las páginas WebP se guardan como JPG (para lectores antiguos). Los originales no se tocan.</summary>
    public bool ExportWebpToJpg { get; init; }
    /// <summary>cbz (un archivo por capítulo) o folder (carpeta con una imagen por página).</summary>
    public string Format { get; init; } = "cbz";
    public string FolderPattern { get; init; } = "Capitulo {chapter_padded}{ - title}";
    public int ChapterPadding { get; init; } = 3;
    public int MaxParallelQueues { get; init; } = 2;
    public int PagesAtOnce { get; init; } = 4;
    public bool VerifyExisting { get; init; } = true;
    public bool OverwriteFiles { get; init; }
    public int MinImageBytes { get; init; } = 1024;
    public string PreferredGroup { get; init; } = "";
    public bool SaveHistory { get; init; } = true;
    public int MinFreeGb { get; init; } = 5;

    /// <summary>Descargar solo en las franjas de <see cref="Schedule"/> (fuera de ellas, las colas de descarga esperan).</summary>
    public bool ScheduleEnabled { get; init; }
    /// <summary>Franjas horarias del horario de descargas, cada una con sus días y su límite de velocidad.</summary>
    public IReadOnlyList<ScheduleWindow> Schedule { get; init; } = [];
    /// <summary>Límite de velocidad general en KB/s (0 = sin límite); con horario, manda el de la franja.</summary>
    public int SpeedLimitKBps { get; init; }
    /// <summary>Calidad WebP al optimizar las imágenes de los capítulos (50–100).</summary>
    public int OptimizeQuality { get; init; } = 85;

    public static DownloadSettings Default { get; } = new();

    /// <summary>Carpeta efectiva de exportación.</summary>
    public string ExportDirectory => string.IsNullOrWhiteSpace(ExportRoot) ? Path.Combine(DownloadsRoot, "Exportados") : ExportRoot;

    public IReadOnlyList<string> Validate()
    {
        var e = new List<string>();
        if (Format is not ("cbz" or "folder")) e.Add("Formato desconocido.");
        if (string.IsNullOrWhiteSpace(FolderPattern) || !FolderPattern.Contains("{chapter", StringComparison.Ordinal)) e.Add("El patrón del nombre debe incluir {chapter} o {chapter_padded}.");
        if (MaxParallelQueues is < 1 or > 4) e.Add("Series descargando a la vez: entre 1 y 4.");
        if (PagesAtOnce is not (1 or 2 or 4 or 8)) e.Add("Páginas simultáneas: 1, 2, 4 u 8.");
        if (MinImageBytes is < 0 or > 1_000_000) e.Add("Tamaño mínimo de imagen: entre 0 y 1.000.000 bytes.");
        if (MinFreeGb is < 0 or > 1000) e.Add("Espacio libre mínimo: entre 0 y 1000 GB.");
        if (SpeedLimitKBps is < 0 or > 1_000_000) e.Add("Límite de velocidad: entre 0 (sin límite) y 1.000.000 KB/s.");
        if (OptimizeQuality is < 50 or > 100) e.Add("Calidad al optimizar imágenes: entre 50 y 100.");
        if (ScheduleEnabled && Schedule.Count == 0) e.Add("El horario de descargas necesita al menos una franja.");
        foreach (var w in Schedule)
        {
            if (!DownloadSchedule.TryParseTime(w.From, out _) || !DownloadSchedule.TryParseTime(w.To, out _))
            {
                e.Add("Las horas del horario van como 00:00 o 23:30.");
                break;
            }
            if ((w.Days & 0x7F) == 0)
            {
                e.Add("Cada franja del horario necesita al menos un día.");
                break;
            }
            if (w.LimitKBps is < 0 or > 1_000_000)
            {
                e.Add("Límite de una franja: entre 0 (sin límite) y 1.000.000 KB/s.");
                break;
            }
        }
        return e;
    }
}