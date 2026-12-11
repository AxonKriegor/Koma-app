using System.Globalization;
using System.Text.RegularExpressions;
using Koma.Contracts.Series;
using Koma.Core;

namespace Koma.Series.Catalog;

/// <summary>Datos no válidos introducidos por el usuario. El mensaje se puede mostrar tal cual.</summary>
public class CatalogValidationException(string message) : ValidationException(message);

/// <summary>Ya existe una serie con el mismo título normalizado y año.</summary>
public sealed class DuplicateSeriesException(string message, int existingSeriesId) : CatalogValidationException(message)
{
    public int ExistingSeriesId { get; } = existingSeriesId;
}

public static class AirDateSchedule
{
    /// <summary>Fecha del episodio número <paramref name="index"/> (desde 0) según la fecha del primero y la frecuencia.</summary>
    public static DateOnly? DateFor(DateOnly? first, AirInterval interval, int index) => (first, interval) switch
    {
        (null, _) or (_, AirInterval.None) => null,
        (_, AirInterval.Weekly) => first.Value.AddDays(7 * index),
        (_, AirInterval.Daily) => first.Value.AddDays(index),
        _ => first.Value,
    };
}

/// <summary>
/// Interpreta el número de episodios por temporada escrito como "8, 8, 6" (también con espacios o
/// punto y coma). Cada número es una temporada, empezando por la 1.
/// </summary>
public static class SeasonSpecParser
{
    public const int MaxSeasons = 100;
    public const int MaxEpisodesPerSeason = 2000;

    public static IReadOnlyList<int> Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new CatalogValidationException("Indica cuántos episodios tiene cada temporada, separados por comas: 8, 8, 6.");

        var parts = text.Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var counts = new List<int>(parts.Length);
        foreach (var part in parts)
        {
            if (!int.TryParse(part, out var n) || n < 1 || n > MaxEpisodesPerSeason)
                throw new CatalogValidationException(
                    $"«{part}» no es un número de episodios válido. Usa números entre 1 y {MaxEpisodesPerSeason}, por ejemplo: 8, 8, 6.");
            counts.Add(n);
        }

        if (counts.Count > MaxSeasons)
            throw new CatalogValidationException($"Como máximo se pueden crear {MaxSeasons} temporadas a la vez.");

        return counts;
    }
}

/// <summary>Una línea de la lista de episodios pegada por el usuario.</summary>
/// <param name="Season">Temporada indicada en la línea (S01E03, 1x03) o null si no se indicó.</param>
/// <param name="Episode">Número de episodio indicado en la línea o null para usar el orden.</param>
public sealed record EpisodeLine(int? Season, int? Episode, string Title, DateOnly? AirDate);

/// <summary>
/// Interpreta una lista de episodios pegada línea a línea. Formatos admitidos en cada línea:
/// <list type="bullet">
/// <item><c>Título</c>: se asigna por orden.</item>
/// <item><c>S01E03 Título</c>, <c>1x03 - Título</c>: temporada y episodio explícitos.</item>
/// <item><c>3. Título</c>, <c>3 - Título</c>, <c>E03 Título</c>: episodio explícito en la temporada actual.</item>
/// <item>Fecha opcional al final, separada por tabulador o <c>|</c>: <c>2021-02-07</c> o <c>07/02/2021</c>.</item>
/// </list>
/// Las líneas vacías se ignoran.
/// </summary>
public static partial class EpisodeListParser
{
    [GeneratedRegex(@"^\s*[Ss](?<s>\d{1,3})\s*[Ee](?<e>\d{1,4})\b[\s.:\-–—]*(?<t>.*)$")]
    private static partial Regex SxxExx();

    [GeneratedRegex(@"^\s*(?<s>\d{1,3})[xX](?<e>\d{1,4})\b[\s.:\-–—]*(?<t>.*)$")]
    private static partial Regex NxNN();

    // "E03 Título", "Ep. 3 Título", "3. Título", "3 - Título". Un número seguido solo de un espacio
    // ("24 horas") se considera parte del título.
    [GeneratedRegex(@"^\s*(?:[Ee](?:p(?:isodio)?)?\.?\s*(?<e>\d{1,4})[\s.:)\-–—]+|(?<e>\d{1,4})\s*[.:)\-–—]\s+)(?<t>.+)$")]
    private static partial Regex Numbered();

    [GeneratedRegex(@"(?:\t+|\s+\|\s*)(?<d>\d{4}-\d{2}-\d{2}|\d{1,2}/\d{1,2}/\d{4})\s*$")]
    private static partial Regex TrailingDate();

    public static IReadOnlyList<EpisodeLine> Parse(string? text)
    {
        var result = new List<EpisodeLine>();
        if (string.IsNullOrWhiteSpace(text)) return result;

        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;

            DateOnly? date = null;
            var dm = TrailingDate().Match(line);
            if (dm.Success && TryParseDate(dm.Groups["d"].Value, out var d))
            {
                date = d;
                line = line[..dm.Index].Trim();
            }
            // Separadores de columnas restantes (p. ej. tablas copiadas) se tratan como espacios.
            line = line.Replace('\t', ' ').Trim();

            Match m;
            if ((m = SxxExx().Match(line)).Success || (m = NxNN().Match(line)).Success)
                result.Add(new EpisodeLine(int.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups["e"].Value, CultureInfo.InvariantCulture),
                    Clean(m.Groups["t"].Value), date));
            else if ((m = Numbered().Match(line)).Success)
                result.Add(new EpisodeLine(null, int.Parse(m.Groups["e"].Value, CultureInfo.InvariantCulture), Clean(m.Groups["t"].Value), date));
            else
                result.Add(new EpisodeLine(null, null, Clean(line), date));
        }

        return result;
    }

    private static string Clean(string title) => title.Trim().Trim('"', '“', '”', '«', '»').Trim();

    private static bool TryParseDate(string value, out DateOnly date) =>
        DateOnly.TryParseExact(value, ["yyyy-MM-dd", "d/M/yyyy", "dd/MM/yyyy"], CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
}

public sealed record SeasonPlan(int Season, int EpisodeCount);

public sealed record PlannedEpisode(int Season, int Number, string? Title, DateOnly? AirDate);

/// <summary>
/// Reparte la lista de episodios pegada por el usuario entre las temporadas indicadas.
/// Las líneas sin número se asignan en orden; las numeradas fijan la posición y las siguientes
/// continúan a partir de ella. Devuelve todos los episodios del plan, con título y fecha si se dieron.
/// </summary>
public static class EpisodePlanner
{
    public static IReadOnlyList<PlannedEpisode> Plan(IReadOnlyList<SeasonPlan> seasons, IReadOnlyList<EpisodeLine> lines)
    {
        if (seasons.Count == 0) throw new CatalogValidationException("No hay ninguna temporada en la que cargar episodios.");

        var counts = seasons.ToDictionary(s => s.Season, s => s.EpisodeCount);
        var order = seasons.Select(s => s.Season).ToList();
        var assigned = new Dictionary<(int Season, int Number), EpisodeLine>();

        var seasonIndex = 0;
        var nextNumber = 1;

        foreach (var line in lines)
        {
            int season, number;
            if (line.Season is int s)
            {
                if (!counts.ContainsKey(s))
                    throw new CatalogValidationException($"La línea «{Describe(line)}» indica la temporada {s}, que no está entre las que se van a cargar.");
                seasonIndex = order.IndexOf(s);
                season = s;
                number = line.Episode!.Value;
            }
            else
            {
                // Pasa a la siguiente temporada cuando la actual está completa (solo en el reparto por orden).
                while (line.Episode is null && seasonIndex < order.Count && nextNumber > counts[order[seasonIndex]])
                {
                    seasonIndex++;
                    nextNumber = 1;
                }
                if (seasonIndex >= order.Count)
                    throw new CatalogValidationException(
                        $"Hay más títulos que episodios. Sobra a partir de «{Describe(line)}». Revisa el número de episodios por temporada.");
                season = order[seasonIndex];
                number = line.Episode ?? nextNumber;
            }

            if (number < 1 || number > counts[season])
                throw new CatalogValidationException(
                    $"La línea «{Describe(line)}» indica el episodio {number}, pero la temporada {season} tiene {counts[season]} episodios.");
            if (!assigned.TryAdd((season, number), line))
                throw new CatalogValidationException($"El episodio T{season} E{number} aparece más de una vez en la lista.");

            nextNumber = number + 1;
        }

        return seasons
            .SelectMany(sp => Enumerable.Range(1, sp.EpisodeCount).Select(n =>
            {
                assigned.TryGetValue((sp.Season, n), out var line);
                var title = string.IsNullOrWhiteSpace(line?.Title) ? null : line.Title;
                return new PlannedEpisode(sp.Season, n, title, line?.AirDate);
            }))
            .ToList();
    }

    private static string Describe(EpisodeLine line)
    {
        var prefix = line.Season is int s ? $"S{s:00}E{line.Episode:00} " : line.Episode is int e ? $"{e}. " : "";
        var text = prefix + line.Title;
        return text.Length > 60 ? text[..57] + "…" : text;
    }
}
