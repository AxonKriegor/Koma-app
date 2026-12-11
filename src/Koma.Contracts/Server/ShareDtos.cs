namespace Koma.Contracts.Server;

// DTO del módulo Compartir. Pequeños: nada de imágenes ni rutas de la biblioteca (solo la del EPUB creado y la carpeta
// de exportaciones, que elige el usuario).

/// <summary>Estado del servidor HTTP.</summary>
public enum ShareRunState { Stopped, Starting, Running, Failed }

/// <summary>Estado de Compartir para la pantalla.</summary>
/// <param name="Enabled">El usuario lo dejó encendido (arranca solo al abrir Koma).</param>
/// <param name="Error">Por qué no arrancó (puerto ocupado, sin PIN…) o un aviso con el servidor en marcha.</param>
/// <param name="Urls">Direcciones para el móvil (<c>http://192.168.x.x:8790/</c>), sin la del propio equipo.</param>
/// <param name="Port">Puerto real en el que escucha (0 si está apagado).</param>
/// <param name="LibraryConnected">El módulo Manga responde (sin él no hay biblioteca que servir).</param>
/// <param name="PublicNetworks">Redes conectadas que Windows tiene como públicas (el cortafuegos no deja entrar al móvil).</param>
public sealed record ShareStatusDto(
    ShareRunState State, bool Enabled, string? Error, IReadOnlyList<string> Urls, int Port, bool HasPin, bool LibraryConnected,
    IReadOnlyList<string> PublicNetworks)
{
    /// <summary>Catálogo OPDS de la primera dirección (para pegarlo en una app de lectura).</summary>
    public string? OpdsUrl => Urls.Count > 0 ? Urls[0].TrimEnd('/') + "/opds" : null;
}

/// <summary>Ajustes de Compartir (sin el PIN, que va aparte con <see cref="IShareService.SetPinAsync"/>).</summary>
/// <param name="Address">«auto» (todas las IP privadas del equipo) o una IP privada concreta. Nunca 0.0.0.0.</param>
/// <param name="OpdsProgress">Guardar el progreso de las apps OPDS a partir de las páginas que piden (OPDS-PSE).</param>
/// <param name="EpubProfile">Id de <see cref="EpubProfileDto"/> («paperwhite5», «custom»…).</param>
/// <param name="EpubDirection">«auto», «rtl» o «ltr».</param>
/// <param name="EpubChaptersPerVolume">Capítulos por tomo al agrupar una serie para exportarla.</param>
/// <param name="ExportDirectory">Carpeta propia de exportaciones; null = la de Ajustes › Rutas (<c>paths.exports</c>, D-11).</param>
public sealed record ShareSettingsDto(
    int Port = ServerModule.DefaultPort,
    string Address = "auto",
    bool OpdsProgress = true,
    string EpubProfile = "paperwhite5",
    int EpubWidth = 1236,
    int EpubHeight = 1648,
    bool EpubGrayscale = true,
    bool EpubTrim = true,
    string EpubDirection = "auto",
    int EpubChaptersPerVolume = 10,
    string? ExportDirectory = null);

/// <summary>Resultado de guardar: vacío si salió bien; si no, los errores para mostrar.</summary>
public sealed record ShareSaveResult(IReadOnlyList<string> Errors)
{
    public bool Ok => Errors.Count == 0;

    public static ShareSaveResult Success { get; } = new([]);

    public static ShareSaveResult Fail(string error) => new([error]);
}

/// <summary>Una IP privada del equipo y su adaptador («Wi-Fi», «Ethernet»…).</summary>
public sealed record ShareInterfaceDto(string Name, string Address);

public sealed record ShareNetworksDto(IReadOnlyList<ShareInterfaceDto> Interfaces, IReadOnlyList<string> PublicNetworks);

/// <summary>Un dispositivo que entró con el PIN: su IP, qué parece ser («App de lectura (iPad)», «Android · Chrome») y cuándo.</summary>
/// <param name="Kind">«App OPDS» o «Lector web».</param>
public sealed record ShareDeviceDto(string Address, string Name, string Kind, DateTime FirstSeen, DateTime LastSeen, int Requests);

/// <summary>Código QR: <paramref name="Rows"/> tiene <paramref name="Size"/> filas de «1» (oscuro) y «0» (claro), sin margen.</summary>
public sealed record ShareQrDto(int Size, IReadOnlyList<string> Rows);

/// <summary>Pantalla de un lector de tinta electrónica (resolución en vertical; 0 = sin redimensionar).</summary>
public sealed record EpubProfileDto(string Id, string Name, int Width, int Height);

/// <summary>Un tomo de la serie: un bloque de capítulos en disco.</summary>
public sealed record EpubVolumeDto(int Number, string Label, string Range, IReadOnlyList<int> LocalChapterIds);

/// <summary>Un capítulo en disco que se puede exportar.</summary>
public sealed record EpubChapterDto(int LocalChapterId, string Label, string? Title, int Pages, bool Read);

public sealed record EpubSeriesDto(int SeriesId, string Title, IReadOnlyList<EpubVolumeDto> Volumes, IReadOnlyList<EpubChapterDto> Chapters,
    bool RightToLeft, int PerVolume);

/// <summary>Qué exportar y cómo.</summary>
/// <param name="Label">Va en el título y en el nombre del archivo («Tomo 3», «Capítulos 1–5»).</param>
/// <param name="Volume">Número del tomo (posición en la colección del lector), si es un tomo.</param>
/// <param name="RightToLeft">null = la dirección de la serie o, si no tiene, la de su tipo (manga de derecha a izquierda).</param>
/// <param name="Width">Ancho máximo de página (0 = sin redimensionar).</param>
public sealed record EpubExportRequest(int SeriesId, IReadOnlyList<int> LocalChapterIds, string Label, int? Volume = null,
    int Width = 1236, int Height = 1648, bool Grayscale = true, bool Trim = true, bool? RightToLeft = null, int Quality = 85);

/// <param name="Skipped">Páginas que faltaban o no se pudieron convertir (p. ej. AVIF).</param>
public sealed record EpubResultDto(string Path, int Pages, long Bytes, int Chapters, int Skipped);

/// <param name="Entries">Capítulos leídos en el archivo.</param>
/// <param name="ChaptersUpdated">Capítulos del disco cuya lectura cambió.</param>
/// <param name="UnmatchedSeries">Series del archivo que no están en la biblioteca (las primeras 30).</param>
/// <param name="UnmatchedChapters">Capítulos de series reconocidas que no están en el disco.</param>
public sealed record ProgressImportResultDto(int Entries, int SeriesMatched, int ChaptersUpdated, int AlreadyUpToDate,
    IReadOnlyList<string> UnmatchedSeries, int UnmatchedChapters);
