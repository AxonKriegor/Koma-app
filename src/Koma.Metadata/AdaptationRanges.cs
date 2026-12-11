using System.Globalization;
using System.Text.RegularExpressions;
using Koma.Core.Naming;
using Koma.Core.Text;

namespace Koma.Metadata;

/// <summary>
/// Tramo de capítulos del manga que adapta una entrada del anime (temporada, película…): una fila de AdaptationRanges
/// sin AnimeExternalId. Lo carga el usuario (ningún servicio fiable da este dato).
/// </summary>
/// <param name="Entry">Entrada del anime («T1», «Temporada 2», «Película»).</param>
/// <param name="Origin"><see cref="Manual"/> o <see cref="Imported"/>.</param>
public sealed record AdaptationRange(string Entry, ChapterNumber From, ChapterNumber To, string Origin = AdaptationRange.Manual)
{
    public const string Manual = "manual";
    public const string Imported = "importado";
}

/// <summary>Lo visto de una entrada del anime.</summary>
/// <param name="Entry">La misma clave que en el tramo («T1»); si no coincide ninguna, se empareja por orden.</param>
/// <param name="Aired">Episodios emitidos (null = todos): si es menor que <paramref name="Total"/>, está en emisión.</param>
public sealed record EntryProgress(string Entry, int Watched, int Total, int? Aired = null, bool IsMovie = false)
{
    public bool Complete => Total > 0 && Watched >= Total;

    public bool Airing => Aired is { } a && a < Total;
}

public enum AdaptationIssueKind
{
    /// <summary>El tramo empieza después de donde termina (se dio la vuelta).</summary>
    Inverted,
    /// <summary>Dos tramos se pisan.</summary>
    Overlap,
    /// <summary>Entre dos tramos quedan capítulos sin adaptar.</summary>
    Gap,
    /// <summary>Dos tramos con la misma entrada.</summary>
    DuplicateEntry,
    /// <summary>Hay progreso de una entrada que no tiene tramo.</summary>
    NoRange,
}

/// <summary>Un aviso sobre los tramos, con el mensaje para el usuario.</summary>
public sealed record AdaptationIssue(AdaptationIssueKind Kind, string Entry, string Message);

/// <summary>«¿Dónde sigue el anime?» para una franquicia.</summary>
/// <param name="Ordered">Los tramos ordenados (y dados la vuelta si venían al revés).</param>
/// <param name="AnimeEndsAt">Último capítulo que adapta el anime (el mayor «hasta»).</param>
/// <param name="NextChapter">Capítulo en el que sigue el manga después de todo el anime.</param>
/// <param name="WatchedThrough">Capítulo aproximado hasta el que se conoce la historia por lo visto (null = nada visto).</param>
/// <param name="ContinueAt">Capítulo en el que seguir leyendo según lo visto.</param>
/// <param name="LastEntry">La entrada que da <paramref name="WatchedThrough"/>.</param>
/// <param name="Airing">Alguna entrada sigue en emisión: el final del anime puede moverse.</param>
public sealed record AdaptationPosition(
    IReadOnlyList<AdaptationRange> Ordered,
    ChapterNumber? AnimeEndsAt,
    ChapterNumber? NextChapter,
    ChapterNumber? WatchedThrough,
    ChapterNumber? ContinueAt,
    string? LastEntry,
    int LastWatched,
    int LastTotal,
    bool Airing,
    IReadOnlyList<AdaptationIssue> Issues)
{
    public bool LastComplete => LastTotal > 0 && LastWatched >= LastTotal;

    /// <summary>«Temporada 1 completa», «T2, episodio 7» o null.</summary>
    public string? WatchedLabel => LastEntry is null ? null : LastComplete ? $"{LastEntry} completa" : $"{LastEntry}, episodio {LastWatched}";
}

/// <summary>Propuesta para el siguiente tramo (el «+ Tramo (desde el 105)» de la interfaz).</summary>
public sealed record AdaptationSuggestion(string Entry, ChapterNumber From);

/// <summary>
/// Lógica pura de «¿Dónde sigue el anime?» (D-10): con los tramos y el progreso de visionado calcula hasta dónde llega el
/// anime, en qué capítulo sigue el manga y hasta qué capítulo, más o menos, se conoce la historia. Una temporada a
/// medias se reparte en proporción: 7 de 12 episodios de un tramo de 30 capítulos ≈ los 17 primeros.
/// </summary>
public static partial class AdaptationRanges
{
    public static AdaptationPosition Compute(IReadOnlyList<AdaptationRange> ranges, IReadOnlyList<EntryProgress>? progress = null)
    {
        progress ??= [];
        var issues = new List<AdaptationIssue>();

        // Orden por «desde», dando la vuelta a los que vienen al revés.
        var ordered = new List<AdaptationRange>(ranges.Count);
        foreach (var r in ranges)
        {
            if (r.From > r.To)
            {
                issues.Add(new AdaptationIssue(AdaptationIssueKind.Inverted, r.Entry, $"El tramo «{r.Entry}» empieza en el {r.From} y termina en el {r.To}: se toma del {r.To} al {r.From}."));
                ordered.Add(r with { From = r.To, To = r.From });
            }
            else
            {
                ordered.Add(r);
            }
        }
        ordered = ordered.OrderBy(r => r.From).ThenBy(r => r.To).ToList();

        foreach (var dup in ordered.GroupBy(r => Key(r.Entry)).Where(g => g.Key.Length > 0 && g.Count() > 1))
            issues.Add(new AdaptationIssue(AdaptationIssueKind.DuplicateEntry, dup.First().Entry, $"Hay {dup.Count()} tramos para «{dup.First().Entry}»."));

        // Solapes y capítulos sin adaptar entre tramos (contra el mayor «hasta» visto hasta ahí).
        ChapterNumber? reach = null;
        string? reachEntry = null;
        foreach (var r in ordered)
        {
            if (reach is { } top)
            {
                if (r.From <= top)
                {
                    issues.Add(new AdaptationIssue(AdaptationIssueKind.Overlap, r.Entry, $"«{r.Entry}» ({r.From}–{r.To}) se pisa con «{reachEntry}» (hasta el {top})."));
                }
                else if (r.From.Value > Math.Floor(top.Value) + 1)
                {
                    var from = Math.Floor(top.Value) + 1;
                    var to = Math.Ceiling(r.From.Value) - 1;
                    issues.Add(new AdaptationIssue(AdaptationIssueKind.Gap, r.Entry,
                        from == to ? $"El capítulo {Num(from)} no está en ningún tramo." : $"Los capítulos {Num(from)}–{Num(to)} no están en ningún tramo."));
                }
            }
            if (reach is null || r.To > reach.Value) (reach, reachEntry) = (r.To, r.Entry);
        }

        // Progreso ↔ tramo: por la clave de la entrada y, lo que sobre, por orden.
        var matched = Match(ranges, progress, issues);

        ChapterNumber? watched = null;
        EntryProgress? last = null;
        foreach (var (p, r0) in matched)
        {
            if (p.Watched <= 0) continue;
            var r = r0.From > r0.To ? r0 with { From = r0.To, To = r0.From } : r0;
            ChapterNumber? through;
            if (p.Complete || p.Total <= 0)
            {
                through = p.Complete ? r.To : null;
            }
            else
            {
                var first = Math.Ceiling(r.From.Value);
                var span = Math.Floor(r.To.Value) - first + 1;
                var count = Math.Floor((decimal)p.Watched / p.Total * span);
                through = count >= 1 ? Integer(first + count - 1) : null;
            }
            if (through is { } t && (watched is null || t >= watched.Value)) (watched, last) = (t, p);
        }

        var ends = ordered.Count > 0 ? ordered.Max(r => r.To) : (ChapterNumber?)null;
        return new AdaptationPosition(ordered, ends, ends is { } e ? Next(e) : null, watched, watched is { } w ? Next(w) : null,
            last?.Entry, last?.Watched ?? 0, last?.Total ?? 0, progress.Any(p => p.Airing), issues);
    }

    /// <summary>
    /// Propuesta del siguiente tramo: empieza en el capítulo siguiente al último tramo (1 si no hay ninguno) y se llama
    /// como la siguiente entrada («T2» → «T3»; si no, «T{n}»).
    /// </summary>
    public static AdaptationSuggestion SuggestNext(IReadOnlyList<AdaptationRange> ranges)
    {
        if (ranges.Count == 0) return new AdaptationSuggestion("T1", Integer(1));
        var top = ranges.Select(r => r.From > r.To ? r.From : r.To).Max();
        var lastEntry = ranges.OrderBy(r => r.From > r.To ? r.From : r.To).Last().Entry.Trim();
        var m = SeasonKey().Match(lastEntry);
        var entry = m.Success && int.TryParse(m.Groups["n"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            ? m.Groups["p"].Value + (n + 1).ToString(CultureInfo.InvariantCulture)
            : "T" + (ranges.Count + 1).ToString(CultureInfo.InvariantCulture);
        return new AdaptationSuggestion(entry, Next(top));
    }

    [GeneratedRegex(@"^(?<p>.*?)(?<n>\d{1,3})$")]
    private static partial Regex SeasonKey();

    private static List<(EntryProgress Progress, AdaptationRange Range)> Match(IReadOnlyList<AdaptationRange> ranges, IReadOnlyList<EntryProgress> progress,
        List<AdaptationIssue> issues)
    {
        var result = new List<(EntryProgress, AdaptationRange)>();
        var free = ranges.ToList();
        var pending = new List<EntryProgress>();
        foreach (var p in progress)
        {
            var i = free.FindIndex(r => Key(r.Entry).Length > 0 && Key(r.Entry) == Key(p.Entry));
            if (i >= 0)
            {
                result.Add((p, free[i]));
                free.RemoveAt(i);
            }
            else
            {
                pending.Add(p);
            }
        }
        // Sin clave común (p. ej. la temporada se llama «Temporada 1» y el tramo «T1»): por orden, como en la demo.
        for (var i = 0; i < pending.Count; i++)
        {
            if (i < free.Count) result.Add((pending[i], free[i]));
            else if (pending[i].Watched > 0)
                issues.Add(new AdaptationIssue(AdaptationIssueKind.NoRange, pending[i].Entry, $"«{pending[i].Entry}» no tiene tramo: no cuenta para «¿Dónde sigue?»."));
        }
        return result;
    }

    private static string Key(string entry) => TitleNormalizer.Normalize(entry);

    /// <summary>Capítulo siguiente: el entero después de <paramref name="n"/> (104 → 105, 104.5 → 105).</summary>
    private static ChapterNumber Next(ChapterNumber n) => Integer(Math.Floor(n.Value) + 1);

    private static ChapterNumber Integer(decimal value) => ChapterNumber.Parse(Num(value));

    private static string Num(decimal value) => value.ToString("0.############", CultureInfo.InvariantCulture);
}
