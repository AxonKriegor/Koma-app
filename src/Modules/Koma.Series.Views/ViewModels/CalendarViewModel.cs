using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts.Series;

namespace Koma.Series.Views.ViewModels;

/// <summary>Un episodio en el calendario.</summary>
/// <param name="Kind">«anime» o «serie» (el color de la leyenda).</param>
public sealed record CalendarEntryViewModel(int SeriesId, int EpisodeId, string Text, string Detail, string Kind, bool IsWatched, string? PosterPath);

public sealed class CalendarDayViewModel(DateOnly date, bool isToday, IReadOnlyList<CalendarEntryViewModel> entries)
{
    public DateOnly Date { get; } = date;
    public bool IsToday { get; } = isToday;
    public string DayName => SeriesFormat.DayName(Date);
    public string DateText => SeriesFormat.ShortDate(Date);
    public IReadOnlyList<CalendarEntryViewModel> Entries { get; } = entries;
    public bool IsEmpty => Entries.Count == 0;
}

/// <summary>
/// Calendario semanal de estrenos (koma-demo.html). Las fechas salen de series.db (a mano,
/// TMDB o AniList); para el anime enlazado se pide antes a AniList su calendario de emisión (<c>AiringSchedule</c>), que
/// actualiza las fechas en la base y aporta la hora exacta de cada emisión.
/// </summary>
public sealed partial class CalendarViewModel(SeriesViewsContext context) : SeriesPageViewModel(context)
{
    private readonly Dictionary<int, AniListAiringInfo> _airingByEpisode = [];
    private DateTime _airingCheckedAt = DateTime.MinValue;

    /// <summary>Cada cuánto se vuelve a preguntar a AniList al abrir la pantalla.</summary>
    public static readonly TimeSpan AiringRefreshEvery = TimeSpan.FromHours(1);

    public ObservableCollection<CalendarDayViewModel> Days { get; } = [];
    public ObservableCollection<CalendarEntryViewModel> NextDays { get; } = [];
    public ObservableCollection<CalendarEntryViewModel> Undated { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RangeText))]
    public partial DateOnly WeekStart { get; private set; }

    [ObservableProperty]
    public partial string? AiringNote { get; private set; }

    public string RangeText => $"Semana del {SeriesFormat.ShortDate(WeekStart)} al {SeriesFormat.ShortDate(WeekStart.AddDays(6))}";

    public bool HasUndated => Undated.Count > 0;

    public static DateOnly MondayOf(DateOnly day) => day.AddDays(-(((int)day.DayOfWeek + 6) % 7));

    protected override async Task OnLoadAsync(object? parameter)
    {
        if (WeekStart == default) WeekStart = MondayOf(Context.Today());
        if (DateTime.UtcNow - _airingCheckedAt > AiringRefreshEvery) await RefreshAiringCoreAsync();
        await LoadWeekAsync();
    }

    private async Task RefreshAiringCoreAsync()
    {
        IReadOnlyList<AniListLink> links;
        try { links = await Context.ExternalIds.GetAniListLinksAsync(); }
        catch (Exception) { links = []; }
        _airingCheckedAt = DateTime.UtcNow;
        if (links.Count == 0) { AiringNote = null; return; }
        try
        {
            var result = await Service.RefreshAiringAsync(links);
            _airingByEpisode.Clear();
            foreach (var a in result.Airing.Where(a => a.EpisodeId is not null)) _airingByEpisode[a.EpisodeId!.Value] = a;
            AiringNote = result.Failed > 0 ? $"AniList: {result.Errors.FirstOrDefault()}" : null;
        }
        catch (Exception e)
        {
            // Sin conexión el calendario sigue saliendo de las fechas guardadas.
            AiringNote = $"No se pudo consultar AniList ({e.Message}). Se muestran las fechas guardadas.";
        }
    }

    private async Task LoadWeekAsync()
    {
        var today = Context.Today();
        var data = await Service.GetCalendarAsync(WeekStart, WeekStart.AddDays(6));
        Days.Clear();
        for (var i = 0; i < 7; i++)
        {
            var day = WeekStart.AddDays(i);
            Days.Add(new CalendarDayViewModel(day, day == today, data.Episodes.Where(e => e.AirDate == day).Select(e => Entry(e, today)).ToList()));
        }
        NextDays.Clear();
        foreach (var e in data.NextDays) NextDays.Add(Entry(e, today, withDate: true));
        Undated.Clear();
        foreach (var e in data.Undated) Undated.Add(Entry(e, today));
        OnPropertyChanged(nameof(HasUndated));
    }

    private CalendarEntryViewModel Entry(EpisodeItem e, DateOnly today, bool withDate = false)
    {
        var anime = e.IsAnime || _airingByEpisode.ContainsKey(e.EpisodeId);
        var state = e.WatchedAt is not null ? "visto" : e.AirDate is { } d && d <= today ? "emitido" : e.AirDate is null ? "sin fecha" : "por emitir";
        if (_airingByEpisode.TryGetValue(e.EpisodeId, out var airing) && e.WatchedAt is null)
            state = $"{airing.AiringAt.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture)} · AniList";
        if (withDate && e.AirDate is { } date) state = $"{SeriesFormat.DayName(date)} {SeriesFormat.ShortDate(date)} · {state}";
        return new CalendarEntryViewModel(e.SeriesId, e.EpisodeId, $"{e.SeriesTitle} {SeriesFormat.Code(e.Season, e.Number)}", state,
            anime ? "anime" : "serie", e.WatchedAt is not null, e.PosterPath);
    }

    [RelayCommand]
    private async Task PreviousWeekAsync()
    {
        WeekStart = WeekStart.AddDays(-7);
        await LoadAsync();
    }

    [RelayCommand]
    private async Task NextWeekAsync()
    {
        WeekStart = WeekStart.AddDays(7);
        await LoadAsync();
    }

    [RelayCommand]
    private async Task ThisWeekAsync()
    {
        WeekStart = MondayOf(Context.Today());
        await LoadAsync();
    }

    /// <summary>Vuelve a preguntar a AniList aunque no haya pasado una hora.</summary>
    [RelayCommand]
    private async Task RefreshAiringAsync()
    {
        _airingCheckedAt = DateTime.MinValue;
        await LoadAsync();
    }

    [RelayCommand]
    private void Open(CalendarEntryViewModel? entry)
    {
        if (entry is not null) Context.Navigation.NavigateTo(SeriesViews.DetailKey, entry.SeriesId);
    }
}
