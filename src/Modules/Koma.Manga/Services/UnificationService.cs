using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Koma.Manga.Domain;
using Koma.Core.Naming;
using Koma.Core.IO;
using Koma.Core.Imaging;
using Koma.Core.Text;
using Koma.Manga.Engine;
using Koma.Manga.Persistence;

namespace Koma.Manga.Services;

/// <summary>Una serie de la unificación: la base (primera) o una que la alimenta.</summary>
public sealed record UnifyMember(int SeriesId, string Title, string SourceId, int Order, bool IsBase, int Chapters, string? CoverUrl, string? FolderName,
    bool IsAdult, int Provides);

/// <summary>Cómo está un número de capítulo en la unificación.</summary>
public enum UnifyChapterState
{
    /// <summary>En Listas, en la carpeta de la serie unificada.</summary>
    Ready,
    /// <summary>Descargado (o en Listas en otra carpeta): falta juntarlo.</summary>
    OnDisk,
    /// <summary>En disco pero incompleto.</summary>
    Incomplete,
    /// <summary>En una cola de descarga.</summary>
    Queued,
    /// <summary>Alguna serie lo tiene en su fuente: se puede descargar.</summary>
    ToDownload,
    /// <summary>Ninguna serie de la unificación lo tiene disponible.</summary>
    Missing,
}

/// <param name="ProviderId">Serie que lo aporta (la que lo descargó o la que lo descargaría).</param>
/// <param name="Copies">Archivos en disco con ese número (más de uno: repetido).</param>
public sealed record UnifyChapterRow(string Number, double SortKey, string? Title, UnifyChapterState State, int? ProviderId, string? ProviderSource,
    int? VersionId, int Copies, IReadOnlyList<string> Sources, int? LocalChapterId = null);

public sealed record UnificationDetail(int BaseId, string Title, string? FolderName, bool AutoReady, IReadOnlyList<UnifyMember> Members, IReadOnlyList<UnifyChapterRow> Chapters)
{
    public bool IsUnified => Members.Count > 1;
    public int Count(UnifyChapterState state) => Chapters.Count(c => c.State == state);
    public int Duplicates => Chapters.Sum(c => Math.Max(0, c.Copies - 1));
}

/// <summary>Serie que se puede unir (sugerida por el parecido del título).</summary>
public sealed record UnifyCandidate(int SeriesId, string Title, string SourceId, int Chapters, double Score, string? MatchedTitle, LibraryRoot Root,
    string? CoverUrl, string? FolderName, bool IsAdult, bool HasFeeders);

public sealed record UnifyDownloadResult(int Added, int Series);

/// <summary>
/// Unificar una serie: una serie «base» reúne en su carpeta de Listas los capítulos de otras series (la misma obra en otras
/// fuentes o con otro nombre). Cada número se toma una sola vez, de la serie con más prioridad que lo tenga: si un número ya
/// está en disco (venga de donde venga), no se vuelve a descargar de ninguna. Los archivos se juntan con el paso a Listas.
/// </summary>
public sealed class UnificationService(IDbContextFactory<MangaDbContext> contextFactory, QueueService queues, ReadyService ready, DownloadEngine engine,
    ILogger<UnificationService> logger)
{
    private static readonly QueueState[] Active = [QueueState.Waiting, QueueState.Running, QueueState.Paused];

    /// <summary>La base de la unificación a la que pertenece la serie (ella misma si no alimenta a otra).</summary>
    public async Task<int> BaseOfAsync(int seriesId, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        return await db.Series.Where(s => s.Id == seriesId).Select(s => s.UnifiedIntoId).FirstOrDefaultAsync(ct) ?? seriesId;
    }

    // ===================================================================== detalle y plan

    public async Task<UnificationDetail?> DetailAsync(int seriesId, CancellationToken ct = default)
    {
        var baseId = await BaseOfAsync(seriesId, ct);
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var series = await db.Series.AsNoTracking().Where(s => s.Id == baseId || s.UnifiedIntoId == baseId)
            .Include(s => s.Chapters).ThenInclude(c => c.Versions).AsSplitQuery().ToListAsync(ct);
        var root = series.FirstOrDefault(s => s.Id == baseId);
        if (root is null) return null;
        var ordered = series.OrderBy(s => s.Id == baseId ? -1 : s.UnifyOrder).ThenBy(s => s.Id).ToList();
        var ids = ordered.Select(s => s.Id).ToList();

        var local = await db.LocalChapters.AsNoTracking().Where(c => c.SeriesId == baseId)
            .Select(c => new { c.Id, c.ChapterNumber, c.Root, c.State, c.SourceId, c.SourceChapterId, c.RelativePath }).ToListAsync(ct);
        // Quién trajo cada archivo: por el id del capítulo en su fuente (dos series pueden ser de la misma página) o por la fuente.
        var byUpload = ordered.SelectMany(s => s.Chapters.SelectMany(c => c.Versions).Select(v => (Key: (s.SourceId, v.SourceChapterId), s.Id)))
            .GroupBy(x => x.Key).ToDictionary(g => g.Key, g => g.First().Id);
        var queued = (await db.QueueItems.AsNoTracking().Where(i => i.ChapterVersion != null && ids.Contains(i.ChapterVersion.Chapter!.SeriesId)
                && (i.State == QueueItemState.Waiting || i.State == QueueItemState.Running) && Active.Contains(i.Queue!.State))
            .Select(i => i.ChapterVersion!.Chapter!.Number).ToListAsync(ct)).ToHashSet();

        var folder = root.FolderName ?? PathSanitizer.Segment(root.Title);
        var bySource = ordered.GroupBy(s => s.SourceId).ToDictionary(g => g.Key, g => g.First());
        var numbers = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var c in ordered.SelectMany(s => s.Chapters)) numbers.TryAdd(c.Number, c.SortKey);
        foreach (var l in local)
            if (l.ChapterNumber is { } n && ChapterNumber.TryParse(n, out var cn)) numbers.TryAdd(cn.Text, cn.SortKey);
        var localByNumber = local.Where(l => l.ChapterNumber is not null).ToLookup(l => l.ChapterNumber!);

        var rows = new List<UnifyChapterRow>(numbers.Count);
        var provides = ids.ToDictionary(id => id, _ => 0);
        foreach (var (number, sortKey) in numbers.OrderByDescending(kv => kv.Value))
        {
            var files = localByNumber[number].ToList();
            var offers = ordered.Select(s => (Series: s, Chapter: s.Chapters.FirstOrDefault(c => c.Number == number))).Where(x => x.Chapter is not null).ToList();
            var title = offers.Select(o => o.Chapter!.Title).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
            var sources = offers.Select(o => o.Series.SourceId).Distinct().ToList();
            var placed = files.FirstOrDefault(f => f.Root == LibraryRoot.Ready && f.State == LocalChapterState.Complete
                && f.RelativePath.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase));
            int? OwnerOf(string? sourceId, string? uploadId) =>
                sourceId is null ? null
                : uploadId is not null && byUpload.TryGetValue((sourceId, uploadId), out var m) ? m
                : bySource.TryGetValue(sourceId, out var o) ? o.Id : null;
            var complete = files.Where(f => f.State == LocalChapterState.Complete)
                .OrderBy(f => OwnerOf(f.SourceId, f.SourceChapterId) is { } o ? ids.IndexOf(o) : int.MaxValue).FirstOrDefault();
            var file = placed ?? complete;
            if (file is not null)
            {
                var owner = OwnerOf(file.SourceId, file.SourceChapterId);
                if (owner is { } oid) provides[oid]++;
                rows.Add(new UnifyChapterRow(number, sortKey, title, placed is not null ? UnifyChapterState.Ready : UnifyChapterState.OnDisk,
                    owner, file.SourceId, null, files.Count, sources, file.Id));
                continue;
            }
            // Sin archivo completo: la primera serie (por prioridad) que lo tenga disponible.
            var offer = offers.Select(o => (o.Series, Version: Preferred(o.Chapter!, o.Series.PreferredGroup))).FirstOrDefault(o => o.Version is not null);
            var state = queued.Contains(number) ? UnifyChapterState.Queued
                : files.Count > 0 ? UnifyChapterState.Incomplete
                : offer.Version is not null ? UnifyChapterState.ToDownload
                : UnifyChapterState.Missing;
            if (offer.Series is not null) provides[offer.Series.Id]++;
            rows.Add(new UnifyChapterRow(number, sortKey, title, state, offer.Series?.Id, offer.Series?.SourceId, offer.Version?.Id, files.Count, sources));
        }

        var members = ordered.Select((s, i) => new UnifyMember(s.Id, s.Title, s.SourceId, i, s.Id == baseId, s.Chapters.Count, s.CustomCover ?? s.CoverUrl, s.FolderName,
            s.IsAdult, provides[s.Id])).ToList();
        return new UnificationDetail(baseId, root.Title, root.FolderName, root.AutoReady, members, rows);
    }

    /// <summary>La versión que se descargaría: la del scan preferido o la más reciente; nunca una retirada.</summary>
    private static ChapterVersion? Preferred(Chapter chapter, string? group)
    {
        var available = chapter.Versions.Where(v => !v.IsUnavailable).OrderByDescending(v => v.PublishedAt).ThenByDescending(v => v.Id).ToList();
        return (group is { Length: > 0 } ? available.FirstOrDefault(v => v.GroupName?.Contains(group, StringComparison.CurrentCultureIgnoreCase) == true) : null)
            ?? available.FirstOrDefault();
    }

    // ===================================================================== candidatos

    /// <summary>
    /// Series de la biblioteca que se pueden unir a la base, de más a menos parecidas (título y títulos alternativos). Con
    /// <paramref name="search"/> se filtran por texto; sin él, solo las que se parecen algo.
    /// </summary>
    public async Task<IReadOnlyList<UnifyCandidate>> CandidatesAsync(int baseId, string? search = null, int take = 60, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var all = await db.Series.AsNoTracking()
            .Select(s => new { s.Id, s.Title, s.TitleNormalized, s.AltTitles, s.SourceId, s.UnifiedIntoId, s.Root, CoverUrl = s.CustomCover ?? s.CoverUrl, s.FolderName, s.IsAdult, Chapters = s.Chapters.Count })
            .ToListAsync(ct);
        var root = all.FirstOrDefault(s => s.Id == baseId);
        if (root is null) return [];
        var bases = all.Where(s => s.UnifiedIntoId is not null).Select(s => s.UnifiedIntoId!.Value).ToHashSet();
        var mine = Titles(root.Title, root.AltTitles);
        var query = TitleNormalizer.Normalize(search);
        var result = new List<UnifyCandidate>();
        foreach (var s in all)
        {
            if (s.Id == baseId || s.UnifiedIntoId is not null) continue;
            var theirs = Titles(s.Title, s.AltTitles);
            if (query.Length > 0 && !theirs.Any(t => t.Contains(query, StringComparison.Ordinal))) continue;
            var (score, matched) = Best(mine, theirs);
            if (query.Length == 0 && score < 0.5) continue;
            result.Add(new UnifyCandidate(s.Id, s.Title, s.SourceId, s.Chapters, score, matched, s.Root, s.CoverUrl, s.FolderName, s.IsAdult, bases.Contains(s.Id)));
        }
        return result.OrderByDescending(c => c.Score).ThenBy(c => c.Title, StringComparer.CurrentCultureIgnoreCase).Take(take).ToList();
    }

    private static List<string> Titles(string title, string? alt) =>
        new[] { title }.Concat((alt ?? "").Split('\n')).Select(TitleNormalizer.Normalize).Where(t => t.Length > 0).Distinct().ToList();

    /// <summary>Parecido entre dos títulos normalizados (0–1): igual = 1; si no, palabras en común (Jaccard) o uno contiene al otro.</summary>
    public static double Similarity(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return 0;
        if (a == b) return 1;
        var wa = a.Split(' ').ToHashSet();
        var wb = b.Split(' ').ToHashSet();
        var jaccard = (double)wa.Intersect(wb).Count() / wa.Union(wb).Count();
        var contains = a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal) ? 0.85 * Math.Min(a.Length, b.Length) / Math.Max(a.Length, b.Length) + 0.1 : 0;
        return Math.Max(jaccard, contains);
    }

    private static (double Score, string? Matched) Best(List<string> mine, List<string> theirs)
    {
        double best = 0;
        string? matched = null;
        foreach (var a in mine)
            foreach (var b in theirs)
            {
                var s = Similarity(a, b);
                if (s > best) (best, matched) = (s, b);
            }
        return (best, matched);
    }

    // ===================================================================== cambios

    /// <summary>
    /// Une <paramref name="memberId"/> a la base: sus capítulos en disco pasan a contar para la base. Si era a su vez una
    /// unificación, sus series pasan también a esta (detrás de ella).
    /// </summary>
    public async Task AddAsync(int baseId, int memberId, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var root = await db.Series.FirstOrDefaultAsync(s => s.Id == baseId, ct) ?? throw new InvalidOperationException("La serie ya no está en la biblioteca.");
        if (root.UnifiedIntoId is not null) throw new InvalidOperationException("Esa serie ya alimenta a otra unificación: abre la serie unificada para añadir más.");
        if (memberId == baseId) throw new InvalidOperationException("Una serie no se puede unir consigo misma.");
        var member = await db.Series.FirstOrDefaultAsync(s => s.Id == memberId, ct) ?? throw new InvalidOperationException("La serie ya no está en la biblioteca.");
        if (member.UnifiedIntoId is not null) throw new InvalidOperationException($"«{member.Title}» ya forma parte de otra unificación.");
        if (await db.Queues.AnyAsync(q => (q.SeriesId == baseId || q.SeriesId == memberId) && q.Lane == QueueLane.Disk && Active.Contains(q.State), ct))
            throw new InvalidOperationException("Espera a que terminen los movimientos a Listas de estas series.");

        var order = (await db.Series.Where(s => s.UnifiedIntoId == baseId).MaxAsync(s => (int?)s.UnifyOrder, ct) ?? 0) + 1;
        var moved = new List<Domain.Series> { member };
        moved.AddRange((await db.Series.Where(s => s.UnifiedIntoId == memberId).ToListAsync(ct)).OrderBy(s => s.UnifyOrder));
        foreach (var s in moved)
        {
            s.UnifiedIntoId = baseId;
            s.UnifyOrder = order++;
            s.AutoReady = false;
        }
        // Una serie de la biblioteca asociada a una de fuente que aún no descargó nada: lo que descargue va a la misma carpeta.
        if (Library.LocalSeries.IsLocal(member.SourceId) && root.FolderName is null && member.FolderName is { } folder && !folder.Contains('/')
            && root.Root == member.Root)
            root.FolderName = folder;
        await db.SaveChangesAsync(ct);
        await RelinkToBaseAsync(db, baseId, [memberId], ct);
        logger.LogInformation("Unificación: «{Member}» alimenta ahora a «{Base}»", member.Title, root.Title);
        engine.Wake(structural: true);
    }

    /// <summary>
    /// Los capítulos en disco de esas series pasan a la base, enlazados a la versión de la que salieron (su chapter.json
    /// guarda el id del capítulo en la fuente) o, si no, a la del mismo número.
    /// </summary>
    private static async Task RelinkToBaseAsync(MangaDbContext db, int baseId, IReadOnlyCollection<int> from, CancellationToken ct)
    {
        var versions = await db.ChapterVersions.Where(v => v.Chapter!.SeriesId == baseId)
            .Select(v => new { v.Id, v.SourceChapterId, v.Chapter!.Number }).ToListAsync(ct);
        var byNumber = versions.GroupBy(v => v.Number).ToDictionary(g => g.Key, g => g.First().Id);
        var bySource = versions.GroupBy(v => v.SourceChapterId).ToDictionary(g => g.Key, g => g.First().Id);
        var rows = await db.LocalChapters.Where(c => c.SeriesId != null && from.Contains(c.SeriesId.Value)).ToListAsync(ct);
        foreach (var row in rows)
        {
            row.SeriesId = baseId;
            row.ChapterVersionId = row.SourceChapterId is { } sc && bySource.TryGetValue(sc, out var exact) ? exact
                : row.ChapterNumber is { } n && byNumber.TryGetValue(n, out var v) ? v : null;
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Separa la serie de su unificación: vuelve a Mis series y recupera sus capítulos (los que descargó de su fuente). Los
    /// archivos no se mueven: los que ya están en la carpeta de la serie unificada se quedan allí.
    /// </summary>
    public async Task RemoveAsync(int memberId, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var member = await db.Series.Include(s => s.Chapters).ThenInclude(c => c.Versions).FirstOrDefaultAsync(s => s.Id == memberId, ct);
        if (member?.UnifiedIntoId is not { } baseId) return;
        if (await db.Queues.AnyAsync(q => q.SeriesId == baseId && q.Lane == QueueLane.Disk && Active.Contains(q.State), ct))
            throw new InvalidOperationException("Espera a que termine el paso a Listas de la serie unificada.");
        await ReleaseAsync(db, member, baseId, ct);
        // Las que quedan detrás suben un puesto.
        var rest = await db.Series.Where(s => s.UnifiedIntoId == baseId).OrderBy(s => s.UnifyOrder).ToListAsync(ct);
        for (var i = 0; i < rest.Count; i++) rest[i].UnifyOrder = i + 1;
        if (rest.Count == 0) await db.Series.Where(s => s.Id == baseId).ExecuteUpdateAsync(s => s.SetProperty(x => x.AutoReady, false), ct);
        await db.SaveChangesAsync(ct);
        engine.Wake(structural: true);
    }

    /// <summary>La serie deja de alimentar a la base y recupera los capítulos en disco que descargó de su fuente.</summary>
    private static async Task ReleaseAsync(MangaDbContext db, Domain.Series member, int baseId, CancellationToken ct)
    {
        member.UnifiedIntoId = null;
        member.UnifyOrder = 0;
        if (Library.LocalSeries.IsLocal(member.SourceId) && member.FolderName is { } folder)
        {
            // Una serie de la biblioteca recupera lo que está en su carpeta (no tiene capítulos de una fuente).
            member.Root = Library.LocalSeries.RootOf(member.SourceKey);
            var prefix = folder + "/";
            var mine = await db.LocalChapters.Where(c => c.SeriesId == baseId && c.Root == member.Root && c.RelativePath.StartsWith(prefix)).ToListAsync(ct);
            foreach (var row in mine)
            {
                row.SeriesId = member.Id;
                row.ChapterVersionId = null;
            }
            await db.SaveChangesAsync(ct);
            return;
        }
        member.Root = LibraryRoot.Downloads;
        var versions = member.Chapters.SelectMany(c => c.Versions).GroupBy(v => v.SourceChapterId).ToDictionary(g => g.Key, g => g.First().Id);
        var baseSource = await db.Series.Where(s => s.Id == baseId).Select(s => s.SourceId).FirstAsync(ct);
        var baseIds = baseSource == member.SourceId
            ? (await db.ChapterVersions.Where(v => v.Chapter!.SeriesId == baseId).Select(v => v.SourceChapterId).ToListAsync(ct)).ToHashSet()
            : [];
        var rows = await db.LocalChapters.Where(c => c.SeriesId == baseId && c.SourceId == member.SourceId && c.SourceChapterId != null).ToListAsync(ct);
        foreach (var row in rows.Where(r => versions.ContainsKey(r.SourceChapterId!) && !baseIds.Contains(r.SourceChapterId!)))
        {
            row.SeriesId = member.Id;
            row.ChapterVersionId = versions[row.SourceChapterId!];
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Antes de quitar la base de la biblioteca: sus series vuelven a ser independientes, cada una con sus capítulos.</summary>
    public static async Task ReleaseAllAsync(MangaDbContext db, int baseId, CancellationToken ct = default)
    {
        var members = await db.Series.Include(s => s.Chapters).ThenInclude(c => c.Versions).Where(s => s.UnifiedIntoId == baseId).ToListAsync(ct);
        foreach (var m in members) await ReleaseAsync(db, m, baseId, ct);
    }

    /// <summary>Sube (−1) o baja (+1) una serie en la prioridad de la unificación.</summary>
    public async Task MoveAsync(int memberId, int delta, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var member = await db.Series.FirstOrDefaultAsync(s => s.Id == memberId, ct);
        if (member?.UnifiedIntoId is not { } baseId) return;
        var list = await db.Series.Where(s => s.UnifiedIntoId == baseId).OrderBy(s => s.UnifyOrder).ThenBy(s => s.Id).ToListAsync(ct);
        var i = list.FindIndex(s => s.Id == memberId);
        var j = i + Math.Sign(delta);
        if (j < 0 || j >= list.Count) return;
        (list[i], list[j]) = (list[j], list[i]);
        for (var k = 0; k < list.Count; k++) list[k].UnifyOrder = k + 1;
        await db.SaveChangesAsync(ct);
    }

    public async Task SetAutoReadyAsync(int baseId, bool value, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        await db.Series.Where(s => s.Id == baseId).ExecuteUpdateAsync(s => s.SetProperty(x => x.AutoReady, value), ct);
    }

    /// <summary>Pone en cola los capítulos que faltan, cada uno de la serie con más prioridad que lo tiene.</summary>
    public async Task<UnifyDownloadResult> DownloadMissingAsync(int seriesId, CancellationToken ct = default)
    {
        var detail = await DetailAsync(seriesId, ct) ?? throw new InvalidOperationException("La serie ya no está en la biblioteca.");
        var plan = detail.Chapters.Where(c => c.State == UnifyChapterState.ToDownload && c.ProviderId is not null && c.VersionId is not null)
            .GroupBy(c => c.ProviderId!.Value).ToList();
        var added = 0;
        foreach (var g in plan)
        {
            var r = await queues.EnqueueAsync(g.Key, g.Select(c => c.VersionId!.Value).ToList(), ct: ct);
            added += r.Added;
        }
        return new UnifyDownloadResult(added, plan.Count);
    }

    /// <summary>Junta en la carpeta de Listas de la serie unificada lo que está descargado (un archivo por número).</summary>
    public async Task<ReadyEnqueueResult> BuildAsync(int seriesId, CancellationToken ct = default) => await ready.MoveToReadyAsync(await BaseOfAsync(seriesId, ct), ct);

    // ===================================================================== automático

    /// <summary>
    /// Escucha las colas que terminan: si la unificación tiene «pasar a Listas al terminar», junta lo nuevo (si no hay ya un
    /// movimiento en marcha y la carpeta de Listas está configurada).
    /// </summary>
    public void Attach() => engine.QueueFinished += f =>
    {
        if (f.Kind != QueueKind.Download || f.SeriesId is not { } sid) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var baseId = await BaseOfAsync(sid);
                await using var db = await contextFactory.CreateDbContextAsync();
                var auto = await db.Series.Where(s => s.Id == baseId).Select(s => s.AutoReady).FirstOrDefaultAsync();
                if (!auto || ready.Problem() is not null) return;
                if (await db.Queues.AnyAsync(q => q.SeriesId == baseId && q.Lane == QueueLane.Disk && Active.Contains(q.State))) return;
                // Si todavía se descarga algo de la unificación, se espera a la última cola.
                if (await db.Queues.AnyAsync(q => q.SeriesId != null && q.Lane == QueueLane.Download && Active.Contains(q.State)
                        && (q.SeriesId == baseId || db.Series.Any(s => s.Id == q.SeriesId && s.UnifiedIntoId == baseId)))) return;
                var r = await ready.MoveToReadyAsync(baseId);
                if (r.Chapters > 0) logger.LogInformation("Unificación {Base}: {N} capítulos pasan solos a Listas", baseId, r.Chapters);
            }
            catch (Exception e) when (e is InvalidOperationException or DbUpdateException)
            {
                logger.LogInformation("Unificación: no se pudo pasar a Listas al terminar ({Message})", e.Message);
            }
        });
    };
}
