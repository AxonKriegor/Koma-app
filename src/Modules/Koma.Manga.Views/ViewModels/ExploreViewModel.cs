using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts.Manga;

namespace Koma.Manga.Views.ViewModels;

/// <summary>Un desplegable de los filtros de una fuente (tipo, demografía, estado, orden…).</summary>
public sealed partial class ExploreSelect(string key, IReadOnlyList<MangaFilterChoice> choices) : ObservableObject
{
    public string Key { get; } = key;
    public IReadOnlyList<MangaFilterChoice> Choices { get; } = choices;

    public string Label => Key switch
    {
        "type" => "Tipo", "demography" => "Demografía", "status" => "Estado", "order_item" or "orderItem" => "Orden",
        "order_dir" or "orderDir" => "Sentido", "filter_by" or "filterBy" => "Buscar en", "adult" or "erotic" => "Adultos", _ => Key,
    };

    [ObservableProperty]
    public partial MangaFilterChoice? Selected { get; set; }
}

/// <summary>Un género del catálogo: incluir, excluir o ninguno.</summary>
public sealed partial class ExploreGenre(MangaFilterChoice choice) : ObservableObject
{
    public MangaFilterChoice Choice { get; } = choice;

    [ObservableProperty]
    public partial bool IsIncluded { get; set; }
}

/// <summary>
/// Explorar: el catálogo de cada fuente con sus filtros y, en las que lo tienen (ZonaTMO:
/// sitemap), el índice completo. Una obra que ya está en la biblioteca abre su ficha; si no, va a Añadir con su URL.
/// </summary>
public sealed partial class ExploreViewModel(MangaViewsContext context) : MangaPageViewModel(context)
{
    public ObservableCollection<MangaExploreSource> Sources { get; } = [];
    public ObservableCollection<ExploreSelect> Selects { get; } = [];
    public ObservableCollection<ExploreGenre> Genres { get; } = [];
    public ObservableCollection<ExploreCard> Items { get; } = [];
    public ObservableCollection<MangaIndexHit> IndexHits { get; } = [];

    private readonly RemoteCoverLoader _covers = new(context.Discover);
    private CancellationTokenSource _coversCts = new();

    /// <summary>La fuente tiene filtros (desplegables o géneros): se muestra su fila.</summary>
    public bool HasFilters => Selects.Count > 0 || Genres.Count > 0;

    /// <summary>Hay géneros elegidos (muestra «Quitar filtros»).</summary>
    public bool HasGenreFilter => Genres.Any(g => g.IsIncluded);

    /// <summary>Cuántos géneros hay elegidos («Géneros · 3»), o vacío.</summary>
    public string GenreSummary => Genres.Count(g => g.IsIncluded) is var n and > 0 ? n.ToString(System.Globalization.CultureInfo.CurrentCulture) : "";

    /// <summary>Muestra u oculta la lista de géneros.</summary>
    [ObservableProperty]
    public partial bool ShowGenres { get; set; }

    /// <summary>Las portadas de una búsqueda anterior que todavía no llegaron ya no hacen falta.</summary>
    private CancellationToken RestartCovers()
    {
        _coversCts.Cancel();
        _coversCts.Dispose();
        _coversCts = new CancellationTokenSource();
        return _coversCts.Token;
    }

    private void AddCards(string sourceId, IEnumerable<MangaExploreItem> items, CancellationToken ct)
    {
        foreach (var item in items)
        {
            var card = new ExploreCard(item);
            Items.Add(card);
            if (item.Cover is { Length: > 0 } cover) _ = LoadCoverAsync(card, sourceId, cover, ct);
        }
    }

    private async Task LoadCoverAsync(ExploreCard card, string sourceId, string cover, CancellationToken ct)
    {
        // Referer: la ficha de la obra (algunas fuentes no sirven la imagen sin él).
        var path = await _covers.LoadAsync(sourceId, cover, card.Url, ct);
        if (!ct.IsCancellationRequested) card.CoverPath = path;
    }

    public override void OnNavigatedFrom()
    {
        base.OnNavigatedFrom();
        RestartCovers();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Unavailable), nameof(HasIndex), nameof(SearchPlaceholder))]
    public partial MangaExploreSource? Source { get; set; }

    [ObservableProperty]
    public partial string Query { get; set; } = "";

    [ObservableProperty]
    public partial int Page { get; private set; } = 1;

    [ObservableProperty]
    public partial bool HasNext { get; private set; }

    [ObservableProperty]
    public partial string? IndexText { get; private set; }

    /// <summary>«catalog» (catálogo con filtros) o «index» (índice completo de la fuente).</summary>
    [ObservableProperty]
    public partial string Mode { get; set; } = "catalog";

    public string? Unavailable => Source?.Unavailable;
    public bool HasIndex => Source?.HasIndex == true;
    public string SearchPlaceholder => $"Buscar en {Source?.Name ?? "la fuente"}…";

    private bool _loadingSource;

    protected override async Task OnLoadAsync(object? parameter)
    {
        if (Sources.Count > 0) return;
        foreach (var s in await Discover.GetExploreSourcesAsync()) Sources.Add(s);
        Source = Sources.FirstOrDefault(s => s.Unavailable is null) ?? Sources.FirstOrDefault();
    }

    partial void OnSourceChanged(MangaExploreSource? value)
    {
        if (value is not null) _ = TryAsync(() => LoadSourceAsync(value));
    }

    private async Task LoadSourceAsync(MangaExploreSource source)
    {
        _loadingSource = true;
        try
        {
            RestartCovers();
            Items.Clear();
            IndexHits.Clear();
            Selects.Clear();
            Genres.Clear();
            ShowGenres = false;
            OnPropertyChanged(nameof(HasFilters));
            OnPropertyChanged(nameof(HasGenreFilter));
            OnPropertyChanged(nameof(GenreSummary));
            Mode = "catalog";
            if (source.Unavailable is not null) return;
            var filters = await Discover.GetExploreFiltersAsync(source.Id);
            foreach (var (key, choices) in filters.Selects)
                Selects.Add(new ExploreSelect(key, choices) { Selected = choices.FirstOrDefault() });
            foreach (var g in filters.Genres) Genres.Add(new ExploreGenre(g));
            OnPropertyChanged(nameof(HasFilters));
            OnPropertyChanged(nameof(HasGenreFilter));
            OnPropertyChanged(nameof(GenreSummary));
            if (source.HasIndex)
            {
                var info = await Discover.GetIndexInfoAsync(source.Id);
                IndexText = IndexInfoText(info);
            }
            else IndexText = null;
        }
        finally { _loadingSource = false; }
        await BrowseAsync();
    }

    private static string IndexInfoText(MangaIndexInfo info) => info.FetchedAt is { } at
        ? $"Índice completo: {MangaFormat.Plural(info.Count, "serie", "series")} · {at.ToLocalTime():d MMM yyyy}"
        : "El índice completo todavía no se ha descargado.";

    /// <summary>La búsqueda con los filtros elegidos (los desplegables se reconocen por su clave).</summary>
    internal MangaExploreQuery BuildQuery(int page)
    {
        string? Pick(params string[] keys) => Selects.FirstOrDefault(s => keys.Contains(s.Key))?.Selected?.Value is { Length: > 0 } v ? v : null;
        var genres = Genres.Where(g => g.IsIncluded).Select(g => g.Choice.Value).ToList();
        return new MangaExploreQuery(
            Title: string.IsNullOrWhiteSpace(Query) ? null : Query.Trim(),
            FilterBy: Pick("filter_by", "filterBy"),
            Type: Pick("type"),
            Demography: Pick("demography"),
            Status: Pick("status"),
            OrderItem: Pick("order_item", "orderItem"),
            OrderDir: Pick("order_dir", "orderDir"),
            Genres: genres.Count > 0 ? genres : null,
            Page: page,
            Adult: Pick("adult", "erotic"));
    }

    [RelayCommand]
    private Task SearchAsync() => Mode == "index" ? SearchIndexAsync() : BrowseAsync();

    private async Task BrowseAsync()
    {
        if (Source is not { Unavailable: null } source || _loadingSource) return;
        Page = 1;
        MangaExplorePage? page = null;
        if (!await TryAsync(async () => page = await Discover.BrowseAsync(source.Id, BuildQuery(1)))) return;
        var ct = RestartCovers();
        Items.Clear();
        AddCards(source.Id, page!.Items, ct);
        HasNext = page.HasNext;
    }

    [RelayCommand]
    private async Task MoreAsync()
    {
        if (Source is not { Unavailable: null } source || !HasNext) return;
        MangaExplorePage? page = null;
        if (!await TryAsync(async () => page = await Discover.BrowseAsync(source.Id, BuildQuery(Page + 1)))) return;
        Page = page!.Page;
        AddCards(source.Id, page.Items, _coversCts.Token);
        HasNext = page.HasNext;
    }

    private async Task SearchIndexAsync()
    {
        if (Source is not { HasIndex: true } source) return;
        if (string.IsNullOrWhiteSpace(Query))
        {
            IndexHits.Clear();
            return;
        }
        IReadOnlyList<MangaIndexHit>? hits = null;
        if (!await TryAsync(async () => hits = await Discover.SearchIndexAsync(source.Id, Query.Trim()))) return;
        IndexHits.Clear();
        foreach (var h in hits!) IndexHits.Add(h);
    }

    [RelayCommand]
    private async Task RefreshIndexAsync()
    {
        if (Source is not { HasIndex: true } source) return;
        IndexText = "Descargando el índice completo…";
        MangaIndexInfo? info = null;
        if (await TryAsync(async () => info = await Discover.RefreshIndexAsync(source.Id))) IndexText = IndexInfoText(info!);
    }

    [RelayCommand]
    private void ToggleGenre(ExploreGenre? genre)
    {
        if (genre is null) return;
        genre.IsIncluded = !genre.IsIncluded;
        OnPropertyChanged(nameof(HasGenreFilter));
        OnPropertyChanged(nameof(GenreSummary));
        _ = BrowseAsync();
    }

    /// <summary>«Quitar filtros»: ningún género elegido.</summary>
    [RelayCommand]
    private void ClearGenres()
    {
        if (!HasGenreFilter) return;
        foreach (var g in Genres) g.IsIncluded = false;
        OnPropertyChanged(nameof(HasGenreFilter));
        OnPropertyChanged(nameof(GenreSummary));
        _ = BrowseAsync();
    }

    /// <summary>La «×» del buscador: vacía el texto y vuelve a buscar sin él.</summary>
    [RelayCommand]
    private Task ClearQueryAsync()
    {
        if (Query.Length == 0) return Task.CompletedTask;
        Query = "";
        return SearchAsync();
    }

    [RelayCommand]
    private void OpenItem(ExploreCard? card)
    {
        if (card is null) return;
        if (card.SeriesId is { } id) OpenSeries(id);
        else Context.Navigation.NavigateTo(MangaViews.AddKey, card.Url);
    }

    [RelayCommand]
    private void OpenHit(MangaIndexHit? hit)
    {
        if (hit is null) return;
        if (hit.SeriesId is { } id) OpenSeries(id);
        else Context.Navigation.NavigateTo(MangaViews.AddKey, hit.Url);
    }
}
