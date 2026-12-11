using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts;
using Koma.Contracts.Manga;

namespace Koma.Manga.Views.ViewModels;

/// <summary>Una opción de un desplegable (orden, etiqueta, género).</summary>
public sealed record FilterOption<T>(string Label, T Value);

/// <summary>
/// Mi Biblioteca o Listas (las dos raíces): todos los mangas, descargados o copiados a mano, cada uno con su ficha.
/// Tarjetas filtradas, ordenadas y paginadas por el módulo (riesgo R-16: 1.778 series), en cuadrícula, carrusel
/// (<c>CoverFlow</c>) o estante de lomos. Los filtros van por chips (estado de lectura, tipo), búsqueda, orden, etiqueta,
/// género y «solo con pendientes». Lo que se agrega desde el disco se copia a la carpeta de la biblioteca
/// (<see cref="ILibraryFiles"/>) y aparece solo, con su carátula de AniList.
/// </summary>
public sealed partial class LibraryViewModel : MangaPageViewModel
{
    public const int PageSize = 60;

    private HashSet<int> _withAnime = [];
    private int _version;
    private bool _stale = true;
    private bool _suspendReload;

    public LibraryViewModel(MangaViewsContext context, MangaRoot root) : base(context)
    {
        Root = root;
        Cards.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(IsEmpty));
            if (ViewMode == "shelf") RebuildShelf();
        };
    }

    public MangaRoot Root { get; }
    public bool IsReady => Root == MangaRoot.Ready;
    public string Title => IsReady ? "Listas" : "Mi Biblioteca";

    public string EmptyText => HasFilters ? "Ninguna serie coincide con los filtros." : IsReady
        ? "Todavía no hay series en Listas. Las terminadas se pasan desde su ficha («Mover a Listas»)."
        : "Tu biblioteca está vacía. Suelta aquí tus mangas (carpetas o cómics) o agrégalos con «Agregar carpeta…»; para bajar uno de una página, «Añadir».";

    public ObservableCollection<SeriesCardViewModel> Cards { get; } = [];

    public IReadOnlyList<FilterOption<MangaSeriesSort>> SortOptions { get; } =
    [
        new("Título", MangaSeriesSort.Title), new("Añadida", MangaSeriesSort.Added), new("Última descarga", MangaSeriesSort.LastDownload),
        new("Última lectura", MangaSeriesSort.LastRead), new("Pendientes", MangaSeriesSort.Pending), new("Tamaño", MangaSeriesSort.Size),
        new("Mi nota", MangaSeriesSort.Rating), new("Puntuación", MangaSeriesSort.Score),
    ];

    public ObservableCollection<FilterOption<int?>> TagOptions { get; } = [new("Todas las etiquetas", null)];
    public ObservableCollection<FilterOption<int?>> GenreOptions { get; } = [new("Todos los géneros", null)];

    [ObservableProperty]
    public partial string SearchText { get; set; } = "";

    /// <summary>Chip de estado de lectura: «all» o el nombre de <see cref="MangaReadStatus"/>.</summary>
    [ObservableProperty]
    public partial string StatusFilter { get; set; } = "all";

    /// <summary>Chip de tipo: «all» o el nombre de <see cref="MangaKind"/>.</summary>
    [ObservableProperty]
    public partial string KindFilter { get; set; } = "all";

    [ObservableProperty]
    public partial MangaSeriesSort Sort { get; set; } = MangaSeriesSort.Title;

    [ObservableProperty]
    public partial bool Descending { get; set; }

    [ObservableProperty]
    public partial bool OnlyPending { get; set; }

    [ObservableProperty]
    public partial int? TagId { get; set; }

    [ObservableProperty]
    public partial int? GenreId { get; set; }

    /// <summary>«grid», «carousel» o «shelf».</summary>
    [ObservableProperty]
    public partial string ViewMode { get; set; } = "grid";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Subtitle), nameof(HasMore), nameof(MoreText))]
    public partial int Total { get; private set; }

    /// <summary>Portada central del carrusel.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedCard))]
    public partial int SelectedIndex { get; set; }

    public SeriesCardViewModel? SelectedCard => SelectedIndex >= 0 && SelectedIndex < Cards.Count ? Cards[SelectedIndex] : null;

    public bool IsEmpty => !_stale && Cards.Count == 0;
    public bool HasMore => Cards.Count < Total;
    public string MoreText => $"Cargar más ({MangaFormat.Number(Total - Cards.Count)} restantes)";
    public string Subtitle => MangaFormat.Plural(Total, "serie", "series") + (IsReady ? " · terminadas y archivadas" : "");

    public bool HasFilters => !string.IsNullOrWhiteSpace(SearchText) || StatusFilter != "all" || KindFilter != "all" || OnlyPending
                              || TagId is not null || GenreId is not null;

    partial void OnSearchTextChanged(string value) => RequestReload();
    partial void OnStatusFilterChanged(string value) => RequestReload();
    partial void OnKindFilterChanged(string value) => RequestReload();
    partial void OnSortChanged(MangaSeriesSort value) => RequestReload();
    partial void OnDescendingChanged(bool value) => RequestReload();
    partial void OnOnlyPendingChanged(bool value) => RequestReload();
    partial void OnTagIdChanged(int? value) => RequestReload();
    partial void OnGenreIdChanged(int? value) => RequestReload();

    partial void OnViewModeChanged(string value)
    {
        if (value == "shelf") RebuildShelf();
    }

    public override void OnNavigatedTo(object? parameter)
    {
        // Al volver de la ficha no se pierde la posición: solo se relee si algo cambió mientras tanto.
        if (_stale || Cards.Count == 0) base.OnNavigatedTo(parameter);
    }

    protected override async Task OnLoadAsync(object? parameter)
    {
        if (TagOptions.Count == 1 && GenreOptions.Count == 1) await LoadFilterOptionsAsync();
        _withAnime = (await Context.Anime.GetLinksAsync()).Select(l => l.MangaSeriesId).ToHashSet();
        if (!IsReady) await PrepareLibraryAsync();
        await ReloadAsync();
    }

    private async Task LoadFilterOptionsAsync()
    {
        _suspendReload = true;
        try
        {
            foreach (var tag in (await Library.GetTagsAsync()).OrderBy(t => t.Order)) TagOptions.Add(new($"{tag.Name} ({tag.Count})", tag.Id));
            foreach (var genre in (await Library.GetGenresAsync()).OrderBy(g => g.Value, StringComparer.CurrentCultureIgnoreCase))
                GenreOptions.Add(new(genre.Value, genre.Key));
        }
        finally { _suspendReload = false; }
    }

    /// <summary>La consulta con los filtros actuales.</summary>
    internal MangaSeriesQuery BuildQuery(int offset, int count) => new(
        Root,
        string.IsNullOrWhiteSpace(SearchText) ? null : SearchText.Trim(),
        Sort,
        Descending,
        TagId,
        GenreId,
        StatusFilter != "all" && Enum.TryParse<MangaReadStatus>(StatusFilter, out var status) ? status : null,
        KindFilter != "all" && Enum.TryParse<MangaKind>(KindFilter, out var kind) ? kind : null,
        OnlyPending,
        ShowAdult: true,
        offset,
        count);

    private void RequestReload()
    {
        OnPropertyChanged(nameof(HasFilters));
        OnPropertyChanged(nameof(EmptyText));
        if (!_suspendReload) _ = TryAsync(ReloadAsync);
    }

    /// <summary>Vuelve a pedir la primera página (o tantas tarjetas como había, para no perder lo cargado).</summary>
    public async Task ReloadAsync()
    {
        var version = ++_version;
        var count = Math.Max(PageSize, Cards.Count);
        var page = await Library.GetSeriesPageAsync(BuildQuery(0, count));
        if (version != _version) return; // llegó una consulta más nueva mientras tanto
        _stale = false;
        Merge(page.Items, append: false);
        Total = page.Total;
    }

    [RelayCommand]
    private async Task LoadMoreAsync()
    {
        if (!HasMore) return;
        var version = _version;
        MangaPage<MangaSeriesCard>? page = null;
        if (!await TryAsync(async () => page = await Library.GetSeriesPageAsync(BuildQuery(Cards.Count, PageSize)))) return;
        if (version != _version) return;
        Merge(page!.Items, append: true);
        Total = page.Total;
    }

    /// <summary>Pone las tarjetas reutilizando las que ya estaban (mismo objeto, datos nuevos).</summary>
    private void Merge(IReadOnlyList<MangaSeriesCard> items, bool append)
    {
        var existing = Cards.ToDictionary(c => c.Id);
        var desired = append ? Cards.ToList() : [];
        foreach (var card in items)
        {
            if (existing.TryGetValue(card.Id, out var vm))
            {
                vm.Update(card);
                vm.HasAnime = _withAnime.Contains(card.Id);
                if (append) continue;
            }
            else vm = new SeriesCardViewModel(card, _withAnime.Contains(card.Id));
            desired.Add(vm);
        }
        CollectionSync.Sync(Cards, desired);
        if (SelectedIndex >= Cards.Count) SelectedIndex = Math.Max(0, Cards.Count - 1);
        OnPropertyChanged(nameof(SelectedCard));
        OnPropertyChanged(nameof(HasMore));
        OnPropertyChanged(nameof(MoreText));
        OnPropertyChanged(nameof(IsEmpty));
    }

    [RelayCommand]
    private void ClearFilters()
    {
        _suspendReload = true;
        try
        {
            SearchText = "";
            StatusFilter = "all";
            KindFilter = "all";
            OnlyPending = false;
            TagId = null;
            GenreId = null;
        }
        finally { _suspendReload = false; }
        RequestReload();
    }

    [RelayCommand]
    private void Open(SeriesCardViewModel? card)
    {
        if (card is not null) OpenSeries(card.Id);
    }

    [RelayCommand]
    private Task ContinueAsync(SeriesCardViewModel? card) => card is null ? Task.CompletedTask : ContinueSeriesAsync(card.Id);

    [RelayCommand]
    private void GoToAdd() => Context.Navigation.NavigateTo(MangaViews.AddKey);

    /// <summary>«↻ Actualizar catálogos»: consulta los proveedores de las series a la vista (de una en una, con su ritmo).</summary>
    [RelayCommand]
    private async Task SyncCatalogsAsync()
    {
        var ids = Cards.Select(c => c.Id).ToList();
        if (ids.Count == 0) return;
        if (!await Dialogs.ConfirmAsync("Actualizar catálogos",
                $"Se consultarán la fuente, MangaDex, MangaUpdates y AniList para {MangaFormat.Plural(ids.Count, "serie", "series")}, respetando el ritmo de cada uno. Puede tardar.",
                "Actualizar", danger: false)) return;
        var done = 0;
        foreach (var id in ids)
            if (await TryAsync(() => Library.SyncCatalogAsync(id))) done++;
        Toasts.Show($"Catálogo actualizado en {MangaFormat.Plural(done, "serie", "series")}");
    }

    protected override void OnProgress(ProgressNotification n)
    {
        switch (n.Operation)
        {
            case MangaOperations.LibraryChanged or MangaOperations.ChapterFinished or MangaOperations.QueueFinished or MangaOperations.QueuesChanged:
                if (IsVisible) _ = TryAsync(ReloadAsync);
                else _stale = true;
                break;
            case MangaOperations.Metadata when _fillingAniList && n.Total > 0:
                Busy = n.Done >= n.Total ? "" : $"Buscando en AniList ({n.Done + 1} de {n.Total}): {n.Message}";
                break;
        }
    }
}
