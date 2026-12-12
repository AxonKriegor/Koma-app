using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts.Series;

namespace Koma.Series.Views.ViewModels;

/// <summary>Una carátula del catálogo.</summary>
public sealed class SeriesCardItem(SeriesCard card, bool isAnime, int? aniListId = null)
{
    public SeriesCard Card { get; } = card;

    /// <summary>La obra de AniList enlazada (null si no lo está).</summary>
    public int? AniListId { get; } = aniListId;

    public string AniListMenuText => AniListId is null ? "Enlazar con AniList…" : "Cambiar el enlace de AniList…";
    public int Id => Card.Id;
    public string Title => Card.Title;
    public string? PosterPath => Card.PosterPath;
    public bool IsAnime { get; } = isAnime;
    public string KindText => IsAnime ? "Anime" : "Serie";

    public string Subtitle => string.Join(" · ", new[]
    {
        Card.FirstAirYear?.ToString(),
        Card.Genres.Count > 0 ? string.Join(", ", Card.Genres.Take(2)) : null,
    }.Where(s => !string.IsNullOrEmpty(s)));

    public int Percent => Card.Progress.Percent;
    public string ProgressText => $"{Card.Progress.Watched}/{Card.Progress.Available}";
    public string StatusText => SeriesFormat.Status(Card.Status);
    public string StatusKind => SeriesFormat.StatusKind(Card.Status);
    public bool HasLocalFiles => Card.LocalEpisodes > 0;
    public string LocalText => Card.LocalEpisodes == 1 ? "1 episodio en disco" : $"{Card.LocalEpisodes} episodios en disco";
}

public sealed record CatalogFilterOption(string Label, PersonalStatus? Status);

/// <summary>
/// Catálogo de series (koma-demo.html): carátulas con progreso sobre lo emitido, filtros por tipo
/// (anime o serie), estado y texto, altas desde TMDB o a mano, y búsqueda de las carátulas que faltan en AniList.
/// </summary>
public sealed partial class CatalogViewModel : SeriesPageViewModel
{
    public const string AllKinds = "Todos";
    public const string AnimeKind = "Anime";
    public const string SeriesKind = "Serie";

    public CatalogViewModel(SeriesViewsContext context) : base(context)
    {
        // Al terminar una tanda de carátulas (de aquí o de las series recién creadas) se vuelve a leer el catálogo.
        Context.Covers.Finished += () => _ = LoadAsync();
        Context.Covers.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CoverSearch.IsRunning)) OnPropertyChanged(nameof(CanSearchCovers));
        };
    }

    private IReadOnlyList<SeriesCardItem> _all = [];
    private Dictionary<int, int> _aniListIds = [];

    /// <summary>La búsqueda de carátulas en segundo plano (progreso y cancelar).</summary>
    public CoverSearch Covers => Context.Covers;

    /// <summary>Series sin carátula que AniList podría tener: anime o sin TMDB (las creadas desde carpetas).</summary>
    public IReadOnlyList<SeriesCardItem> MissingCovers => _all.Where(c => c.Card.PosterFile is null && (c.IsAnime || c.Card.TmdbId is null)).ToList();

    public bool CanSearchCovers => !Covers.IsRunning && MissingCovers.Count > 0;

    [RelayCommand]
    private void SearchCovers() => EnqueueCovers(MissingCovers, "No falta ninguna carátula.");

    /// <summary>Las que faltan entre las que se ven ahora (con el filtro o la búsqueda puestos).</summary>
    [RelayCommand]
    private void SearchShownCovers() => EnqueueCovers(MissingCovers.Where(Items.Contains).ToList(), "No falta ninguna carátula entre las series que se ven.");

    private void EnqueueCovers(IReadOnlyList<SeriesCardItem> series, string none)
    {
        if (series.Count == 0)
        {
            Context.Toasts.Show(none, Koma.UI.Services.ToastKind.Info);
            return;
        }
        Covers.Enqueue(series.Select(c => (c.Id, c.AniListId)));
    }

    public string MissingCoversMenuText => $"Bajar de AniList todas las carátulas que faltan ({MissingCovers.Count})";

    public string ShownCoversMenuText => $"Bajar las que faltan de las series que se ven ({MissingCovers.Count(Items.Contains)})";

    // ===================== Clic derecho en una serie =====================

    /// <summary>«Enlazar con AniList…»: el mismo diálogo de la ficha (al enlazar se baja la carátula si no tiene).</summary>
    [RelayCommand]
    private async Task LinkAniListAsync(SeriesCardItem? item)
    {
        if (item is null) return;
        var result = await Context.Dialogs.ShowAsync<AniListLinkResult>(new AniListLinkDialogViewModel(Context, item.Id, item.Card.OriginalTitle ?? item.Title));
        if (result is null) return;
        Context.Toasts.Show($"«{item.Title}» enlazada con AniList ({result.Title})");
        await LoadAsync();
    }

    /// <summary>Su carátula de AniList (con su enlace, o buscándola por el título). No pisa una que ya tenga.</summary>
    [RelayCommand]
    private void FindCover(SeriesCardItem? item)
    {
        if (item is null) return;
        if (item.Card.PosterFile is not null)
        {
            Context.Toasts.Show($"«{item.Title}» ya tiene carátula. Para cambiarla, «Cambiar carátula…».", Koma.UI.Services.ToastKind.Info);
            return;
        }
        Covers.Enqueue([(item.Id, item.AniListId)]);
    }

    [RelayCommand]
    private async Task ChangePosterAsync(SeriesCardItem? item)
    {
        if (item is null || Context.Dialogs.PickFile("Elegir la carátula", SeriesDetailViewModel.PosterFilter) is not { } file) return;
        if (!await TryAsync(() => Service.SetPosterAsync(item.Id, file))) return;
        Context.Toasts.Show("Carátula cambiada");
        await LoadAsync();
    }

    [RelayCommand]
    private void CancelCovers() => Covers.Cancel();

    public ObservableCollection<SeriesCardItem> Items { get; } = [];

    public IReadOnlyList<string> Kinds { get; } = [AllKinds, AnimeKind, SeriesKind];

    public IReadOnlyList<CatalogFilterOption> StatusOptions => AllStatusOptions;

    private static readonly IReadOnlyList<CatalogFilterOption> AllStatusOptions =
    [
        new("Todos los estados", null),
        new(SeriesFormat.Status(PersonalStatus.Watching), PersonalStatus.Watching),
        new(SeriesFormat.Status(PersonalStatus.Pending), PersonalStatus.Pending),
        new(SeriesFormat.Status(PersonalStatus.Paused), PersonalStatus.Paused),
        new(SeriesFormat.Status(PersonalStatus.Completed), PersonalStatus.Completed),
        new(SeriesFormat.Status(PersonalStatus.Dropped), PersonalStatus.Dropped),
    ];

    [ObservableProperty]
    public partial string Kind { get; set; } = AllKinds;

    [ObservableProperty]
    public partial CatalogFilterOption? StatusFilter { get; set; } = AllStatusOptions[0];

    [ObservableProperty]
    public partial string SearchText { get; set; } = "";

    [ObservableProperty]
    public partial int TotalCount { get; private set; }

    public bool IsEmpty => !IsBusy && LoadError is null && TotalCount == 0;

    public string CountText => Items.Count == TotalCount ? $"{TotalCount} series" : $"{Items.Count} de {TotalCount} series";

    partial void OnKindChanged(string value) => ApplyFilter();
    partial void OnStatusFilterChanged(CatalogFilterOption? value) => ApplyFilter();
    partial void OnSearchTextChanged(string value) => ApplyFilter();

    protected override async Task OnLoadAsync(object? parameter)
    {
        var cards = await Service.GetCatalogAsync();
        // Una serie enlazada con AniList es anime aunque sus metadatos no lo digan.
        IReadOnlyList<AniListLink> links;
        try { links = await Context.ExternalIds.GetAniListLinksAsync(); }
        catch (Exception) { links = []; }
        var linked = links.Select(l => l.SeriesId).ToHashSet();
        _aniListIds = links.DistinctBy(l => l.SeriesId).ToDictionary(l => l.SeriesId, l => l.AniListId);
        _all = cards.Select(c => new SeriesCardItem(c, c.IsAnime || linked.Contains(c.Id), _aniListIds.TryGetValue(c.Id, out var a) ? a : null))
            // Primero lo que se está viendo y lo último visto; después, por título.
            .OrderBy(c => c.Card.Status == PersonalStatus.Watching ? 0 : 1)
            .ThenByDescending(c => c.Card.LastWatchedAt ?? DateTime.MinValue)
            .ThenBy(c => c.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        TotalCount = _all.Count;
        // Sin series pero con vídeos escaneados: las propuestas esperan en Biblioteca de video.
        PendingProposals = TotalCount == 0 ? (await Service.GetProposalsAsync()).Count : 0;
        ApplyFilter();
        OnPropertyChanged(nameof(CanSearchCovers));
    }

    [ObservableProperty]
    public partial int PendingProposals { get; private set; }

    public string PendingText => PendingProposals == 1
        ? "Koma encontró 1 serie en tus carpetas de video."
        : $"Koma encontró {PendingProposals} series en tus carpetas de video.";

    partial void OnPendingProposalsChanged(int value) => OnPropertyChanged(nameof(PendingText));

    // IsEmpty depende de IsBusy: sin esto, el aviso de vacío no salía nunca (se calculaba mientras aún cargaba).
    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(IsBusy) or nameof(LoadError)) base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(IsEmpty)));
    }

    private void ApplyFilter()
    {
        var key = SeriesFormat.SearchKey(SearchText);
        var status = StatusFilter?.Status;
        Items.Clear();
        foreach (var item in _all)
        {
            if (Kind == AnimeKind && !item.IsAnime) continue;
            if (Kind == SeriesKind && item.IsAnime) continue;
            if (status is not null && item.Card.Status != status) continue;
            if (key.Length > 0 && !SeriesFormat.SearchKey(item.Title).Contains(key, StringComparison.Ordinal)
                && !SeriesFormat.SearchKey(item.Card.OriginalTitle).Contains(key, StringComparison.Ordinal)) continue;
            Items.Add(item);
        }
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(MissingCoversMenuText));
        OnPropertyChanged(nameof(ShownCoversMenuText));
    }

    [RelayCommand]
    private void SetKind(string kind) => Kind = kind;

    [RelayCommand]
    private Task RefreshAsync() => LoadAsync();

    [RelayCommand]
    private void Open(SeriesCardItem? item)
    {
        if (item is not null) Context.Navigation.NavigateTo(SeriesViews.DetailKey, item.Id);
    }

    [RelayCommand]
    private void GoToLibrary() => Context.Navigation.NavigateTo(SeriesViews.LibraryKey);

    [RelayCommand]
    private void OpenCinema() => Context.Navigation.NavigateTo(SeriesViews.CinemaKey);

    [RelayCommand]
    private async Task AddFromTmdbAsync()
    {
        var id = await Context.Dialogs.ShowAsync<int?>(new TmdbSearchDialogViewModel(Context, linkSeriesId: null, SearchText));
        if (id is int seriesId)
        {
            Context.Toasts.Show("Serie añadida desde TMDB");
            Context.Navigation.NavigateTo(SeriesViews.DetailKey, seriesId);
        }
    }

    [RelayCommand]
    private async Task AddManualAsync()
    {
        var id = await Context.Dialogs.ShowAsync<int?>(new NewSeriesDialogViewModel(Context, SearchText));
        if (id is int seriesId)
        {
            Context.Toasts.Show("Serie creada");
            Context.Navigation.NavigateTo(SeriesViews.DetailKey, seriesId);
        }
    }
}
