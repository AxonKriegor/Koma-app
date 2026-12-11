using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Koma.Core;
using Koma.Manga.Domain;
using Koma.Core.Naming;
using Koma.Core.IO;
using Koma.Core.Imaging;
using Koma.Core.Text;
using Koma.Net;
using Koma.Manga.Engine;
using Koma.Manga.Persistence;
using Koma.Manga.Sources;

namespace Koma.Manga.Services;

/// <summary>Seguimiento de novedades (Configuración › Novedades).</summary>
/// <param name="Mode">off (desactivado), notify (solo avisar) o queue (avisar y poner en cola).</param>
/// <param name="Hours">Cada cuántas horas se comprueba.</param>
public sealed record NewsSettings(string Mode = "notify", int Hours = 6)
{
    public const string Key = "news";
    public static readonly int[] AllowedHours = [1, 3, 6, 12, 24];
    public bool Enabled => Mode is "notify" or "queue";
}

/// <summary>Resultado de la última comprobación (se guarda para mostrarlo en Novedades).</summary>
public sealed record NewsState(DateTime? LastCheck = null, int Found = 0, IReadOnlyList<string>? Problems = null)
{
    public const string Key = "news.state";
}

public sealed record NewsCheckResult(int NewChapters, int Series, int Uploads, IReadOnlyList<string> Problems, int Queued);

public sealed record NewsItemRow(int Id, string Number, string? Group, DateOnly? PublishedAt, DateTime DetectedAt);

public sealed record NewsSeriesRow(int SeriesId, string Title, string SourceId, MangaType Type, string? CoverUrl, string? CoverFile,
    string? FolderName, LibraryRoot Root, string? LastLocal, IReadOnlyList<NewsItemRow> Items, bool IsAdult = false);

public sealed record NewsDownloadResult(int Added, int AlreadyDone, string? Error);

/// <summary>Capítulos nuevos de una serie en una comprobación (para las notificaciones de Windows).</summary>
/// <param name="Queued">Se pusieron en cola solos (modo «avisar y poner en cola» o la regla «descargar lo nuevo»).</param>
public sealed record NewsFound(int SeriesId, string Title, IReadOnlyList<string> Numbers, bool Queued, bool Automatic);

/// <summary>
/// Novedades: lee las últimas subidas de cada fuente que las tiene (ZonaTMO, MangaDex, ManhwaWeb y los sitios Madara;
/// de una a tres peticiones por fuente, al ritmo de la fuente) y las cruza con las series de la biblioteca. Un capítulo es
/// nuevo si no está en el disco (con ninguna versión), no está en cola y no se descartó antes. Solo se consultan las
/// fuentes de las que hay series en la biblioteca.
/// </summary>
public sealed class NewsService(IDbContextFactory<MangaDbContext> contextFactory, SourceRegistry sources, SettingsService settings,
    SeriesService seriesService, QueueService queues, DownloadSettingsService downloadSettings, SourcesService sourcesService,
    IClock clock, ILogger<NewsService> logger)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Cambió la lista de novedades o el resultado de la última comprobación.</summary>
    public event Action? Changed;

    /// <summary>Una comprobación encontró capítulos nuevos (uno por serie).</summary>
    public event Action<IReadOnlyList<NewsFound>>? Found;

    public bool IsChecking { get; private set; }

    public async Task<NewsSettings> SettingsAsync(CancellationToken ct = default)
    {
        var s = await settings.GetAsync<NewsSettings>(NewsSettings.Key, ct) ?? new NewsSettings();
        return s with
        {
            Mode = s.Mode is "off" or "notify" or "queue" ? s.Mode : "notify",
            Hours = NewsSettings.AllowedHours.Contains(s.Hours) ? s.Hours : 6,
        };
    }

    public async Task SaveSettingsAsync(NewsSettings value, CancellationToken ct = default)
    {
        await settings.SetAsync(NewsSettings.Key, value, ct);
        Changed?.Invoke();
    }

    public async Task<NewsState> StateAsync(CancellationToken ct = default) => await settings.GetAsync<NewsState>(NewsState.Key, ct) ?? new NewsState();

    /// <summary>Páginas de últimas subidas que se leen de cada fuente.</summary>
    private static int PagesOf(string sourceId) => sourceId switch
    {
        SourceCatalog.ZonaTmo => 3,  // 48 subidas por página: suelen cubrir varias horas
        _ => 1,                      // MangaDex: 100 capítulos; ManhwaWeb y Madara, una página
    };

    /// <summary>
    /// Comprueba las novedades ahora. <paramref name="automatic"/>: la lanza el seguimiento automático (con el modo
    /// «avisar y poner en cola», lo nuevo se pone en cola). Si ya hay una comprobación en curso, espera a que acabe.
    /// </summary>
    public async Task<NewsCheckResult> CheckAsync(bool automatic, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        IsChecking = true;
        Changed?.Invoke();
        try
        {
            return await CheckCoreAsync(automatic, ct);
        }
        finally
        {
            IsChecking = false;
            _gate.Release();
            Changed?.Invoke();
        }
    }

    internal sealed record SeriesKey(int Id, string SourceId, string SourceKey, string Url, string TitleNormalized, string? AltTitles);

    private async Task<NewsCheckResult> CheckCoreAsync(bool automatic, CancellationToken ct)
    {
        List<SeriesKey> library;
        await using (var db = await contextFactory.CreateDbContextAsync(ct))
        {
            library = await db.Series.AsNoTracking()
                .Select(s => new SeriesKey(s.Id, s.SourceId, s.SourceKey, s.Url, s.TitleNormalized, s.AltTitles)).ToListAsync(ct);
        }
        var problems = new List<string>();
        var matched = new List<(int SeriesId, LatestUpload Upload)>();
        var uploads = 0;
        foreach (var source in sources.All.OfType<ICatalogSource>().Where(c => c.CatalogFeatures.Latest).Cast<IMangaSource>())
        {
            var id = source.Descriptor.Id;
            var own = library.Where(s => s.SourceId == id).ToList();
            if (own.Count == 0) continue; // sin series de esa fuente: ni una petición
            try
            {
                var latest = new List<LatestUpload>();
                for (var page = 1; page <= PagesOf(id); page++)
                {
                    var items = await ((ICatalogSource)source).LatestAsync(page, NetPriority.Background, ct);
                    latest.AddRange(items);
                    if (items.Count == 0) break;
                }
                uploads += latest.Count;
                matched.AddRange(Match(source, own, latest));
            }
            catch (SourceException e)
            {
                problems.Add($"{source.Descriptor.Name}: {e.Message}");
                if (e.IsBlocked) await sourcesService.SaveHealthAsync(id, SourceHealth.Blocked, e.Message, CancellationToken.None);
                logger.LogWarning("Novedades de {Source}: {Message}", id, e.Message);
            }
        }

        var added = await SaveAsync(matched, ct);
        var series = added.Select(a => a.SeriesId).Distinct().ToList();
        var queued = 0;
        var mode = (await SettingsAsync(ct)).Mode;
        // Lo nuevo se pone en cola solo con «avisar y poner en cola» (seguimiento automático) o con la regla de la serie
        // «descargar lo nuevo automáticamente» (también al buscar a mano).
        var autoRule = await AutoDownloadSeriesAsync(series, ct);
        var queuedSeries = new HashSet<int>();
        foreach (var id in series.Where(id => automatic && mode == "queue" || autoRule.Contains(id)))
        {
            var r = await DownloadAsync(id, ct);
            queued += r.Added;
            if (r.Added > 0) queuedSeries.Add(id);
            else if (r.Error is not null) logger.LogInformation("Novedades: no se pudo poner en cola la serie {Id}: {Error}", id, r.Error);
        }
        if (added.Count > 0)
        {
            await using var db = await contextFactory.CreateDbContextAsync(ct);
            db.Alerts.Add(new Alert
            {
                At = clock.UtcNow, Kind = AlertKind.News,
                Title = $"{Plural(added.Count, "capítulo nuevo", "capítulos nuevos")} en {Plural(series.Count, "serie", "series")}",
                Detail = (automatic ? "Seguimiento automático" : "Búsqueda manual") + (queued > 0 ? $" · {Plural(queued, "capítulo", "capítulos")} en cola" : ""),
                Target = "news",
            });
            await db.SaveChangesAsync(ct);
        }
        await settings.SetAsync(NewsState.Key, new NewsState(clock.UtcNow, added.Count, problems), ct);
        logger.LogInformation("Novedades: {Uploads} subidas leídas, {New} capítulos nuevos en {Series} series{Problems}",
            uploads, added.Count, series.Count, problems.Count > 0 ? " · " + string.Join(" · ", problems) : "");
        if (added.Count > 0 && Found is { } found)
        {
            Dictionary<int, string> titles;
            await using (var db = await contextFactory.CreateDbContextAsync(ct))
                titles = await db.Series.Where(s => series.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.Title, ct);
            found(added.GroupBy(a => a.SeriesId)
                .Select(g => new NewsFound(g.Key, titles.GetValueOrDefault(g.Key, ""), g.Select(e => e.Number).OrderBy(SortKey).ToList(), queuedSeries.Contains(g.Key), automatic))
                .ToList());
        }
        return new NewsCheckResult(added.Count, series.Count, uploads, problems, queued);
    }

    /// <summary>Series con la regla «descargar lo nuevo automáticamente» (la suya o la de la serie unificada a la que alimentan).</summary>
    private async Task<HashSet<int>> AutoDownloadSeriesAsync(List<int> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return [];
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var rows = await db.Series.AsNoTracking().Where(s => ids.Contains(s.Id))
            .Select(s => new { s.Id, s.Rules, BaseRules = s.UnifiedIntoId == null ? null : db.Series.Where(b => b.Id == s.UnifiedIntoId).Select(b => b.Rules).FirstOrDefault() })
            .ToListAsync(ct);
        return rows.Where(r => SeriesRules.Parse(r.Rules).AutoDownload || SeriesRules.Parse(r.BaseRules).AutoDownload).Select(r => r.Id).ToHashSet();
    }

    /// <summary>
    /// Qué subidas son de series de la biblioteca: por el id de la serie en la fuente o su URL, y en ZonaTMO (que solo da
    /// el título) por el título normalizado, siempre que no lo compartan dos series.
    /// </summary>
    internal static IEnumerable<(int SeriesId, LatestUpload Upload)> Match(IMangaSource source, IReadOnlyList<SeriesKey> own, IReadOnlyList<LatestUpload> latest)
    {
        var byKey = own.GroupBy(s => s.SourceKey, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);
        var byUrl = own.GroupBy(s => UrlKey(s.Url)).ToDictionary(g => g.Key, g => g.First().Id);
        var byTitle = new Dictionary<string, int?>(StringComparer.Ordinal);
        foreach (var s in own)
        {
            var titles = new[] { s.TitleNormalized }.Concat((s.AltTitles ?? "").Split('\n').Select(TitleNormalizer.Normalize)).Where(t => t.Length > 0).Distinct();
            foreach (var t in titles) byTitle[t] = byTitle.TryGetValue(t, out var other) && other != s.Id ? null : s.Id;
        }
        foreach (var u in latest)
        {
            int? id = null;
            if (u.SeriesKey is { } key && byKey.TryGetValue(key, out var k)) id = k;
            else if (u.SeriesUrl is { } url && byUrl.TryGetValue(UrlKey(SafeNormalize(source, url)), out var v)) id = v;
            else if (u.SeriesKey is null && u.Title is { } title && byTitle.TryGetValue(TitleNormalizer.Normalize(title), out var t) && t is { } tid) id = tid;
            if (id is { } found) yield return (found, u);
        }
    }

    private static string SafeNormalize(IMangaSource source, string url)
    {
        try { return source.Recognize(url) is null ? url : source.NormalizeUrl(url); }
        catch (Exception e) when (e is SourceException or UriFormatException) { return url; }
    }

    private static string UrlKey(string url) => url.Trim().TrimEnd('/').Replace("http://", "https://", StringComparison.OrdinalIgnoreCase).ToLowerInvariant();

    /// <summary>Guarda las subidas que son capítulos nuevos de verdad y devuelve las añadidas.</summary>
    private async Task<List<NewsEntry>> SaveAsync(List<(int SeriesId, LatestUpload Upload)> matched, CancellationToken ct)
    {
        if (matched.Count == 0) return [];
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var ids = matched.Select(m => m.SeriesId).Distinct().ToList();
        var have = await NumbersOnDiskOrQueuedAsync(db, ids, ct);
        var known = (await db.News.Where(n => ids.Contains(n.SeriesId)).Select(n => new { n.SeriesId, n.Number }).ToListAsync(ct))
            .Select(n => (n.SeriesId, n.Number)).ToHashSet();
        var added = new List<NewsEntry>();
        var now = clock.UtcNow;
        foreach (var (seriesId, u) in matched)
        {
            if (u.Chapter is null || !ChapterNumber.TryParse(u.Chapter, out var n)) continue;
            var number = n.Text;
            if (have.Contains((seriesId, number)) || !known.Add((seriesId, number))) continue;
            var entry = new NewsEntry
            {
                SeriesId = seriesId, Number = number, SourceChapterId = Cut(u.UploadId, 200), GroupName = Cut(u.Scan, 200),
                PublishedAt = u.PublishedAt, DetectedAt = now,
            };
            db.News.Add(entry);
            added.Add(entry);
        }
        if (added.Count > 0)
        {
            await db.SaveChangesAsync(ct);
            Changed?.Invoke();
        }
        return added;
    }

    /// <summary>
    /// Números de capítulo que ya están completos en disco o en una cola activa (con cualquier versión). En una unificación
    /// cuenta todo el grupo: lo que trajo cualquiera de sus series no es nuevo para ninguna.
    /// </summary>
    private static async Task<HashSet<(int SeriesId, string Number)>> NumbersOnDiskOrQueuedAsync(MangaDbContext db, List<int> ids, CancellationToken ct)
    {
        var own = await db.Series.Where(s => ids.Contains(s.Id)).Select(s => new { s.Id, Base = s.UnifiedIntoId ?? s.Id }).ToListAsync(ct);
        var bases = own.Select(s => s.Base).Distinct().ToList();
        var members = await db.Series.Where(s => bases.Contains(s.Id) || s.UnifiedIntoId != null && bases.Contains(s.UnifiedIntoId.Value))
            .Select(s => new { s.Id, Base = s.UnifiedIntoId ?? s.Id }).ToListAsync(ct);
        var baseOf = members.Concat(own).GroupBy(m => m.Id).ToDictionary(g => g.Key, g => g.First().Base);
        var all = baseOf.Keys.ToList();
        var local = await db.LocalChapters.Where(c => c.SeriesId != null && all.Contains(c.SeriesId.Value) && c.State == LocalChapterState.Complete)
            .Select(c => new { SeriesId = c.SeriesId!.Value, c.ChapterNumber, Linked = c.ChapterVersion != null ? c.ChapterVersion.Chapter!.Number : null })
            .ToListAsync(ct);
        var queued = await db.QueueItems.Where(i => i.ChapterVersion != null && all.Contains(i.ChapterVersion.Chapter!.SeriesId)
                && (i.State == QueueItemState.Waiting || i.State == QueueItemState.Running)
                && (i.Queue!.State == QueueState.Waiting || i.Queue.State == QueueState.Running || i.Queue.State == QueueState.Paused))
            .Select(i => new { i.ChapterVersion!.Chapter!.SeriesId, i.ChapterVersion.Chapter.Number }).ToListAsync(ct);
        var byBase = new HashSet<(int, string)>();
        foreach (var c in local)
        {
            foreach (var raw in new[] { c.ChapterNumber, c.Linked })
                if (raw is not null && ChapterNumber.TryParse(raw, out var n)) byBase.Add((baseOf.GetValueOrDefault(c.SeriesId, c.SeriesId), n.Text));
        }
        foreach (var q in queued)
            if (ChapterNumber.TryParse(q.Number, out var n)) byBase.Add((baseOf.GetValueOrDefault(q.SeriesId, q.SeriesId), n.Text));
        var set = new HashSet<(int, string)>();
        foreach (var (b, number) in byBase)
            foreach (var id in own.Where(s => s.Base == b).Select(s => s.Id)) set.Add((id, number));
        return set;
    }

    /// <summary>
    /// Novedades pendientes por serie (lo más reciente primero). Las que ya se descargaron por otro camino desaparecen
    /// (se borran: una comprobación posterior no las vuelve a añadir porque ya están en disco).
    /// </summary>
    public async Task<IReadOnlyList<NewsSeriesRow>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var entries = await db.News.Where(n => n.DismissedAt == null).AsNoTracking().ToListAsync(ct);
        if (entries.Count == 0) return [];
        var ids = entries.Select(e => e.SeriesId).Distinct().ToList();
        var have = await NumbersOnDiskOrQueuedAsync(db, ids, ct);
        var stale = entries.Where(e => have.Contains((e.SeriesId, e.Number))).Select(e => e.Id).ToList();
        if (stale.Count > 0) await db.News.Where(n => stale.Contains(n.Id)).ExecuteDeleteAsync(ct);
        entries = entries.Where(e => !stale.Contains(e.Id)).ToList();
        var series = await db.Series.Where(s => ids.Contains(s.Id)).AsNoTracking()
            .Select(s => new { s.Id, s.Title, s.SourceId, s.Type, CoverUrl = s.CustomCover ?? s.CoverUrl, s.CoverFile, s.FolderName, s.Root, s.IsAdult }).ToListAsync(ct);
        var last = await LastLocalAsync(db, ids, ct);
        return entries.GroupBy(e => e.SeriesId)
            .Select(g =>
            {
                var s = series.First(x => x.Id == g.Key);
                var items = g.OrderByDescending(e => SortKey(e.Number)).Select(e => new NewsItemRow(e.Id, e.Number, e.GroupName, e.PublishedAt, e.DetectedAt)).ToList();
                return new NewsSeriesRow(s.Id, s.Title, s.SourceId, s.Type, s.CoverUrl, s.CoverFile, s.FolderName, s.Root, last.GetValueOrDefault(s.Id), items, s.IsAdult);
            })
            .OrderByDescending(r => r.Items.Max(i => i.DetectedAt)).ThenBy(r => r.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static async Task<Dictionary<int, string>> LastLocalAsync(MangaDbContext db, List<int> ids, CancellationToken ct)
    {
        var rows = await db.LocalChapters.Where(c => c.SeriesId != null && ids.Contains(c.SeriesId.Value) && c.State == LocalChapterState.Complete && c.ChapterNumber != null)
            .Select(c => new { SeriesId = c.SeriesId!.Value, c.ChapterNumber }).ToListAsync(ct);
        return rows.GroupBy(r => r.SeriesId).ToDictionary(g => g.Key, g => g.Select(r => r.ChapterNumber!).MaxBy(SortKey)!);
    }

    private static double SortKey(string number) => ChapterNumber.TryParse(number, out var n) ? n.SortKey : 0;

    /// <summary>Capítulos nuevos pendientes (insignia del menú).</summary>
    public async Task<int> CountAsync(CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        return await db.News.CountAsync(n => n.DismissedAt == null, ct);
    }

    /// <summary>
    /// Descarga las novedades de una serie: vuelve a leer su ficha (así aparecen las versiones nuevas) y pone en cola cada
    /// número nuevo con la versión que se detectó, la del scan preferido o la más reciente.
    /// </summary>
    public async Task<NewsDownloadResult> DownloadAsync(int seriesId, CancellationToken ct = default)
    {
        List<NewsEntry> entries;
        Series? series;
        await using (var db = await contextFactory.CreateDbContextAsync(ct))
        {
            series = await db.Series.AsNoTracking().FirstOrDefaultAsync(s => s.Id == seriesId, ct);
            entries = await db.News.Where(n => n.SeriesId == seriesId && n.DismissedAt == null).AsNoTracking().ToListAsync(ct);
        }
        if (series is null || entries.Count == 0) return new NewsDownloadResult(0, 0, null);
        var source = sources.Find(series.SourceId);
        if (source is null) return new NewsDownloadResult(0, 0, $"La fuente de «{series.Title}» no está activa.");
        try
        {
            var manga = await source.GetSeriesAsync(series.Url, NetPriority.Interactive, fresh: true, ct);
            await seriesService.SaveFromSourceAsync(series.SourceId, manga, ct);
        }
        catch (SourceException e)
        {
            if (e.IsBlocked) await sourcesService.SaveHealthAsync(series.SourceId, SourceHealth.Blocked, e.Message, CancellationToken.None);
            return new NewsDownloadResult(0, 0, e.Message);
        }

        var preferred = series.PreferredGroup ?? downloadSettings.Current.PreferredGroup;
        var numbers = entries.Select(e => e.Number).ToHashSet(StringComparer.Ordinal);
        List<int> versionIds;
        await using (var db = await contextFactory.CreateDbContextAsync(ct))
        {
            var chapters = await db.Chapters.Include(c => c.Versions).AsNoTracking()
                .Where(c => c.SeriesId == seriesId && numbers.Contains(c.Number)).ToListAsync(ct);
            versionIds = chapters.Select(c =>
            {
                var available = c.Versions.Where(v => !v.IsUnavailable).OrderByDescending(v => v.PublishedAt).ThenByDescending(v => v.Id).ToList();
                var detected = entries.FirstOrDefault(e => e.Number == c.Number)?.SourceChapterId;
                return (available.FirstOrDefault(v => v.SourceChapterId == detected)
                        ?? (string.IsNullOrWhiteSpace(preferred) ? null : available.FirstOrDefault(v => v.GroupName?.Contains(preferred.Trim(), StringComparison.CurrentCultureIgnoreCase) == true))
                        ?? available.FirstOrDefault())?.Id;
            }).OfType<int>().ToList();
        }
        if (versionIds.Count == 0) return new NewsDownloadResult(0, 0, "La ficha todavía no muestra esos capítulos; prueba más tarde.");
        var r = await queues.EnqueueAsync(seriesId, versionIds, ct: ct);
        Changed?.Invoke();
        return new NewsDownloadResult(r.Added, r.AlreadyDownloaded + r.AlreadyQueued, null);
    }

    /// <summary>Descarta las novedades de una serie (o todas): no se vuelven a mostrar esos números.</summary>
    public async Task DismissAsync(int? seriesId, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var now = clock.UtcNow;
        await db.News.Where(n => n.DismissedAt == null && (seriesId == null || n.SeriesId == seriesId))
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.DismissedAt, now), ct);
        Changed?.Invoke();
    }

    private static string? Cut(string? s, int max) => s is null || s.Length <= max ? s : s[..max];

    private static string Plural(int n, string one, string many) => $"{n.ToString(CultureInfo.CurrentCulture)} {(n == 1 ? one : many)}";
}

/// <summary>
/// Seguimiento automático: con el modo activado, comprueba las novedades cada N horas (la primera, unos minutos después
/// de abrir la app si la última fue hace más de N horas). Sin hilos sueltos: un bucle que se detiene al cerrar.
/// </summary>
public sealed class NewsTracker(NewsService news, IClock clock, ILogger<NewsTracker> logger) : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;

    /// <summary>Espera inicial (pruebas: cero).</summary>
    public TimeSpan StartDelay { get; init; } = TimeSpan.FromMinutes(2);

    public void Start() => _loop ??= Task.Run(LoopAsync);

    private async Task LoopAsync()
    {
        try
        {
            await Task.Delay(StartDelay, _stop.Token);
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    var s = await news.SettingsAsync(_stop.Token);
                    var last = (await news.StateAsync(_stop.Token)).LastCheck;
                    if (s.Enabled && (last is null || clock.UtcNow - last.Value >= TimeSpan.FromHours(s.Hours)))
                        await news.CheckAsync(automatic: true, _stop.Token);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    logger.LogError(e, "Error en el seguimiento automático de novedades");
                }
                await Task.Delay(TimeSpan.FromMinutes(5), _stop.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // cierre de la app
        }
    }

    private int _disposed;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        await _stop.CancelAsync();
        if (_loop is not null)
        {
            try { await _loop; } catch (OperationCanceledException) { }
        }
        _stop.Dispose();
    }
}
