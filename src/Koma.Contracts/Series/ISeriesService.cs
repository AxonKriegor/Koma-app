namespace Koma.Contracts.Series;

/// <summary>
/// Contrato del módulo Series (<c>Koma.exe --module series</c>). Lo atiende el proceso del módulo, único escritor de
/// series.db; las vistas del shell lo usan a través del proxy IPC (<c>IModuleClient.GetService&lt;ISeriesService&gt;()</c>).
/// <list type="bullet">
/// <item>Los errores de datos del usuario llegan como excepción con un mensaje que se puede mostrar tal cual.</item>
/// <item>El progreso de los trabajos largos (escaneo, actualización de metadatos) llega como notificación
/// (<see cref="ProgressNotification"/> con las operaciones de <see cref="SeriesOperations"/>).</item>
/// <item>Ningún método mueve, renombra ni borra vídeos; reproducir nunca marca como visto.</item>
/// <item>Los nombres no coinciden con los de <see cref="IModuleService"/> (comparten conexión).</item>
/// </list>
/// </summary>
public interface ISeriesService
{
    // ===================== Catálogo y ficha =====================

    Task<IReadOnlyList<SeriesCard>> GetCatalogAsync(CancellationToken cancellationToken = default);

    /// <summary>Ficha con temporadas, episodios, seguimiento y archivo principal de cada episodio; null si no existe.</summary>
    Task<SeriesDetail?> GetSeriesAsync(int seriesId, CancellationToken cancellationToken = default);

    /// <summary>Series y episodios cuyo título contiene el texto (sin tildes ni mayúsculas).</summary>
    Task<IReadOnlyList<SearchHit>> SearchAsync(string query, int limit = 8, CancellationToken cancellationToken = default);

    /// <summary>Alta a mano con sus temporadas y episodios. Devuelve el id. Rechaza duplicados (título y año).</summary>
    Task<int> CreateSeriesAsync(NewSeriesRequest request, CancellationToken cancellationToken = default);

    /// <summary>Edita los metadatos; los campos cambiados quedan protegidos (LockedFields) frente a TMDB y AniList.</summary>
    Task UpdateSeriesAsync(int seriesId, SeriesInput input, CancellationToken cancellationToken = default);

    Task<EpisodeBatchResult> LoadEpisodesAsync(EpisodeBatchRequest request, CancellationToken cancellationToken = default);

    Task UpdateEpisodeAsync(EpisodeUpdate update, CancellationToken cancellationToken = default);

    /// <summary>Copia la imagen a la caché de carátulas (null = quitar la elegida a mano).</summary>
    Task SetPosterAsync(int seriesId, string? sourceFile, CancellationToken cancellationToken = default);

    /// <summary>Como <see cref="SetPosterAsync"/> para el fondo (modo cine y cabecera; null = quitar el elegido a mano).</summary>
    Task SetBackdropAsync(int seriesId, string? sourceFile, CancellationToken cancellationToken = default);

    /// <summary>
    /// «Traducir»: pasa la sinopsis al español (traductor de Google) y la guarda protegida, para que TMDB y AniList no
    /// vuelvan a poner la original. Devuelve la traducción.
    /// </summary>
    Task<string> TranslateOverviewAsync(int seriesId, CancellationToken cancellationToken = default);

    /// <summary>Borra la serie con su seguimiento e historial (solo tras confirmarlo el usuario). Los vídeos no se tocan.</summary>
    Task DeleteSeriesAsync(int seriesId, CancellationToken cancellationToken = default);

    // ===================== Seguimiento =====================

    /// <summary>
    /// Marca o desmarca episodios de una misma serie. Los de fecha futura no se marcan (si todos lo son, error). Si la
    /// serie estaba pendiente, pasa a «Siguiendo».
    /// </summary>
    Task<WatchChange> SetEpisodesWatchedAsync(IReadOnlyList<int> episodeIds, bool watched, WatchSource source = WatchSource.Manual,
        CancellationToken cancellationToken = default);

    /// <summary>Toda una temporada (solo lo ya emitido).</summary>
    Task<WatchChange> SetSeasonWatchedAsync(int seasonId, bool watched, CancellationToken cancellationToken = default);

    /// <summary>Revierte un cambio de visto: fechas y estado exactamente como estaban.</summary>
    Task UndoWatchAsync(WatchChange change, CancellationToken cancellationToken = default);

    /// <summary>Cambia el estado personal; devuelve el anterior para poder deshacerlo.</summary>
    Task<SeriesTrackingSnapshot> SetStatusAsync(int seriesId, PersonalStatus status, CancellationToken cancellationToken = default);

    Task RestoreTrackingAsync(SeriesTrackingSnapshot snapshot, CancellationToken cancellationToken = default);

    /// <summary>Nota de 1 a 10, o null para quitarla.</summary>
    Task SetRatingAsync(int seriesId, int? rating, CancellationToken cancellationToken = default);

    Task SetSeriesNotesAsync(int seriesId, string notes, CancellationToken cancellationToken = default);

    Task SetEpisodeNotesAsync(int episodeId, string notes, CancellationToken cancellationToken = default);

    // ===================== Historial, estadísticas y calendario =====================

    Task<IReadOnlyList<HistoryEntry>> GetHistoryAsync(HistoryFilter filter, CancellationToken cancellationToken = default);

    Task<HistorySummary> GetHistorySummaryAsync(CancellationToken cancellationToken = default);

    /// <summary>Borra marcas y sesiones (el visto de cada episodio se conserva). Antes hace una copia de series.db.</summary>
    Task<HistoryClearResult> ClearHistoryAsync(CancellationToken cancellationToken = default);

    Task<DashboardData> GetDashboardAsync(CancellationToken cancellationToken = default);

    /// <param name="months">Meses hacia atrás desde hoy, o null para todo el historial.</param>
    Task<StatisticsData> GetStatisticsAsync(int? months, CancellationToken cancellationToken = default);

    Task<CalendarData> GetCalendarAsync(DateOnly from, DateOnly to, int? seriesId = null, CancellationToken cancellationToken = default);

    // ===================== Biblioteca de video =====================

    Task<IReadOnlyList<FolderInfo>> GetFoldersAsync(CancellationToken cancellationToken = default);

    /// <summary>Autoriza otra carpeta (además de las de Ajustes › Rutas). Rechaza unidades, rutas de red y solapes.</summary>
    Task<FolderInfo> AddFolderAsync(string path, string? label = null, CancellationToken cancellationToken = default);

    /// <summary>Deja de escanearla: si tiene archivos se deshabilita y se conservan; si no, se quita.</summary>
    Task RemoveFolderAsync(int folderId, CancellationToken cancellationToken = default);

    /// <summary>Vuelve a leer las rutas de video de Ajustes › Rutas (llamarlo tras guardarlas) y las registra.</summary>
    Task<IReadOnlyList<FolderInfo>> ReloadConfiguredFoldersAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MediaFileRow>> GetFilesAsync(int? seriesId = null, CancellationToken cancellationToken = default);

    /// <summary>Archivos presentes pendientes de revisar o sin asociar (contador del menú).</summary>
    Task<int> CountPendingFilesAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<MissingEpisodeRow>> GetEpisodesWithoutFileAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<FileSuggestion>> SuggestEpisodesAsync(int fileId, int top = 3, CancellationToken cancellationToken = default);

    /// <summary>Asigna un archivo a un episodio. Con <paramref name="makePrimary"/> pasa a ser el que se reproduce.</summary>
    Task AssociateFileAsync(int fileId, int episodeId, bool makePrimary = true, CancellationToken cancellationToken = default);

    Task UnassociateFileAsync(int fileId, CancellationToken cancellationToken = default);

    /// <summary>No relacionado: no se asocia ni se vuelve a sugerir.</summary>
    Task IgnoreFileAsync(int fileId, CancellationToken cancellationToken = default);

    Task RestoreIgnoredFileAsync(int fileId, CancellationToken cancellationToken = default);

    Task<ScanSettings> GetScanSettingsAsync(CancellationToken cancellationToken = default);

    Task SaveScanSettingsAsync(ScanSettings settings, CancellationToken cancellationToken = default);

    /// <summary>
    /// Escanea (solo lectura del disco) y aplica el resultado en una transacción: si se cancela, no cambia nada. El
    /// progreso llega como notificación. Solo un escaneo a la vez.
    /// </summary>
    Task<ScanSummary> ScanAsync(ScanRequest request, CancellationToken cancellationToken = default);

    /// <summary>Cancela el escaneo en curso (si lo hay). Devuelve si había uno.</summary>
    Task<bool> CancelScanAsync(CancellationToken cancellationToken = default);

    Task<bool> IsScanRunningAsync(CancellationToken cancellationToken = default);

    Task<ScanRunInfo?> GetLastScanAsync(CancellationToken cancellationToken = default);

    // ===================== Propuestas (series a partir de carpetas) =====================

    Task<IReadOnlyList<FolderProposal>> GetProposalsAsync(CancellationToken cancellationToken = default);

    /// <summary>Crea la serie propuesta (o completa la existente) y asocia sus archivos.</summary>
    Task<ProposalResult> AcceptProposalAsync(string key, string title, int? year, CancellationToken cancellationToken = default);

    // ===================== Reproducción (reproductor externo, D-04) =====================

    Task<PlayerInfo> GetPlayerAsync(CancellationToken cancellationToken = default);

    Task SavePlayerAsync(PlayerSettings settings, CancellationToken cancellationToken = default);

    /// <summary>Abre el archivo principal del episodio y registra la sesión. Nunca lo marca como visto.</summary>
    Task<PlaybackResult> PlayEpisodeAsync(int episodeId, CancellationToken cancellationToken = default);

    // ===================== Reproductor de Koma (D-17) =====================

    /// <summary>Con qué se reproduce: Koma (por defecto) o el reproductor externo.</summary>
    Task<PlaybackMode> GetPlaybackModeAsync(CancellationToken cancellationToken = default);

    Task SavePlaybackModeAsync(PlaybackMode mode, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lo que necesita el reproductor de Koma para abrir el episodio (ruta comprobada, posición y siguiente). Si no se puede
    /// reproducir (sin archivo, disco desconectado, archivo movido), error con un mensaje para mostrar.
    /// </summary>
    Task<EpisodePlayback> GetEpisodePlaybackAsync(int episodeId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Guarda dónde va el reproductor. Al pasar <see cref="PlaybackRules.WatchedFraction"/> marca el episodio como visto
    /// (una sola vez) y olvida la posición. Avisa a las vistas con <see cref="SeriesOperations.PlaybackPosition"/>.
    /// </summary>
    Task<PlaybackPositionResult> SavePlaybackPositionAsync(PlaybackPosition position, CancellationToken cancellationToken = default);

    /// <summary>Episodios a medias (con posición guardada y sin ver), el más reciente primero.</summary>
    Task<IReadOnlyList<ContinueWatchingItem>> GetContinueWatchingAsync(int limit = 20, CancellationToken cancellationToken = default);

    // ===================== TMDB (series) =====================

    Task<TmdbStatus> GetTmdbStatusAsync(CancellationToken cancellationToken = default);

    /// <summary>Comprueba la clave con TMDB y, si vale, la guarda cifrada (DPAPI, secrets.bin).</summary>
    Task SaveTmdbKeyAsync(string key, CancellationToken cancellationToken = default);

    Task ClearTmdbKeyAsync(CancellationToken cancellationToken = default);

    Task SaveTmdbLanguageAsync(string language, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TmdbCandidate>> SearchTmdbAsync(string query, int? year = null, CancellationToken cancellationToken = default);

    Task<TmdbImportResult> ImportTmdbAsync(int tmdbId, PersonalStatus status, CancellationToken cancellationToken = default);

    /// <summary>Vincula una serie creada a mano y completa sus datos (conserva seguimiento, archivos y lo editado a mano).</summary>
    Task<MetadataResult> LinkTmdbAsync(int seriesId, int tmdbId, CancellationToken cancellationToken = default);

    /// <summary>Vuelve a descargar. Respeta LockedFields; los episodios retirados quedan como huérfanos.</summary>
    Task<MetadataResult> RefreshTmdbAsync(int seriesId, CancellationToken cancellationToken = default);

    Task<RefreshAllResult> RefreshAllTmdbAsync(CancellationToken cancellationToken = default);

    // ===================== AniList (anime, D-05) =====================

    Task<IReadOnlyList<AniListCandidate>> SearchAniListAsync(string query, CancellationToken cancellationToken = default);

    /// <summary>
    /// Enlaza la serie con un anime de AniList: completa los datos vacíos y las fechas de emisión de la temporada
    /// (<c>AiringSchedule</c>). Devuelve el <see cref="ExternalIdRecord"/> que el shell guarda en core.db.
    /// </summary>
    Task<AniListLinkResult> LinkAniListAsync(int seriesId, int aniListId, int? seasonNumber = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Vuelve a consultar el calendario de emisión de los anime enlazados (los enlaces salen de core.db) y actualiza
    /// las fechas de sus episodios. Un fallo en uno no detiene los demás.
    /// </summary>
    Task<AiringRefreshResult> RefreshAiringAsync(IReadOnlyList<AniListLink> links, CancellationToken cancellationToken = default);

    /// <summary>
    /// Carátula de AniList para una serie que no tiene (ni propia ni de TMDB). Con <paramref name="aniListId"/> (ya
    /// enlazada) solo baja su portada; sin él, busca por título y año y, si una obra encaja con seguridad, la enlaza
    /// (como <see cref="LinkAniListAsync"/>) y baja su portada. Si la coincidencia es dudosa, no cambia nada.
    /// </summary>
    Task<CoverSearchResult> FindAniListCoverAsync(int seriesId, int? aniListId = null, CancellationToken cancellationToken = default);
}
