namespace Koma.Contracts.Server;

/// <summary>
/// Contrato del módulo Compartir (<c>Koma.exe --module server</c>): servidor en la red local (OPDS 1.2 + PSE y lector web),
/// exportación a EPUB para tinta electrónica y exportar/importar el progreso de lectura (JSON, CSV y copias
/// .tachibk). Lo atiende el proceso del módulo; la pantalla Compartir del shell lo usa a través del proxy IPC
/// (<c>IModuleClient.GetService&lt;IShareService&gt;()</c>).
/// <list type="bullet">
/// <item>El servidor no abre <c>manga.db</c>: lee la biblioteca por IPC del módulo Manga y las páginas del disco.</item>
/// <item>El PIN nunca viaja de vuelta: solo se sabe si hay uno (<see cref="ShareStatusDto.HasPin"/>).</item>
/// <item>Los errores de datos del usuario llegan en <see cref="ShareSaveResult.Errors"/> o como excepción con un mensaje
/// que se puede mostrar tal cual.</item>
/// <item>Los cambios de estado, de dispositivos y el avance de las exportaciones llegan como notificación
/// (<see cref="ServerOperations"/>).</item>
/// </list>
/// </summary>
public interface IShareService
{
    // ===================== Servidor =====================

    /// <summary>Estado del servidor, direcciones para el móvil y avisos (red pública, sin PIN, sin biblioteca).</summary>
    Task<ShareStatusDto> GetShareStatusAsync(CancellationToken cancellationToken = default);

    /// <summary>Enciende Compartir (queda encendido al volver a abrir Koma). Hace falta un PIN.</summary>
    Task<ShareStatusDto> TurnOnAsync(CancellationToken cancellationToken = default);

    /// <summary>Apaga Compartir y deja de escuchar en la red.</summary>
    Task<ShareStatusDto> TurnOffAsync(CancellationToken cancellationToken = default);

    Task<ShareSettingsDto> GetShareSettingsAsync(CancellationToken cancellationToken = default);

    /// <summary>Valida y guarda los ajustes; si el servidor estaba en marcha, se reinicia con ellos.</summary>
    Task<ShareSaveResult> SaveShareSettingsAsync(ShareSettingsDto settings, CancellationToken cancellationToken = default);

    /// <summary>
    /// Cambia el PIN o la contraseña (de 4 a 64 caracteres). Se guarda solo su huella PBKDF2 y las sesiones abiertas del
    /// lector web caducan.
    /// </summary>
    Task<ShareSaveResult> SetPinAsync(string pin, CancellationToken cancellationToken = default);

    /// <summary>IP privadas del equipo (para elegir la red) y redes que Windows tiene como públicas.</summary>
    Task<ShareNetworksDto> GetNetworksAsync(CancellationToken cancellationToken = default);

    /// <summary>Dispositivos que entraron con el PIN en los últimos <paramref name="withinMinutes"/> minutos.</summary>
    Task<IReadOnlyList<ShareDeviceDto>> GetDevicesAsync(int withinMinutes = 60, CancellationToken cancellationToken = default);

    /// <summary>Código QR de un texto (la dirección para el móvil), para dibujarlo en la pantalla.</summary>
    Task<ShareQrDto> GetQrAsync(string text, CancellationToken cancellationToken = default);

    // ===================== Exportar a EPUB =====================

    /// <summary>Pantallas de lectores de tinta electrónica conocidas (Kindle, Kobo…).</summary>
    Task<IReadOnlyList<EpubProfileDto>> GetEpubProfilesAsync(CancellationToken cancellationToken = default);

    /// <summary>Tomos y capítulos en disco de una serie para elegir qué exportar; null si la serie no existe.</summary>
    Task<EpubSeriesDto?> GetEpubSeriesAsync(int seriesId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Crea el EPUB en la carpeta de exportaciones (subcarpeta «EPUB»). El avance llega como notificación
    /// <see cref="ServerOperations.Epub"/>.
    /// </summary>
    Task<EpubResultDto> ExportEpubAsync(EpubExportRequest request, CancellationToken cancellationToken = default);

    // ===================== Progreso de lectura =====================

    /// <summary>Guarda todo el progreso en un archivo .json o .csv elegido por el usuario. Devuelve cuántos capítulos.</summary>
    Task<int> ExportProgressAsync(string file, CancellationToken cancellationToken = default);

    /// <summary>
    /// Importa un progreso propio (.json/.csv) o una copia
    /// .tachibk. Solo avanza: nunca borra lo leído ni vuelve atrás una lectura más reciente.
    /// </summary>
    Task<ProgressImportResultDto> ImportProgressAsync(string file, CancellationToken cancellationToken = default);
}
