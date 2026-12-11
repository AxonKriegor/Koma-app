using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Koma.Manga.Domain;
using Koma.Core.Naming;
using Koma.Core.IO;
using Koma.Core.Imaging;
using Koma.Core.Text;
using Koma.Manga.Persistence;

namespace Koma.Manga.Services;

/// <summary>Una serie encontrada por la búsqueda global.</summary>
/// <param name="Matched">Título alternativo que coincidió (null si fue el principal).</param>
public sealed record SearchSeriesHit(int Id, string Title, string? Matched, string SourceId, LibraryRoot Root, string? CoverUrl, string? FolderName, bool IsAdult, double Score);

/// <summary>Un capítulo encontrado («título cap. N»): abre el lector si está en disco y, si no, la serie.</summary>
public sealed record SearchChapterHit(int SeriesId, string SeriesTitle, string Number, string? ChapterTitle, int? LocalChapterId, LibraryRoot Root, bool IsRead);

public sealed record SearchResults(string Query, IReadOnlyList<SearchSeriesHit> Series, IReadOnlyList<SearchChapterHit> Chapters)
{
    public static readonly SearchResults Empty = new("", [], []);
}

/// <summary>
/// Búsqueda global de la barra superior: Mis series y Listas por título y títulos alternativos (sin acentos ni
/// mayúsculas) y, si el texto termina en un número («berserk 120», «berserk cap. 120»), ese capítulo de las series que
/// encajan.
/// </summary>
public sealed partial class LibrarySearchService(IDbContextFactory<MangaDbContext> contextFactory)
{
    [GeneratedRegex(@"^(?<title>.+?)\s*(?:(?:cap[ií]tulo|cap|ch|chapter|episodio|ep)\.?\s*|#\s*|\s)(?<n>\d+(?:[.,]\d+)?)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ChapterQuery();

    /// <summary>«berserk cap. 120» → («berserk», 120); null si no termina en un número de capítulo.</summary>
    public static (string Title, ChapterNumber Number)? ParseChapterQuery(string text)
    {
        var m = ChapterQuery().Match(text.Trim());
        if (!m.Success || !ChapterNumber.TryParse(m.Groups["n"].Value, out var n)) return null;
        var title = m.Groups["title"].Value.Trim();
        return title.Length < 2 ? null : (title, n);
    }

    private sealed record Row(int Id, string Title, string? AltTitles, string SourceId, LibraryRoot Root, string? CoverUrl, string? FolderName, bool IsAdult);

    public async Task<SearchResults> SearchAsync(string text, int take = 8, CancellationToken ct = default)
    {
        var query = TitleNormalizer.Normalize(text);
        if (query.Length < 2) return SearchResults.Empty;
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        // Las series que alimentan una unificación no salen solas (como en Mis series).
        var rows = await db.Series.AsNoTracking().Where(s => s.UnifiedIntoId == null)
            .Select(s => new Row(s.Id, s.Title, s.AltTitles, s.SourceId, s.Root, s.CustomCover ?? s.CoverUrl, s.FolderName, s.IsAdult)).ToListAsync(ct);

        var series = Rank(rows, query).Take(take).ToList();

        var chapters = new List<SearchChapterHit>();
        if (ParseChapterQuery(text) is { } cq)
        {
            var titleQuery = TitleNormalizer.Normalize(cq.Title);
            var targets = Rank(rows, titleQuery).Take(3).ToList();
            if (targets.Count > 0)
            {
                var ids = targets.Select(t => t.Id).ToList();
                var number = cq.Number.Text;
                var sort = cq.Number.SortKey;
                var inFicha = await db.Chapters.AsNoTracking().Where(c => ids.Contains(c.SeriesId) && c.SortKey == sort)
                    .Select(c => new { c.SeriesId, c.Number, c.Title }).ToListAsync(ct);
                var onDisk = await db.LocalChapters.AsNoTracking().Where(l => l.SeriesId != null && ids.Contains(l.SeriesId.Value) && l.ChapterNumber != null)
                    .Select(l => new { SeriesId = l.SeriesId!.Value, l.Id, l.ChapterNumber, l.Root, l.State }).ToListAsync(ct);
                var diskIds = onDisk.Select(d => d.Id).ToList();
                var read = await db.ReadingPositions.AsNoTracking().Where(p => diskIds.Contains(p.LocalChapterId) && p.Finished).Select(p => p.LocalChapterId).ToListAsync(ct);
                foreach (var t in targets)
                {
                    var file = onDisk.Where(d => d.SeriesId == t.Id && ChapterNumber.TryParse(d.ChapterNumber, out var dn) && dn.Text == number)
                        .OrderByDescending(d => d.State == LocalChapterState.Complete).FirstOrDefault();
                    var ficha = inFicha.FirstOrDefault(c => c.SeriesId == t.Id);
                    if (file is null && ficha is null) continue;
                    chapters.Add(new SearchChapterHit(t.Id, t.Title, number, ficha?.Title, file?.Id, file?.Root ?? t.Root, file is not null && read.Contains(file.Id)));
                }
            }
        }
        return new SearchResults(text.Trim(), series, chapters);
    }

    private static IEnumerable<SearchSeriesHit> Rank(List<Row> rows, string query)
    {
        var hits = new List<SearchSeriesHit>();
        foreach (var r in rows)
        {
            var (score, matched) = (Score(TitleNormalizer.Normalize(r.Title), query), (string?)null);
            if (!string.IsNullOrWhiteSpace(r.AltTitles))
                foreach (var alt in r.AltTitles.Split(['\n', ';', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var s = Score(TitleNormalizer.Normalize(alt), query) - 0.01; // a igualdad, gana el título principal
                    if (s > score) (score, matched) = (s, alt);
                }
            if (score > 0) hits.Add(new SearchSeriesHit(r.Id, r.Title, matched, r.SourceId, r.Root, r.CoverUrl, r.FolderName, r.IsAdult, score));
        }
        return hits.OrderByDescending(h => h.Score).ThenBy(h => h.Title.Length).ThenBy(h => h.Title, StringComparer.CurrentCultureIgnoreCase);
    }

    /// <summary>
    /// Parecido de un título con lo escrito: igual (1), empieza igual (0.9), alguna palabra empieza igual (0.75), lo
    /// contiene (0.6) o contiene todas las palabras en otro orden (0.5). 0 si no encaja.
    /// </summary>
    public static double Score(string title, string query)
    {
        if (title.Length == 0 || query.Length == 0) return 0;
        if (title == query) return 1;
        if (title.StartsWith(query, StringComparison.Ordinal)) return 0.9;
        if (title.Contains(" " + query, StringComparison.Ordinal)) return 0.75;
        if (title.Contains(query, StringComparison.Ordinal)) return 0.6;
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length > 1 && words.All(w => title.Contains(w, StringComparison.Ordinal)) ? 0.5 : 0;
    }
}
