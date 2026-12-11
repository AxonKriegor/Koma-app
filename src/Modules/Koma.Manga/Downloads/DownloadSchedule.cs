using System.Globalization;

namespace Koma.Manga.Downloads;

/// <summary>Una franja del horario de descargas (Configuración › Descargas).</summary>
public sealed record ScheduleWindow
{
    /// <summary>Días en que empieza la franja: bit 0 = lunes … bit 6 = domingo (127: todos).</summary>
    public int Days { get; init; } = DownloadSchedule.AllDays;
    /// <summary>Hora de inicio («00:00»).</summary>
    public string From { get; init; } = "00:00";
    /// <summary>Hora de fin («08:00»). Igual que el inicio: el día entero. Menor que el inicio: cruza la medianoche.</summary>
    public string To { get; init; } = "08:00";
    /// <summary>Límite de velocidad dentro de la franja, en KB/s (0 = sin límite).</summary>
    public int LimitKBps { get; init; }
}

/// <summary>Qué permite el horario en un momento dado.</summary>
/// <param name="Allowed">Se puede descargar ahora.</param>
/// <param name="LimitBps">Límite de velocidad en bytes por segundo (0 = sin límite).</param>
/// <param name="Window">Franja en la que se está (null sin horario o fuera de él).</param>
/// <param name="NextStart">Fuera del horario: cuándo empieza la siguiente franja (hora local).</param>
public sealed record ScheduleState(bool Allowed, long LimitBps, ScheduleWindow? Window, DateTime? NextStart);

/// <summary>
/// Horario de descargas: franjas con sus días y su límite de velocidad. Fuera de ellas, las colas de descarga esperan (las
/// de disco no). Una franja que cruza la medianoche («de 22:00 a 06:00») pertenece al día en que empieza.
/// </summary>
public static class DownloadSchedule
{
    public const int AllDays = 0x7F;
    public const int Weekdays = 0x1F;
    public const int Weekend = 0x60;

    private static readonly CultureInfo Es = CultureInfo.GetCultureInfo("es-ES");
    private static readonly string[] Short = ["lun", "mar", "mié", "jue", "vie", "sáb", "dom"];

    /// <summary>Bit del día (lunes = 0 … domingo = 6).</summary>
    public static int DayBit(DayOfWeek day) => day == DayOfWeek.Sunday ? 6 : (int)day - 1;

    /// <summary>«08:00», «8:00», «24:00» (fin del día).</summary>
    public static bool TryParseTime(string? text, out TimeSpan time)
    {
        time = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Trim().Split(':');
        if (parts.Length != 2 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var h)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var m) || parts[1].Length != 2) return false;
        if (h == 24 && m == 0)
        {
            time = TimeSpan.FromHours(24);
            return true;
        }
        if (h is < 0 or > 23 || m is < 0 or > 59) return false;
        time = new TimeSpan(h, m, 0);
        return true;
    }

    public static ScheduleState Evaluate(DownloadSettings s, DateTime local)
    {
        var general = Math.Max(0, s.SpeedLimitKBps) * 1024L;
        if (!s.ScheduleEnabled || s.Schedule.Count == 0) return new ScheduleState(true, general, null, null);
        foreach (var w in s.Schedule)
            if (IsInside(w, local)) return new ScheduleState(true, Math.Max(0, w.LimitKBps) * 1024L, w, null);
        return new ScheduleState(false, 0, null, NextStart(s.Schedule, local));
    }

    public static bool IsInside(ScheduleWindow w, DateTime local)
    {
        if (!TryParseTime(w.From, out var from) || !TryParseTime(w.To, out var to)) return false;
        var t = local.TimeOfDay;
        var today = DayBit(local.DayOfWeek);
        var yesterday = (today + 6) % 7;
        bool On(int day) => (w.Days & (1 << day)) != 0;
        if (from == to || from == TimeSpan.Zero && to == TimeSpan.FromHours(24)) return On(today); // el día entero
        if (from < to) return On(today) && t >= from && t < to;
        // Cruza la medianoche: la parte de después de las 00:00 es del día anterior.
        return On(today) && t >= from || On(yesterday) && t < to;
    }

    /// <summary>Próximo inicio de franja después de <paramref name="local"/> (en la próxima semana), o null.</summary>
    public static DateTime? NextStart(IReadOnlyList<ScheduleWindow> windows, DateTime local)
    {
        DateTime? best = null;
        for (var d = 0; d <= 7; d++)
        {
            var date = local.Date.AddDays(d);
            foreach (var w in windows)
            {
                if ((w.Days & (1 << DayBit(date.DayOfWeek))) == 0 || !TryParseTime(w.From, out var from)) continue;
                var start = date + from;
                if (start > local && (best is null || start < best)) best = start;
            }
        }
        return best;
    }

    /// <summary>«todos los días», «de lunes a viernes», «sábados y domingos», «lun, mié, vie».</summary>
    public static string DescribeDays(int days)
    {
        days &= AllDays;
        return days switch
        {
            AllDays => "todos los días",
            Weekdays => "de lunes a viernes",
            Weekend => "sábados y domingos",
            0 => "ningún día",
            _ => string.Join(", ", Enumerable.Range(0, 7).Where(i => (days & (1 << i)) != 0).Select(i => Short[i])),
        };
    }

    /// <summary>«de 00:00 a 08:00, todos los días» o «todo el día, de lunes a viernes».</summary>
    public static string Describe(ScheduleWindow w)
    {
        var hours = TryParseTime(w.From, out var from) && TryParseTime(w.To, out var to) && (from == to || from == TimeSpan.Zero && to == TimeSpan.FromHours(24))
            ? "todo el día"
            : $"de {w.From} a {w.To}";
        var limit = w.LimitKBps > 0 ? $", máx. {w.LimitKBps.ToString("N0", Es)} KB/s" : "";
        return $"{hours}, {DescribeDays(w.Days)}{limit}";
    }

    /// <summary>Cuándo vuelve a descargar: «a las 00:00», «mañana a las 00:00» o «el sábado a las 09:00».</summary>
    public static string DescribeNext(DateTime next, DateTime local)
    {
        var hour = next.ToString("HH:mm", Es);
        if (next.Date == local.Date) return $"a las {hour}";
        if (next.Date == local.Date.AddDays(1)) return $"mañana a las {hour}";
        return $"el {next.ToString("dddd", Es)} a las {hour}";
    }

    /// <summary>Motivo para «las descargas esperan» fuera del horario.</summary>
    public static string HoldReason(DownloadSettings s, ScheduleState state, DateTime local)
    {
        var windows = string.Join("; ", s.Schedule.Select(Describe));
        var next = state.NextStart is { } n ? $" Siguen solas {DescribeNext(n, local)}." : "";
        return $"Fuera del horario de descargas ({windows}): las colas de descarga esperan.{next} Las tareas de disco siguen.";
    }
}
