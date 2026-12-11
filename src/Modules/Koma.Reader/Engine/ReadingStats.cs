namespace Koma.Reader.Engine;

/// <summary>Un capítulo abierto en el lector, para el historial de lectura (fechas en UTC).</summary>
public sealed record ReadingEntry(
    int LocalChapterId, int? SeriesId, string Series, string Label, int Page, int Pages, bool Finished, DateTime ViewedAt, DateTime UpdatedAt)
{
    /// <summary>Se dejó a medias (también si ya se había terminado y se está releyendo).</summary>
    public bool InProgress => Page < Pages;
}

/// <summary>
/// Lo que se cuenta de una posición de lectura abierta en el lector (UTC). Solo se guarda la última vez que se abrió cada
/// capítulo (<see cref="ViewedAt"/>) y el último cambio (<see cref="UpdatedAt"/>): las cifras salen de esas dos fechas.
/// </summary>
public sealed record ReadingEvent(int? SeriesId, bool Finished, DateTime ViewedAt, DateTime UpdatedAt);

/// <summary>Capítulos terminados en una semana (de lunes a domingo, en hora local).</summary>
public sealed record WeekCount(DateOnly Start, int Chapters);

/// <param name="Weeks">Capítulos terminados por semana, de la más antigua a la actual.</param>
/// <param name="SeriesInProgress">Series leídas en los últimos días que aún tienen capítulos sin terminar en el disco.</param>
/// <param name="CurrentStreak">Días seguidos con lectura hasta hoy (o hasta ayer, si hoy aún no se ha leído).</param>
/// <param name="BestStreak">La racha más larga que se recuerda.</param>
/// <param name="ReadToday">Hoy ya se ha leído algo (la racha está al día).</param>
public sealed record ReadingSummary(IReadOnlyList<WeekCount> Weeks, int SeriesInProgress, int CurrentStreak, int BestStreak, bool ReadToday)
{
    public int ThisWeek => Weeks.Count == 0 ? 0 : Weeks[^1].Chapters;
    public int Total => Weeks.Sum(w => w.Chapters);
}

/// <summary>Historial de lectura: los últimos capítulos abiertos y las estadísticas.</summary>
public sealed record ReadingOverview(IReadOnlyList<ReadingEntry> Recent, ReadingSummary Summary);

/// <summary>
/// Estadísticas de lectura a partir de las posiciones guardadas por el lector. Un capítulo cuenta como leído en la semana
/// de su último cambio (<see cref="ReadingEvent.UpdatedAt"/>) si está terminado y se abrió en el lector; los que solo se
/// marcaron a mano no cuentan. Un día «con lectura» es uno en el que se abrió un capítulo en el lector
/// (<see cref="ReadingEvent.ViewedAt"/>; como solo se guarda la última vez de cada capítulo, releer uno mueve su día).
/// </summary>
public static class ReadingStats
{
    /// <summary>Días hacia atrás en los que una serie leída cuenta como «en curso».</summary>
    public const int RecentDays = 30;

    /// <summary>Lunes de la semana de <paramref name="day"/>.</summary>
    public static DateOnly WeekStart(DateOnly day) => day.AddDays(-(((int)day.DayOfWeek + 6) % 7));

    /// <param name="seriesWithUnread">Series con capítulos sin terminar en el disco (null: se cuentan todas las leídas hace poco).</param>
    /// <param name="zone">Zona horaria de los días y las semanas (null: la del equipo).</param>
    public static ReadingSummary Compute(IEnumerable<ReadingEvent> events, DateTime nowUtc, int weeks = 12,
        IReadOnlySet<int>? seriesWithUnread = null, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        DateOnly Day(DateTime utc) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone));
        var today = Day(nowUtc);
        var list = events.ToList();

        // Semanas: de la más antigua a la actual.
        weeks = Math.Max(1, weeks);
        var current = WeekStart(today);
        var counts = new int[weeks];
        foreach (var e in list.Where(e => e.Finished))
        {
            var diff = current.DayNumber - WeekStart(Day(e.UpdatedAt)).DayNumber;
            if (diff < 0 || diff % 7 != 0) continue; // fechas futuras (reloj cambiado): no cuentan
            var index = weeks - 1 - diff / 7;
            if (index >= 0) counts[index]++;
        }
        var weekList = Enumerable.Range(0, weeks).Select(i => new WeekCount(current.AddDays(-7 * (weeks - 1 - i)), counts[i])).ToList();

        // Series en curso: leídas en los últimos días y con algo por terminar.
        var since = today.AddDays(-RecentDays);
        var inProgress = list.Where(e => e.SeriesId is not null && Day(e.ViewedAt) > since)
            .Select(e => e.SeriesId!.Value).Distinct()
            .Count(id => seriesWithUnread is null || seriesWithUnread.Contains(id));

        // Rachas: días seguidos con lectura.
        var days = list.Select(e => Day(e.ViewedAt)).Where(d => d <= today).ToHashSet();
        var readToday = days.Contains(today);
        var streak = 0;
        for (var d = readToday ? today : today.AddDays(-1); days.Contains(d); d = d.AddDays(-1)) streak++;
        var best = 0;
        foreach (var d in days)
        {
            if (days.Contains(d.AddDays(-1))) continue; // no es el primero de su racha
            var run = 0;
            for (var x = d; days.Contains(x); x = x.AddDays(1)) run++;
            best = Math.Max(best, run);
        }
        return new ReadingSummary(weekList, inProgress, streak, best, readToday);
    }
}
