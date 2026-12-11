using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts.Series;
using Koma.Manga.Views.ViewModels;
using Koma.Series.Views;
using Koma.UI.Services;
using Microsoft.Extensions.Logging;

namespace Koma.App.Shell;

/// <summary>Un episodio de «Continuar viendo».</summary>
internal sealed record WatchingItem(ContinueItem Item)
{
    public string Title => Item.SeriesTitle;
    public string Episode => $"T{Item.Season}E{Item.Number}" + (string.IsNullOrWhiteSpace(Item.EpisodeTitle) ? "" : $" · {Item.EpisodeTitle}");
    public string Progress => $"{Item.Watched} de {Item.Available} vistos";
    public string? PosterPath => Item.PosterPath;
    public bool CanPlay => Item.HasFile;
}

/// <summary>
/// El lado Series de Inicio común (koma-demo.html › Inicio): la viñeta «Continuar viendo» y lo que suma a «Esta semana»
/// (estrenos de la semana) y a «Koma en números» (episodios vistos). Va dentro del Inicio de Manga
/// (<see cref="HomeViewModel.Companion"/>). Si no hay series.db no arranca el módulo Series solo por Inicio.
/// </summary>
internal sealed partial class SeriesHomeCompanion(ISeriesService series, INavigationService navigation, IToastService toasts, Func<bool> hasSeriesData,
    ILogger log) : ObservableObject, IHomeCompanion
{
    public const int ContinueCount = 5;

    public ObservableCollection<WatchingItem> Watching { get; } = [];

    [ObservableProperty]
    public partial bool HasWatching { get; private set; }

    /// <summary>Texto cuando no hay nada que seguir viendo (o Series no respondió).</summary>
    [ObservableProperty]
    public partial string EmptyText { get; private set; } = "Estás al día.";

    public async Task<HomeCompanionData> LoadAsync(DateOnly monday, CancellationToken cancellationToken = default)
    {
        if (!hasSeriesData())
        {
            Show([]);
            EmptyText = "Añade series o anime en Series › Catálogo para verlos aquí.";
            return new HomeCompanionData([], []);
        }
        try
        {
            var dashboard = await series.GetDashboardAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
            Show(dashboard.Continue.Take(ContinueCount).Select(c => new WatchingItem(c)));
            EmptyText = "Estás al día.";
            var calendar = await series.GetCalendarAsync(monday, monday.AddDays(6), null, cancellationToken).WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
            var week = calendar.Episodes.Where(e => e.AirDate is not null)
                .Select(e => new HomeWeekEntry(e.AirDate!.Value, new WeekEvent(e.SeriesTitle, $"T{e.Season}E{e.Number} · estreno", "good", null,
                    SeriesViews.DetailKey, e.SeriesId)))
                .ToList();
            HomeNumber[] numbers = [new(dashboard.Kpis.EpisodesWatched.ToString("N0", CultureInfo.CurrentCulture), "episodios vistos", "Ver")];
            return new HomeCompanionData(week, numbers);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogInformation(e, "Inicio: el módulo Series no respondió");
            Show([]);
            EmptyText = "El módulo Series no respondió: «Continuar viendo» vuelve al recargar Inicio.";
            return new HomeCompanionData([], []);
        }
    }

    private void Show(IEnumerable<WatchingItem> items)
    {
        Watching.Clear();
        foreach (var i in items) Watching.Add(i);
        HasWatching = Watching.Count > 0;
    }

    [RelayCommand]
    private void Open(WatchingItem? item)
    {
        if (item is not null) navigation.NavigateTo(SeriesViews.DetailKey, item.Item.SeriesId);
    }

    [RelayCommand]
    private void GoCatalog() => navigation.NavigateTo(SeriesViews.CatalogKey);

    /// <summary>▶ Reproducir: abre el archivo del episodio en el reproductor externo (no lo marca como visto, D-04).</summary>
    [RelayCommand]
    private async Task PlayAsync(WatchingItem? item)
    {
        if (item is null) return;
        try
        {
            var r = await series.PlayEpisodeAsync(item.Item.EpisodeId);
            if (r.Started) toasts.Show($"Reproduciendo «{item.Title}» en el reproductor externo", ToastKind.Info);
            else toasts.ShowError(r.Message ?? "No se pudo abrir el reproductor.");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            toasts.ShowError(e.Message);
        }
    }
}
