using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts.Manga;

namespace Koma.Manga.Views.ViewModels;

/// <summary>Un registro del historial de descargas.</summary>
public sealed record HistoryRow(MangaHistoryDto Item)
{
    public string Title => $"{Item.MangaTitle ?? Item.Url}" + (Item.ChapterNumber is { } n ? $" · Cap. {n}" : "");
    public string Detail => string.Join(" · ", new[]
    {
        Item.SourceId, Item.Group, Item.PageCount > 0 ? $"{Item.PagesOk}/{Item.PageCount} páginas" : null, Item.Bytes > 0 ? MangaFormat.Size(Item.Bytes) : null,
    }.Where(s => !string.IsNullOrWhiteSpace(s)));
    public string When => MangaFormat.Date(Item.CompletedAt ?? Item.StartedAt);
    public string StatusText => MangaFormat.DownloadStatus(Item.Status);
    public string StatusKind => MangaFormat.DownloadStatusKind(Item.Status);
}

/// <summary>Un chip de estado con su cuenta.</summary>
public sealed record HistoryFilter(string Label, string Key, int Count)
{
    public string Text => Count >= 0 ? $"{Label} ({MangaFormat.Number(Count)})" : Label;
}

/// <summary>
/// Historial: las descargas, paginadas y filtrables por estado y texto, y las lecturas
/// recientes (con «Abrir» en el lector).
/// </summary>
public sealed partial class HistoryViewModel(MangaViewsContext context) : MangaPageViewModel(context)
{
    public const int PageSize = 100;

    private int _version;

    public ObservableCollection<HistoryRow> Rows { get; } = [];
    public ObservableCollection<HistoryFilter> Filters { get; } = [];
    public ObservableCollection<MangaReadingEntry> Readings { get; } = [];

    /// <summary>«downloads» o «reading».</summary>
    [ObservableProperty]
    public partial string Section { get; set; } = "downloads";

    /// <summary>Chip de estado: «all» o el nombre de <see cref="MangaDownloadStatus"/>.</summary>
    [ObservableProperty]
    public partial string StatusFilter { get; set; } = "all";

    [ObservableProperty]
    public partial string Search { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMore))]
    public partial int Total { get; private set; }

    public bool HasMore => Rows.Count < Total;

    protected override async Task OnLoadAsync(object? parameter)
    {
        var counts = await Downloads.GetHistoryCountsAsync();
        Filters.Clear();
        Filters.Add(new("Todas", "all", counts.Values.Sum()));
        foreach (var s in new[] { MangaDownloadStatus.Completed, MangaDownloadStatus.Partial, MangaDownloadStatus.Failed, MangaDownloadStatus.Cancelled })
            Filters.Add(new(MangaFormat.DownloadStatus(s), s.ToString(), counts.GetValueOrDefault(s)));
        await ReloadAsync();
        var reading = await Library.GetReadingOverviewAsync(100, 1);
        Readings.Clear();
        foreach (var r in reading.Recent) Readings.Add(r);
    }

    internal MangaHistoryQuery BuildQuery(int offset) => new(
        StatusFilter != "all" && Enum.TryParse<MangaDownloadStatus>(StatusFilter, out var s) ? s : null,
        string.IsNullOrWhiteSpace(Search) ? null : Search.Trim(), offset, PageSize);

    [RelayCommand]
    private void SetStatus(string? key) => StatusFilter = string.IsNullOrEmpty(key) ? "all" : key;

    partial void OnStatusFilterChanged(string value) => _ = TryAsync(ReloadAsync);

    partial void OnSearchChanged(string value) => _ = TryAsync(ReloadAsync);

    private async Task ReloadAsync()
    {
        var version = ++_version;
        var page = await Downloads.GetHistoryAsync(BuildQuery(0));
        if (version != _version) return;
        Rows.Clear();
        foreach (var h in page.Items) Rows.Add(new HistoryRow(h));
        Total = page.Total;
    }

    [RelayCommand]
    private async Task MoreAsync()
    {
        if (!HasMore) return;
        MangaPage<MangaHistoryDto>? page = null;
        if (!await TryAsync(async () => page = await Downloads.GetHistoryAsync(BuildQuery(Rows.Count)))) return;
        foreach (var h in page!.Items) Rows.Add(new HistoryRow(h));
        Total = page.Total;
        OnPropertyChanged(nameof(HasMore));
    }

    [RelayCommand]
    private async Task DeleteAsync(HistoryRow? row)
    {
        if (row is null) return;
        if (!await Dialogs.ConfirmAsync("Borrar del historial", $"Se borra el registro «{row.Title}». El capítulo en disco no se toca.", "Borrar")) return;
        if (!await TryAsync(() => Downloads.DeleteHistoryAsync(row.Item.Id))) return;
        Rows.Remove(row);
        Total--;
    }

    [RelayCommand]
    private void OpenSeriesOf(HistoryRow? row)
    {
        if (row?.Item.SeriesId is { } id) OpenSeries(id);
    }

    [RelayCommand]
    private async Task OpenReadingAsync(MangaReadingEntry? entry)
    {
        if (entry is null) return;
        MangaReadTarget? target = null;
        if (!await TryAsync(async () => target = await Library.ResolveChapterAsync(entry.LocalChapterId))) return;
        await OpenTargetAsync(entry.Finished ? target! with { StartPage = 1 } : target!);
    }
}
