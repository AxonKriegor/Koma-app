using System.Globalization;
using Koma.Core;
using Koma.Core.Naming;
using Koma.Manga.Domain;
using Koma.Manga.Persistence;
using Koma.Manga.Services;
using Koma.Metadata;
using Koma.Metadata.AniList;
using Koma.Metadata.MangaDex;
using Koma.Metadata.MangaUpdates;
using Koma.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using KomaMetadataException = Koma.Metadata.MetadataException;

namespace Koma.Manga.Catalog;

/// <summary>Cómo quedó un proveedor del catálogo para una serie (fila de ChapterCatalogSync).</summary>
public sealed record ProviderSync(string Provider, CatalogSyncStatus Status, string? LatestNumber, DateTime LastSyncAt, string? ExternalId, string? Detail);

/// <summary>El catálogo calculado de una serie más el estado de cada proveedor.</summary>
public sealed record SeriesCatalog(int SeriesId, CatalogResult Result, IReadOnlyList<ProviderSync> Providers);

/// <summary>Ritmo de la actualización en segundo plano del catálogo.</summary>
/// <param name="MaxAge">Cada cuánto se vuelve a consultar a los proveedores de una serie.</param>
/// <param name="PerRound">Series por vuelta (cada una son 2–5 peticiones repartidas entre proveedores).</param>
/// <param name="Pause">Pausa entre dos series de la misma vuelta (además del ritmo de cada proveedor).</param>
public sealed record CatalogSyncOptions(TimeSpan MaxAge, int PerRound, TimeSpan Pause, TimeSpan Interval)
{
    public const string Key = "catalog";

    public static CatalogSyncOptions Default { get; } = new(TimeSpan.FromDays(7), 30, TimeSpan.FromSeconds(2), TimeSpan.FromHours(6));
}

/// <summary>Enlaces ya conocidos de una serie con un proveedor (los usa también la búsqueda de metadatos).</summary>
public static class CatalogLinks
{
    /// <summary>Recuerda el id de la serie en el proveedor (sin tocar su última consulta).</summary>
    public static async Task RememberAsync(MangaDbContext db, int seriesId, string provider, string externalId, DateTime now, CancellationToken ct)
    {
        var row = await db.ChapterCatalogSync.FirstOrDefaultAsync(s => s.SeriesId == seriesId && s.Provider == provider, ct);
        if (row is null)
            db.ChapterCatalogSync.Add(new ChapterCatalogSync
            {
                SeriesId = seriesId, Provider = provider, ExternalId = externalId, Status = CatalogSyncStatus.Skipped, LastSyncAt = DateTime.MinValue.ToUniversalTime(),
                Detail = "Pendiente de consultar",
            });
        else row.ExternalId = externalId;
    }
}

/// <summary>
/// Catálogo de capítulos (D-10): qué capítulos existen de cada serie según la fuente (la ficha guardada), el agregado de
/// MangaDex (tomos y números publicados), MangaUpdates (último publicado) y AniList (total si la obra terminó). Lo que
/// informa cada proveedor se guarda en ChapterCatalog y ChapterCatalogSync; el estado de cada capítulo (Leído, En disco,
/// Disponible, Publicado no disponible, Hueco), los tomos, los huecos y lo que falta los calcula
/// <see cref="ChapterCatalog.Compute"/> cruzándolo con LocalChapters y ReadingPositions: no se guarda.
/// Cada proveedor va por su red con su ritmo (MetadataNetworks.Profiles); en segundo plano se consulta de a una serie.
/// </summary>
public sealed class ChapterCatalogService(IDbContextFactory<MangaDbContext> contextFactory, AniListClient aniList, MangaDexClient mangaDex,
    MangaUpdatesClient mangaUpdates, IClock clock, ILogger<ChapterCatalogService> logger)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Opciones del cálculo (capítulos por bloque sin tomos…).</summary>
    public CatalogOptions Options { get; set; } = CatalogOptions.Default;

    // ===================================================================== cálculo (sin red)

    /// <summary>El catálogo de una serie con lo que ya se sabe (no consulta a nadie). null si la serie no existe.</summary>
    public async Task<SeriesCatalog?> GetAsync(int seriesId, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var own = await db.Series.AsNoTracking().Where(s => s.Id == seriesId).Select(s => new { s.UserVolumes, s.ChaptersPerVolume }).FirstOrDefaultAsync(ct);
        if (own is null) return null;
        var group = await GroupAsync(db, seriesId, ct);

        // Fuente: los capítulos de la ficha (de la serie y de las que se le fusionaron) con alguna versión descargable.
        var source = (await db.Chapters.AsNoTracking().Where(c => group.Contains(c.SeriesId) && c.Versions.Any(v => !v.IsUnavailable))
                .Select(c => new { c.Number, Published = c.Versions.Max(v => v.PublishedAt) }).ToListAsync(ct))
            .Where(c => ChapterNumber.TryParse(c.Number, out _))
            .Select(c => new CatalogEntry(ChapterNumber.Parse(c.Number), null, c.Published is { } d ? new DateTimeOffset(d.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) : null))
            .ToList();
        var reports = new List<ProviderReport> { new(CatalogProvider.Source, source) };

        var stored = await db.ChapterCatalog.AsNoTracking().Where(c => c.SeriesId == seriesId && c.Provider != CatalogProvider.Source).ToListAsync(ct);
        var syncs = await db.ChapterCatalogSync.AsNoTracking().Where(s => s.SeriesId == seriesId).ToListAsync(ct);
        foreach (var provider in new[] { CatalogProvider.MangaDex, CatalogProvider.MangaUpdates, CatalogProvider.AniList })
        {
            var entries = stored.Where(c => c.Provider == provider && ChapterNumber.TryParse(c.Number, out _))
                .Select(c => new CatalogEntry(ChapterNumber.Parse(c.Number), c.Volume, c.PublishedAt is { } p ? new DateTimeOffset(p, TimeSpan.Zero) : null)).ToList();
            var sync = syncs.FirstOrDefault(s => s.Provider == provider);
            // MangaUpdates y AniList solo dan el último número: de él se deducen los enteros 1…N.
            ChapterNumber? latest = provider != CatalogProvider.MangaDex && sync is { Status: CatalogSyncStatus.Ok, LatestNumber: { } ln } && ChapterNumber.TryParse(ln, out var n)
                ? n : null;
            if (entries.Count > 0 || latest is not null) reports.Add(new ProviderReport(provider, entries, latest));
        }

        var local = await db.LocalChapters.AsNoTracking().Where(c => c.SeriesId != null && group.Contains(c.SeriesId.Value) && c.ChapterNumber != null)
            .Select(c => new { c.ChapterNumber, Finished = db.ReadingPositions.Any(p => p.LocalChapterId == c.Id && p.Finished) }).ToListAsync(ct);
        var onDisk = local.Where(c => ChapterNumber.TryParse(c.ChapterNumber, out _)).Select(c => ChapterNumber.Parse(c.ChapterNumber!)).ToHashSet();
        var read = local.Where(c => c.Finished && ChapterNumber.TryParse(c.ChapterNumber, out _)).Select(c => ChapterNumber.Parse(c.ChapterNumber!)).ToHashSet();

        // Los tomos propios de la serie (los armados a mano o de tamaño fijo) mandan sobre los de la obra.
        var plan = VolumePlanStore.Read(own.UserVolumes, own.ChaptersPerVolume);
        var result = ChapterCatalog.Compute(new CatalogInput(reports, onDisk, read, Plan: plan), Options);
        return new SeriesCatalog(seriesId, result, syncs.Select(ToSync).OrderBy(s => s.Provider, StringComparer.Ordinal).ToList());
    }

    private static ProviderSync ToSync(ChapterCatalogSync s) => new(s.Provider, s.Status, s.LatestNumber, s.LastSyncAt, s.ExternalId, s.Detail);

    /// <summary>La serie y las que le aportan capítulos (fusión de fuentes).</summary>
    private static async Task<List<int>> GroupAsync(MangaDbContext db, int seriesId, CancellationToken ct) =>
        [seriesId, .. await db.Series.Where(s => s.UnifiedIntoId == seriesId).Select(s => s.Id).ToListAsync(ct)];

    // ===================================================================== consulta a los proveedores

    /// <summary>
    /// Consulta los proveedores de una serie y guarda lo que informan. Un fallo de un proveedor queda en su fila
    /// (Status = Error) y no impide los demás. Devuelve el catálogo recalculado.
    /// </summary>
    public async Task<SeriesCatalog?> SyncAsync(int seriesId, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await SyncCoreAsync(seriesId, priority, ct);
        }
        finally { _gate.Release(); }
        return await GetAsync(seriesId, ct);
    }

    private sealed record SeriesInfo(int Id, string Title, string? AltTitles, string SourceId, string SourceKey, int? AniListId);

    private async Task SyncCoreAsync(int seriesId, NetPriority priority, CancellationToken ct)
    {
        SeriesInfo? s;
        Dictionary<string, ChapterCatalogSync> syncs;
        await using (var db = await contextFactory.CreateDbContextAsync(ct))
        {
            s = await db.Series.AsNoTracking().Where(x => x.Id == seriesId)
                .Select(x => new SeriesInfo(x.Id, x.Title, x.AltTitles, x.SourceId, x.SourceKey, x.AniListId)).FirstOrDefaultAsync(ct);
            syncs = await db.ChapterCatalogSync.AsNoTracking().Where(x => x.SeriesId == seriesId).ToDictionaryAsync(x => x.Provider, ct);
        }
        if (s is null) return;
        var titles = Services.MetadataText.SeriesTitles(s.Title, s.AltTitles);

        // La fuente: lo que dice la ficha guardada (la refrescan Novedades y «Actualizar ficha»); aquí solo se anota.
        await SaveSourceAsync(s.Id, ct);

        // MangaDex: la obra (la de la fuente si la serie es de MangaDex, la ya encontrada o una búsqueda) y su agregado.
        await RunAsync(s.Id, CatalogProvider.MangaDex, async () =>
        {
            var id = s.SourceId == Sources.SourceCatalog.MangaDex && Guid.TryParse(s.SourceKey, out _) ? s.SourceKey
                : syncs.GetValueOrDefault(CatalogProvider.MangaDex)?.ExternalId
                ?? (await mangaDex.FindAsync(titles, s.AniListId, priority, ct))?.Id;
            if (id is null) return new Outcome(CatalogSyncStatus.NotFound, null, [], null, "MangaDex no tiene esta obra.");
            // Sin filtro de idioma: interesa lo publicado en cualquier traducción.
            var aggregate = await mangaDex.GetAggregateAsync(id, [], priority, ct);
            if (aggregate is null) return new Outcome(CatalogSyncStatus.NotFound, id, [], null, "MangaDex ya no tiene esta obra.");
            var entries = aggregate.Volumes.SelectMany(v => v.Chapters.Select(c => (Number: c, Volume: v.Volume))).GroupBy(x => x.Number)
                .Select(g => g.First()).ToList();
            return new Outcome(CatalogSyncStatus.Ok, id, entries.Select(e => (e.Number, e.Volume)).ToList(), aggregate.Chapters.Count > 0 ? aggregate.Chapters[^1] : null, null);
        }, ct);

        // MangaUpdates: último capítulo publicado.
        await RunAsync(s.Id, CatalogProvider.MangaUpdates, async () =>
        {
            long? id = long.TryParse(syncs.GetValueOrDefault(CatalogProvider.MangaUpdates)?.ExternalId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var known) ? known
                : (await mangaUpdates.FindAsync(titles, priority, ct))?.Id;
            if (id is null) return new Outcome(CatalogSyncStatus.NotFound, null, [], null, "MangaUpdates no tiene esta obra.");
            var latest = await mangaUpdates.GetLatestAsync(id.Value, priority, ct);
            var ext = id.Value.ToString(CultureInfo.InvariantCulture);
            if (latest is null) return new Outcome(CatalogSyncStatus.NotFound, ext, [], null, "MangaUpdates ya no tiene esta obra.");
            return latest.LatestChapter is { } n
                ? new Outcome(CatalogSyncStatus.Ok, ext, [], n, latest.Groups.Count > 0 ? "Grupos: " + string.Join(", ", latest.Groups.Take(5)) : null)
                : new Outcome(CatalogSyncStatus.Skipped, ext, [], null, "MangaUpdates no informa el último capítulo.");
        }, ct);

        // AniList: total de capítulos, solo si la obra terminó.
        await RunAsync(s.Id, CatalogProvider.AniList, async () =>
        {
            var id = s.AniListId ?? (int.TryParse(syncs.GetValueOrDefault(CatalogProvider.AniList)?.ExternalId, out var known) ? known : null);
            if (id is null)
            {
                var found = await aniList.SearchAsync(titles[0], AniListMediaType.Manga, priority, ct);
                id = AniListClient.PickBest(found, titles)?.Media.Id;
            }
            if (id is null) return new Outcome(CatalogSyncStatus.NotFound, null, [], null, "AniList no tiene esta obra.");
            var media = await aniList.GetAsync(id.Value, priority, ct);
            var ext = id.Value.ToString(CultureInfo.InvariantCulture);
            if (media is null) return new Outcome(CatalogSyncStatus.NotFound, ext, [], null, "AniList ya no tiene esta obra.");
            return media.TotalChapters is { } total
                ? new Outcome(CatalogSyncStatus.Ok, ext, [], ChapterNumber.Parse(total.ToString(CultureInfo.InvariantCulture)), null)
                : new Outcome(CatalogSyncStatus.Skipped, ext, [], null, "La obra no terminó: AniList no da el total de capítulos.");
        }, ct);
    }

    private sealed record Outcome(CatalogSyncStatus Status, string? ExternalId, IReadOnlyList<(ChapterNumber Number, string? Volume)> Chapters,
        ChapterNumber? Latest, string? Detail);

    /// <summary>Un proveedor: lo consulta y guarda su resultado (o el fallo) en una transacción.</summary>
    private async Task RunAsync(int seriesId, string provider, Func<Task<Outcome>> query, CancellationToken ct)
    {
        Outcome outcome;
        try
        {
            outcome = await query();
        }
        catch (KomaMetadataException e)
        {
            logger.LogInformation("Catálogo de la serie {Series}, {Provider}: {Message}", seriesId, provider, e.Message);
            outcome = new Outcome(CatalogSyncStatus.Error, null, [], null, e.Message);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidOperationException or ArgumentException)
        {
            logger.LogWarning(e, "Catálogo de la serie {Series}, {Provider}", seriesId, provider);
            outcome = new Outcome(CatalogSyncStatus.Error, null, [], null, e.Message);
        }
        await SaveAsync(seriesId, provider, outcome, ct);
    }

    private async Task SaveAsync(int seriesId, string provider, Outcome o, CancellationToken ct)
    {
        var now = clock.UtcNow;
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var sync = await db.ChapterCatalogSync.FirstOrDefaultAsync(s => s.SeriesId == seriesId && s.Provider == provider, ct);
        if (sync is null)
        {
            sync = new ChapterCatalogSync { SeriesId = seriesId, Provider = provider };
            db.ChapterCatalogSync.Add(sync);
        }
        sync.LastSyncAt = now;
        sync.Status = o.Status;
        sync.Detail = o.Detail is { Length: > 500 } d ? d[..500] : o.Detail;
        if (o.ExternalId is not null) sync.ExternalId = o.ExternalId;
        // Un fallo de red conserva lo último que se supo (no se borra el catálogo por un corte).
        if (o.Status != CatalogSyncStatus.Error)
        {
            sync.LatestNumber = o.Latest?.Text;
            await ReplaceEntriesAsync(db, seriesId, provider, o.Chapters, now, ct);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>Las filas de un proveedor pasan a ser exactamente las de ahora (las que ya estaban conservan su SeenAt).</summary>
    private static async Task ReplaceEntriesAsync(MangaDbContext db, int seriesId, string provider, IReadOnlyList<(ChapterNumber Number, string? Volume)> chapters,
        DateTime now, CancellationToken ct, IReadOnlyDictionary<string, DateTime?>? published = null)
    {
        var existing = await db.ChapterCatalog.Where(c => c.SeriesId == seriesId && c.Provider == provider).ToDictionaryAsync(c => c.Number, ct);
        var wanted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (number, volume) in chapters)
        {
            if (!wanted.Add(number.Text)) continue;
            var at = published?.GetValueOrDefault(number.Text);
            if (existing.TryGetValue(number.Text, out var row))
            {
                row.Volume = volume;
                row.PublishedAt = at ?? row.PublishedAt;
            }
            else db.ChapterCatalog.Add(new ChapterCatalogEntry { SeriesId = seriesId, Provider = provider, Number = number.Text, Volume = volume, PublishedAt = at, SeenAt = now });
        }
        db.ChapterCatalog.RemoveRange(existing.Values.Where(r => !wanted.Contains(r.Number)));
    }

    /// <summary>La fuente en ChapterCatalog: los números de la ficha con alguna versión descargable.</summary>
    private async Task SaveSourceAsync(int seriesId, CancellationToken ct)
    {
        var now = clock.UtcNow;
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var group = await GroupAsync(db, seriesId, ct);
        var chapters = (await db.Chapters.AsNoTracking().Where(c => group.Contains(c.SeriesId) && c.Versions.Any(v => !v.IsUnavailable))
            .Select(c => new { c.Number, Published = c.Versions.Max(v => v.PublishedAt) }).ToListAsync(ct))
            .Where(c => ChapterNumber.TryParse(c.Number, out _)).ToList();
        var numbers = chapters.Select(c => (ChapterNumber.Parse(c.Number), (string?)null)).ToList();
        var dates = chapters.GroupBy(c => ChapterNumber.Parse(c.Number).Text)
            .ToDictionary(g => g.Key, g => g.Max(c => c.Published) is { } d ? DateTime.SpecifyKind(d.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc) : (DateTime?)null);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await ReplaceEntriesAsync(db, seriesId, CatalogProvider.Source, numbers, now, ct, dates);
        var sync = await db.ChapterCatalogSync.FirstOrDefaultAsync(s => s.SeriesId == seriesId && s.Provider == CatalogProvider.Source, ct);
        if (sync is null)
        {
            sync = new ChapterCatalogSync { SeriesId = seriesId, Provider = CatalogProvider.Source };
            db.ChapterCatalogSync.Add(sync);
        }
        sync.LastSyncAt = now;
        sync.Status = numbers.Count > 0 ? CatalogSyncStatus.Ok : CatalogSyncStatus.NotFound;
        sync.LatestNumber = numbers.Count > 0 ? numbers.Max(n => n.Item1).Text : null;
        sync.Detail = numbers.Count > 0 ? null : "La ficha guardada no tiene capítulos descargables.";
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    // ===================================================================== segundo plano

    /// <summary>
    /// Una vuelta: las series cuya última consulta pasó de <see cref="CatalogSyncOptions.MaxAge"/> (primero las que se
    /// están leyendo y las nunca consultadas), de a una y con pausa. Devuelve cuántas se consultaron.
    /// </summary>
    public async Task<int> SyncDueAsync(CatalogSyncOptions options, IProgress<(int Done, int Total, string Title)>? progress = null, CancellationToken ct = default)
    {
        var limit = clock.UtcNow - options.MaxAge;
        List<(int Id, string Title)> due;
        await using (var db = await contextFactory.CreateDbContextAsync(ct))
        {
            due = (await db.Series.AsNoTracking()
                    .Where(s => s.UnifiedIntoId == null && s.ReadStatus != ReadStatus.Dropped)
                    .Select(s => new
                    {
                        s.Id,
                        s.Title,
                        s.ReadStatus,
                        Last = db.ChapterCatalogSync.Where(x => x.SeriesId == s.Id && x.Provider == CatalogProvider.MangaUpdates).Select(x => (DateTime?)x.LastSyncAt).FirstOrDefault(),
                    })
                    .ToListAsync(ct))
                .Where(s => s.Last is null || s.Last < limit)
                .OrderBy(s => s.Last is null ? 0 : 1).ThenBy(s => s.ReadStatus == ReadStatus.Reading ? 0 : 1).ThenBy(s => s.Last)
                .Take(Math.Max(1, options.PerRound)).Select(s => (s.Id, s.Title)).ToList();
        }
        var done = 0;
        foreach (var (id, title) in due)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report((done, due.Count, title));
            await _gate.WaitAsync(ct);
            try { await SyncCoreAsync(id, NetPriority.Background, ct); }
            finally { _gate.Release(); }
            done++;
            if (done < due.Count && options.Pause > TimeSpan.Zero) await Task.Delay(options.Pause, ct);
        }
        progress?.Report((done, due.Count, ""));
        return done;
    }
}
