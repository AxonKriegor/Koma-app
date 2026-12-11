using Koma.Contracts.Series;

namespace Koma.Series.Catalog;

/// <summary>
/// Progreso personal. Un episodio está <b>disponible</b> si su fecha de emisión es hoy o anterior,
/// o si no tiene fecha (habitual en series registradas a mano). Los episodios con fecha futura no
/// cuentan para el porcentaje. El porcentaje se redondea hacia abajo: 100 % solo con todo visto.
/// </summary>
public static class ProgressCalculator
{
    public static bool IsAvailable(DateOnly? airDate, DateOnly today) => airDate is null || airDate <= today;

    public static ProgressSummary Calculate(IEnumerable<EpisodeState> episodes, DateOnly today)
    {
        var ordered = episodes.OrderBy(e => e.Season).ThenBy(e => e.Number).ToList();
        var available = ordered.Where(e => IsAvailable(e.AirDate, today)).ToList();
        // Un episodio visto cuenta aunque su fecha registrada sea futura (fecha mal introducida).
        var watched = ordered.Count(e => e.IsWatched);
        var watchedAvailable = available.Count(e => e.IsWatched);
        var pending = available.Count - watchedAvailable;
        var percent = available.Count == 0 ? 0 : (int)Math.Floor(watchedAvailable * 100.0 / available.Count);

        // Siguiente: el primer episodio disponible sin ver después del último visto; si no hay, el primero sin ver.
        var lastWatched = ordered.Where(e => e.IsWatched).MaxBy(e => e.WatchedAt);
        var lastIndex = lastWatched is null ? -1 : ordered.IndexOf(lastWatched);
        var next = available.FirstOrDefault(e => !e.IsWatched && ordered.IndexOf(e) > lastIndex)
                   ?? available.FirstOrDefault(e => !e.IsWatched);

        return new ProgressSummary(
            ordered.Count,
            available.Count,
            watched,
            pending,
            ordered.Count - available.Count,
            percent,
            next,
            lastWatched);
    }
}

/// <summary>Episodio visto, con su duración efectiva (la del episodio o la habitual de la serie) si se conoce.</summary>
public sealed record WatchedRecord(int EpisodeId, int SeriesId, string SeriesTitle, IReadOnlyList<string> Genres, DateOnly WatchedOn, int? RuntimeMinutes);

/// <summary>Sesión de reproducción; <paramref name="MeasuredMinutes"/> solo si el reproductor informó la duración.</summary>
public sealed record SessionRecord(DateOnly StartedOn, int? MeasuredMinutes);

/// <summary>
/// Estadísticas de un periodo a partir de los registros reales. El tiempo <b>estimado</b> suma la
/// duración conocida de cada episodio visto; el tiempo <b>medido</b> solo procede de sesiones en las que
/// el reproductor informó la duración. Los episodios sin duración no suman minutos y se cuentan aparte.
/// </summary>
public static class StatisticsCalculator
{
    public static StatisticsResult Compute(
        IReadOnlyList<WatchedRecord> watched,
        IReadOnlyList<SessionRecord> sessions,
        IReadOnlyList<SeriesFinishedRecord> finished,
        DateOnly from,
        DateOnly to,
        int topSeries = 8)
    {
        if (to < from) throw new ArgumentException("El final del periodo no puede ser anterior al inicio.");

        var inPeriod = watched.Where(w => w.WatchedOn >= from && w.WatchedOn <= to).ToList();
        var sessionsInPeriod = sessions.Where(s => s.StartedOn >= from && s.StartedOn <= to).ToList();
        var days = to.DayNumber - from.DayNumber + 1;

        // Meses del periodo, con el acumulado total (incluidos los vistos antes del periodo).
        var months = new List<MonthPoint>();
        var cumulative = watched.Count(w => w.WatchedOn < from);
        for (var m = new DateOnly(from.Year, from.Month, 1); m <= to; m = m.AddMonths(1))
        {
            var start = m < from ? from : m;
            var end = m.AddMonths(1).AddDays(-1);
            if (end > to) end = to;
            var mw = inPeriod.Where(w => w.WatchedOn >= start && w.WatchedOn <= end).ToList();
            cumulative += mw.Count;
            months.Add(new MonthPoint(m.Year, m.Month, mw.Count, mw.Sum(w => w.RuntimeMinutes ?? 0),
                sessionsInPeriod.Where(s => s.StartedOn >= start && s.StartedOn <= end).Sum(s => s.MeasuredMinutes ?? 0), cumulative));
        }

        var top = inPeriod.GroupBy(w => (w.SeriesId, w.SeriesTitle))
            .Select(g => new RankedValue(g.Key.SeriesTitle, g.Sum(w => w.RuntimeMinutes ?? 0), g.Count()))
            .OrderByDescending(r => r.Minutes).ThenByDescending(r => r.Episodes).ThenBy(r => r.Label)
            .Take(topSeries).ToList();

        // Una serie con varios géneros suma su tiempo a cada uno.
        var genres = inPeriod.SelectMany(w => w.Genres.DefaultIfEmpty("Sin género").Select(g => (Genre: g, w)))
            .GroupBy(x => x.Genre, StringComparer.OrdinalIgnoreCase)
            .Select(g => new RankedValue(g.Key, g.Sum(x => x.w.RuntimeMinutes ?? 0), g.Count()))
            .OrderByDescending(r => r.Minutes).ThenByDescending(r => r.Episodes).ThenBy(r => r.Label)
            .ToList();

        var daily = inPeriod.GroupBy(w => w.WatchedOn).Select(g => new DayActivity(g.Key, g.Count())).OrderBy(d => d.Day).ToList();

        return new StatisticsResult(
            from, to,
            inPeriod.Count,
            inPeriod.Sum(w => w.RuntimeMinutes ?? 0),
            sessionsInPeriod.Sum(s => s.MeasuredMinutes ?? 0),
            inPeriod.Count(w => w.RuntimeMinutes is null),
            sessionsInPeriod.Count,
            sessionsInPeriod.Count(s => s.MeasuredMinutes is not null),
            Math.Round(inPeriod.Count / (double)days, 2),
            Math.Round(inPeriod.Count / (double)days * 7, 1),
            finished.Where(f => f.FinishedOn >= from && f.FinishedOn <= to).OrderBy(f => f.FinishedOn).ToList(),
            months,
            top,
            genres,
            daily);
    }
}

/// <summary>Reglas del reproductor externo configurado.</summary>
public static class PlayerRules
{
    public const int MaxArguments = 12;
    public const int MaxArgumentLength = 200;

    public static IReadOnlyList<string> DefaultArguments(PlayerKind kind) => kind switch
    {
        PlayerKind.Vlc => ["--play-and-exit"],
        _ => [],
    };

    /// <summary>Comprueba la ruta y los argumentos. Lanza un error explicativo si no son válidos.</summary>
    public static void Validate(PlayerSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.ExecutablePath))
            throw new CatalogValidationException("Indica la ruta del reproductor.");
        if (!Path.IsPathFullyQualified(settings.ExecutablePath) || !settings.ExecutablePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new CatalogValidationException("La ruta del reproductor debe ser completa y terminar en .exe, por ejemplo C:\\Program Files\\Reproductor\\reproductor.exe.");
        var arguments = settings.Arguments ?? [];
        if (arguments.Count > MaxArguments)
            throw new CatalogValidationException($"Como máximo se admiten {MaxArguments} argumentos.");
        foreach (var a in arguments) ValidateArgument(a);
    }

    public static void ValidateArgument(string argument)
    {
        if (string.IsNullOrWhiteSpace(argument))
            throw new CatalogValidationException("Un argumento no puede estar vacío.");
        if (argument.Length > MaxArgumentLength)
            throw new CatalogValidationException($"Un argumento no puede superar {MaxArgumentLength} caracteres.");
        if (argument.Any(char.IsControl))
            throw new CatalogValidationException("Los argumentos no pueden contener saltos de línea ni caracteres de control.");
    }
}
