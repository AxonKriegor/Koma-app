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
using Koma.Manga.Engine;
using Koma.Manga.Library;
using Koma.Manga.Persistence;
using Koma.Manga.Sources;

namespace Koma.Manga.Services;

/// <summary>Una serie tal como la muestra Salud de la biblioteca.</summary>
/// <param name="Chapters">Capítulos de la ficha.</param>
/// <param name="OnDisk">Archivos de capítulo en disco (las dos carpetas).</param>
public sealed record HealthSeries(int Id, string Title, string SourceId, LibraryRoot Root, int Chapters, int OnDisk, long Bytes, string? CoverUrl,
    string? FolderName, bool IsAdult);

/// <summary>Serie con capítulos en disco a medias (números con archivo, pero ninguno completo).</summary>
public sealed record HealthIncomplete(HealthSeries Series, int Incomplete);

/// <summary>Dos fichas que parecen la misma obra.</summary>
/// <param name="Keep">La que se propone como base (más capítulos en disco).</param>
/// <param name="Other">La otra.</param>
/// <param name="Reason">Por qué se emparejan («Mismo título», «Título alternativo»…).</param>
/// <param name="SharedOnDisk">Números que las dos tienen en disco (capítulos repetidos entre ellas).</param>
public sealed record HealthDuplicate(HealthSeries Keep, HealthSeries Other, string Reason, string MatchedTitle, int SharedOnDisk);

/// <summary>Un archivo de un capítulo repetido.</summary>
/// <param name="Keep">El que se propone conservar (completo, en Listas, del scan preferido y más reciente).</param>
public sealed record HealthCopy(int LocalChapterId, string RelativePath, LibraryRoot Root, LocalChapterState State, long Bytes, DateTime ModifiedAt,
    string? Group, int Pages, bool Keep);

/// <summary>Un número de capítulo de una serie con varios archivos en disco.</summary>
public sealed record HealthRepeated(int SeriesId, string SeriesTitle, string Number, double SortKey, IReadOnlyList<HealthCopy> Copies)
{
    /// <summary>Lo que se libera mandando a la papelera las copias que no se conservan.</summary>
    public long SpareBytes => Copies.Where(c => !c.Keep).Sum(c => c.Bytes);
}

/// <summary>Serie con un detalle (portada que falta, ficha antigua, capítulos raros…).</summary>
public sealed record HealthSeriesNote(HealthSeries Series, string Detail, DateTime? At = null, int Count = 0);

/// <summary>Resultado del análisis: cada lista es una sección de la pantalla.</summary>
public sealed record LibraryHealthReport(
    IReadOnlyList<HealthIncomplete> Incomplete,
    IReadOnlyList<HealthDuplicate> Duplicates,
    IReadOnlyList<HealthRepeated> Repeated,
    IReadOnlyList<HealthSeriesNote> NoCover,
    IReadOnlyList<HealthSeriesNote> ReadyCandidates,
    IReadOnlyList<HealthSeriesNote> Stale,
    IReadOnlyList<HealthSeriesNote> Odd,
    TimeSpan Elapsed)
{
    /// <summary>
    /// Problemas para el contador del menú: series con incompletos, duplicadas, con capítulos repetidos y sin portada. Las
    /// que se pueden pasar a Listas y las fichas antiguas son sugerencias, no problemas.
    /// </summary>
    public int Problems => Incomplete.Count + Duplicates.Count + Repeated.Select(r => r.SeriesId).Distinct().Count() + NoCover.Count;
}

/// <summary>Resultado de releer fichas en la fuente.</summary>
public sealed record HealthRefreshResult(int Refreshed, int NewChapters, int Covers, IReadOnlyList<string> Problems);

/// <summary>
/// Salud de la biblioteca: busca lo que conviene arreglar (capítulos incompletos, series duplicadas, capítulos repetidos en
/// disco, series sin portada, series finalizadas y completas que siguen en Mis series, fichas sin revisar y capítulos
/// raros) y ofrece las acciones en lote. Las cifras se agregan en SQLite: no se cargan los ~100.000 capítulos.
/// Nada se borra para siempre: los repetidos van a la papelera de reciclaje (<see cref="ChapterEditService"/>) y quitar una
/// serie de la biblioteca no toca sus archivos.
/// </summary>
public sealed class LibraryHealthService(IDbContextFactory<MangaDbContext> contextFactory, LibraryQueries queries, QueueService queues, ReadyService ready,
    UnificationService unification, ChapterEditService chapters, SeriesService seriesService, SourceRegistry sources, CoverService covers,
    DownloadSettingsService settings, DownloadEngine engine, IClock clock, ILogger<LibraryHealthService> logger)
{
    /// <summary>Días sin leer la ficha en la fuente a partir de los que se considera desactualizada.</summary>
    public const int StaleDays = 30;

    private static readonly string[] CoverNames = ["cover.jpg", "cover.webp", "cover.png", "cover.jpeg"];

    /// <summary>Terminó un análisis (para el contador del menú).</summary>
    public event Action<LibraryHealthReport>? Analyzed;

    /// <summary>El último análisis, o null si todavía no se ha hecho ninguno.</summary>
    public LibraryHealthReport? Last { get; private set; }

    // Los enumerados se guardan como texto (Complete, Downloads).
    private const string LocalBySeriesSql = """
        SELECT l."SeriesId" AS "SeriesId", COUNT(*) AS "Files", COALESCE(SUM(l."Bytes"), 0) AS "Bytes"
        FROM "LocalChapters" AS l
        WHERE l."SeriesId" IS NOT NULL
        GROUP BY l."SeriesId"
        """;

    private const string RepeatedSql = """
        SELECT l."Id" AS "Id", l."SeriesId" AS "SeriesId", l."ChapterNumber" AS "Number", l."RelativePath" AS "RelativePath", l."Root" AS "Root",
               l."State" AS "State", l."Bytes" AS "Bytes", l."ModifiedAt" AS "ModifiedAt", l."ValidPages" AS "Pages", v."GroupName" AS "GroupName"
        FROM "LocalChapters" AS l
        JOIN (SELECT "SeriesId", "ChapterNumber" FROM "LocalChapters"
              WHERE "SeriesId" IS NOT NULL AND "ChapterNumber" IS NOT NULL
              GROUP BY "SeriesId", "ChapterNumber" HAVING COUNT(*) > 1) AS d
          ON d."SeriesId" = l."SeriesId" AND d."ChapterNumber" = l."ChapterNumber"
        LEFT JOIN "ChapterVersions" AS v ON v."Id" = l."ChapterVersionId"
        """;

    private const string OddSql = """
        SELECT l."SeriesId" AS "SeriesId",
               SUM(CASE WHEN l."ValidPages" = 0 THEN 1 ELSE 0 END) AS "Empty",
               SUM(CASE WHEN l."ExcludedPages" IS NOT NULL AND l."ExcludedPages" <> '' THEN 1 ELSE 0 END) AS "Excluded"
        FROM "LocalChapters" AS l
        WHERE l."SeriesId" IS NOT NULL AND (l."ValidPages" = 0 OR (l."ExcludedPages" IS NOT NULL AND l."ExcludedPages" <> ''))
        GROUP BY l."SeriesId"
        """;

    private sealed class LocalRow
    {
        public int SeriesId { get; set; }
        public int Files { get; set; }
        public long Bytes { get; set; }
    }

    private sealed class RepeatedRow
    {
        public int Id { get; set; }
        public int SeriesId { get; set; }
        public string Number { get; set; } = "";
        public string RelativePath { get; set; } = "";
        public string Root { get; set; } = "";
        public string State { get; set; } = "";
        public long Bytes { get; set; }
        public DateTime ModifiedAt { get; set; }
        public int Pages { get; set; }
        public string? GroupName { get; set; }
    }

    private sealed class OddRow
    {
        public int SeriesId { get; set; }
        public int Empty { get; set; }
        public int Excluded { get; set; }
    }

    private sealed record SeriesRow(int Id, string Title, string TitleNormalized, string? AltTitles, string SourceId, LibraryRoot Root, int? UnifiedIntoId,
        string? CoverUrl, string? CustomCover, string? CoverFile, string? FolderName, bool IsAdult, DateTime? CheckedAt, string? PreferredGroup);

    // ===================================================================== análisis

    /// <summary>Analiza la biblioteca entera (solo lectura). Con la base real (1.800 series, 108.000 capítulos) tarda poco.</summary>
    public async Task<LibraryHealthReport> AnalyzeAsync(CancellationToken ct = default)
    {
        var watch = Stopwatch.StartNew();
        List<SeriesRow> all;
        Dictionary<int, int> fichas;
        Dictionary<int, LocalRow> local;
        List<RepeatedRow> repeatedRows;
        List<OddRow> odd;
        await using (var db = await contextFactory.CreateDbContextAsync(ct))
        {
            all = await db.Series.AsNoTracking()
                .Select(s => new SeriesRow(s.Id, s.Title, s.TitleNormalized, s.AltTitles, s.SourceId, s.Root, s.UnifiedIntoId, s.CoverUrl, s.CustomCover,
                    s.CoverFile, s.FolderName, s.IsAdult, s.CheckedAt, s.PreferredGroup))
                .ToListAsync(ct);
            fichas = await db.Chapters.GroupBy(c => c.SeriesId).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
            local = (await db.Database.SqlQueryRaw<LocalRow>(LocalBySeriesSql).ToListAsync(ct)).ToDictionary(x => x.SeriesId);
            repeatedRows = await db.Database.SqlQueryRaw<RepeatedRow>(RepeatedSql).ToListAsync(ct);
            odd = await db.Database.SqlQueryRaw<OddRow>(OddSql).ToListAsync(ct);
        }
        var sqlMs = watch.ElapsedMilliseconds;
        // Mismas tarjetas que Mis series: los incompletos y las listas para Listas cuadran con lo que se ve allí.
        var cards = await queries.SeriesCardsAsync(LibraryRoot.Downloads, ct);
        var cardsMs = watch.ElapsedMilliseconds - sqlMs;

        var byId = all.ToDictionary(s => s.Id);
        HealthSeries Info(SeriesRow s) => new(s.Id, s.Title, s.SourceId, s.Root, fichas.GetValueOrDefault(s.Id), local.GetValueOrDefault(s.Id)?.Files ?? 0,
            local.GetValueOrDefault(s.Id)?.Bytes ?? 0, s.CustomCover ?? s.CoverUrl, s.FolderName, s.IsAdult);
        var visible = all.Where(s => s.UnifiedIntoId is null).ToList(); // las que alimentan a otra no salen solas

        // 1. Capítulos incompletos.
        var incomplete = cards.Where(c => c.Incomplete > 0 && byId.ContainsKey(c.Id))
            .Select(c => new HealthIncomplete(Info(byId[c.Id]), c.Incomplete))
            .OrderByDescending(x => x.Incomplete).ThenBy(x => x.Series.Title, StringComparer.CurrentCultureIgnoreCase).ToList();

        // 2. Series duplicadas.
        var duplicates = await DuplicatesAsync(visible, Info, ct);

        // 3. Capítulos repetidos en disco.
        var preferredDefault = settings.Current.PreferredGroup;
        var repeated = repeatedRows.GroupBy(r => (r.SeriesId, r.Number))
            .Select(g =>
            {
                var s = byId.GetValueOrDefault(g.Key.SeriesId);
                var copies = Choose(g.Select(r => new HealthCopy(r.Id, r.RelativePath, Enum.Parse<LibraryRoot>(r.Root), Enum.Parse<LocalChapterState>(r.State),
                    r.Bytes, DateTime.SpecifyKind(r.ModifiedAt, DateTimeKind.Utc), r.GroupName, r.Pages, false)).ToList(), s?.PreferredGroup ?? preferredDefault,
                    s?.FolderName);
                return new HealthRepeated(g.Key.SeriesId, s?.Title ?? "", g.Key.Number, ChapterNumber.TryParse(g.Key.Number, out var n) ? n.SortKey : double.MaxValue, copies);
            })
            .OrderBy(r => r.SeriesTitle, StringComparer.CurrentCultureIgnoreCase).ThenBy(r => r.SortKey).ToList();

        // 4. Series sin portada (ni personalizada, ni en caché, ni en su carpeta).
        var coversStart = watch.ElapsedMilliseconds;
        var noCover = await Task.Run(() => visible.Where(s => !HasCover(s)).Select(s => new HealthSeriesNote(Info(s),
            s.CoverUrl is null ? "La ficha no tiene portada" : "La portada no está descargada")).ToList(), ct);
        var coversMs = watch.ElapsedMilliseconds - coversStart;

        // 5. Finalizadas y completas en Mis series: se pueden pasar a Listas (mismo criterio que el aviso de Mis series).
        var readyList = cards.Where(c => c.Root == LibraryRoot.Downloads && c.Status == PublicationStatus.Finished && c.Downloaded > 0 && c.Pending == 0
                && c.Incomplete == 0 && c.QueueId is null && !c.Moving && byId.ContainsKey(c.Id))
            .Select(c => new HealthSeriesNote(Info(byId[c.Id]), $"{c.Downloaded} de {c.Chapters} capítulos", Count: c.Downloaded))
            .OrderBy(x => x.Series.Title, StringComparer.CurrentCultureIgnoreCase).ToList();

        // 6. Fichas sin leer en la fuente desde hace más de 30 días (o nunca).
        var limit = clock.UtcNow.AddDays(-StaleDays);
        var stale = visible.Where(s => s.CheckedAt is null || s.CheckedAt < limit)
            .Select(s => new HealthSeriesNote(Info(s), s.CheckedAt is null ? "Nunca se ha revisado" : "Revisada hace " + Days(clock.UtcNow - s.CheckedAt.Value), s.CheckedAt))
            .OrderBy(x => x.At ?? DateTime.MinValue).ToList();

        // 7. Capítulos vacíos (ninguna página válida) o con páginas quitadas.
        var oddList = odd.Where(o => byId.ContainsKey(o.SeriesId))
            .Select(o => new HealthSeriesNote(Info(byId[o.SeriesId]), OddText(o.Empty, o.Excluded), Count: o.Empty + o.Excluded))
            .OrderByDescending(x => x.Count).ThenBy(x => x.Series.Title, StringComparer.CurrentCultureIgnoreCase).ToList();

        logger.LogInformation("Salud de la biblioteca: analizada en {Ms} ms (consultas {Sql} ms, tarjetas {Cards} ms, portadas {Covers} ms)",
            watch.ElapsedMilliseconds, sqlMs, cardsMs, coversMs);
        var report = new LibraryHealthReport(incomplete, duplicates, repeated, noCover, readyList, stale, oddList, watch.Elapsed);
        Last = report;
        Analyzed?.Invoke(report);
        return report;
    }

    private static string Days(TimeSpan span) => (int)span.TotalDays == 1 ? "1 día" : $"{(int)span.TotalDays} días";

    private static string OddText(int empty, int excluded)
    {
        var parts = new List<string>();
        if (empty > 0) parts.Add(empty == 1 ? "1 capítulo vacío" : $"{empty} capítulos vacíos");
        if (excluded > 0) parts.Add(excluded == 1 ? "1 con páginas quitadas" : $"{excluded} con páginas quitadas");
        return string.Join(" · ", parts);
    }

    /// <summary>
    /// Marca la copia que se conserva: la completa, la que está en Listas, la que está en la carpeta de la serie (en una
    /// unificación, la de la base), la del scan preferido, la que tiene más páginas y, a igualdad, la más reciente. Las demás
    /// se proponen para la papelera.
    /// </summary>
    public static IReadOnlyList<HealthCopy> Choose(IReadOnlyList<HealthCopy> copies, string? preferredGroup, string? seriesFolder = null)
    {
        bool Preferred(HealthCopy c) => preferredGroup is { Length: > 0 } g && c.Group?.Contains(g.Trim(), StringComparison.CurrentCultureIgnoreCase) == true;
        bool Own(HealthCopy c) => seriesFolder is { Length: > 0 } f && c.RelativePath.StartsWith(f + "/", StringComparison.OrdinalIgnoreCase);
        var keep = copies.OrderByDescending(c => c.State == LocalChapterState.Complete).ThenByDescending(c => c.Root == LibraryRoot.Ready).ThenByDescending(Own)
            .ThenByDescending(Preferred).ThenByDescending(c => c.Pages).ThenByDescending(c => c.ModifiedAt).ThenBy(c => c.LocalChapterId).First();
        return copies.Select(c => c with { Keep = c.LocalChapterId == keep.LocalChapterId })
            .OrderByDescending(c => c.Keep).ThenBy(c => c.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Fichas con el mismo título normalizado, o con un título alternativo igual al título (o a otro alternativo) de otra.
    /// Las series de una misma unificación no cuentan. Cada pareja propone como base la que tiene más capítulos en disco.
    /// </summary>
    private async Task<List<HealthDuplicate>> DuplicatesAsync(List<SeriesRow> visible, Func<SeriesRow, HealthSeries> info, CancellationToken ct)
    {
        var byTitle = new Dictionary<string, List<(SeriesRow Series, bool Alt)>>(StringComparer.Ordinal);
        foreach (var s in visible)
        {
            var main = s.TitleNormalized.Length > 0 ? s.TitleNormalized : TitleNormalizer.Normalize(s.Title);
            Add(main, s, false);
            foreach (var alt in (s.AltTitles ?? "").Split('\n').Select(TitleNormalizer.Normalize).Where(t => t.Length > 0 && t != main).Distinct())
                Add(alt, s, true);
        }
        void Add(string key, SeriesRow s, bool alt)
        {
            if (key.Length == 0) return;
            if (!byTitle.TryGetValue(key, out var list)) byTitle[key] = list = [];
            if (!list.Any(x => x.Series.Id == s.Id)) list.Add((s, alt));
        }

        var seen = new HashSet<(int, int)>();
        var pairs = new List<(SeriesRow A, SeriesRow B, string Reason, string Title)>();
        foreach (var (title, list) in byTitle.Where(kv => kv.Value.Count > 1).OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            // Dentro del grupo: la que tiene más en disco, contra cada una de las demás.
            var ordered = list.OrderByDescending(x => info(x.Series).OnDisk).ThenBy(x => x.Series.Id).ToList();
            var first = ordered[0];
            foreach (var other in ordered.Skip(1))
            {
                var key = (Math.Min(first.Series.Id, other.Series.Id), Math.Max(first.Series.Id, other.Series.Id));
                if (!seen.Add(key)) continue;
                var reason = first.Alt || other.Alt ? "Título alternativo" : first.Series.SourceId == other.Series.SourceId ? "Mismo título en la misma fuente" : "Mismo título en otra fuente";
                pairs.Add((first.Series, other.Series, reason, title));
            }
        }
        if (pairs.Count == 0) return [];

        // Números que las dos tienen en disco: solo las series emparejadas (pocas).
        var ids = pairs.SelectMany(p => new[] { p.A.Id, p.B.Id }).Distinct().ToList();
        Dictionary<int, HashSet<string>> numbers;
        await using (var db = await contextFactory.CreateDbContextAsync(ct))
        {
            numbers = (await db.LocalChapters.AsNoTracking().Where(l => l.SeriesId != null && ids.Contains(l.SeriesId.Value) && l.ChapterNumber != null)
                    .Select(l => new { SeriesId = l.SeriesId!.Value, l.ChapterNumber }).ToListAsync(ct))
                .GroupBy(x => x.SeriesId).ToDictionary(g => g.Key, g => g.Select(x => x.ChapterNumber!).ToHashSet(StringComparer.Ordinal));
        }
        return pairs.Select(p =>
            {
                var shared = numbers.TryGetValue(p.A.Id, out var a) && numbers.TryGetValue(p.B.Id, out var b) ? a.Count(b.Contains) : 0;
                return new HealthDuplicate(info(p.A), info(p.B), p.Reason, p.Title, shared);
            })
            .OrderByDescending(d => d.SharedOnDisk).ThenBy(d => d.Keep.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>Portada personalizada, en la caché de portadas o en la carpeta de la serie (como la busca la interfaz).</summary>
    private bool HasCover(SeriesRow s)
    {
        if (BookcaseService.CustomFile(s.CustomCover) is { } custom && File.Exists(custom)) return true;
        if (s.CoverUrl is { Length: > 0 } url && File.Exists(covers.CachedFile(url))) return true;
        if (string.IsNullOrEmpty(s.FolderName)) return false;
        var names = s.CoverFile is { Length: > 0 } cf ? CoverNames.Prepend(Path.GetFileName(cf)).Distinct(StringComparer.OrdinalIgnoreCase) : CoverNames;
        foreach (var root in settings.Library.PhysicalRoots(LibraryRoot.Downloads).Concat(settings.Library.PhysicalRoots(LibraryRoot.Ready)))
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            var dir = Path.Combine(root, s.FolderName);
            if (!Directory.Exists(dir)) continue;
            if (names.Any(n => File.Exists(Path.Combine(dir, n)))) return true;
        }
        return false;
    }

    // ===================================================================== acciones

    /// <summary>
    /// Vuelve a poner en cola los capítulos incompletos de estas series: la misma versión que está en disco, así la descarga
    /// solo completa lo que falta (como «Completar» en la página de la serie). En una unificación, cada capítulo se pide a
    /// la serie que lo descargó.
    /// </summary>
    public async Task<(int Added, int Series)> RetryIncompleteAsync(IReadOnlyCollection<int> seriesIds, CancellationToken ct = default)
    {
        List<(int Owner, int Version)> plan;
        await using (var db = await contextFactory.CreateDbContextAsync(ct))
        {
            var rows = await db.LocalChapters.AsNoTracking()
                .Where(l => l.SeriesId != null && seriesIds.Contains(l.SeriesId.Value) && l.ChapterVersionId != null)
                .Select(l => new { l.State, Version = l.ChapterVersionId!.Value, l.ChapterVersion!.ChapterId, Owner = l.ChapterVersion.Chapter!.SeriesId })
                .ToListAsync(ct);
            var complete = rows.Where(r => r.State == LocalChapterState.Complete).Select(r => r.ChapterId).ToHashSet();
            plan = rows.Where(r => r.State != LocalChapterState.Complete && !complete.Contains(r.ChapterId))
                .GroupBy(r => r.ChapterId).Select(g => (g.First().Owner, g.First().Version)).ToList();
        }
        var added = 0;
        var series = 0;
        foreach (var g in plan.GroupBy(p => p.Owner))
        {
            var r = await queues.EnqueueAsync(g.Key, g.Select(p => p.Version).ToList(), ct: ct);
            added += r.Added;
            if (r.Added > 0) series++;
        }
        return (added, series);
    }

    /// <summary>Une dos fichas duplicadas: la que tiene más capítulos en disco queda como base. Devuelve el id de la base.</summary>
    public async Task<int> UnifyAsync(int a, int b, CancellationToken ct = default)
    {
        Dictionary<int, int> onDisk;
        await using (var db = await contextFactory.CreateDbContextAsync(ct))
        {
            onDisk = await db.LocalChapters.Where(l => l.SeriesId == a || l.SeriesId == b).GroupBy(l => l.SeriesId!.Value)
                .Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
        }
        var (baseId, member) = onDisk.GetValueOrDefault(b) > onDisk.GetValueOrDefault(a) ? (b, a) : (a, b);
        await unification.AddAsync(baseId, member, ct);
        return baseId;
    }

    /// <summary>Quita la serie de la biblioteca (y su cola). Sus archivos se quedan en el disco.</summary>
    public Task RemoveSeriesAsync(int seriesId, CancellationToken ct = default) => queries.RemoveSeriesAsync(seriesId, engine, ct);

    /// <summary>
    /// Manda a la papelera de reciclaje estas copias de capítulos repetidos. Por seguridad, nunca la última copia de un
    /// número: si se eligieran todas, la que se conservaría por defecto se queda. Solo en discos locales (como en
    /// <see cref="ChapterEditService.RecycleAsync"/>, que se salta lo que está en uso o en una unidad sin papelera).
    /// </summary>
    public async Task<RecycleResult> RecycleCopiesAsync(IReadOnlyCollection<int> localChapterIds, CancellationToken ct = default)
    {
        var wanted = localChapterIds.ToHashSet();
        List<RepeatedRow> rows;
        Dictionary<int, (string? PreferredGroup, string? FolderName)> owners;
        await using (var db = await contextFactory.CreateDbContextAsync(ct))
        {
            var keys = await db.LocalChapters.AsNoTracking().Where(l => wanted.Contains(l.Id) && l.SeriesId != null && l.ChapterNumber != null)
                .Select(l => new { SeriesId = l.SeriesId!.Value, l.ChapterNumber }).Distinct().ToListAsync(ct);
            var seriesIds = keys.Select(k => k.SeriesId).Distinct().ToList();
            var numbers = keys.Select(k => k.ChapterNumber!).Distinct().ToList();
            rows = (await db.LocalChapters.AsNoTracking()
                    .Where(l => l.SeriesId != null && seriesIds.Contains(l.SeriesId.Value) && l.ChapterNumber != null && numbers.Contains(l.ChapterNumber))
                    .Select(l => new { l.Id, SeriesId = l.SeriesId!.Value, l.ChapterNumber, l.RelativePath, l.Root, l.State, l.Bytes, l.ModifiedAt, l.ValidPages,
                        Group = l.ChapterVersion != null ? l.ChapterVersion.GroupName : null })
                    .ToListAsync(ct))
                .Where(l => keys.Any(k => k.SeriesId == l.SeriesId && k.ChapterNumber == l.ChapterNumber))
                .Select(l => new RepeatedRow { Id = l.Id, SeriesId = l.SeriesId, Number = l.ChapterNumber!, RelativePath = l.RelativePath, Root = l.Root.ToString(),
                    State = l.State.ToString(), Bytes = l.Bytes, ModifiedAt = l.ModifiedAt, Pages = l.ValidPages, GroupName = l.Group })
                .ToList();
            var ownerIds = rows.Select(r => r.SeriesId).Distinct().ToList();
            owners = await db.Series.AsNoTracking().Where(s => ownerIds.Contains(s.Id))
                .ToDictionaryAsync(s => s.Id, s => (s.PreferredGroup, s.FolderName), ct);
        }
        var problems = new List<string>();
        var safe = new List<int>();
        foreach (var g in rows.GroupBy(r => (r.SeriesId, r.Number)))
        {
            var mine = g.Where(r => wanted.Contains(r.Id)).Select(r => r.Id).ToList();
            if (mine.Count >= g.Count())
            {
                // Se pedían todas las copias (o la única que queda): se conserva la que se propone por defecto.
                var owner = owners.GetValueOrDefault(g.Key.SeriesId);
                var copies = Choose(g.Select(r => new HealthCopy(r.Id, r.RelativePath, Enum.Parse<LibraryRoot>(r.Root), Enum.Parse<LocalChapterState>(r.State), r.Bytes,
                    r.ModifiedAt, r.GroupName, r.Pages, false)).ToList(), owner.PreferredGroup ?? settings.Current.PreferredGroup, owner.FolderName);
                var keep = copies.First(c => c.Keep).LocalChapterId;
                mine.Remove(keep);
                problems.Add($"Capítulo {g.Key.Number}: no se manda a la papelera la única copia que quedaría; se conserva «{Path.GetFileName(copies.First(c => c.Keep).RelativePath)}».");
            }
            safe.AddRange(mine);
        }
        // Lo que ya no está en el índice (o no tiene número de capítulo) no se toca desde aquí.
        var skipped = wanted.Count - rows.Count(r => wanted.Contains(r.Id));
        if (skipped > 0) problems.Add(skipped == 1 ? "1 archivo ya no está en el índice o no tiene número: no se ha tocado." : $"{skipped} archivos ya no están en el índice o no tienen número: no se han tocado.");
        var result = safe.Count == 0 ? new RecycleResult(0, []) : await chapters.RecycleAsync(safe, ct);
        logger.LogInformation("Salud de la biblioteca: {N} capítulos repetidos a la papelera", result.Recycled);
        return new RecycleResult(result.Recycled, [.. problems, .. result.Problems]);
    }

    /// <summary>Pasa a Listas las series (colas del carril de disco). Devuelve cuántas se pusieron en cola y los problemas.</summary>
    public async Task<(int Queued, IReadOnlyList<string> Problems)> MoveToReadyAsync(IReadOnlyCollection<int> seriesIds, CancellationToken ct = default)
    {
        if (ready.Problem() is { } problem) return (0, [problem]);
        var n = 0;
        var problems = new List<string>();
        foreach (var id in seriesIds)
        {
            try
            {
                await ready.MoveToReadyAsync(id, ct);
                n++;
            }
            catch (InvalidOperationException e)
            {
                problems.Add(e.Message);
                logger.LogWarning("No se pudo pasar la serie {Id} a Listas: {Message}", id, e.Message);
            }
        }
        return (n, problems);
    }

    /// <summary>
    /// Vuelve a leer la ficha de cada serie en su fuente, de una en una y con el ritmo de la fuente (prioridad baja: lo que
    /// pide el usuario va antes). Guarda los capítulos nuevos y, con <paramref name="withCovers"/>, descarga la portada.
    /// </summary>
    public async Task<HealthRefreshResult> RefreshAsync(IReadOnlyList<int> seriesIds, bool withCovers, IProgress<(int Done, int Total, string Title)>? progress = null,
        CancellationToken ct = default)
    {
        List<(int Id, string Title, string SourceId, string Url)> list;
        await using (var db = await contextFactory.CreateDbContextAsync(ct))
        {
            var rows = (await db.Series.AsNoTracking().Where(s => seriesIds.Contains(s.Id)).Select(s => new { s.Id, s.Title, s.SourceId, s.Url }).ToListAsync(ct))
                .ToDictionary(r => r.Id);
            // En el orden pedido (el de la lista de la pantalla).
            list = seriesIds.Distinct().Where(rows.ContainsKey).Select(id => (id, rows[id].Title, rows[id].SourceId, rows[id].Url)).ToList();
        }
        int refreshed = 0, newChapters = 0, coverCount = 0, done = 0;
        var problems = new List<string>();
        foreach (var (id, title, sourceId, url) in list)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report((done, list.Count, title));
            var source = sources.Find(sourceId);
            if (source is null)
            {
                problems.Add($"«{title}»: la fuente no está disponible.");
                done++;
                continue;
            }
            try
            {
                var manga = await source.GetSeriesAsync(url, NetPriority.Background, fresh: true, ct);
                var r = await seriesService.SaveFromSourceAsync(source.Descriptor.Id, manga, ct);
                refreshed++;
                newChapters += r.NewChapters;
                if (withCovers && manga.CoverUrl is { Length: > 0 } cover && await covers.GetAsync(sourceId, cover, url, ct) is not null) coverCount++;
            }
            catch (SourceException e)
            {
                problems.Add($"«{title}»: {e.Message}");
                // Un bloqueo de la fuente no se fuerza: se deja para otro momento.
                if (e.IsBlocked) break;
            }
            done++;
        }
        progress?.Report((done, list.Count, ""));
        return new HealthRefreshResult(refreshed, newChapters, coverCount, problems);
    }
}
