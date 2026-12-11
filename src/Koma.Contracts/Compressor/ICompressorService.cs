namespace Koma.Contracts.Compressor;

/// <summary>
/// Contrato del módulo Compresor (<c>Koma.exe --module compressor</c>): la tubería de CBZ, su cola, el
/// panel «En vivo», Revisar («Por revisar» → «Listos») y el editor de CBZ. Todo lo pesado (leer, comprimir, comprobar,
/// mover) ocurre en el proceso del módulo; las vistas del shell solo hablan con este contrato.
/// </summary>
/// <remarks>
/// El progreso llega además como notificaciones (<see cref="CompressorOperations"/>) para la barra de estado y la bandeja;
/// el panel «En vivo» pide <see cref="GetLiveAsync"/> varias veces por segundo mientras se ve (con el número del último
/// registro visto, así solo viaja lo nuevo).
/// </remarks>
public interface ICompressorService
{
    // ------------------------------------------------------------ comprimir

    /// <summary>Qué CBZ saldrían de estas rutas con estas opciones (no toca nada).</summary>
    Task<IReadOnlyList<PlannedJobDto>> PlanAsync(CompressRequest request, CancellationToken cancellationToken = default);

    /// <summary>Planifica y pone los trabajos en la cola; la cola arranca sola. Devuelve los trabajos agregados.</summary>
    Task<EnqueueResult> EnqueueAsync(CompressRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Pone en la cola el CBZ de un tomo armado con capítulos sueltos (carpetas o archivos, cada uno en su carpeta dentro
    /// del CBZ, en ese orden) con los datos dados en ComicInfo.xml. Los capítulos no se tocan.
    /// </summary>
    /// <exception cref="ArgumentException">Falta algún capítulo o el destino no sirve (el mensaje lo dice).</exception>
    Task<EnqueueResult> EnqueueVolumeAsync(VolumeBuildRequest request, CancellationToken cancellationToken = default);

    /// <summary>Cancela un trabajo (pendiente o en curso) o, con null, todos. Devuelve cuántos se cancelaron.</summary>
    Task<int> CancelAsync(string? jobId = null, CancellationToken cancellationToken = default);

    Task<CompressorQueueDto> GetQueueAsync(CancellationToken cancellationToken = default);

    /// <summary>Quita de la lista los trabajos terminados (listos, saltados, con error o cancelados).</summary>
    Task<int> ClearFinishedAsync(CancellationToken cancellationToken = default);

    /// <summary>Cifras en vivo, el registro posterior a <paramref name="afterSequence"/> (como mucho los últimos 60) y la cola.</summary>
    Task<LiveSnapshot> GetLiveAsync(long afterSequence, CancellationToken cancellationToken = default);

    /// <summary>Las carpetas «Por revisar» y «Listos» que usa el módulo si el pedido no trae otras.</summary>
    Task<CompressorFolders> GetFoldersAsync(CancellationToken cancellationToken = default);

    // ------------------------------------------------------------ revisar

    /// <summary>
    /// Los CBZ de «Por revisar» o de «Listos» (también los de sus subcarpetas: primero los sueltos y después cada carpeta en
    /// orden natural), filtrados por nombre o carpeta si se da <paramref name="search"/>.
    /// </summary>
    Task<ReviewListing> ListAsync(ReviewArea area, CompressorFolders? folders = null, string? search = null, CancellationToken cancellationToken = default);

    /// <summary>Renombra un CBZ en su carpeta (sin «.cbz» o con él). Devuelve la ruta nueva.</summary>
    /// <exception cref="InvalidOperationException">El nombre no sirve o ya hay otro con ese nombre (el mensaje lo dice).</exception>
    Task<string> RenameAsync(string path, string newName, CancellationToken cancellationToken = default);

    /// <summary>
    /// «Listo»: lo mueve a «Listos», a la misma carpeta que tenía en «Por revisar» (que se crea si hace falta; la que queda
    /// vacía en «Por revisar» se quita). Si ya hay uno con ese nombre y no se dijo qué hacer, devuelve
    /// <see cref="MarkReadyStatus.Conflict"/> con la comparación.
    /// </summary>
    Task<MarkReadyResult> MarkReadyAsync(MarkReadyRequest request, CancellationToken cancellationToken = default);

    Task<CbzSummaryDto> GetSummaryAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>Los datos de la serie pasan a otros CBZ, uno por uno (cada uno se reescribe comprobado, sin tocar sus páginas).</summary>
    Task<PropagateResult> PropagateSeriesInfoAsync(PropagateRequest request, CancellationToken cancellationToken = default);

    // ------------------------------------------------------------ editor

    /// <summary>Lee el índice del CBZ y su ComicInfo.xml (no las páginas).</summary>
    Task<CbzDocumentDto> OpenAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>Una página (o cualquier imagen del CBZ) reducida a <paramref name="maxWidth"/>×<paramref name="maxHeight"/>, en JPEG; null si no se puede leer.</summary>
    Task<PageImageDto?> GetPageImageAsync(string path, string entryName, int maxWidth, int maxHeight, CancellationToken cancellationToken = default);

    /// <summary>
    /// Guarda el CBZ con los cambios (renombrados, borrados, portada, renumerado y datos): en «.part», comprobado, y luego
    /// reemplaza el original. Las imágenes van en orden de páginas y el ComicInfo.xml se pone al día.
    /// </summary>
    Task<SaveCbzResult> SaveAsync(SaveCbzRequest request, CancellationToken cancellationToken = default);

    /// <summary>Serie, número y tomo según un nombre de archivo («Berserk Tomo 03»); vacío si el nombre no trae número ni tomo.</summary>
    Task<ComicInfoDto> GuessInfoAsync(string fileName, CancellationToken cancellationToken = default);
}
