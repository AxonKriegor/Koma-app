using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts;
using Koma.Contracts.Manga;
using Koma.UI.Services;

namespace Koma.Manga.Views.ViewModels;

/// <summary>Pestañas de la ficha (las de koma-demo.html › obra).</summary>
public enum SeriesDetailTab { Chapters, Story, Anime, Catalog, Rules }

/// <summary>Parámetro de navegación de la ficha con la pestaña que se abre («Ver la historia» desde Inicio).</summary>
public sealed record SeriesDetailRequest(int SeriesId, SeriesDetailTab Tab = SeriesDetailTab.Chapters);

/// <summary>
/// Ficha de una serie (sobre los contratos de Koma), con pestañas: Capítulos (chips con los
/// cinco estados de D-10 y «en cola», por tomos), Línea de la historia (con los tramos del anime), Anime (si hay uno
/// enlazado), Catálogo de capítulos y Reglas (Taller por serie). Está dividida en partes: capítulos, historia y anime,
/// catálogo, reglas.
/// </summary>
public sealed partial class SeriesDetailViewModel(MangaViewsContext context) : MangaPageViewModel(context)
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDetail), nameof(Title), nameof(Subtitle), nameof(ContinueLabel), nameof(HasContinue), nameof(KindText),
        nameof(PublicationText), nameof(HasKind), nameof(HasPublication), nameof(IsReady), nameof(MoveLabel), nameof(IsMerged), nameof(MergedText),
        nameof(Synopsis), nameof(CanTranslate), nameof(IsLocal), nameof(CanRefreshFromSource))]
    public partial MangaSeriesDetail? Detail { get; private set; }

    [ObservableProperty]
    public partial SeriesDetailTab SelectedTab { get; set; } = SeriesDetailTab.Chapters;

    public int SeriesId { get; private set; }
    public bool HasDetail => Detail is not null;
    public string Title => Detail?.Title ?? "";
    public string KindText => Detail is null ? "" : MangaFormat.Kind(Detail.Kind);
    public string PublicationText => Detail is null ? "" : MangaFormat.Publication(Detail.Status);

    /// <summary>Hay tipo y estado de publicación que mostrar (una serie sin fuente ni metadatos no los tiene: sin etiqueta vacía).</summary>
    public bool HasKind => KindText.Length > 0;
    public bool HasPublication => PublicationText.Length > 0;

    /// <summary>Algún capítulo tiene nombre; si ninguno lo tiene, la lista no repite «Sin nombre» en todas las filas.</summary>
    public bool AnyChapterTitle => Chips.Any(c => c.HasTitle);
    public bool IsReady => Detail?.Root == MangaRoot.Ready;
    public string MoveLabel => IsReady ? "Devolver a la Biblioteca" : "Mover a Listas";
    public bool IsMerged => Detail?.Feeders > 0;
    public string MergedText => Detail is null ? "" : $"Fusionada · {Detail.Feeders + 1} fuentes";
    public string? Synopsis => Detail?.Synopsis ?? Detail?.MetaSynopsis;

    /// <summary>La sinopsis está en inglés (la de AniList lo está siempre): se ofrece «Traducir».</summary>
    public bool CanTranslate => Koma.Contracts.TextLanguage.IsEnglish(Synopsis);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TranslateText))]
    public partial bool IsTranslating { get; private set; }

    public string TranslateText => IsTranslating ? "Traduciendo…" : "Traducir al español";

    [RelayCommand]
    private async Task TranslateSynopsisAsync()
    {
        if (Detail is null || IsTranslating) return;
        IsTranslating = true;
        try
        {
            if (!await TryAsync(() => Library.TranslateSynopsisAsync(SeriesId))) return;
            await TryAsync(ReloadDetailAsync);
            Toasts.Show("Sinopsis traducida");
        }
        finally
        {
            IsTranslating = false;
        }
    }

    public string Subtitle => Detail is null ? "" : string.Join(" · ", new[]
    {
        Detail.Authors, Detail.MetaYearStart?.ToString(System.Globalization.CultureInfo.InvariantCulture),
        Detail.Genres.Count > 0 ? string.Join(", ", Detail.Genres) : null,
    }.Where(s => !string.IsNullOrWhiteSpace(s)));

    public bool HasContinue => Detail?.Continue is not null;

    public string ContinueLabel => Detail?.Continue is not { } c ? "" : c.Kind switch
    {
        MangaContinueKind.Resume => $"Continuar cap. {c.Number}" + (c.Page is { } p ? $" · pág. {p}" : ""),
        MangaContinueKind.Next => $"Leer cap. {c.Number}",
        _ => $"Empezar por el cap. {c.Number}",
    };

    /// <summary>Lo que cuenta la cabecera: leídos, en disco, en la fuente, publicados.</summary>
    public IReadOnlyList<HomeNumber> Facts { get; private set; } = [];

    public override void OnNavigatedTo(object? parameter)
    {
        switch (parameter)
        {
            case SeriesDetailRequest request:
                SelectedTab = request.Tab;
                Open(request.SeriesId);
                break;
            case int id:
                if (id != SeriesId) SelectedTab = SeriesDetailTab.Chapters;
                Open(id);
                break;
            default:
                if (SeriesId > 0) Open(SeriesId);
                break;
        }
    }

    /// <summary>
    /// Otra serie: se carga entera. La misma (al volver del lector, por ejemplo): se refrescan en su sitio la cabecera y los
    /// capítulos, sin rehacer la lista ni perder lo abierto o cerrado.
    /// </summary>
    private void Open(int id)
    {
        if (id == SeriesId && Detail is not null && LoadError is null) _ = RefreshReadingAsync();
        else base.OnNavigatedTo(id);
    }

    private bool _refreshing, _refreshAgain;

    /// <summary>Relee la cabecera («Continuar») y los capítulos; si llega otro aviso mientras tanto, se relee una vez más al terminar.</summary>
    internal async Task RefreshReadingAsync()
    {
        if (_refreshing)
        {
            _refreshAgain = true;
            return;
        }
        _refreshing = true;
        try
        {
            do
            {
                _refreshAgain = false;
                await TryAsync(async () =>
                {
                    await ReloadDetailAsync();
                    await RefreshChaptersAsync();
                });
            }
            while (_refreshAgain);
        }
        finally { _refreshing = false; }
    }

    protected override async Task OnLoadAsync(object? parameter)
    {
        if (parameter is int id) SeriesId = id;
        var detail = await Library.GetSeriesDetailAsync(SeriesId);
        if (detail is null)
        {
            Detail = null;
            LoadError = "Esta serie ya no está en la biblioteca.";
            return;
        }
        Detail = detail;
        _chapters = await ChapterPicker.LoadAllAsync(Library, SeriesId);
        Catalog = await Library.GetCatalogAsync(SeriesId, 0, WhereNext.CatalogPage);
        BuildChips();
        LoadRules(detail);
        await LoadAnimeAsync(detail);
        UpdateFacts();
    }

    private void UpdateFacts()
    {
        if (Detail is null) return;
        var read = Chips.Count(c => c.State == CatalogChapterState.Read);
        var onDisk = Chips.Count(c => c.IsOnDisk);
        // Una serie de tu biblioteca (sin fuente) no tiene «en la fuente» (sería repetir «en disco»), y «publicados» solo
        // si se sabe (por los metadatos); con fuente van siempre las cuatro cifras.
        var facts = new List<HomeNumber> { new(MangaFormat.Number(read), "leídos"), new(MangaFormat.Number(onDisk), "en disco") };
        if (!IsLocal) facts.Add(new(Catalog?.LatestInSource ?? MangaFormat.Number(Detail.Chapters), $"en {Detail.SourceName}"));
        if (!IsLocal || Catalog?.LatestPublished is not null) facts.Add(new(Catalog?.LatestPublished ?? "—", "publicados"));
        Facts = facts;
        OnPropertyChanged(nameof(Facts));
        OnPropertyChanged(nameof(AnyChapterTitle));
        NotifyIncomplete();

        // Lo leído de la serie: los capítulos terminados más lo que va de los que están a medias.
        var started = Chips.Where(c => c.State != CatalogChapterState.Read).Sum(c => c.Progress / 100);
        SeriesReadPercent = Chips.Count == 0 ? 0 : 100.0 * (read + started) / Chips.Count;
        SeriesReadText = $"{MangaFormat.Number(read)} de {MangaFormat.Number(Chips.Count)} capítulos leídos · {SeriesReadPercent:0} %";
        HasSeriesRead = onDisk > 0;
    }

    [ObservableProperty]
    public partial double SeriesReadPercent { get; private set; }

    [ObservableProperty]
    public partial string SeriesReadText { get; private set; } = "";

    /// <summary>Hay algo en disco: tiene sentido la barra de lo leído.</summary>
    [ObservableProperty]
    public partial bool HasSeriesRead { get; private set; }

    /// <summary>Vuelve a leer la cabecera (tras cambiar reglas, portada, Listas…).</summary>
    private async Task ReloadDetailAsync()
    {
        if (await Library.GetSeriesDetailAsync(SeriesId) is { } detail) Detail = detail;
    }

    // ===================== Acciones de la cabecera =====================

    [RelayCommand]
    private Task ContinueAsync() => Detail?.Continue is { } c ? OpenChapterAsync(SeriesId, c.Number, c.Page) : Task.CompletedTask;

    [RelayCommand]
    private async Task RefreshSeriesAsync()
    {
        MangaAddResult? result = null;
        if (!await TryAsync(async () => result = await Library.RefreshSeriesAsync(SeriesId))) return;
        Toasts.Show(result!.NewChapters + result.NewVersions == 0 ? "La ficha ya estaba al día."
            : $"{MangaFormat.Plural(result.NewChapters, "capítulo nuevo", "capítulos nuevos")} y {MangaFormat.Plural(result.NewVersions, "versión nueva", "versiones nuevas")}");
        await LoadAsync(SeriesId);
    }

    [RelayCommand]
    private async Task MoveRootAsync()
    {
        if (Detail is null) return;
        var toReady = !IsReady;
        if (!await Dialogs.ConfirmAsync(toReady ? "Mover a Listas" : "Devolver a la Biblioteca",
                toReady ? $"«{Title}» pasará a Listas: sus capítulos se mueven a la carpeta de Listas en el carril de disco."
                        : $"«{Title}» vuelve a la Biblioteca: sus capítulos se mueven a la biblioteca principal.",
                toReady ? "Mover" : "Devolver", danger: false)) return;
        if (await TryAsync(() => toReady ? Downloads.MoveToReadyAsync(SeriesId) : Downloads.ReturnFromReadyAsync(SeriesId)))
            Toasts.Show("Puesto en el carril de disco (Descargas).");
    }

    [RelayCommand]
    private async Task ExportAsync()
    {
        MangaDiskJobResult? r = null;
        if (await TryAsync(async () => r = await Downloads.ExportAsync(SeriesId)))
            Toasts.Show(r!.Added > 0 ? $"{MangaFormat.Plural(r.Added, "capítulo", "capítulos")} para exportar (carril de disco)" : "No hay capítulos que exportar.");
    }

    [RelayCommand]
    private async Task OptimizeAsync()
    {
        if (!await Dialogs.ConfirmAsync("Optimizar imágenes",
                $"Se recomprimen a WebP las páginas de «{Title}» (solo las que ahorran lo suficiente). Los archivos se sustituyen tras verificarlos.",
                "Optimizar", danger: false)) return;
        IReadOnlyList<MangaDiskJobResult>? jobs = null;
        if (await TryAsync(async () => jobs = await Downloads.OptimizeAsync(SeriesId)))
            Toasts.Show($"{MangaFormat.Plural(jobs!.Sum(j => j.Added), "capítulo", "capítulos")} para optimizar (carril de disco)");
    }

    [RelayCommand]
    private async Task ChangeCoverAsync()
    {
        var file = Dialogs.PickFile("Elegir portada", "Imágenes|*.jpg;*.jpeg;*.png;*.webp;*.avif");
        if (file is null) return;
        if (await TryAsync(() => Library.SetCustomCoverAsync(SeriesId, file))) await TryAsync(ReloadDetailAsync);
    }

    [RelayCommand]
    private async Task ResetCoverAsync()
    {
        if (await TryAsync(() => Library.SetCustomCoverAsync(SeriesId, null))) await TryAsync(ReloadDetailAsync);
    }

    [RelayCommand]
    private async Task LookupMetadataAsync()
    {
        MangaMetadataOutcome? outcome = null;
        if (!await TryAsync(async () => outcome = await Tools.LookupMetadataAsync(SeriesId))) return;
        Toasts.Show(outcome!.Message, outcome.Found ? ToastKind.Success : ToastKind.Warning);
        if (outcome.Found) await LoadAsync(SeriesId);
    }

    /// <summary>«Fusionar fuentes de una serie».</summary>
    [RelayCommand]
    private async Task MergeAsync()
    {
        if (Detail is null) return;
        var dialog = new MergeDialogViewModel(Context, SeriesId, Title);
        _ = dialog.LoadAsync();
        await Dialogs.ShowAsync<bool>(dialog);
        await LoadAsync(SeriesId);
    }

    /// <summary>Serie de tu biblioteca (un manga copiado a mano, sin fuente): se puede asociar a otra y no se actualiza.</summary>
    public bool IsLocal => MangaLocalSeries.IsLocal(Detail?.SourceId);

    public bool CanRefreshFromSource => Detail is not null && !IsLocal;

    /// <summary>«Asociar…»: une esta serie de tu biblioteca a otra o a la ficha de una fuente, y abre la que queda.</summary>
    [RelayCommand]
    private async Task AssociateAsync()
    {
        if (Detail is null || !IsLocal) return;
        var dialog = new AssociateDialogViewModel(Context, SeriesId, Title);
        _ = dialog.LoadAsync();
        var target = await Dialogs.ShowAsync<int>(dialog);
        if (target <= 0) return;
        Toasts.Show($"«{Title}» quedó vinculada. En Capítulos ves lo que falta, lo incompleto y lo que la fuente no tiene.");
        Context.Navigation.NavigateTo(MangaViews.DetailKey, target);
    }

    [RelayCommand]
    private async Task RemoveAsync()
    {
        if (Detail is null) return;
        if (!await Dialogs.ConfirmAsync("Quitar de la biblioteca",
                $"«{Title}» deja de seguirse. Los archivos y el índice del disco se conservan: si vuelves a añadirla, aparece con sus capítulos.", "Quitar")) return;
        if (!await TryAsync(() => Library.RemoveSeriesAsync(SeriesId))) return;
        Toasts.Show($"«{Title}» quitada de la biblioteca");
        if (!Context.Navigation.GoBack()) Context.Navigation.NavigateTo(MangaViews.LibraryKey);
    }

    protected override void OnProgress(ProgressNotification n)
    {
        if (Detail is null) return;
        var mine = n.Key == SeriesId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        switch (n.Operation)
        {
            case MangaOperations.ChapterFinished when mine || n.Key is null:
            case MangaOperations.QueuesChanged:
                if (IsVisible) _ = TryAsync(RefreshChaptersAsync);
                break;
            case MangaOperations.Reading when mine || n.Key is null:
                if (IsVisible) _ = RefreshReadingAsync();
                break;
            case MangaOperations.Catalog when mine:
                CatalogProgress = n.Total > 0 && n.Done < n.Total ? $"Consultando… {n.Done} de {n.Total}" : n.Message;
                break;
        }
    }
}
