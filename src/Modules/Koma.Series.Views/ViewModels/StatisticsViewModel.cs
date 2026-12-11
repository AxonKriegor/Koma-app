using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts.Series;
using Koma.UI.Controls;

namespace Koma.Series.Views.ViewModels;

public sealed record PeriodOption(string Label, int? Months);

/// <summary>Una fila de una clasificación (géneros, series), con la fracción de la barra respecto a la primera.</summary>
public sealed record RankedRow(string Label, string Value, double Fraction);

public sealed record SeasonProgressRow(string SeriesTitle, string Seasons, int Percent);

/// <summary>
/// Estadísticas de reproducción: episodios por mes, géneros, series más vistas, actividad
/// diaria y progreso por temporada. El tiempo es <b>estimado</b> por la duración de cada episodio; el <b>medido</b> solo
/// existe si el reproductor lo informa (con un reproductor externo, nunca), y la pantalla lo dice.
/// </summary>
public sealed partial class StatisticsViewModel(SeriesViewsContext context) : SeriesPageViewModel(context)
{
    public IReadOnlyList<PeriodOption> Periods { get; } =
    [
        new("3 meses", 3), new("6 meses", 6), new("12 meses", 12), new("Todo", null),
    ];

    [ObservableProperty]
    public partial PeriodOption? Period { get; set; }

    [ObservableProperty]
    public partial StatisticsData? Data { get; private set; }

    [ObservableProperty]
    public partial IReadOnlyList<ChartPoint> Months { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<HeatDay> Daily { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<RankedRow> Genres { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<RankedRow> TopSeries { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<SeasonProgressRow> SeasonProgress { get; private set; } = [];

    public string EpisodesText => Data?.Result.Episodes.ToString() ?? "—";
    public string EstimatedText => Data is { } d ? SeriesFormat.Hours(d.Result.EstimatedMinutes) : "—";
    public string MeasuredText => Data is { } d && d.Result.SessionsWithMeasuredTime > 0 ? SeriesFormat.Hours(d.Result.MeasuredMinutes) : "—";
    public string PerWeekText => Data is { } d ? SeriesFormat.Number(d.Result.EpisodesPerWeek) : "—";
    public string FinishedText => Data?.Result.SeriesFinished.Count.ToString() ?? "—";
    public string RangeText => Data is { } d ? $"Del {SeriesFormat.Date(d.Result.From)} al {SeriesFormat.Date(d.Result.To)}" : "";

    /// <summary>Aviso de cobertura: cuántos episodios no tienen duración y cuántas sesiones no tienen tiempo medido.</summary>
    public string? CoverageNote => Data?.Result is not { IsTimeIncomplete: true } r ? null : string.Join(" ", new[]
    {
        r.EpisodesWithoutRuntime > 0 ? $"{r.EpisodesWithoutRuntime} episodios vistos no tienen duración y no suman tiempo." : null,
        r.Sessions > r.SessionsWithMeasuredTime ? $"{r.Sessions - r.SessionsWithMeasuredTime} de {r.Sessions} sesiones no tienen tiempo medido (el reproductor externo no lo informa)." : null,
    }.Where(s => s is not null));

    partial void OnPeriodChanged(PeriodOption? value)
    {
        if (value is not null && Data is not null) _ = LoadAsync();
    }

    protected override async Task OnLoadAsync(object? parameter)
    {
        Period ??= Periods[2];
        var data = await Service.GetStatisticsAsync(Period.Months);
        var r = data.Result;
        Months = r.Months.Select(m => new ChartPoint(SeriesFormat.MonthName(m.Year, m.Month), m.Episodes,
            $"{SeriesFormat.MonthName(m.Year, m.Month)} {m.Year}: {m.Episodes} episodios · {SeriesFormat.Hours(m.EstimatedMinutes)}", m.EstimatedMinutes / 60.0)).ToList();
        Daily = r.Daily.Select(d => new HeatDay(d.Day, d.Episodes, $"{SeriesFormat.Date(d.Day)}: {d.Episodes} episodios")).ToList();
        Genres = Rank(r.Genres);
        TopSeries = Rank(r.TopSeries);
        SeasonProgress = data.SeasonProgress.Select(s => new SeasonProgressRow(s.SeriesTitle,
            string.Join("  ", s.Seasons.Select(x => $"T{x.Season} {x.Percent} %")),
            s.Seasons.Sum(x => x.Available) is var a and > 0 ? (int)Math.Floor(s.Seasons.Sum(x => x.Watched) * 100.0 / a) : 0)).ToList();
        Data = data;
        OnPropertyChanged(nameof(EpisodesText));
        OnPropertyChanged(nameof(EstimatedText));
        OnPropertyChanged(nameof(MeasuredText));
        OnPropertyChanged(nameof(PerWeekText));
        OnPropertyChanged(nameof(FinishedText));
        OnPropertyChanged(nameof(RangeText));
        OnPropertyChanged(nameof(CoverageNote));
    }

    private static IReadOnlyList<RankedRow> Rank(IReadOnlyList<RankedValue> values)
    {
        // La barra mide el tiempo; si ningún episodio tiene duración, los episodios.
        var byMinutes = values.Any(v => v.Minutes > 0);
        double Key(RankedValue v) => byMinutes ? v.Minutes : v.Episodes;
        var max = values.Count == 0 ? 0 : values.Max(Key);
        return values.Take(8).Select(v => new RankedRow(v.Label,
            v.Minutes > 0 ? $"{SeriesFormat.Hours(v.Minutes)} · {v.Episodes} ep." : $"{v.Episodes} ep.",
            max == 0 ? 0 : Key(v) / max)).ToList();
    }

    [RelayCommand]
    private Task RefreshAsync() => LoadAsync();
}
