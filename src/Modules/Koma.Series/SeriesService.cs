using System.Globalization;
using Koma.Contracts;
using Koma.Contracts.Series;
using Koma.Core;
using Koma.Data;
using Koma.Hosting.Modules;
using Koma.Metadata;
using Koma.Series.Catalog;
using Koma.Series.Persistence;
using Koma.Series.Services;
using Microsoft.Extensions.Logging;
using LibraryProgress = Koma.Library.ScanProgress;
using LibraryStage = Koma.Library.ScanStage;

namespace Koma.Series;

/// <summary>
/// Lo que atiende <see cref="ISeriesService"/> en el proceso del módulo: reparte cada llamada entre los servicios del
/// módulo y añade lo que pide el modelo de procesos (D-13):
/// <list type="bullet">
/// <item>la base se prepara (copia previa, migración, WAL) antes de la primera llamada;</item>
/// <item>los trabajos largos (escaneo, metadatos) se marcan con <see cref="ModuleWorkTracker"/> para que el supervisor no
/// cierre el módulo a mitad, y su progreso sale como notificación (<see cref="IModuleNotifier"/>);</item>
/// <item>los errores pensados para el usuario (validación, TMDB/AniList, reproductor) pasan tal cual; cualquier otro se
/// registra y se devuelve con un mensaje genérico, sin rutas ni trazas.</item>
/// </list>
/// </summary>
public sealed class SeriesService : ISeriesService, IDisposable
{
    private readonly DatabaseInitializer<SeriesDbContext> _initializer;
    private readonly BackupManager<SeriesDbContext> _backups;
    private readonly SeriesSettings _settings;
    private readonly CatalogService _catalog;
    private readonly TrackingService _tracking;
    private readonly LibraryService _library;
    private readonly ScanService _scanner;
    private readonly PlaybackService _playback;
    private readonly PlaybackPositionService _positions;
    private readonly HistoryService _history;
    private readonly InsightsService _insights;
    private readonly MetadataService _metadata;
    private readonly AniListService _anilist;
    private readonly ModuleWorkTracker _work;
    private readonly IModuleNotifier _notifier;
    private readonly ILogger<SeriesService> _log;
    private readonly Koma.Metadata.Translation.Translator? _translator;

    private readonly Lock _initLock = new();
    private Task? _init;
    private readonly SemaphoreSlim _scanGate = new(1, 1);
    private CancellationTokenSource? _scanCts;
    private readonly Lock _notifyLock = new();
    private Task _notifyChain = Task.CompletedTask;

    public SeriesService(DatabaseInitializer<SeriesDbContext> initializer, BackupManager<SeriesDbContext> backups, SeriesSettings settings,
        CatalogService catalog, TrackingService tracking, LibraryService library, ScanService scanner, PlaybackService playback,
        PlaybackPositionService positions, HistoryService history, InsightsService insights, MetadataService metadata, AniListService anilist,
        ModuleWorkTracker work, IModuleNotifier notifier, ILogger<SeriesService> log, Koma.Metadata.Translation.Translator? translator = null)
    {
        _translator = translator;
        _positions = positions;
        _initializer = initializer;
        _backups = backups;
        _settings = settings;
        _catalog = catalog;
        _tracking = tracking;
        _library = library;
        _scanner = scanner;
        _playback = playback;
        _history = history;
        _insights = insights;
        _metadata = metadata;
        _anilist = anilist;
        _work = work;
        _notifier = notifier;
        _log = log;
        _playback.SessionClosed += OnSessionClosed;
    }

    // ===================== Arranque =====================

    /// <summary>
    /// Prepara series.db (copia si hay migraciones pendientes, migra y activa WAL) una sola vez y registra las carpetas
    /// de Ajustes › Rutas. Lo llama el host al arrancar; cualquier llamada lo espera.
    /// </summary>
    public Task InitializeAsync()
    {
        lock (_initLock)
        {
            if (_init is null || _init.IsFaulted) _init = Task.Run(async () =>
            {
                var status = _initializer.Initialize();
                _log.LogInformation("series.db lista: {Migrations} migraciones, versión {Schema}{Backup}", status.AppliedMigrations, status.SchemaVersion,
                    status.PreMigrationBackupPath is { } b ? $", copia previa {Path.GetFileName(b)}" : "");
                try { await _library.SyncConfiguredFoldersAsync(); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
                {
                    _log.LogWarning(e, "No se pudieron leer las rutas de video de Ajustes");
                }
            });
            return _init;
        }
    }

    /// <summary>Copia automática según la política (diaria por defecto) y limpieza de la carpeta de copias.</summary>
    public async Task RunScheduledBackupAsync(CancellationToken ct = default)
    {
        await InitializeAsync();
        using var _ = _work.BeginWork("copia de seguridad de series.db");
        var policy = await _settings.Store.GetAsync<BackupPolicy>(BackupPolicy.Key, ct) ?? BackupPolicy.Default;
        if (await _backups.RunScheduledAsync(policy, ct) is { } created) _log.LogInformation("Copia automática de series.db: {File}", created.FileName);
        _backups.Tidy(policy);
    }

    /// <summary>Cancela el escaneo en curso (al cerrar el módulo).</summary>
    public void CancelWork()
    {
        try { _scanCts?.Cancel(); }
        catch (ObjectDisposedException) { /* ya terminó */ }
    }

    public void Dispose()
    {
        _playback.SessionClosed -= OnSessionClosed;
        _scanGate.Dispose();
    }

    // ===================== Catálogo y ficha =====================

    public Task<IReadOnlyList<SeriesCard>> GetCatalogAsync(CancellationToken cancellationToken = default) =>
        Run("leer el catálogo", () => _catalog.GetCatalogAsync(cancellationToken));

    public Task<SeriesDetail?> GetSeriesAsync(int seriesId, CancellationToken cancellationToken = default) =>
        Run("leer la ficha", () => _catalog.GetDetailAsync(seriesId, cancellationToken));

    public Task<IReadOnlyList<SearchHit>> SearchAsync(string query, int limit = 8, CancellationToken cancellationToken = default) =>
        Run("buscar", () => _catalog.SearchAsync(query ?? "", limit, cancellationToken));

    public Task<int> CreateSeriesAsync(NewSeriesRequest request, CancellationToken cancellationToken = default) =>
        Run("crear la serie", () => _catalog.CreateAsync(request, cancellationToken));

    public Task UpdateSeriesAsync(int seriesId, SeriesInput input, CancellationToken cancellationToken = default) =>
        Run("guardar la serie", () => _catalog.UpdateAsync(seriesId, input, cancellationToken));

    public Task<EpisodeBatchResult> LoadEpisodesAsync(EpisodeBatchRequest request, CancellationToken cancellationToken = default) =>
        Run("cargar los episodios", () => _catalog.LoadEpisodesAsync(request, cancellationToken));

    public Task UpdateEpisodeAsync(EpisodeUpdate update, CancellationToken cancellationToken = default) =>
        Run("guardar el episodio", () => _catalog.UpdateEpisodeAsync(update, cancellationToken));

    public Task SetPosterAsync(int seriesId, string? sourceFile, CancellationToken cancellationToken = default) =>
        Run("cambiar la carátula", () => _catalog.SetPosterAsync(seriesId, sourceFile, cancellationToken));

    public Task SetBackdropAsync(int seriesId, string? sourceFile, CancellationToken cancellationToken = default) =>
        Run("cambiar el fondo", () => _catalog.SetBackdropAsync(seriesId, sourceFile, cancellationToken));

    public Task DeleteSeriesAsync(int seriesId, CancellationToken cancellationToken = default) =>
        Run("borrar la serie", () => _catalog.DeleteAsync(seriesId, cancellationToken));

    // ===================== Seguimiento =====================

    public Task<WatchChange> SetEpisodesWatchedAsync(IReadOnlyList<int> episodeIds, bool watched, WatchSource source = WatchSource.Manual,
        CancellationToken cancellationToken = default) =>
        Run("marcar los episodios", () => _tracking.SetWatchedAsync(episodeIds ?? [], watched, source, cancellationToken));

    public Task<WatchChange> SetSeasonWatchedAsync(int seasonId, bool watched, CancellationToken cancellationToken = default) =>
        Run("marcar la temporada", () => _tracking.SetSeasonWatchedAsync(seasonId, watched, cancellationToken));

    public Task UndoWatchAsync(WatchChange change, CancellationToken cancellationToken = default) =>
        Run("deshacer", () => _tracking.UndoAsync(change, cancellationToken));

    public Task<SeriesTrackingSnapshot> SetStatusAsync(int seriesId, PersonalStatus status, CancellationToken cancellationToken = default) =>
        Run("cambiar el estado", () => _tracking.SetStatusAsync(seriesId, status, cancellationToken));

    public Task RestoreTrackingAsync(SeriesTrackingSnapshot snapshot, CancellationToken cancellationToken = default) =>
        Run("deshacer", () => _tracking.RestoreTrackingAsync(snapshot, cancellationToken));

    public Task SetRatingAsync(int seriesId, int? rating, CancellationToken cancellationToken = default) =>
        Run("guardar la nota", () => _tracking.SetRatingAsync(seriesId, rating, cancellationToken));

    public Task SetSeriesNotesAsync(int seriesId, string notes, CancellationToken cancellationToken = default) =>
        Run("guardar las notas", () => _tracking.SetSeriesNotesAsync(seriesId, notes, cancellationToken));

    public Task SetEpisodeNotesAsync(int episodeId, string notes, CancellationToken cancellationToken = default) =>
        Run("guardar las notas", () => _tracking.SetEpisodeNotesAsync(episodeId, notes, cancellationToken));

    // ===================== Historial, estadísticas y calendario =====================

    public Task<IReadOnlyList<HistoryEntry>> GetHistoryAsync(HistoryFilter filter, CancellationToken cancellationToken = default) =>
        Run("leer el historial", () => _history.GetAsync(filter ?? new HistoryFilter(), cancellationToken));

    public Task<HistorySummary> GetHistorySummaryAsync(CancellationToken cancellationToken = default) =>
        Run("leer el historial", () => _history.GetSummaryAsync(cancellationToken));

    public Task<HistoryClearResult> ClearHistoryAsync(CancellationToken cancellationToken = default) => Run("borrar el historial", async () =>
    {
        using var _ = _work.BeginWork("borrando el historial");
        // Antes, una copia manual (las manuales no se borran nunca): el historial no se puede rehacer.
        var backup = await _backups.CreateAsync(BackupKind.Manual, cancellationToken);
        var (events, sessions) = await _history.ClearAsync(cancellationToken);
        return new HistoryClearResult(events, sessions, backup.FileName);
    });

    public Task<DashboardData> GetDashboardAsync(CancellationToken cancellationToken = default) =>
        Run("leer el inicio", () => _insights.GetDashboardAsync(cancellationToken));

    public Task<StatisticsData> GetStatisticsAsync(int? months, CancellationToken cancellationToken = default) =>
        Run("calcular las estadísticas", () => _insights.GetStatisticsAsync(months, cancellationToken));

    public Task<CalendarData> GetCalendarAsync(DateOnly from, DateOnly to, int? seriesId = null, CancellationToken cancellationToken = default) =>
        Run("leer el calendario", () => _insights.GetCalendarAsync(from, to, seriesId, cancellationToken));

    // ===================== Biblioteca de video =====================

    public Task<IReadOnlyList<FolderInfo>> GetFoldersAsync(CancellationToken cancellationToken = default) =>
        Run("leer las carpetas", () => _library.GetFoldersAsync(cancellationToken));

    public Task<FolderInfo> AddFolderAsync(string path, string? label = null, CancellationToken cancellationToken = default) =>
        Run("añadir la carpeta", () => _library.AddFolderAsync(path, label, cancellationToken));

    public Task RemoveFolderAsync(int folderId, CancellationToken cancellationToken = default) =>
        Run("quitar la carpeta", () => _library.RemoveFolderAsync(folderId, cancellationToken));

    public Task<IReadOnlyList<FolderInfo>> ReloadConfiguredFoldersAsync(CancellationToken cancellationToken = default) => Run("leer las rutas", async () =>
    {
        await _library.SyncConfiguredFoldersAsync(cancellationToken);
        return await _library.GetFoldersAsync(cancellationToken);
    });

    public Task<IReadOnlyList<MediaFileRow>> GetFilesAsync(int? seriesId = null, CancellationToken cancellationToken = default) =>
        Run("leer los archivos", () => _library.GetFilesAsync(seriesId, cancellationToken));

    public Task<int> CountPendingFilesAsync(CancellationToken cancellationToken = default) =>
        Run("contar los pendientes", () => _library.CountPendingAsync(cancellationToken));

    public Task<IReadOnlyList<MissingEpisodeRow>> GetEpisodesWithoutFileAsync(CancellationToken cancellationToken = default) =>
        Run("leer los episodios sin archivo", () => _library.GetEpisodesWithoutFileAsync(cancellationToken));

    public Task<IReadOnlyList<FileSuggestion>> SuggestEpisodesAsync(int fileId, int top = 3, CancellationToken cancellationToken = default) =>
        Run("buscar sugerencias", () => _library.SuggestAsync(fileId, top, cancellationToken));

    public Task AssociateFileAsync(int fileId, int episodeId, bool makePrimary = true, CancellationToken cancellationToken = default) =>
        Run("asociar el archivo", () => _library.AssociateAsync(fileId, episodeId, makePrimary, cancellationToken));

    public Task UnassociateFileAsync(int fileId, CancellationToken cancellationToken = default) =>
        Run("quitar la asociación", () => _library.UnassociateAsync(fileId, cancellationToken));

    public Task IgnoreFileAsync(int fileId, CancellationToken cancellationToken = default) =>
        Run("ignorar el archivo", () => _library.IgnoreAsync(fileId, cancellationToken));

    public Task RestoreIgnoredFileAsync(int fileId, CancellationToken cancellationToken = default) =>
        Run("recuperar el archivo", () => _library.RestoreIgnoredAsync(fileId, cancellationToken));

    public Task<ScanSettings> GetScanSettingsAsync(CancellationToken cancellationToken = default) =>
        Run("leer el escáner", () => _settings.GetScanSettingsAsync(cancellationToken));

    public Task SaveScanSettingsAsync(ScanSettings settings, CancellationToken cancellationToken = default) =>
        Run("guardar el escáner", () => _settings.SaveScanSettingsAsync(settings, cancellationToken));

    public Task<ScanSummary> ScanAsync(ScanRequest request, CancellationToken cancellationToken = default) => Run("escanear", async () =>
    {
        if (!await _scanGate.WaitAsync(0, cancellationToken)) throw new CatalogValidationException("Ya hay un escaneo en curso.");
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _scanCts = cts;
            using var _ = _work.BeginWork("escaneando la biblioteca de video");
            var key = Guid.NewGuid().ToString("N");
            try { await _library.SyncConfiguredFoldersAsync(cts.Token); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                _log.LogWarning(e, "No se pudieron leer las rutas de video de Ajustes");
            }

            var summary = await _scanner.ScanAsync(request?.FolderIds, new ScanNotifier(this, key), cts.Token);
            Notify(new ProgressNotification(SeriesModule.Id, SeriesOperations.ScanFinished, key, summary.Examined, summary.Examined, Describe(summary)));
            return summary;
        }
        finally
        {
            _scanCts = null;
            _scanGate.Release();
        }
    });

    public Task<bool> CancelScanAsync(CancellationToken cancellationToken = default)
    {
        var cts = _scanCts;
        if (cts is null) return Task.FromResult(false);
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { return Task.FromResult(false); }
        return Task.FromResult(true);
    }

    public Task<bool> IsScanRunningAsync(CancellationToken cancellationToken = default) => Task.FromResult(_scanCts is not null);

    public Task<ScanRunInfo?> GetLastScanAsync(CancellationToken cancellationToken = default) =>
        Run("leer el último escaneo", () => _scanner.GetLastRunAsync(cancellationToken));

    // ===================== Propuestas =====================

    public Task<IReadOnlyList<FolderProposal>> GetProposalsAsync(CancellationToken cancellationToken = default) =>
        Run("leer las propuestas", () => _library.GetProposalsAsync(cancellationToken));

    public Task<ProposalResult> AcceptProposalAsync(string key, string title, int? year, CancellationToken cancellationToken = default) =>
        Run("aceptar la propuesta", () => _library.ApplyProposalAsync(key ?? "", title, year, cancellationToken));

    // ===================== Reproducción =====================

    public Task<PlayerInfo> GetPlayerAsync(CancellationToken cancellationToken = default) => Run("leer el reproductor", async () =>
    {
        var stored = await _settings.GetPlayerSettingsAsync(cancellationToken);
        return new PlayerInfo(await _playback.GetEffectivePlayerAsync(cancellationToken), stored is not null, _playback.Detect());
    });

    public Task SavePlayerAsync(PlayerSettings settings, CancellationToken cancellationToken = default) =>
        Run("guardar el reproductor", () => _settings.SavePlayerSettingsAsync(settings, cancellationToken));

    public Task<PlaybackResult> PlayEpisodeAsync(int episodeId, CancellationToken cancellationToken = default) => Run("reproducir", async () =>
    {
        try
        {
            var started = await _playback.PlayEpisodeAsync(episodeId, cancellationToken);
            return new PlaybackResult(true, started.SessionId, started.PlayerName, started.FilePath, null, null);
        }
        catch (PlaybackException e)
        {
            return new PlaybackResult(false, null, null, null, e.Error, e.Message);
        }
    });

    // ===================== Reproductor de Koma =====================

    public Task<PlaybackMode> GetPlaybackModeAsync(CancellationToken cancellationToken = default) =>
        Run("leer el modo de reproducción", () => _settings.GetPlaybackModeAsync(cancellationToken));

    public Task SavePlaybackModeAsync(PlaybackMode mode, CancellationToken cancellationToken = default) =>
        Run("guardar el modo de reproducción", () => _settings.SavePlaybackModeAsync(mode, cancellationToken));

    public Task<EpisodePlayback> GetEpisodePlaybackAsync(int episodeId, CancellationToken cancellationToken = default) =>
        Run("abrir el episodio", () => _positions.GetPlaybackAsync(episodeId, cancellationToken));

    public Task<PlaybackPositionResult> SavePlaybackPositionAsync(PlaybackPosition position, CancellationToken cancellationToken = default) =>
        Run("guardar la posición", async () =>
        {
            var result = await _positions.SaveAsync(position, cancellationToken);
            Notify(new ProgressNotification(SeriesModule.Id, SeriesOperations.PlaybackPosition, position.EpisodeId.ToString(CultureInfo.InvariantCulture),
                position.PositionSeconds, position.DurationSeconds, result.MarkedWatched ? SeriesOperations.PlaybackWatchedMessage : null));
            return result;
        });

    public Task<IReadOnlyList<ContinueWatchingItem>> GetContinueWatchingAsync(int limit = 20, CancellationToken cancellationToken = default) =>
        Run("leer Continuar viendo", () => _positions.GetContinueWatchingAsync(limit, cancellationToken));

    // ===================== TMDB =====================

    public Task<TmdbStatus> GetTmdbStatusAsync(CancellationToken cancellationToken = default) => Run("leer TMDB", async () =>
        new TmdbStatus(_metadata.IsConfigured, (await _settings.GetTmdbSettingsAsync(cancellationToken)).Language, Koma.Metadata.Tmdb.TmdbClient.Languages,
            MetadataService.Attribution));

    public Task SaveTmdbKeyAsync(string key, CancellationToken cancellationToken = default) =>
        Run("guardar la clave de TMDB", () => _metadata.SaveKeyAsync(key, cancellationToken));

    public Task ClearTmdbKeyAsync(CancellationToken cancellationToken = default) => Run("quitar la clave de TMDB", () =>
    {
        _metadata.ClearKey();
        return Task.CompletedTask;
    });

    public Task SaveTmdbLanguageAsync(string language, CancellationToken cancellationToken = default) =>
        Run("guardar el idioma", () => _settings.SaveTmdbSettingsAsync(new TmdbSettings(language ?? ""), cancellationToken));

    public Task<IReadOnlyList<TmdbCandidate>> SearchTmdbAsync(string query, int? year = null, CancellationToken cancellationToken = default) =>
        Run("buscar en TMDB", () => _metadata.SearchAsync(query, year, cancellationToken));

    public Task<TmdbImportResult> ImportTmdbAsync(int tmdbId, PersonalStatus status, CancellationToken cancellationToken = default) => Run("importar de TMDB", async () =>
    {
        using var _ = _work.BeginWork("importando de TMDB");
        try
        {
            return new TmdbImportResult(await _metadata.ImportAsync(tmdbId, status, cancellationToken), null, null);
        }
        catch (DuplicateSeriesException e)
        {
            return new TmdbImportResult(null, e.ExistingSeriesId, e.Message);
        }
    });

    public Task<MetadataResult> LinkTmdbAsync(int seriesId, int tmdbId, CancellationToken cancellationToken = default) => Run("vincular con TMDB", async () =>
    {
        using var _ = _work.BeginWork("vinculando con TMDB");
        return await _metadata.LinkAsync(seriesId, tmdbId, cancellationToken);
    });

    public Task<MetadataResult> RefreshTmdbAsync(int seriesId, CancellationToken cancellationToken = default) => Run("actualizar desde TMDB", async () =>
    {
        using var _ = _work.BeginWork("actualizando desde TMDB");
        return await _metadata.RefreshAsync(seriesId, cancellationToken);
    });

    public Task<RefreshAllResult> RefreshAllTmdbAsync(CancellationToken cancellationToken = default) => Run("actualizar desde TMDB", async () =>
    {
        using var _ = _work.BeginWork("actualizando todas las series desde TMDB");
        var progress = new SyncProgress<(int Done, int Total)>(p =>
            Notify(new ProgressNotification(SeriesModule.Id, SeriesOperations.MetadataRefresh, null, p.Done, p.Total, $"{p.Done} de {p.Total} series")));
        return await _metadata.RefreshAllAsync(progress, cancellationToken);
    });

    // ===================== AniList =====================

    public Task<IReadOnlyList<AniListCandidate>> SearchAniListAsync(string query, CancellationToken cancellationToken = default) =>
        Run("buscar en AniList", () => _anilist.SearchAsync(query, cancellationToken));

    public Task<AniListLinkResult> LinkAniListAsync(int seriesId, int aniListId, int? seasonNumber = null, CancellationToken cancellationToken = default) =>
        Run("enlazar con AniList", async () =>
        {
            using var _ = _work.BeginWork("enlazando con AniList");
            return await _anilist.LinkAsync(seriesId, aniListId, seasonNumber, cancellationToken);
        });

    public Task<AiringRefreshResult> RefreshAiringAsync(IReadOnlyList<AniListLink> links, CancellationToken cancellationToken = default) =>
        Run("consultar las emisiones", async () =>
        {
            using var _ = _work.BeginWork("consultando las emisiones en AniList");
            return await _anilist.RefreshAiringAsync(links ?? [], cancellationToken);
        });

    public Task<CoverSearchResult> FindAniListCoverAsync(int seriesId, int? aniListId = null, CancellationToken cancellationToken = default) =>
        Run("buscar la carátula", async () =>
        {
            using var _ = _work.BeginWork("buscando carátulas en AniList");
            return await _anilist.FindCoverAsync(seriesId, aniListId, cancellationToken);
        });

    public Task<string> TranslateOverviewAsync(int seriesId, CancellationToken cancellationToken = default) =>
        Run("traducir la sinopsis", async () =>
        {
            if (_translator is null) throw new InvalidOperationException("El traductor no está disponible.");
            var overview = (await _catalog.GetDetailAsync(seriesId, cancellationToken))?.Overview;
            if (string.IsNullOrWhiteSpace(overview)) throw new CatalogValidationException("Esta serie no tiene sinopsis.");
            var spanish = await _translator.ToSpanishAsync(overview, cancellationToken);
            await _catalog.SetOverviewAsync(seriesId, spanish, cancellationToken);
            return spanish;
        });

    // ===================== Auxiliares =====================

    private async Task<T> Run<T>(string what, Func<Task<T>> body)
    {
        await InitializeAsync().ConfigureAwait(false);
        try
        {
            return await body().ConfigureAwait(false);
        }
        catch (Exception e) when (!IsForUser(e))
        {
            _log.LogError(e, "Error al {What}", what);
            throw new InvalidOperationException($"No se ha podido {what}. Los detalles están en el registro de Series (Logs\\series-*.log).");
        }
    }

    private Task Run(string what, Func<Task> body) => Run(what, async () =>
    {
        await body().ConfigureAwait(false);
        return true;
    });

    /// <summary>Errores con un mensaje pensado para el usuario: pasan tal cual al shell.</summary>
    private static bool IsForUser(Exception e) => e is ValidationException or MetadataException or PlaybackException or OperationCanceledException;

    private static string Describe(ScanSummary s) => s.Outcome switch
    {
        ScanOutcome.Canceled => "Escaneo cancelado: no se ha cambiado nada.",
        _ => string.Create(CultureInfo.CurrentCulture,
            $"{s.Videos} vídeos: {s.Added} nuevos, {s.AutoAssociated} asociados solos, {s.NeedsReview} para revisar, {s.Unmatched} sin asociar, {s.Moved} movidos, {s.Missing} desaparecidos."),
    };

    private void OnSessionClosed(long sessionId) =>
        Notify(new ProgressNotification(SeriesModule.Id, SeriesOperations.PlayerClosed, sessionId.ToString(CultureInfo.InvariantCulture), 1, 1,
            "Se cerró el reproductor. ¿Lo terminaste? Márcalo como visto si quieres; Koma no lo marca solo."));

    /// <summary>Encadena las notificaciones: llegan al shell en el orden en que se produjeron.</summary>
    private void Notify(ProgressNotification notification)
    {
        lock (_notifyLock)
        {
            _notifyChain = _notifyChain.ContinueWith(async _ =>
            {
                try { await _notifier.ProgressAsync(notification).ConfigureAwait(false); }
                catch (Exception e) { _log.LogDebug(e, "No se pudo enviar una notificación de progreso"); }
            }, TaskScheduler.Default).Unwrap();
        }
    }

    /// <summary>Progreso del escáner como notificaciones (las etapas, cada 80 ms; los hechos, todos).</summary>
    private sealed class ScanNotifier(SeriesService owner, string key) : IProgress<LibraryProgress>
    {
        public void Report(LibraryProgress p)
        {
            if (p.Event is { } ev)
                owner.Notify(new ProgressNotification(SeriesModule.Id, SeriesOperations.ScanEvent, key, p.Examined, 0, ev));
            owner.Notify(new ProgressNotification(SeriesModule.Id, SeriesOperations.Scan, key, p.Examined, 0,
                string.Create(CultureInfo.CurrentCulture, $"{StageName(p.Stage)} · {p.Found} vídeos")));
        }

        private static string StageName(LibraryStage stage) => stage switch
        {
            LibraryStage.Enumerating => "Examinando",
            LibraryStage.Fingerprinting => "Calculando huellas",
            LibraryStage.Comparing => "Comparando",
            LibraryStage.Matching => "Emparejando",
            _ => "Completado",
        };
    }

    private sealed class SyncProgress<T>(Action<T> action) : IProgress<T>
    {
        public void Report(T value) => action(value);
    }
}
