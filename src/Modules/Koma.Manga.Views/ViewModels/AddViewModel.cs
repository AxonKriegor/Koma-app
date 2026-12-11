using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts.Manga;
using Koma.UI.Services;

namespace Koma.Manga.Views.ViewModels;

/// <summary>
/// Añadir: se pega la URL de una ficha o de un capítulo, se analiza sin guardar
/// nada y se elige qué hacer. Si el sitio pidió una verificación anti-bot la fuente queda bloqueada: Koma no la evade y lo
/// explica (<see cref="IsBlocked"/>).
/// </summary>
public sealed partial class AddViewModel(MangaViewsContext context) : MangaPageViewModel(context)
{
    [ObservableProperty]
    public partial string Url { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSeries), nameof(HasChapter), nameof(IsBlocked), nameof(ErrorText), nameof(IsExisting), nameof(SeriesSummary),
        nameof(ChapterSummary), nameof(SourceName))]
    public partial MangaAnalysis? Analysis { get; private set; }

    [ObservableProperty]
    public partial bool IsAnalyzing { get; private set; }

    [ObservableProperty]
    public partial string RangeFrom { get; set; } = "";

    [ObservableProperty]
    public partial string RangeTo { get; set; } = "";

    [ObservableProperty]
    public partial string? SelectedScan { get; set; }

    public ObservableCollection<string> Scans { get; } = [];
    public ObservableCollection<string> Diagnostics { get; } = [];

    /// <summary>La portada de la ficha analizada en la caché del módulo (null mientras llega o si no se pudo).</summary>
    [ObservableProperty]
    public partial string? CoverPath { get; private set; }

    private readonly RemoteCoverLoader _covers = new(context.Discover, parallel: 1);
    private CancellationTokenSource _coverCts = new();

    private async Task LoadCoverAsync(MangaAnalysis analysis)
    {
        await _coverCts.CancelAsync();
        _coverCts.Dispose();
        _coverCts = new CancellationTokenSource();
        var ct = _coverCts.Token;
        CoverPath = null;
        if (analysis is not { SourceId: { } sourceId, Series: { CoverUrl: { Length: > 0 } cover } series }) return;
        var path = await _covers.LoadAsync(sourceId, cover, series.Url, ct);
        if (!ct.IsCancellationRequested) CoverPath = path;
    }

    public bool HasSeries => Analysis?.Series is not null;
    public bool HasChapter => Analysis?.Chapter is not null && Analysis.Series is null;
    public bool IsBlocked => Analysis?.Blocked == true;
    public bool IsExisting => Analysis?.ExistingSeriesId is not null;
    public string? SourceName => Analysis?.SourceName;

    public string? ErrorText => Analysis switch
    {
        null => null,
        { Blocked: true } a => $"{a.SourceName ?? "La fuente"} pidió una verificación anti-bot y queda en pausa; Koma no la evade. Ábrela en el navegador, pásala y pulsa «Probar» en Ajustes › Fuentes.",
        { Error: { } error } => error,
        _ => null,
    };

    public string SeriesSummary => Analysis?.Series is not { } s ? "" : string.Join(" · ", new[]
    {
        s.Type, s.Authors.Count > 0 ? string.Join(", ", s.Authors) : null, s.Genres.Count > 0 ? string.Join(", ", s.Genres.Take(5)) : null,
        MangaFormat.Plural(s.Chapters.Count, "capítulo", "capítulos"), MangaFormat.Plural(Scans.Count, "scan", "scans"),
    }.Where(x => !string.IsNullOrWhiteSpace(x)));

    public string ChapterSummary => Analysis?.Chapter is not { } c ? "" : string.Join(" · ", new[]
    {
        c.MangaTitle, c.Number is { } n ? $"Cap. {n}" : null, c.Scan, MangaFormat.Plural(c.Pages, "página", "páginas"),
    }.Where(x => !string.IsNullOrWhiteSpace(x)));

    /// <summary>Desde Explorar llega la URL de la obra: se analiza al entrar.</summary>
    protected override async Task OnLoadAsync(object? parameter)
    {
        if (parameter is string url && !string.IsNullOrWhiteSpace(url))
        {
            Url = url;
            await AnalyzeAsync();
        }
    }

    [RelayCommand]
    private async Task AnalyzeAsync()
    {
        var url = Url.Trim();
        if (url.Length == 0)
        {
            Toasts.ShowError("Pega la URL de una ficha o de un capítulo.");
            return;
        }
        IsAnalyzing = true;
        Analysis = null;
        Diagnostics.Clear();
        try
        {
            MangaAnalysis? result = null;
            if (!await TryAsync(async () => result = await Discover.AnalyzeUrlAsync(url))) return;
            Scans.Clear();
            if (result!.Series is { } s)
            {
                foreach (var g in s.Chapters.SelectMany(c => c.Versions).Select(v => v.Group).Where(g => !string.IsNullOrWhiteSpace(g))
                             .GroupBy(g => g!, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).Select(g => g.Key))
                    Scans.Add(g);
                var numbers = s.Chapters.Select(c => MangaFormat.ChapterValue(c.Number)).OfType<decimal>().ToList();
                RangeFrom = numbers.Count > 0 ? MangaFormat.ChapterText(numbers.Min()) : "";
                RangeTo = numbers.Count > 0 ? MangaFormat.ChapterText(numbers.Max()) : "";
            }
            SelectedScan = Scans.FirstOrDefault();
            foreach (var d in result.Diagnostics) Diagnostics.Add(d);
            Analysis = result;
            _ = LoadCoverAsync(result);
        }
        finally { IsAnalyzing = false; }
    }

    /// <summary>«Solo seguir»: guarda la ficha en Mis series sin poner nada en cola.</summary>
    [RelayCommand]
    private Task FollowAsync() => AddAsync(download: false);

    /// <summary>«Seguir y descargar»: guarda la ficha y pone en cola el rango elegido.</summary>
    [RelayCommand]
    private Task FollowAndDownloadAsync() => AddAsync(download: true);

    private async Task AddAsync(bool download)
    {
        if (Analysis?.Series is not { } series) return;
        decimal from = 0, to = 0;
        if (download && (!MangaFormat.TryParseChapter(RangeFrom, out from) || !MangaFormat.TryParseChapter(RangeTo, out to)))
        {
            Toasts.ShowError("Escribe el rango con números de capítulo.");
            return;
        }
        MangaAddResult? added = null;
        if (!await TryAsync(async () => added = await Discover.AddSeriesAsync(series.Url))) return;
        var title = series.Title ?? "la serie";
        if (download) await EnqueueRangeAsync(added!.SeriesId, title, from, to, SelectedScan);
        else Toasts.Show(added!.IsNew ? $"«{title}» añadida a la Biblioteca" : $"«{title}» ya estaba en la Biblioteca: ficha actualizada");
        Analysis = Analysis with { ExistingSeriesId = added.SeriesId };
    }

    [RelayCommand]
    private async Task DownloadChapterAsync()
    {
        if (Analysis?.Chapter is not { } chapter) return;
        MangaEnqueueResult? result = null;
        if (!await TryAsync(async () => result = await Downloads.EnqueueChapterUrlAsync(chapter.Url))) return;
        ShowEnqueued(result!, chapter.MangaTitle ?? "el capítulo");
    }

    [RelayCommand]
    private void OpenExisting()
    {
        if (Analysis?.ExistingSeriesId is { } id) OpenSeries(id);
    }

    [RelayCommand]
    private void GoToSources() => Context.Navigation.NavigateTo(MangaViews.SourcesKey);
}
