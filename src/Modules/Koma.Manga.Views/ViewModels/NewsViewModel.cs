using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts;
using Koma.Contracts.Manga;
using Koma.UI.Services;

namespace Koma.Manga.Views.ViewModels;

/// <summary>
/// Novedades: capítulos nuevos de las series que se siguen, con «Buscar ahora» (el avance
/// llega por notificación), descargar o descartar por serie o todo, y cómo se buscan (avisar, poner en cola solo o nada).
/// </summary>
public sealed partial class NewsViewModel(MangaViewsContext context) : MangaPageViewModel(context)
{
    public ObservableCollection<HomeNewsItem> Items { get; } = [];

    public IReadOnlyList<FilterOption<string>> ModeOptions { get; } =
        [new("Avisar", "notify"), new("Poner en cola solo", "download"), new("No buscar", "off")];

    public IReadOnlyList<int> HoursOptions { get; } = [1, 2, 3, 6, 12, 24];

    [ObservableProperty]
    public partial bool IsChecking { get; private set; }

    [ObservableProperty]
    public partial string? CheckStatus { get; private set; }

    [ObservableProperty]
    public partial string Mode { get; set; } = "notify";

    [ObservableProperty]
    public partial int Hours { get; set; } = 6;

    private bool _loadingSettings;

    public bool IsEmpty => Items.Count == 0;
    public int NewCount => Items.Sum(i => i.Series.Items.Count);
    public string DownloadAllLabel => $"Descargar todo ({MangaFormat.Number(NewCount)})";

    protected override async Task OnLoadAsync(object? parameter)
    {
        await ReloadAsync();
        var settings = await Discover.GetNewsSettingsAsync();
        _loadingSettings = true;
        try
        {
            Mode = settings.Mode;
            Hours = settings.Hours;
        }
        finally { _loadingSettings = false; }
    }

    private async Task ReloadAsync()
    {
        var news = await Discover.GetNewsAsync();
        Items.Clear();
        foreach (var n in news) Items.Add(new HomeNewsItem(n));
        Notify();
    }

    private void Notify()
    {
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(NewCount));
        OnPropertyChanged(nameof(DownloadAllLabel));
    }

    [RelayCommand]
    private async Task CheckAsync()
    {
        if (IsChecking) return;
        IsChecking = true;
        CheckStatus = "Buscando novedades…";
        try
        {
            MangaNewsCheck? check = null;
            if (!await TryAsync(async () => check = await Discover.CheckNewsAsync())) return;
            CheckStatus = $"{MangaFormat.Plural(check!.NewChapters, "capítulo nuevo", "capítulos nuevos")} en {MangaFormat.Plural(check.Series, "serie", "series")}"
                          + (check.Queued > 0 ? $" · {check.Queued} a la cola" : "")
                          + (check.Problems.Count > 0 ? $" · {MangaFormat.Plural(check.Problems.Count, "problema", "problemas")}" : "");
            await TryAsync(ReloadAsync);
        }
        finally { IsChecking = false; }
    }

    [RelayCommand]
    private async Task DownloadAsync(HomeNewsItem? item)
    {
        if (item is null || item.IsQueued) return;
        MangaEnqueueResult? result = null;
        if (!await TryAsync(async () => result = await Discover.DownloadNewsAsync(item.SeriesId))) return;
        item.IsQueued = true;
        if (result is not null) ShowEnqueued(result, item.Title);
    }

    [RelayCommand]
    private async Task DownloadAllAsync()
    {
        var pending = Items.Where(i => !i.IsQueued).ToList();
        if (pending.Count == 0) return;
        var added = 0;
        foreach (var item in pending)
            if (await TryAsync(async () => added += (await Discover.DownloadNewsAsync(item.SeriesId))?.Added ?? 0)) item.IsQueued = true;
        Toasts.Show($"{MangaFormat.Plural(added, "capítulo", "capítulos")} a la cola");
    }

    [RelayCommand]
    private async Task DismissAsync(HomeNewsItem? item)
    {
        if (item is null) return;
        if (!await TryAsync(() => Discover.DismissNewsAsync(item.SeriesId))) return;
        Items.Remove(item);
        Notify();
    }

    [RelayCommand]
    private async Task DismissAllAsync()
    {
        if (Items.Count == 0) return;
        if (!await Dialogs.ConfirmAsync("Descartar todas las novedades",
                $"Se descartan {MangaFormat.Plural(NewCount, "capítulo nuevo", "capítulos nuevos")}. No se descargan y dejan de aparecer aquí.", "Descartar")) return;
        if (!await TryAsync(() => Discover.DismissNewsAsync(null))) return;
        Items.Clear();
        Notify();
    }

    [RelayCommand]
    private void Open(HomeNewsItem? item)
    {
        if (item is not null) OpenSeries(item.SeriesId);
    }

    partial void OnModeChanged(string value) => SaveSettings();

    partial void OnHoursChanged(int value) => SaveSettings();

    private void SaveSettings()
    {
        if (!_loadingSettings) _ = TryAsync(() => Discover.SaveNewsSettingsAsync(new MangaNewsSettings(Mode, Hours)));
    }

    protected override void OnProgress(ProgressNotification n)
    {
        if (n.Operation != MangaOperations.News) return;
        if (n.Message is { } summary && (n.Total == 0 || n.Done >= n.Total))
        {
            CheckStatus = summary;
            if (IsVisible && !IsChecking) _ = TryAsync(ReloadAsync);
        }
        else if (n.Total > 0) CheckStatus = $"Buscando novedades… {n.Done} de {n.Total} series";
    }
}
