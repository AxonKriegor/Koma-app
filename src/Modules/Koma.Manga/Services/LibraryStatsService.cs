using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Koma.Core;
using Koma.Manga.Domain;
using Koma.Manga.Persistence;

namespace Koma.Manga.Services;

/// <summary>Una barra de las estadísticas: etiqueta, valor y datos extra para la ayuda.</summary>
public sealed record StatBar(string Key, string Label, long Value, int Series = 0, int Chapters = 0, string? Color = null);

/// <summary>Estadísticas de la biblioteca, agregadas en SQLite (una fila por grupo, no los ~100.000 capítulos).</summary>
public sealed record LibraryStats(
    int Series, int ChaptersOnDisk, long Bytes, int Rated, double? AverageRating, int WithAniList,
    IReadOnlyList<StatBar> BySource, IReadOnlyList<StatBar> ByType, IReadOnlyList<StatBar> Largest,
    IReadOnlyList<StatBar> ByMonth, bool MonthsFromHistory, IReadOnlyList<StatBar> ByReadStatus, IReadOnlyList<StatBar> ByTag,
    TimeSpan Elapsed);

/// <summary>Cifras de la pantalla Estadísticas: espacio por fuente y tipo, las series más grandes, descargas por mes y estados.</summary>
public sealed class LibraryStatsService(IDbContextFactory<MangaDbContext> contextFactory, IClock clock)
{
    // Los enumerados se guardan como texto (Manga, Completed…); las fechas, como «2026-09-23 15:39:20».
    private const string BySourceAndTypeSql = """
        SELECT s."SourceId" AS "SourceId", s."Type" AS "Type", COUNT(DISTINCT s."Id") AS "Series", COUNT(*) AS "Chapters", COALESCE(SUM(l."Bytes"), 0) AS "Bytes"
        FROM "LocalChapters" AS l
        JOIN "Series" AS s ON s."Id" = l."SeriesId"
        GROUP BY s."SourceId", s."Type"
        """;

    private const string LargestSql = """
        SELECT l."SeriesId" AS "SeriesId", COUNT(*) AS "Chapters", COALESCE(SUM(l."Bytes"), 0) AS "Bytes"
        FROM "LocalChapters" AS l
        WHERE l."SeriesId" IS NOT NULL
        GROUP BY l."SeriesId"
        ORDER BY "Bytes" DESC
        LIMIT 10
        """;

    private const string HistoryMonthsSql = """
        SELECT substr(COALESCE(h."CompletedAt", h."StartedAt"), 1, 7) AS "Month", COUNT(*) AS "Count"
        FROM "DownloadHistory" AS h
        WHERE h."Status" = 'Completed' AND h."StartedAt" >= {0}
        GROUP BY substr(COALESCE(h."CompletedAt", h."StartedAt"), 1, 7)
        """;

    private const string FileMonthsSql = """
        SELECT substr(l."ModifiedAt", 1, 7) AS "Month", COUNT(*) AS "Count"
        FROM "LocalChapters" AS l
        WHERE l."ModifiedAt" >= {0}
        GROUP BY substr(l."ModifiedAt", 1, 7)
        """;

    public sealed class SourceTypeRow
    {
        public string SourceId { get; set; } = "";
        public string? Type { get; set; }
        public int Series { get; set; }
        public int Chapters { get; set; }
        public long Bytes { get; set; }
    }

    public sealed class SeriesSizeRow
    {
        public int SeriesId { get; set; }
        public int Chapters { get; set; }
        public long Bytes { get; set; }
    }

    public sealed class MonthRow
    {
        public string? Month { get; set; }
        public int Count { get; set; }
    }

    /// <param name="sourceName">Nombre de cada fuente para mostrar (la interfaz pasa el del catálogo).</param>
    public async Task<LibraryStats> ComputeAsync(Func<string, string>? sourceName = null, CancellationToken ct = default)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        sourceName ??= id => id;
        await using var db = await contextFactory.CreateDbContextAsync(ct);

        var series = await db.Series.AsNoTracking().Where(s => s.UnifiedIntoId == null)
            .Select(s => new { s.Id, s.Title, s.ReadStatus, s.Rating, s.AniListId }).ToListAsync(ct);
        var titles = await db.Series.AsNoTracking().Select(s => new { s.Id, s.Title }).ToDictionaryAsync(s => s.Id, s => s.Title, ct);

        var rows = await db.Database.SqlQueryRaw<SourceTypeRow>(BySourceAndTypeSql).ToListAsync(ct);
        var bySource = rows.GroupBy(r => r.SourceId)
            .Select(g => new StatBar(g.Key, sourceName(g.Key), g.Sum(r => r.Bytes), g.Sum(r => r.Series), g.Sum(r => r.Chapters)))
            .OrderByDescending(b => b.Value).ToList();
        var byType = rows.GroupBy(r => Enum.TryParse<MangaType>(r.Type, out var t) ? t : MangaType.Unknown)
            .Select(g => new StatBar(g.Key.ToString(), TypeLabel(g.Key), g.Sum(r => r.Bytes), g.Sum(r => r.Series), g.Sum(r => r.Chapters)))
            .OrderByDescending(b => b.Value).ToList();

        var largest = (await db.Database.SqlQueryRaw<SeriesSizeRow>(LargestSql).ToListAsync(ct))
            .Select(r => new StatBar(r.SeriesId.ToString(CultureInfo.InvariantCulture), titles.GetValueOrDefault(r.SeriesId, "Serie " + r.SeriesId), r.Bytes, 1, r.Chapters))
            .ToList();

        // Últimos 12 meses (el actual incluido). Del historial de descargas; si está vacío (biblioteca importada sin
        // historial), de la fecha de los archivos.
        var now = clock.UtcNow;
        var first = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(-11);
        var since = first.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var months = await db.Database.SqlQueryRaw<MonthRow>(HistoryMonthsSql, since).ToListAsync(ct);
        var fromHistory = months.Sum(m => m.Count) > 0;
        if (!fromHistory) months = await db.Database.SqlQueryRaw<MonthRow>(FileMonthsSql, since).ToListAsync(ct);
        var counts = months.Where(m => m.Month is not null).ToDictionary(m => m.Month!, m => m.Count);
        var spanish = CultureInfo.GetCultureInfo("es-ES");
        var byMonth = Enumerable.Range(0, 12).Select(i => first.AddMonths(i)).Select(d =>
        {
            var key = d.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            var label = d.ToString("MMM yy", spanish).Replace(".", "", StringComparison.Ordinal);
            return new StatBar(key, char.ToUpper(label[0], spanish) + label[1..], counts.GetValueOrDefault(key));
        }).ToList();

        var byStatus = series.GroupBy(s => s.ReadStatus)
            .Select(g => new StatBar(g.Key.ToString(), PersonalDataService.Label(g.Key) ?? "Sin estado", g.Count(), g.Count()))
            .OrderBy(b => Enum.TryParse<ReadStatus>(b.Key, out var k) ? StatusOrder(k) : 99).ToList();

        var tagCounts = await db.SeriesTags.GroupBy(t => t.TagId).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
        var byTag = (await db.Tags.AsNoTracking().ToListAsync(ct)).OrderBy(t => t.Order).ThenBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(t => new StatBar(t.Id.ToString(CultureInfo.InvariantCulture), t.Name, tagCounts.GetValueOrDefault(t.Id), tagCounts.GetValueOrDefault(t.Id), Color: t.Color))
            .ToList();

        var rated = series.Where(s => s.Rating is > 0).ToList();
        return new LibraryStats(series.Count, rows.Sum(r => r.Chapters), rows.Sum(r => r.Bytes), rated.Count,
            rated.Count == 0 ? null : rated.Average(s => s.Rating!.Value), series.Count(s => s.AniListId is not null),
            bySource, byType, largest, byMonth, fromHistory, byStatus, byTag, watch.Elapsed);
    }

    private static int StatusOrder(ReadStatus s) => s switch
    {
        ReadStatus.Reading => 0, ReadStatus.Planned => 1, ReadStatus.OnHold => 2, ReadStatus.Completed => 3, ReadStatus.Dropped => 4, _ => 5,
    };

    public static string TypeLabel(MangaType t) => t switch
    {
        MangaType.Manga => "Manga", MangaType.Manhwa => "Manhwa", MangaType.Manhua => "Manhua", MangaType.Novel => "Novela", MangaType.OneShot => "One shot",
        MangaType.Doujinshi => "Doujinshi", MangaType.Other => "Otro", _ => "Sin tipo",
    };
}
