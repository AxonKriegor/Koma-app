using Koma.Core.Text;

namespace Koma.Core.Naming;

/// <summary>Serie del catálogo con sus episodios, para emparejar archivos.</summary>
public sealed class MatchCandidate
{
    public MatchCandidate(int seriesId, string title, string? originalTitle, int? firstAirYear, IEnumerable<(int Season, int Number, int EpisodeId)> episodes)
    {
        SeriesId = seriesId;
        Title = title;
        FirstAirYear = firstAirYear;
        Keys = new[] { TitleNormalizer.Normalize(title), TitleNormalizer.Normalize(originalTitle) }.Where(k => k.Length > 0).Distinct().ToArray();
        Episodes = episodes.ToDictionary(e => (e.Season, e.Number), e => e.EpisodeId);
        // Numeración absoluta: episodios de las temporadas regulares en orden.
        Absolute = Episodes.Where(e => e.Key.Season > 0).OrderBy(e => e.Key.Season).ThenBy(e => e.Key.Number).Select(e => e.Value).ToArray();
        SeasonCount = Episodes.Keys.Where(k => k.Season > 0).Select(k => k.Season).Distinct().Count();
    }

    public int SeriesId { get; }
    public string Title { get; }
    public int? FirstAirYear { get; }
    public string[] Keys { get; }
    public IReadOnlyDictionary<(int Season, int Number), int> Episodes { get; }
    public int[] Absolute { get; }
    public int SeasonCount { get; }
}

public sealed record MatchResult(int SeriesId, int? EpisodeId, double Confidence, string Reason);

/// <summary>
/// Propone la serie y el episodio de un archivo. La confianza combina lo seguro que es el título y lo
/// inequívoco del patrón de numeración. Solo por encima de <see cref="AutoAssociateThreshold"/> se
/// asocia sin revisión.
/// </summary>
public static class SeriesMatcher
{
    public const double AutoAssociateThreshold = 0.85;

    /// <summary>La mejor coincidencia con un título suficientemente parecido, o null.</summary>
    public static MatchResult? Match(ParsedMediaName parsed, IReadOnlyList<MatchCandidate> candidates) =>
        Rank(parsed, candidates, 1, minTitleScore: 0.6).FirstOrDefault();

    /// <summary>Las <paramref name="top"/> mejores coincidencias, de mayor a menor confianza.</summary>
    public static IReadOnlyList<MatchResult> Rank(ParsedMediaName parsed, IReadOnlyList<MatchCandidate> candidates, int top, double minTitleScore = 0.3)
    {
        var results = new List<MatchResult>();
        foreach (var c in candidates)
        {
            var (score, titleReason) = TitleScore(parsed, c);
            if (score < minTitleScore) continue;
            var (episodeId, patternFactor, patternReason) = ResolveEpisode(parsed, c);
            var confidence = Math.Round(score * patternFactor, 2);
            results.Add(new MatchResult(c.SeriesId, episodeId, episodeId is null ? Math.Min(confidence, 0.5) : confidence, $"{titleReason}; {patternReason}"));
        }
        return results.OrderByDescending(r => r.Confidence).Take(top).ToList();
    }

    private static (double Score, string Reason) TitleScore(ParsedMediaName parsed, MatchCandidate c)
    {
        double best = 0;
        var reason = "";
        foreach (var (raw, weight, source) in new[] { (parsed.Title, 1.0, "nombre del archivo"), (parsed.FolderTitle, 0.95, "carpeta") })
        {
            var key = TitleNormalizer.Normalize(raw);
            if (key.Length == 0) continue;
            foreach (var k in c.Keys)
            {
                double s = key == k ? 1.0
                    : (key.Length >= 4 && k.Length >= 4 && (key.Contains(k) || k.Contains(key))) ? 0.75
                    : TokenSimilarity(key, k) >= 0.6 ? 0.6 : 0;
                s *= weight;
                if (s > best) { best = s; reason = s >= 0.95 ? $"título coincide ({source})" : $"título parecido ({source})"; }
            }
        }
        if (parsed.Year is { } y && c.FirstAirYear is { } cy && Math.Abs(y - cy) > 1) best *= 0.5;
        return (best, reason);
    }

    private static (int? EpisodeId, double Factor, string Reason) ResolveEpisode(ParsedMediaName p, MatchCandidate c)
    {
        int? Find(int season, int number) => c.Episodes.TryGetValue((season, number), out var id) ? id : null;

        if (p.Episode is not int e) return (null, 0.5, "sin número de episodio");
        switch (p.Pattern)
        {
            case EpisodePattern.SeasonEpisode:
            case EpisodePattern.Cross:
                return (Find(p.Season!.Value, e), 1.0, "patrón de temporada y episodio");
            case EpisodePattern.EpisodeInSeasonFolder:
                return (Find(p.Season!.Value, e), 0.95, "episodio con temporada de la carpeta");
            case EpisodePattern.EpisodeOnly:
                return c.SeasonCount <= 1 ? (Find(1, e), 0.9, "episodio de la única temporada") : (Find(1, e), 0.5, "episodio sin temporada");
            case EpisodePattern.Absolute:
                if (c.SeasonCount <= 1) return (Find(1, e), 0.9, "numeración de la única temporada");
                return e >= 1 && e <= c.Absolute.Length ? (c.Absolute[e - 1], 0.85, "numeración absoluta") : (null, 0.5, "numeración absoluta fuera de rango");
            case EpisodePattern.Compact:
                return (Find(p.Season!.Value, e), 0.6, "número de tres cifras ambiguo");
            case EpisodePattern.Special:
                return (Find(0, e), 0.6, "especial");
            default:
                return (null, 0.5, "sin patrón");
        }
    }

    private static double TokenSimilarity(string a, string b)
    {
        var ta = a.Split(' ').ToHashSet();
        var tb = b.Split(' ').ToHashSet();
        var inter = ta.Intersect(tb).Count();
        var union = ta.Union(tb).Count();
        return union == 0 ? 0 : inter / (double)union;
    }
}
