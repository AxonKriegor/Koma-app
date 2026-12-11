namespace Koma.Contracts.Compressor;

/// <summary>Identidad del módulo Compresor (<c>Koma.exe --module compressor</c>) y sus valores en las notificaciones.</summary>
public static class CompressorModule
{
    /// <summary>El mismo valor que <see cref="ModuleIds.Compressor"/>: va en el pipe, en el mutex y en <c>--module</c>.</summary>
    public const string Id = ModuleIds.Compressor;

    /// <summary>Calidades WebP que se ofrecen (null = sin WebP). Medido con CBZ de JPG reales: 75 → ~55 % del peso, 80 → ~65 %…</summary>
    public static IReadOnlyList<int> WebpQualities { get; } = [75, 80, 85, 90];

    /// <summary>¿Es una calidad válida? (null = sin WebP; si no, una de <see cref="WebpQualities"/>).</summary>
    public static bool IsValidQuality(int? quality) => quality is null || WebpQualities.Contains(quality.Value);
}

/// <summary>Valores de <see cref="ProgressNotification.Operation"/> que manda el Compresor.</summary>
public static class CompressorOperations
{
    /// <summary>Avance de un CBZ: <c>Key</c> = id del trabajo, <c>Done</c>/<c>Total</c> = páginas, <c>Message</c> = etapa.</summary>
    public const string Job = "compresion";

    /// <summary>Un CBZ terminó (listo, saltado, con error o cancelado): <c>Key</c> = id, <c>Message</c> = resumen.</summary>
    public const string JobFinished = "compresion.cbz";

    /// <summary>La cola se vació: <c>Done</c> = CBZ hechos, <c>Total</c> = CBZ de la tanda, <c>Message</c> = resumen.</summary>
    public const string QueueFinished = "compresion.fin";
}

/// <summary>Qué CBZ salen de una carpeta (o qué se hace con un CBZ soltado).</summary>
public enum CompressMode
{
    /// <summary>Un CBZ por cada carpeta elegida: plano si solo tiene imágenes; tomo (cada capítulo en su carpeta) si tiene subcarpetas.</summary>
    EachFolder,
    /// <summary>Un CBZ por cada carpeta o subcarpeta que tenga imágenes (capítulos sueltos).</summary>
    Chapters,
    /// <summary>Rehacer los CBZ elegidos en su sitio (se reemplazan tras comprobar el nuevo); las carpetas, como <see cref="EachFolder"/>.</summary>
    Redo,
}

/// <summary>Dónde quedan los CBZ hechos.</summary>
public enum CompressDestination
{
    /// <summary>Junto a cada original.</summary>
    BesideOriginal,
    /// <summary>La carpeta «Por revisar» (<c>paths.compressorReview</c>).</summary>
    Review,
    /// <summary>La carpeta «Listos» (<c>paths.compressorDone</c>).</summary>
    Done,
    /// <summary>Otra carpeta (<see cref="CompressOptions.OutputFolder"/>).</summary>
    Folder,
}

/// <summary>Si el CBZ de destino ya existe.</summary>
public enum ExistingFileMode
{
    /// <summary>Crear otro con « (2)».</summary>
    KeepBoth,
    Replace,
    Skip,
}

/// <summary>
/// Las carpetas «Por revisar» y «Listos». Las elige el usuario en Ajustes › Rutas (core.db, que solo escribe el shell), así
/// que el shell las manda en cada pedido; null = las que conoce el módulo (las de su configuración).
/// </summary>
public sealed record CompressorFolders(string? Review = null, string? Done = null);

/// <summary>Opciones de una tanda (las de la pantalla Comprimir).</summary>
/// <param name="WebpQuality">Páginas JPG/PNG a WebP con esta calidad (75, 80, 85, 90); null = no.</param>
/// <param name="OutputFolder">Con <see cref="CompressDestination.Folder"/>: la carpeta (se repite la estructura de lo soltado).</param>
/// <param name="RecycleOriginals">Lo convertido va a la papelera al terminar (nunca un .cbz rehecho en su sitio).</param>
/// <param name="Store">Todo sin comprimir (lo más rápido de crear y de abrir).</param>
/// <param name="Renumber">Páginas renombradas 001, 002… en orden: la portada va primera en cualquier lector.</param>
/// <param name="SplitStrips">Con WebP: las tiras de webtoon más altas que lo que admite WebP se cortan en partes.</param>
/// <param name="GuessInfo">Completar serie, número y tomo de ComicInfo.xml con los nombres (sin pisar lo que ya traiga).</param>
/// <param name="RenameBySeries">Cada CBZ con nombre «Serie - Capítulo 001» (la serie, de su carpeta).</param>
/// <param name="WebpForChapters">
/// Un capítulo descargado (con chapter.json) solo pasa a WebP si se pide aquí expresamente (D-06); siempre conserva
/// los números de página y se le anota <c>optimizedQuality</c>.
/// </param>
public sealed record CompressOptions(
    CompressMode Mode = CompressMode.EachFolder,
    int? WebpQuality = 80,
    CompressDestination Destination = CompressDestination.Review,
    string? OutputFolder = null,
    ExistingFileMode Existing = ExistingFileMode.KeepBoth,
    bool RecycleOriginals = false,
    bool Store = false,
    bool OptimizePng = true,
    bool Renumber = true,
    bool SplitStrips = true,
    bool GuessInfo = true,
    bool RenameBySeries = false,
    bool WebpForChapters = false);

/// <summary>Rutas soltadas o elegidas (carpetas, archivos comprimidos, PDF o imágenes sueltas) y cómo comprimirlas.</summary>
/// <param name="Exclude">Entradas planificadas que el usuario quitó de la lista (<see cref="PlannedJobDto.Source"/>): no se hacen.</param>
public sealed record CompressRequest(IReadOnlyList<string> Paths, CompressOptions Options, CompressorFolders? Folders = null,
    IReadOnlyList<string>? Exclude = null);

/// <summary>Qué es la entrada de un trabajo.</summary>
public enum CompressSourceKind
{
    Folder,
    Tomo,
    Archive,
    Pdf,
    Images,
    /// <summary>Un .cbz que se rehace en su sitio.</summary>
    Redo,
}

/// <summary>Un CBZ por hacer (lo que sale de planificar, antes de encolarlo).</summary>
public sealed record PlannedJobDto(string Name, CompressSourceKind Kind, string Source, string Output, int Files, bool InPlace);

public enum CompressJobState
{
    Pending,
    Running,
    Done,
    Skipped,
    Failed,
    Canceled,
}

/// <summary>Un trabajo de la cola: qué es, en qué va y cómo quedó.</summary>
/// <param name="Stage">«Esperando el disco…», «Leyendo…», «Comprimiendo…», «Guardando…», «Comprobando…».</param>
/// <param name="Output">El CBZ (el final, con « (2)» si hizo falta).</param>
/// <param name="Summary">Al terminar: «Listo · 24 págs. · 20 a WebP · 3,2 s» o el error.</param>
public sealed record CompressJobDto(
    string Id,
    string BatchId,
    string Name,
    CompressSourceKind Kind,
    string Source,
    string Output,
    CompressJobState State,
    string Stage,
    int PagesDone,
    int PagesTotal,
    long InputBytes,
    long OutputBytes,
    int Webp,
    int PngOptimized,
    int Strips,
    int PdfOriginal,
    bool Recycled,
    double Seconds,
    string? Summary,
    string? Error)
{
    /// <summary>Lo ahorrado (0 a 1; negativo si creció).</summary>
    public double Saving => InputBytes > 0 && State == CompressJobState.Done ? 1 - (double)OutputBytes / InputBytes : 0;

    public bool IsFinished => State is CompressJobState.Done or CompressJobState.Skipped or CompressJobState.Failed or CompressJobState.Canceled;
}

public sealed record EnqueueResult(string BatchId, IReadOnlyList<CompressJobDto> Jobs);

/// <summary>La cola entera.</summary>
public sealed record CompressorQueueDto(bool Running, IReadOnlyList<CompressJobDto> Jobs);

// ------------------------------------------------------------ en vivo

/// <summary>Tono de una línea del registro en vivo (decide el color).</summary>
public enum LiveTone
{
    /// <summary>La página quedó más liviana.</summary>
    Good,
    Same,
    /// <summary>Página dibujada de un PDF.</summary>
    Pdf,
    /// <summary>Un CBZ terminado.</summary>
    Cbz,
    Error,
    Skipped,
    /// <summary>Mensaje de la cola («Inicio: 4 trabajos…», «Terminado»).</summary>
    Info,
}

/// <summary>Una línea del registro en vivo: una página, un CBZ terminado o un mensaje.</summary>
/// <param name="Sequence">Número creciente: el cliente pide lo que vino después del último que vio.</param>
/// <param name="Badge">«JPG → WebP», «CBZ», «Error».</param>
/// <param name="Change">«−66 %», «+2 %» o «igual».</param>
public sealed record LiveLogEntry(long Sequence, DateTimeOffset Time, LiveTone Tone, string Badge, string Title, string Sub, string Sizes, string Change);

/// <summary>La última página que pasó (sin imagen).</summary>
/// <param name="FromBytes">Lo que pesaba (0 en una página dibujada de un PDF).</param>
public sealed record LivePage(string Cbz, string Name, string From, long FromBytes, string To, long ToBytes, int Parts);

/// <summary>Cifras de la tanda en curso (o de la última).</summary>
/// <param name="InputBytes">Lo que pesaban las páginas con peso propio (no las de PDF dibujadas).</param>
/// <param name="RateHistory">Páginas por segundo, una muestra por segundo (las últimas 60).</param>
/// <param name="RemainingSeconds">Lo que falta, con lo que tardaron los terminados (aprox.); null si no se sabe.</param>
public sealed record LiveStats(
    bool Active,
    int CbzTotal,
    int CbzDone,
    int Running,
    long Pages,
    long WebpPages,
    long PdfPages,
    long InputBytes,
    long OutputBytes,
    double PagesPerSecond,
    double BytesPerSecond,
    double ElapsedSeconds,
    double? RemainingSeconds,
    IReadOnlyList<double> RateHistory,
    LivePage? Latest)
{
    public long SavedBytes => Math.Max(0, InputBytes - OutputBytes);

    /// <summary>Lo ahorrado (0 a 1) sobre las páginas con peso propio.</summary>
    public double Saving => InputBytes > 0 ? 1 - (double)OutputBytes / InputBytes : 0;
}

/// <summary>Lo que necesita el panel «En vivo»: cifras, registro nuevo y la cola.</summary>
/// <param name="LastSequence">El último número del registro (para el próximo pedido).</param>
public sealed record LiveSnapshot(LiveStats Stats, IReadOnlyList<LiveLogEntry> Log, long LastSequence, IReadOnlyList<CompressJobDto> Jobs);

// ------------------------------------------------------------ Revisar

public enum ReviewArea
{
    /// <summary>«Por revisar».</summary>
    Review,
    /// <summary>«Listos».</summary>
    Done,
}

/// <summary>Un CBZ visto por fuera (solo el índice del ZIP).</summary>
public sealed record CbzSummaryDto(string Path, long Size, DateTime Modified, int Pages, int Chapters, string? CoverName);

/// <summary>Un CBZ de «Por revisar» o de «Listos».</summary>
/// <param name="Folder">Carpeta dentro del área («Naruto», «Prison School\Volumen 27»); vacío si está suelto.</param>
/// <param name="ExistsInDone">En «Listos», en la misma carpeta, ya hay uno con el mismo nombre.</param>
/// <param name="Error">No se pudo abrir (dañado, en uso…).</param>
public sealed record ReviewFileDto(string Path, string Name, string Folder, long Size, DateTime Modified, int Pages, int Chapters,
    bool ExistsInDone, string? Error);

/// <summary>Lo que hay en un área.</summary>
/// <param name="ReviewFolder">La carpeta «Por revisar» usada (null si no hay ninguna configurada o no existe).</param>
/// <param name="OtherCount">CBZ en la otra área (los de Listos si se listó Por revisar, y al revés).</param>
public sealed record ReviewListing(ReviewArea Area, string? ReviewFolder, string? DoneFolder, IReadOnlyList<ReviewFileDto> Files, int OtherCount);

/// <summary>Qué hacer si en «Listos» ya hay un CBZ con el mismo nombre.</summary>
public enum ConflictResolution
{
    Skip,
    /// <summary>El que había en Listos va a la papelera.</summary>
    Replace,
    /// <summary>Se mueve con otro nombre (<see cref="MarkReadyRequest.RenameTo"/>).</summary>
    Rename,
}

/// <summary>«Listo»: mover un CBZ de «Por revisar» a «Listos», a la misma carpeta en la que estaba.</summary>
/// <param name="Name">Nombre con el que llega (sin «.cbz»); null = el que tiene.</param>
/// <param name="OnConflict">Qué hacer si ya hay uno; null = no hacer nada y devolver la comparación.</param>
/// <param name="RenameTo">Con <see cref="ConflictResolution.Rename"/>: el nombre nuevo (con o sin «.cbz»).</param>
public sealed record MarkReadyRequest(string Path, CompressorFolders? Folders = null, string? Name = null, ConflictResolution? OnConflict = null,
    string? RenameTo = null);

public enum MarkReadyStatus
{
    Moved,
    /// <summary>Ya hay uno con ese nombre: se devuelve la comparación para que el usuario elija.</summary>
    Conflict,
    /// <summary>Se eligió omitir: se queda en Por revisar.</summary>
    Skipped,
    Failed,
}

/// <summary>Los dos CBZ con el mismo nombre, para compararlos (portada y primeras páginas con <c>GetPageImageAsync</c>).</summary>
/// <param name="SuggestedName">Un nombre libre en Listos («x (2).cbz»).</param>
public sealed record ConflictInfo(CbzSummaryDto Incoming, CbzSummaryDto Existing, string SuggestedName, IReadOnlyList<string> IncomingPages,
    IReadOnlyList<string> ExistingPages);

/// <param name="Target">Dónde quedó (o dónde está el que choca).</param>
/// <param name="Message">«x → Listos\Naruto (el anterior quedó en la papelera).» o el motivo del fallo.</param>
public sealed record MarkReadyResult(MarkReadyStatus Status, string? Target, string Message, ConflictInfo? Conflict = null);

/// <summary>Pasar los datos de la serie (no el título, el número ni el tomo) a otros CBZ, sin tocar sus páginas.</summary>
public sealed record PropagateRequest(ComicInfoDto Data, IReadOnlyList<string> Targets);

public sealed record PropagateResult(int Updated, int Failed, string Message);

// ------------------------------------------------------------ Tomo armado

/// <summary>Un capítulo de un tomo armado: su carpeta o archivo y el nombre de su carpeta dentro del CBZ («Capítulo 001»).</summary>
public sealed record VolumePartDto(string Path, string Folder);

/// <summary>El CBZ de un tomo hecho con capítulos sueltos (Manga › «Crear CBZ del tomo»).</summary>
/// <param name="Output">Ruta completa del .cbz.</param>
/// <param name="Parts">Los capítulos en orden de lectura.</param>
/// <param name="Info">Lo que va en ComicInfo.xml (serie, tomo, título…).</param>
/// <param name="WebpQuality">Páginas JPG/PNG a WebP con esta calidad (75, 80, 85, 90); null = como vienen.</param>
public sealed record VolumeBuildRequest(string Output, IReadOnlyList<VolumePartDto> Parts, ComicInfoDto Info,
    ExistingFileMode Existing = ExistingFileMode.Replace, int? WebpQuality = null);

// ------------------------------------------------------------ Editor

/// <summary>Los datos de ComicInfo.xml que se editan (los demás que traiga el archivo se conservan).</summary>
/// <remarks><see cref="Manga"/>: «Yes», «YesAndRightToLeft» (de derecha a izquierda), «No» o vacío.</remarks>
public sealed record ComicInfoDto
{
    public string Series { get; init; } = "";
    public string Title { get; init; } = "";
    public string Number { get; init; } = "";
    public string Volume { get; init; } = "";
    public string Year { get; init; } = "";
    public string Writer { get; init; } = "";
    public string Penciller { get; init; } = "";
    public string Publisher { get; init; } = "";
    public string Genre { get; init; } = "";
    public string Tags { get; init; } = "";
    public string LanguageISO { get; init; } = "";
    public string Manga { get; init; } = "";
    public string Web { get; init; } = "";
    public string Summary { get; init; } = "";

    public bool IsEmpty => new[] { Series, Title, Number, Volume, Year, Writer, Penciller, Publisher, Genre, Tags, LanguageISO, Manga, Web, Summary }
        .All(s => s.Length == 0);

    /// <summary>Qué tiene que no sea válido (el año y el tomo son números), o null. La misma regla que <c>ComicMetadata.Problem</c>.</summary>
    public string? Problem()
    {
        if (Year.Length > 0 && !(int.TryParse(Year, out var y) && y is >= 1800 and <= 2200)) return "El año tiene que ser un número como 2021.";
        if (Volume.Length > 0 && !int.TryParse(Volume, out _)) return "El tomo tiene que ser un número entero.";
        if (Number.Length > 50 || new[] { Series, Title, Writer, Penciller, Publisher, Genre, Tags, Web, Summary }.Any(s => s.Length > 4000))
            return "Hay un dato demasiado largo.";
        return null;
    }
}

/// <summary>Un archivo dentro del CBZ (sin sus bytes).</summary>
public sealed record CbzEntryDto(string Name, long Size, bool IsImage);

/// <summary>Un CBZ abierto en el editor.</summary>
/// <param name="Entries">Todos los archivos, en el orden del ZIP.</param>
/// <param name="HasManifest">Es un capítulo descargado: su chapter.json anota las páginas por su nombre.</param>
/// <param name="ManifestWarning">El aviso para mostrar antes del primer cambio (null si no tiene chapter.json).</param>
public sealed record CbzDocumentDto(string Path, long Size, DateTime Modified, IReadOnlyList<CbzEntryDto> Entries, ComicInfoDto Metadata, bool HasManifest,
    string? ManifestWarning);

/// <summary>Un archivo que se conserva al guardar: con su nombre de ahora (<see cref="OriginalName"/>) y el nuevo.</summary>
public sealed record CbzEntryEdit(string OriginalName, string NewName);

/// <summary>Guardar un CBZ editado: los archivos que no van en <see cref="Entries"/> se eliminan.</summary>
/// <param name="Metadata">Datos nuevos para ComicInfo.xml (null: los que tenía).</param>
/// <param name="ExpectedModified">La fecha con la que se abrió: si el archivo cambió desde entonces, no se guarda.</param>
public sealed record SaveCbzRequest(string Path, IReadOnlyList<CbzEntryEdit> Entries, ComicInfoDto? Metadata = null, DateTime? ExpectedModified = null);

public sealed record SaveCbzResult(bool Saved, string? Error, long Size, DateTime Modified);

/// <summary>Una página reducida para mostrar: JPEG, y las medidas de la original.</summary>
public sealed record PageImageDto(byte[] Jpeg, int Width, int Height);
