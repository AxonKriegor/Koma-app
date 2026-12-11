namespace Koma.Contracts;

/// <summary>
/// Versión del contrato IPC entre el shell y los procesos de módulo. El shell y cada módulo salen del mismo
/// <c>Koma.exe</c>, así que siempre coinciden; la comprobación al conectar protege de un módulo viejo que siga vivo
/// tras una actualización (o de otra copia de Koma en otra carpeta). Subirla con cada cambio incompatible de
/// interfaces o DTO de este proyecto.
/// </summary>
public static class ContractInfo
{
    /// <summary>
    /// 10 (Koma 0.14.0): de qué fuente vienen los archivos de una serie de la biblioteca
    /// (<c>IMangaToolsService.GetSeriesOriginAsync</c>) y las páginas que le faltan a cada capítulo (<c>MangaChapterDto.MissingPages</c>).
    /// 9 (Koma 0.10.0): editar las páginas de un capítulo con imágenes del equipo y agregar capítulos desde el equipo
    /// (<c>IMangaToolsService.PutPagesAsync</c>, <c>InsertPagesAsync</c>, <c>ImportChapterAsync</c>).
    /// 8 (Koma 0.8.0): fondo propio de una serie (<c>ISeriesService.SetBackdropAsync</c>).
    /// 7 (Koma 0.6.0): fichas de los mangas copiados a mano (<c>IMangaService.Get/SetLibraryOptionsAsync</c>,
    /// <c>GetSeriesIdForFolderAsync</c>). 6 (Koma 0.5.0): <c>IMangaService.ResolvePathAsync</c> (Mi Biblioteca sigue en la página guardada).
    /// 5 (Koma 0.4.1): «Traducir» la sinopsis (<c>ISeriesService.TranslateOverviewAsync</c>,
    /// <c>IMangaService.TranslateSynopsisAsync</c>). 4 (Koma 0.4.0): reproductor de Koma en Series (posición por episodio y «Continuar viendo»), carátulas propias y de
    /// AniList, tomos propios de Manga (<c>IMangaService.GetVolumePlanAsync</c> y compañía) y el CBZ de un tomo armado con
    /// capítulos sueltos (<c>ICompressorService.EnqueueVolumeAsync</c>). 3: contratos de Manga (<c>IMangaService</c> y
    /// compañía, con el «Taller por serie» de D-06 en <c>MangaRulesDto</c>) y de Compartir (<c>IShareService</c>). 2: Series
    /// y el Compresor.
    /// </summary>
    public const int Version = 10;
}

/// <summary>Nombres de los métodos JSON-RPC que no salen de una interfaz (saludo y notificaciones).</summary>
public static class RpcMethodNames
{
    /// <summary>Primer mensaje de cada conexión: el cliente manda su versión del contrato y el servidor la suya.</summary>
    public const string Handshake = "koma.handshake";

    /// <summary>Notificación de progreso (descargas, compresión, escaneo) del módulo hacia sus clientes.</summary>
    public const string Progress = "koma.progress";
}

/// <summary>Saludo del cliente al conectar.</summary>
public sealed record HandshakeRequest(int ContractVersion, string ClientName, int ProcessId);

/// <summary>Respuesta al saludo; <see cref="Accepted"/> es false si las versiones del contrato no coinciden.</summary>
public sealed record HandshakeReply(bool Accepted, int ContractVersion, string ModuleId, int ProcessId);
