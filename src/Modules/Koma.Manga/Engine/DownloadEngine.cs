using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Koma.Core;
using Koma.Manga.Domain;
using Koma.Core.Naming;
using Koma.Core.IO;
using Koma.Core.Imaging;
using Koma.Core.Text;
using Koma.Net;
using Koma.Manga.Downloads;
using Koma.Cbz;
using Koma.Cbz.Optimize;
using Koma.Manga.Library;
using Koma.Manga.Persistence;
using Koma.Manga.Services;
using Koma.Manga.Sources;

namespace Koma.Manga.Engine;

/// <summary>Progreso en vivo de una cola en marcha (no se guarda: llega por evento a la interfaz).</summary>
/// <param name="IsMove">Es un movimiento a o desde Listas (PagesDone/PagesTotal cuentan capítulos).</param>
public sealed record LiveProgress(int QueueId, string? CurrentLabel, int PagesDone, int PagesTotal, long Bytes, long SpeedBps, DateTime At, bool IsMove = false);

/// <summary>Por qué las descargas esperan (versión anterior abierta, poco espacio…), o null.</summary>
/// <param name="Schedule">Esperan por el horario de descargas: se puede «Descargar ahora de todos modos».</param>
public sealed record HoldInfo(string Reason, bool Schedule = false);

/// <summary>Cola terminada: de qué serie y tipo, y cómo acabó.</summary>
public sealed record FinishedQueue(int QueueId, int? SeriesId, QueueKind Kind, QueueState State);

/// <summary>Un capítulo recién descargado: la serie de la cola y el capítulo ya indexado en la biblioteca.</summary>
public sealed record DownloadedChapter(int QueueId, int SeriesId, int LocalChapterId);

/// <summary>Un capítulo de una serie que no se pudo descargar de su fuente (para buscarlo en otra de su unificación).</summary>
public sealed record FailedChapter(int QueueId, int ItemId, int SeriesId, string Number, string? Error);

/// <summary>
/// Motor de descargas: un solo proceso, sin procesos sueltos. Un planificador arranca las colas en espera por orden
/// (como mucho N series a la vez en el carril de descargas; una tarea a la vez en el de disco). Cada cola descarga sus
/// capítulos uno a uno con el ritmo de su fuente. Pausar y cancelar son inmediatos; al cerrar la app, lo que estaba en
/// marcha queda en espera y continúa al volver a abrirla. Los cambios llegan a la interfaz por eventos (sin sondeo).
/// </summary>
public sealed partial class DownloadEngine : IAsyncDisposable
{
    private readonly IDbContextFactory<MangaDbContext> _db;
    private readonly SourceRegistry _sources;
    private readonly IFetcherProvider _network;
    private readonly DownloadSettingsService _settings;
    private readonly LibraryIndexer _indexer;
    private readonly CoverService? _covers;
    private readonly MangaPaths _paths;
    private readonly IClock _clock;
    private readonly ILogger<DownloadEngine> _logger;
    private readonly LibraryWatcher? _watcher;
    private readonly SemaphoreSlim _wake = new(0);
    private readonly CancellationTokenSource _stopping = new();
    private readonly ConcurrentDictionary<int, Running> _running = new();
    private readonly ConcurrentDictionary<int, LiveProgress> _live = new();
    private Task? _loop;

    private sealed class Running(QueueLane lane, CancellationTokenSource cts)
    {
        public QueueLane Lane { get; } = lane;
        public CancellationTokenSource Cts { get; } = cts;
        public Task Task { get; set; } = Task.CompletedTask;
        /// <summary>Detenida a propósito (pausa o cancelación), no por el cierre de la app.</summary>
        public volatile bool StoppedByUser;
    }

    public DownloadEngine(IDbContextFactory<MangaDbContext> db, SourceRegistry sources, IFetcherProvider network, DownloadSettingsService settings,
        LibraryIndexer indexer, CoverService? covers, MangaPaths paths, IClock clock, ILogger<DownloadEngine> logger, LibraryWatcher? watcher = null)
    {
        _watcher = watcher;
        _db = db;
        _sources = sources;
        _network = network;
        _settings = settings;
        _indexer = indexer;
        _covers = covers;
        _paths = paths;
        _clock = clock;
        _logger = logger;
        settings.Changed += _ => Wake(structural: false);
    }

    /// <summary>Rutas vigentes de la biblioteca.</summary>
    public LibraryPaths LibraryFolders => _paths.Library;

    /// <summary>Cambió el estado o la composición de las colas (crear, empezar, terminar, pausar…).</summary>
    public event Action? QueuesChanged;

    /// <summary>Progreso de una cola en marcha (como mucho unas 4 veces por segundo por cola).</summary>
    public event Action<LiveProgress>? Progress;

    /// <summary>Las descargas empiezan o dejan de esperar.</summary>
    public event Action<HoldInfo?>? HoldChanged;

    /// <summary>Terminó un capítulo (para refrescar la serie y Mis series).</summary>
    public event Action<int?>? ChapterFinished;

    /// <summary>
    /// Un capítulo se descargó entero y quedó indexado (no se avisa de los que ya estaban, ni de los incompletos): lo usa
    /// el Taller por serie para optimizarlo (D-06).
    /// </summary>
    public event Action<DownloadedChapter>? ChapterDownloaded;

    /// <summary>Una cola terminó (bien o con problemas); no se avisa de las pausadas ni canceladas.</summary>
    public event Action<FinishedQueue>? QueueFinished;

    public HoldInfo? Hold { get; private set; }

    /// <summary>
    /// Fuente de respaldo: si un capítulo falla, se le pregunta si otra serie de su unificación lo puede traer. Devuelve el
    /// mensaje para el registro («Se descarga de X en su lugar») si lo puso en cola allí, o null.
    /// </summary>
    public Func<FailedChapter, Task<string?>>? Fallback { get; set; }

    /// <summary>«Descargar ahora de todos modos»: se ignora el horario hasta que se vacíe la cola de descargas.</summary>
    public bool IgnoringSchedule => _ignoreSchedule;

    private volatile bool _ignoreSchedule;

    /// <summary>Límite de velocidad que toca ahora (bytes/s, 0 = sin límite): el de la franja del horario o el general.</summary>
    public long SpeedLimitBps { get; private set; }

    /// <summary>Ignora el horario de descargas hasta que no quede ninguna cola de descarga en espera ni en marcha.</summary>
    public void RunNowAnyway()
    {
        _ignoreSchedule = true;
        _logger.LogInformation("Descargar ahora de todos modos: se ignora el horario hasta vaciar la cola");
        Wake(structural: true);
    }

    public IReadOnlyCollection<LiveProgress> Live => _live.Values.ToList();

    public long TotalSpeed => _live.Values.Where(l => DateTime.UtcNow - l.At < TimeSpan.FromSeconds(5)).Sum(l => l.SpeedBps);

    public bool IsRunning(int queueId) => _running.ContainsKey(queueId);

    /// <summary>Arranca el planificador. Lo que quedó «en marcha» de una sesión anterior vuelve a la espera.</summary>
    public async Task StartAsync()
    {
        await using (var db = await _db.CreateDbContextAsync())
        {
            await db.Queues.Where(q => q.State == QueueState.Running).ExecuteUpdateAsync(s => s.SetProperty(q => q.State, QueueState.Waiting));
            await db.QueueItems.Where(i => i.State == QueueItemState.Running).ExecuteUpdateAsync(s => s.SetProperty(i => i.State, QueueItemState.Waiting));
        }
        _loop = Task.Run(LoopAsync);
    }

    /// <summary>Despierta al planificador (hay colas nuevas, cambió un ajuste…).</summary>
    public void Wake(bool structural)
    {
        if (structural) QueuesChanged?.Invoke();
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    /// <summary>Detiene una cola en marcha (pausa o cancelación ya guardadas por <see cref="QueueService"/>).</summary>
    public void Stop(int queueId)
    {
        if (_running.TryGetValue(queueId, out var r))
        {
            r.StoppedByUser = true;
            r.Cts.Cancel();
        }
    }

    private async Task LoopAsync()
    {
        while (!_stopping.IsCancellationRequested)
        {
            try
            {
                await ScheduleAsync();
                await _wake.WaitAsync(TimeSpan.FromSeconds(5), _stopping.Token);
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { return; }
            catch (Exception e)
            {
                _logger.LogError(e, "Error en el planificador de descargas");
                try { await Task.Delay(2000, _stopping.Token); } catch (OperationCanceledException) { return; }
            }
        }
    }

    private async Task ScheduleAsync()
    {
        var settings = _settings.Current;
        List<(int Id, QueueLane Lane)> waiting;
        await using (var db = await _db.CreateDbContextAsync())
        {
            waiting = (await db.Queues.Where(q => q.State == QueueState.Waiting).OrderBy(q => q.Position).Select(q => new { q.Id, q.Lane }).ToListAsync())
                .Select(q => (q.Id, q.Lane)).ToList();
        }
        // «Descargar ahora de todos modos» dura hasta que se vacía la cola de descargas.
        if (_ignoreSchedule && !waiting.Any(w => w.Lane == QueueLane.Download) && !_running.Values.Any(r => r.Lane == QueueLane.Download))
        {
            _ignoreSchedule = false;
            _logger.LogInformation("Cola de descargas vacía: vuelve a aplicarse el horario");
        }
        var local = _clock.UtcNow.ToLocalTime();
        var schedule = DownloadSchedule.Evaluate(settings, local);
        SpeedLimitBps = schedule.Allowed ? schedule.LimitBps : Math.Max(0, settings.SpeedLimitKBps) * 1024L;
        var hold = ComputeHold(settings, schedule, local);
        if (hold?.Reason != Hold?.Reason)
        {
            Hold = hold;
            HoldChanged?.Invoke(hold);
            if (hold is not null) _logger.LogInformation("Descargas en espera: {Reason}", hold.Reason);
        }
        // Al salir de la franja, lo que se estaba descargando vuelve a la espera (lo descargado se conserva).
        if (hold is { Schedule: true })
        {
            foreach (var (id, r) in _running.Where(r => r.Value.Lane == QueueLane.Download && !r.Value.Cts.IsCancellationRequested).ToList())
            {
                await LogAsync(id, LogLevelKind.Warning, "Fuera del horario de descargas: la cola espera a la siguiente franja (lo descargado se conserva)");
                try { r.Cts.Cancel(); }
                catch (ObjectDisposedException) { /* acababa de terminar */ }
            }
        }

        foreach (var lane in new[] { QueueLane.Download, QueueLane.Disk })
        {
            if (lane == QueueLane.Download && hold is not null) continue;
            var limit = lane == QueueLane.Download ? settings.MaxParallelQueues : 1;
            foreach (var (id, _) in waiting.Where(w => w.Lane == lane))
            {
                if (_running.Values.Count(r => r.Lane == lane) >= limit) break;
                if (_running.ContainsKey(id)) continue;
                Launch(id, lane);
            }
        }
    }

    private HoldInfo? ComputeHold(DownloadSettings s, ScheduleState schedule, DateTime local)
    {
        if (ComputeHold(s) is { } hold) return hold;
        if (!schedule.Allowed && !_ignoreSchedule) return new HoldInfo(DownloadSchedule.HoldReason(s, schedule, local), Schedule: true);
        return null;
    }

    private HoldInfo? ComputeHold(DownloadSettings s)
    {
        var root = s.DownloadsRoot;
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(root))!);
            if (drive.IsReady && drive.AvailableFreeSpace < s.MinFreeGb * 1024L * 1024 * 1024)
                return new HoldInfo($"Queda poco espacio en el disco {drive.Name} (menos de {s.MinFreeGb} GB): las descargas esperan hasta que haya sitio.");
            if (!drive.IsReady) return new HoldInfo($"El disco {drive.Name} de la carpeta de mangas no está disponible.");
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException) { }
        return null;
    }

    private void Launch(int queueId, QueueLane lane)
    {
        var running = new Running(lane, CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token));
        if (!_running.TryAdd(queueId, running)) return;
        running.Task = Task.Run(async () =>
        {
            try
            {
                await RunQueueAsync(queueId, running);
            }
            catch (Exception e) when (_stopping.IsCancellationRequested)
            {
                // Koma: al cerrar el módulo, un fallo a mitad no marca la cola como fallida: queda en la base y sigue al volver.
                _logger.LogInformation("La cola {Queue} se interrumpió al cerrar el módulo: {Message}", queueId, e.Message);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Error inesperado en la cola {Queue}", queueId);
                try { await FinishQueueAsync(queueId, QueueState.Failed, "Error inesperado: " + e.Message); }
                catch (ObjectDisposedException) { /* el módulo se está cerrando */ }
            }
            finally
            {
                _running.TryRemove(queueId, out _);
                _live.TryRemove(queueId, out _);
                running.Cts.Dispose();
                Wake(structural: true);
            }
        });
    }

    // ===================================================================== una cola

    private async Task RunQueueAsync(int queueId, Running running)
    {
        var ct = running.Cts.Token;
        QueueKind kind;
        await using (var db = await _db.CreateDbContextAsync())
        {
            var q = await db.Queues.FirstOrDefaultAsync(x => x.Id == queueId);
            if (q is null || q.State != QueueState.Waiting) return;
            q.State = QueueState.Running;
            q.StartedAt ??= _clock.UtcNow;
            kind = q.Kind;
            await db.SaveChangesAsync();
        }
        QueuesChanged?.Invoke();
        var isMove = kind is QueueKind.MoveToReady or QueueKind.ReturnFromReady;
        await LogAsync(queueId, LogLevelKind.Info, kind switch
        {
            QueueKind.MoveToReady => "Empieza el paso a Listas",
            QueueKind.ReturnFromReady => "Empieza la vuelta a la Biblioteca",
            QueueKind.Export => "Empieza la exportación a " + Path.GetFullPath(_settings.Current.ExportDirectory),
            QueueKind.Convert => "Empieza la conversión a CBZ",
            QueueKind.Optimize => $"Empieza la optimización de imágenes (WebP, calidad {_settings.Current.OptimizeQuality}; solo si ahorra más de un {OptimizeSettings.DefaultMinSavingPercent} %)",
            _ => "Empieza: había un hueco libre",
        });
        // Mientras se trabaja en el disco, el vigilante de carpetas no relee: el índice lo actualiza el propio trabajo.
        using var pause = kind != QueueKind.Download ? _watcher?.Pause() : null;

        while (true)
        {
            int? itemId;
            await using (var db = await _db.CreateDbContextAsync())
            {
                itemId = await db.QueueItems.Where(i => i.QueueId == queueId && (i.State == QueueItemState.Waiting || i.State == QueueItemState.Running))
                    .OrderBy(i => i.Order).Select(i => (int?)i.Id).FirstOrDefaultAsync();
            }
            if (itemId is null) break;
            try
            {
                var blocked = kind switch
                {
                    QueueKind.MoveToReady or QueueKind.ReturnFromReady => await RunMoveItemAsync(queueId, kind, itemId.Value, ct),
                    QueueKind.Export => await RunExportItemAsync(queueId, itemId.Value, ct),
                    QueueKind.Convert => await RunConvertItemAsync(queueId, itemId.Value, ct),
                    QueueKind.Optimize => await RunOptimizeItemAsync(queueId, itemId.Value, ct),
                    _ => await RunItemAsync(queueId, itemId.Value, ct),
                };
                if (blocked is not null)
                {
                    await FinishQueueAsync(queueId, QueueState.Failed, blocked);
                    return;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await using var db = await _db.CreateDbContextAsync();
                await db.QueueItems.Where(i => i.Id == itemId && i.State == QueueItemState.Running)
                    .ExecuteUpdateAsync(s => s.SetProperty(i => i.State, QueueItemState.Waiting));
                if (!running.StoppedByUser)
                {
                    // Cierre de la app: la cola queda en espera y continúa al volver a abrirla.
                    await db.Queues.Where(q => q.Id == queueId && q.State == QueueState.Running)
                        .ExecuteUpdateAsync(s => s.SetProperty(q => q.State, QueueState.Waiting));
                }
                return;
            }
        }

        if (isMove) await FinishMoveAsync(queueId, kind);
        if (kind is QueueKind.Convert or QueueKind.Optimize)
        {
            int? seriesId;
            await using (var db = await _db.CreateDbContextAsync()) seriesId = await db.Queues.Where(q => q.Id == queueId).Select(q => q.SeriesId).FirstAsync();
            ChapterFinished?.Invoke(seriesId);
        }

        // Resultado de la cola según sus capítulos.
        await using (var db = await _db.CreateDbContextAsync())
        {
            var items = await db.QueueItems.Where(i => i.QueueId == queueId).Select(i => i.State).ToListAsync();
            var problems = items.Count(s => s is QueueItemState.Failed or QueueItemState.Partial);
            var state = problems > 0 ? QueueState.Failed : QueueState.Done;
            await FinishQueueAsync(queueId, state, problems > 0 ? $"{problems} {(problems == 1 ? "capítulo" : "capítulos")} con problemas" : null);
        }
    }

    private async Task FinishQueueAsync(int queueId, QueueState state, string? error)
    {
        string title;
        int? seriesId;
        int total, ok;
        QueueKind kind;
        await using (var db = await _db.CreateDbContextAsync())
        {
            var q = await db.Queues.Include(x => x.Items).FirstOrDefaultAsync(x => x.Id == queueId);
            if (q is null || q.State is QueueState.Paused or QueueState.Cancelled) return;
            q.State = state;
            q.FinishedAt = _clock.UtcNow;
            q.LastError = error;
            title = q.Title;
            seriesId = q.SeriesId;
            total = q.Items.Count;
            ok = q.Items.Count(i => i.State is QueueItemState.Done or QueueItemState.AlreadyDone);
            var what = q.Kind switch
            {
                QueueKind.Export => "Exportación terminada",
                QueueKind.Convert => "Conversión a CBZ terminada",
                QueueKind.MoveToReady => "Paso a Listas terminado",
                QueueKind.ReturnFromReady => "Vuelta a la Biblioteca terminada",
                QueueKind.Optimize => "Optimización de imágenes terminada",
                _ => "Cola terminada",
            };
            // Optimizar: el ahorro real (cada capítulo guarda en Bytes lo que ahorró).
            var saving = q.Kind == QueueKind.Optimize ? " · " + await OptimizeSummaryAsync(db, q) : "";
            db.QueueLog.Add(new QueueLogEntry
            {
                QueueId = queueId, At = _clock.UtcNow, Level = state == QueueState.Done ? LogLevelKind.Success : LogLevelKind.Error,
                Message = (state == QueueState.Done ? $"{what} · {ok} de {total} capítulos" : "Cola con problemas: " + error) + saving,
            });
            db.Alerts.Add(new Alert
            {
                At = _clock.UtcNow, Kind = state == QueueState.Done ? AlertKind.Success : AlertKind.Error,
                Title = state == QueueState.Done ? $"{title}: {what.ToLowerInvariant()}" : $"{title}: {error}",
                Detail = $"{ok} de {total} capítulos{saving}",
                Target = q.Kind == QueueKind.Export ? "downloads" : seriesId is { } s ? $"series:{s}" : "downloads",
            });
            await db.SaveChangesAsync();
            kind = q.Kind;
        }
        QueuesChanged?.Invoke();
        QueueFinished?.Invoke(new FinishedQueue(queueId, seriesId, kind, state));
    }

    /// <summary>Descarga un capítulo de la cola. Devuelve el mensaje si la fuente quedó bloqueada (la cola se detiene).</summary>
    private async Task<string?> RunItemAsync(int queueId, int itemId, CancellationToken ct)
    {
        QueueItem item;
        Series? series;
        // Dueño de la carpeta: la propia serie o, en una unificación, la base (los capítulos se juntan en su carpeta).
        Series? folderOwner;
        string? sourceChapterId;
        await using (var db = await _db.CreateDbContextAsync())
        {
            item = await db.QueueItems.Include(i => i.ChapterVersion).ThenInclude(v => v!.Chapter).FirstAsync(i => i.Id == itemId, ct);
            var queue = await db.Queues.FirstAsync(q => q.Id == queueId, ct);
            series = queue.SeriesId is { } sid ? await db.Series.FirstOrDefaultAsync(s => s.Id == sid, ct) : null;
            folderOwner = series?.UnifiedIntoId is { } baseId ? await db.Series.FirstOrDefaultAsync(s => s.Id == baseId, ct) ?? series : series;
            sourceChapterId = item.ChapterVersion?.SourceChapterId;
            item.State = QueueItemState.Running;
            item.Attempts++;
            await db.SaveChangesAsync(ct);
        }
        var sourceId = series?.SourceId ?? item.SourceId;
        var url = item.ChapterVersion?.Url ?? item.Url;
        _live[queueId] = new LiveProgress(queueId, item.Label, 0, 0, 0, 0, DateTime.UtcNow);
        Progress?.Invoke(_live[queueId]);

        if (sourceId is null || url is null || _sources.Find(sourceId) is not { } source)
        {
            await CompleteItemAsync(itemId, QueueItemState.Failed, "La fuente de este capítulo no está disponible.", ct: ct);
            await TryFallbackAsync(queueId, item, series, "La fuente de este capítulo no está disponible.");
            return null;
        }

        // Ya completo en la biblioteca: no se consulta el sitio (salvo forzar o reparar).
        if (!item.Force && (await IsCompleteOnDiskAsync(item.ChapterVersionId, sourceId, sourceChapterId, ct)
            || folderOwner is not null && folderOwner != series && await IsNumberCompleteAsync(folderOwner.Id, item.ChapterVersion?.Chapter?.Number, ct)))
        {
            await CompleteItemAsync(itemId, QueueItemState.AlreadyDone, null, ct: ct);
            await LogAsync(queueId, LogLevelKind.Info, $"{item.Label}: ya descargado");
            return null;
        }

        var settings = _settings.Current;
        await LogAsync(queueId, LogLevelKind.Info, $"Analizando {item.Label.ToLowerInvariant()}…");
        ChapterInfo chapter;
        try
        {
            chapter = await source.AnalyzeChapterAsync(url, NetPriority.Background, ct);
        }
        catch (SourceException e)
        {
            if (e.IsBlocked)
            {
                await MarkSourceBlockedAsync(sourceId, e.Message);
                await CompleteItemAsync(itemId, QueueItemState.Failed, e.Message, ct: ct);
                await LogAsync(queueId, LogLevelKind.Error, e.Message);
                await TryFallbackAsync(queueId, item, series, e.Message);
                return $"{source.Descriptor.Name} pidió una verificación anti-bot (no se evade)";
            }
            await CompleteItemAsync(itemId, QueueItemState.Failed, e.Message, ct: ct);
            await LogAsync(queueId, LogLevelKind.Error, $"{item.Label}: {e.Message}");
            await TryFallbackAsync(queueId, item, series, e.Message);
            return null;
        }
        await LogAsync(queueId, LogLevelKind.Info, $"{item.Label}: {chapter.PageCount} páginas, {chapter.Hosts.Count} servidor(es)");

        // Reglas de la serie: capítulos vacíos o con demasiadas páginas no se descargan (no cuentan como problema).
        if (!item.Force && SeriesRules.Parse(series?.Rules).SkipReason(chapter.PageCount) is { } skip)
        {
            await CompleteItemAsync(itemId, QueueItemState.Cancelled, char.ToUpperInvariant(skip[0]) + skip[1..], ct: ct);
            await LogAsync(queueId, LogLevelKind.Warning, $"{item.Label}: {skip}");
            return null;
        }

        // La carpeta de la serie: la principal de la biblioteca o, si la serie ya está en una carpeta adicional (D-11), esa.
        var folderName = folderOwner == series ? series?.FolderName : folderOwner!.FolderName ?? folderOwner.Title;
        var root = _settings.Library.SeriesRoot(LibraryRoot.Downloads, folderName);
        var work = _settings.Library.Current.Work;
        ChapterLocation location;
        try
        {
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(work);
            var builder = new ChapterPathBuilder(root, settings.FolderPattern, mangaFolder: true, chapterFolder: true, settings.ChapterPadding,
                settings.Format == "cbz" ? work : null);
            location = builder.Build(chapter.Identity(), folderName);
        }
        catch (IOException e)
        {
            await CompleteItemAsync(itemId, QueueItemState.Failed, "No se puede escribir en la biblioteca: " + e.Message, ct: ct);
            return null;
        }
        catch (InvalidOperationException e)
        {
            await CompleteItemAsync(itemId, QueueItemState.Failed, e.Message, ct: ct);
            await TryFallbackAsync(queueId, item, series, e.Message);
            return null;
        }

        var downloader = new ChapterDownloader(_network.For(sourceId)) { AllowImage = source.IsAllowedImageUrl };
        var startedAt = _clock.UtcNow;
        DownloadResult result;
        if (!item.Force && downloader.AlreadyDownloaded(chapter, location, settings.MinImageBytes) is not null)
        {
            result = new DownloadResult("ALREADY", chapter.PageCount, 0, chapter.PageCount, 0, 0, 0, []);
        }
        else
        {
            var progress = new ItemProgress(this, queueId, item.Label);
            try
            {
                result = await downloader.DownloadAsync(chapter, location, source.ImageHeaders(chapter), new DownloadOptions(
                    Force: item.Force, OverwriteFiles: settings.OverwriteFiles, VerifyExisting: settings.VerifyExisting,
                    MinImageBytes: settings.MinImageBytes, MaxRetries: 3, Concurrency: settings.PagesAtOnce), progress, ct);
            }
            catch (InvalidOperationException e)
            {
                await CompleteItemAsync(itemId, QueueItemState.Failed, e.Message, ct: ct);
                await LogAsync(queueId, LogLevelKind.Error, $"{item.Label}: {e.Message}");
                await TryFallbackAsync(queueId, item, series, e.Message);
                return null;
            }
        }
        if (result.Status == "CANCELLED") ct.ThrowIfCancellationRequested();

        // Índice de la biblioteca, carpeta y portada de la serie.
        var local = File.Exists(location.FinalPath) || Directory.Exists(location.FinalPath)
            ? await _indexer.IndexChapterAsync(LibraryRoot.Downloads, root, location.FinalPath, CancellationToken.None)
            : null;
        if (folderOwner is not null) await RememberFolderAsync(folderOwner, location.MangaDir);
        if (folderOwner is not null && folderOwner != series) await SaveCoverAsync(folderOwner.SourceId, folderOwner.CoverUrl, folderOwner.Url, location.MangaDir);
        else await SaveCoverAsync(sourceId, series?.CoverUrl ?? chapter.Metadata.GetValueOrDefault("coverUrl") as string, chapter.MangaUrl, location.MangaDir);

        var state = result.Status switch
        {
            "ALREADY" => QueueItemState.AlreadyDone,
            "COMPLETED" => QueueItemState.Done,
            "PARTIAL" => QueueItemState.Partial,
            _ => QueueItemState.Failed,
        };
        var error = result.FailedPages.Count > 0
            ? $"{result.Failed} página(s) sin descargar: " + string.Join("; ", result.FailedPages.Take(3).Select(f => $"{f.Index}: {f.Error}"))
            : null;
        await CompleteItemAsync(itemId, state, error, local?.RelativePath ?? location.RelativePath, result, ct);
        if (state != QueueItemState.AlreadyDone && settings.SaveHistory)
            await AddHistoryAsync(series?.Id, sourceId, chapter, result, location, startedAt, error);
        await LogAsync(queueId, state switch { QueueItemState.Done or QueueItemState.AlreadyDone => LogLevelKind.Success, QueueItemState.Partial => LogLevelKind.Warning, _ => LogLevelKind.Error },
            state switch
            {
                QueueItemState.AlreadyDone => $"{item.Label}: ya estaba completo en el disco",
                QueueItemState.Done => $"{item.Label} completo · {Path.GetFileName(location.FinalPath)}",
                QueueItemState.Partial => $"{item.Label} incompleto · {error}",
                _ => $"{item.Label}: {error ?? "no se pudo descargar"}",
            });
        if (state == QueueItemState.Failed) await TryFallbackAsync(queueId, item, series, error);
        if (state == QueueItemState.Done && local is not null && series is not null)
            ChapterDownloaded?.Invoke(new DownloadedChapter(queueId, series.Id, local.Id));
        ChapterFinished?.Invoke(series?.Id);
        return null;
    }

    /// <summary>
    /// Fuente de respaldo: el capítulo falló en su fuente; si otra serie de la unificación lo tiene, se pone en cola allí y
    /// este queda como «descargado en otro sitio» (no cuenta como problema de la cola).
    /// </summary>
    private async Task TryFallbackAsync(int queueId, QueueItem item, Series? series, string? error)
    {
        if (Fallback is null || series is null || item.ChapterVersion?.Chapter?.Number is not { } number) return;
        string? message;
        try
        {
            message = await Fallback(new FailedChapter(queueId, item.Id, series.Id, number, error));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _logger.LogWarning(e, "Fuente de respaldo del capítulo {Number} de la serie {Series}", number, series.Id);
            return;
        }
        if (message is null) return;
        await CompleteItemAsync(item.Id, QueueItemState.Cancelled, message);
        await LogAsync(queueId, LogLevelKind.Warning, $"{item.Label}: {message}");
    }

    private async Task<bool> IsCompleteOnDiskAsync(int? versionId, string sourceId, string? sourceChapterId, CancellationToken ct)
    {
        if (versionId is null && sourceChapterId is null) return false;
        await using var db = await _db.CreateDbContextAsync(ct);
        return await db.LocalChapters.AnyAsync(c => c.State == LocalChapterState.Complete
            && (versionId != null && c.ChapterVersionId == versionId || c.SourceId == sourceId && sourceChapterId != null && c.SourceChapterId == sourceChapterId), ct);
    }

    /// <summary>Unificación: ¿la base ya tiene completo ese número (venga de la fuente que venga)?</summary>
    private async Task<bool> IsNumberCompleteAsync(int baseId, string? number, CancellationToken ct)
    {
        if (number is null) return false;
        await using var db = await _db.CreateDbContextAsync(ct);
        return await db.LocalChapters.AnyAsync(c => c.SeriesId == baseId && c.State == LocalChapterState.Complete && c.ChapterNumber == number, ct);
    }

    private async Task CompleteItemAsync(int itemId, QueueItemState state, string? error, string? path = null, DownloadResult? result = null, CancellationToken ct = default)
    {
        await using var db = await _db.CreateDbContextAsync(CancellationToken.None);
        var item = await db.QueueItems.FirstAsync(i => i.Id == itemId, CancellationToken.None);
        item.State = state;
        item.Error = error;
        item.ResultPath = path ?? item.ResultPath;
        if (result is not null)
        {
            item.PagesTotal = result.Total;
            item.PagesDone = result.Ok;
            item.Bytes = result.Bytes;
        }
        await db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task MarkSourceBlockedAsync(string sourceId, string message)
    {
        await using var db = await _db.CreateDbContextAsync();
        if (sourceId.StartsWith(SourceCatalog.MadaraPrefix, StringComparison.Ordinal) && int.TryParse(sourceId[SourceCatalog.MadaraPrefix.Length..], out var siteId))
        {
            await db.MadaraSites.Where(m => m.Id == siteId).ExecuteUpdateAsync(x => x.SetProperty(m => m.Health, SourceHealth.Blocked));
        }
        else
        {
            var s = await db.Sources.FirstOrDefaultAsync(x => x.Id == sourceId);
            if (s is not null)
            {
                s.Health = SourceHealth.Blocked;
                s.HealthDetail = message;
                s.LastCheckAt = _clock.UtcNow;
            }
        }
        db.Alerts.Add(new Alert { At = _clock.UtcNow, Kind = AlertKind.Error, Title = $"{SourceCatalog.NameOf(sourceId)}: el sitio pidió verificación anti-bot", Detail = message, Target = "downloads" });
        await db.SaveChangesAsync();
    }

    private async Task RememberFolderAsync(Series series, string mangaDir)
    {
        if (!string.IsNullOrEmpty(series.FolderName)) return;
        await using var db = await _db.CreateDbContextAsync();
        await db.Series.Where(s => s.Id == series.Id && s.FolderName == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.FolderName, Path.GetFileName(mangaDir)));
        series.FolderName = Path.GetFileName(mangaDir);
    }

    /// <summary>Portada de la serie en su carpeta (cover.jpg), como en la versión 1.x, si todavía no tiene.</summary>
    private async Task SaveCoverAsync(string sourceId, string? coverUrl, string? referer, string mangaDir)
    {
        if (_covers is null || coverUrl is null || !Directory.Exists(mangaDir)) return;
        if (Directory.EnumerateFiles(mangaDir, "cover.*").Any()) return;
        try
        {
            if (await _covers.GetAsync(sourceId, coverUrl, referer) is { } cached) File.Copy(cached, Path.Combine(mangaDir, "cover.jpg"), overwrite: false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogInformation("No se pudo guardar la portada en {Dir}: {Message}", mangaDir, e.Message);
        }
    }

    private async Task AddHistoryAsync(int? seriesId, string sourceId, ChapterInfo c, DownloadResult r, ChapterLocation loc, DateTime startedAt, string? error)
    {
        await using var db = await _db.CreateDbContextAsync();
        db.DownloadHistory.Add(new DownloadRecord
        {
            SeriesId = seriesId, SourceId = sourceId, SourceChapterId = c.UploadId, Url = c.SourceUrl, MangaTitle = c.MangaTitle,
            ChapterNumber = c.ChapterNumber, ChapterTitle = c.ChapterTitle, GroupName = c.ScanName, PageCount = r.Total,
            PagesOk = r.Ok, PagesFailed = r.Failed, Bytes = r.Bytes, Path = loc.RelativePath, Error = error, StartedAt = startedAt,
            CompletedAt = _clock.UtcNow,
            Status = r.Status switch { "COMPLETED" => DownloadStatus.Completed, "PARTIAL" => DownloadStatus.Partial, "CANCELLED" => DownloadStatus.Cancelled, _ => DownloadStatus.Failed },
        });
        await db.SaveChangesAsync();
    }

    private async Task LogAsync(int queueId, LogLevelKind level, string message)
    {
        await using var db = await _db.CreateDbContextAsync();
        db.QueueLog.Add(new QueueLogEntry { QueueId = queueId, At = _clock.UtcNow, Level = level, Message = message });
        await db.SaveChangesAsync();
    }

    /// <summary>Progreso de un capítulo → evento (con un mínimo de 250 ms entre avisos).</summary>
    private sealed class ItemProgress(DownloadEngine engine, int queueId, string label) : DownloadProgress
    {
        private readonly Stopwatch _since = Stopwatch.StartNew();
        private int _total, _done;
        private long _bytes, _speed;

        public override void ChapterStarted(int total, int toDownload, int skipped)
        {
            _total = total;
            _done = skipped;
            Publish(force: true);
        }

        public override void PageDone(int index, string filename, long bytes)
        {
            Interlocked.Increment(ref _done);
            Publish();
        }

        public override void PageFailed(int index, string error) => _ = engine.LogAsync(queueId, LogLevelKind.Warning, $"{label}, página {index}: {error}");

        public override void PageRetry(int index, int attempt, int max, string error, int waitMs) =>
            _ = engine.LogAsync(queueId, LogLevelKind.Warning, $"{label}, página {index}: {error} · intento {attempt} de {max}");

        public override void Bytes(long bytes, long speed)
        {
            _bytes = bytes;
            _speed = speed;
            Publish();
        }

        private void Publish(bool force = false)
        {
            if (!force && _since.ElapsedMilliseconds < 250) return;
            _since.Restart();
            var p = new LiveProgress(queueId, label, Volatile.Read(ref _done), _total, _bytes, _speed, DateTime.UtcNow);
            engine._live[queueId] = p;
            engine.Progress?.Invoke(p);
        }
    }

    private int _disposed;

    /// <summary>Detiene el motor (se puede llamar dos veces: al restaurar una copia y al cerrar la app).</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _stopping.Cancel();
        var tasks = _running.Values.Select(r => r.Task).Append(_loop ?? Task.CompletedTask).ToArray();
        try { await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10)); }
        catch (Exception e) when (e is OperationCanceledException or TimeoutException or ObjectDisposedException) { }
        _stopping.Dispose();
    }
}
