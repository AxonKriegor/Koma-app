using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts;
using Koma.Contracts.Series;
using Koma.UI.Services;

namespace Koma.Series.Views.ViewModels;

/// <summary>Un episodio de la ficha: marcar visto (solo si ya se emitió) y reproducir (si tiene archivo).</summary>
public sealed partial class EpisodeRowViewModel(SeriesDetailViewModel owner, EpisodeDetail episode) : ObservableObject
{
    public EpisodeDetail Episode { get; } = episode;
    public int Id => Episode.Id;
    public string Code => SeriesFormat.Code(Episode.Season, Episode.Number);
    public string Title => Episode.Title;
    public string? Overview => Episode.Overview;
    public bool IsAired => Episode.IsAired;
    public bool IsWatched => Episode.WatchedAt is not null;
    public bool CanToggle => IsAired || IsWatched;
    public bool HasFile => Episode.File is { Status: FileStatus.Present };
    public bool FileMissing => Episode.File is { Status: FileStatus.Missing };

    /// <summary>Dónde se dejó en el reproductor de Koma (segundos); se actualiza mientras se ve.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPosition), nameof(PositionFraction), nameof(PositionText))]
    public partial int? PositionSeconds { get; set; } = episode.WatchedAt is null ? episode.PositionSeconds : null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PositionFraction))]
    public partial int? DurationSeconds { get; set; } = episode.DurationSeconds;

    /// <summary>A medias: con posición guardada y sin ver.</summary>
    public bool HasPosition => !IsWatched && PositionSeconds is > 0;

    /// <summary>De 0 a 1, para la barra fina bajo el episodio.</summary>
    public double PositionFraction => DurationSeconds is > 0 && PositionSeconds is { } p ? Math.Clamp((double)p / DurationSeconds.Value, 0, 1) : 0;

    public string PositionText => PositionSeconds is { } p ? $"Quedaste en {SeriesFormat.Clock(p)}" : "";

    public string DateText => Episode.AirDate is null ? "" :
        SeriesFormat.Date(Episode.AirDate) + (Episode.AirDateProvisional ? " (provisional)" : "") + (IsAired ? "" : " · por emitir");

    public string FileText => Episode.File switch
    {
        null => "Sin archivo",
        { Status: FileStatus.Missing } f => $"No encontrado: {f.FileName}",
        var f => string.Join(" · ", new[] { f.Quality, f.Extension, SeriesFormat.Size(f.SizeBytes), f.TotalFiles > 1 ? $"{f.TotalFiles} archivos" : null }
            .Where(s => !string.IsNullOrEmpty(s))),
    };

    [RelayCommand(CanExecute = nameof(CanToggle))]
    private Task ToggleWatchedAsync() => owner.SetWatchedAsync([Id], !IsWatched, WatchSource.Manual);

    [RelayCommand]
    private Task PlayAsync() => owner.PlayAsync(this);
}

/// <summary>Una temporada con sus episodios y «marcar toda la temporada» (solo lo emitido).</summary>
public sealed partial class SeasonViewModel(SeriesDetailViewModel owner, SeasonDetail season, IReadOnlyList<EpisodeRowViewModel> episodes) : ObservableObject
{
    public SeasonDetail Season { get; } = season;
    public IReadOnlyList<EpisodeRowViewModel> Episodes { get; } = episodes;
    public int Number => Season.Number;

    public string Title => Season.Number == 0 ? "Especiales" : string.IsNullOrWhiteSpace(Season.Name) ? $"Temporada {Season.Number}" : Season.Name!;

    public int Available => Episodes.Count(e => e.IsAired);
    public int Watched => Episodes.Count(e => e.IsWatched);
    public bool IsComplete => Available > 0 && Episodes.Where(e => e.IsAired).All(e => e.IsWatched);
    public string ProgressText => $"{Watched}/{Available} vistos" + (Episodes.Count > Available ? $" · {Episodes.Count - Available} por emitir" : "");
    public string ToggleText => IsComplete ? "Desmarcar temporada" : "Marcar temporada";

    [ObservableProperty]
    public partial bool IsExpanded { get; set; } = true;

    [RelayCommand]
    private Task ToggleAllAsync() => owner.SetSeasonAsync(this, !IsComplete);
}

public sealed record StatusOption(PersonalStatus Status, string Label);

/// <summary>
/// Ficha de una serie: datos, seguimiento (estado, nota, notas), temporadas y episodios
/// para marcar o reproducir, y enlaces con TMDB y AniList. Reproducir abre el reproductor de Koma (D-17: sigue donde se
/// dejó y marca visto al 90 %) o, si así se eligió, el externo, que solo registra la sesión y al cerrarse ofrece marcarlo.
/// </summary>
public sealed partial class SeriesDetailViewModel : SeriesPageViewModel
{
    private readonly Dictionary<long, int> _sessions = [];

    public SeriesDetailViewModel(SeriesViewsContext context) : base(context)
    {
        Context.Progress.Received += OnProgress;
        // La búsqueda de carátulas en segundo plano puede traer la de la serie abierta.
        Context.Covers.CoverFound += id =>
        {
            if (id == SeriesId) _ = TryAsync(() => ReloadAsync(id));
        };
    }

    public ObservableCollection<SeasonViewModel> Seasons { get; } = [];

    public IReadOnlyList<StatusOption> StatusOptions { get; } =
        Enum.GetValues<PersonalStatus>().Select(s => new StatusOption(s, SeriesFormat.Status(s))).ToList();

    public IReadOnlyList<int?> RatingOptions { get; } = [null, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(Subtitle), nameof(Overview), nameof(PosterPath), nameof(BackdropPath), nameof(Tags),
        nameof(WatchedText), nameof(PercentText), nameof(NextText), nameof(HasNext), nameof(IsUpToDate), nameof(IsTmdbLinked))]
    public partial SeriesDetail? Detail { get; private set; }

    [ObservableProperty]
    public partial StatusOption? SelectedStatus { get; set; }

    [ObservableProperty]
    public partial int? SelectedRating { get; set; }

    [ObservableProperty]
    public partial string Notes { get; set; } = "";

    [ObservableProperty]
    public partial int? AniListId { get; private set; }

    private bool _loading;

    public int SeriesId => Detail?.Id ?? 0;

    /// <summary>«Modo cine» desde la ficha: se abre con esta serie en la portada.</summary>
    [RelayCommand]
    private void OpenCinema()
    {
        if (SeriesId > 0) Context.Navigation.NavigateTo(SeriesViews.CinemaKey, SeriesId);
    }
    public string Title => Detail?.Title ?? "";
    public string? Overview => Detail?.Overview;
    public string? PosterPath => Detail?.PosterPath;
    public string? BackdropPath => Detail?.BackdropPath;
    public bool IsTmdbLinked => Detail?.TmdbId is not null;

    public string Subtitle => Detail is not { } d ? "" : string.Join(" · ", new[]
    {
        d.FirstAirYear is { } y ? (d.LastAirYear is { } z && z != y ? $"{y}–{z}" : y.ToString()) : null,
        d.Genres.Count > 0 ? string.Join(", ", d.Genres) : null,
        d.DefaultRuntimeMinutes is { } r ? $"{r} min por episodio" : null,
        d.OriginalTitle is { } o && o != d.Title ? o : null,
    }.Where(s => !string.IsNullOrEmpty(s)));

    /// <summary>Etiquetas: estado de emisión, anime o serie y de dónde salen los metadatos.</summary>
    public IReadOnlyList<string> Tags => Detail is not { } d ? [] : new[]
    {
        SeriesFormat.Air(d.AirStatus),
        d.IsAnime || AniListId is not null ? "Anime" : "Serie",
        d.TmdbId is not null ? "TMDB" : null,
        AniListId is not null ? "AniList" : null,
        d.Source == SeriesSource.Folder ? "Desde carpeta" : d.Source == SeriesSource.Manual ? "A mano" : null,
    }.Where(s => !string.IsNullOrEmpty(s)).Cast<string>().ToList();

    private IEnumerable<EpisodeRowViewModel> AllEpisodes => Seasons.Where(s => s.Number > 0).SelectMany(s => s.Episodes);

    public string WatchedText => $"{AllEpisodes.Count(e => e.IsWatched && e.IsAired)}/{AllEpisodes.Count(e => e.IsAired)}";

    public string PercentText
    {
        get
        {
            var available = AllEpisodes.Count(e => e.IsAired);
            return available == 0 ? "—" : $"{(int)Math.Floor(AllEpisodes.Count(e => e.IsAired && e.IsWatched) * 100.0 / available)} %";
        }
    }

    /// <summary>El siguiente por ver: el primero emitido sin ver después del último visto.</summary>
    public EpisodeRowViewModel? Next
    {
        get
        {
            var list = AllEpisodes.ToList();
            var last = list.Where(e => e.IsWatched).MaxBy(e => e.Episode.WatchedAt);
            var from = last is null ? -1 : list.IndexOf(last);
            return list.Where((e, i) => i > from && e.IsAired && !e.IsWatched).FirstOrDefault() ?? list.FirstOrDefault(e => e.IsAired && !e.IsWatched);
        }
    }

    /// <summary>
    /// Lo que abre el botón principal: el episodio a medias en el reproductor de Koma (el siguiente por ver, si lo está;
    /// si no, el último a medias) o, sin ninguno, el siguiente por ver.
    /// </summary>
    public EpisodeRowViewModel? Resume
    {
        get
        {
            var next = Next;
            if (next is { HasPosition: true }) return next;
            return AllEpisodes.LastOrDefault(e => e.HasPosition) ?? next;
        }
    }

    public bool HasNext => Resume is not null;
    public bool IsUpToDate => Detail is not null && Resume is null && AllEpisodes.Any(e => e.IsAired);
    public string NextText => Resume is { } n ? (n.HasPosition ? $"Continuar {n.Code}" : $"Reproducir {n.Code}") : "";

    protected override async Task OnLoadAsync(object? parameter)
    {
        var id = parameter switch
        {
            int i => i,
            long l => (int)l,
            string s when int.TryParse(s, out var p) => p,
            _ => SeriesId,
        };
        if (id <= 0) throw new InvalidOperationException("No se indicó la serie.");
        await ReloadAsync(id);
    }

    private async Task ReloadAsync(int id)
    {
        var detail = await Service.GetSeriesAsync(id) ?? throw new InvalidOperationException("La serie ya no existe.");
        try { AniListId = (await Context.ExternalIds.GetAniListLinksAsync()).FirstOrDefault(l => l.SeriesId == id)?.AniListId; }
        catch (Exception) { AniListId = null; }

        _loading = true;
        try
        {
            Seasons.Clear();
            foreach (var s in detail.Seasons)
            {
                var episodes = new List<EpisodeRowViewModel>();
                foreach (var e in s.Episodes) episodes.Add(new EpisodeRowViewModel(this, e));
                // Las temporadas completas se muestran plegadas.
                var season = new SeasonViewModel(this, s, episodes);
                season.IsExpanded = !season.IsComplete || detail.Seasons.Count == 1;
                Seasons.Add(season);
            }
            Detail = detail;
            SelectedStatus = StatusOptions.FirstOrDefault(o => o.Status == detail.Status);
            SelectedRating = detail.Rating;
            Notes = detail.Notes;
        }
        finally { _loading = false; }
        OnPropertyChanged(nameof(Next));
        OnPropertyChanged(nameof(Resume));
    }

    // ===================== Seguimiento =====================

    internal async Task SetWatchedAsync(IReadOnlyList<int> episodeIds, bool watched, WatchSource source)
    {
        WatchChange? change = null;
        if (!await TryAsync(async () => change = await Service.SetEpisodesWatchedAsync(episodeIds, watched, source))) return;
        await ReloadAsync(SeriesId);
        OfferUndo(change!, watched ? (change!.ChangedCount == 1 ? "Marcado como visto" : $"{change.ChangedCount} episodios marcados") : "Marcado como no visto");
    }

    internal async Task SetSeasonAsync(SeasonViewModel season, bool watched)
    {
        WatchChange? change = null;
        if (!await TryAsync(async () => change = await Service.SetSeasonWatchedAsync(season.Season.Id, watched))) return;
        await ReloadAsync(SeriesId);
        OfferUndo(change!, watched
            ? $"{season.Title}: {change!.ChangedCount} episodios marcados (los que aún no se emitieron no se marcan)"
            : $"{season.Title} desmarcada");
    }

    private void OfferUndo(WatchChange change, string message)
    {
        if (change.ChangedCount == 0) { Context.Toasts.Show("No había nada que cambiar", ToastKind.Info); return; }
        var id = SeriesId;
        Context.Toasts.ShowWithAction(message, "Deshacer", async () =>
        {
            await Service.UndoWatchAsync(change);
            if (SeriesId == id) await ReloadAsync(id);
        });
    }

    partial void OnSelectedStatusChanged(StatusOption? value)
    {
        if (_loading || value is null || Detail is null || value.Status == Detail.Status) return;
        _ = ChangeStatusAsync(value.Status);
    }

    private async Task ChangeStatusAsync(PersonalStatus status)
    {
        SeriesTrackingSnapshot? before = null;
        var id = SeriesId;
        if (!await TryAsync(async () => before = await Service.SetStatusAsync(id, status))) return;
        await ReloadAsync(id);
        Context.Toasts.ShowWithAction($"Estado: {SeriesFormat.Status(status)}", "Deshacer", async () =>
        {
            await Service.RestoreTrackingAsync(before!);
            if (SeriesId == id) await ReloadAsync(id);
        });
    }

    partial void OnSelectedRatingChanged(int? value)
    {
        if (_loading || Detail is null || value == Detail.Rating) return;
        var id = SeriesId;
        _ = TryAsync(async () =>
        {
            await Service.SetRatingAsync(id, value);
            Detail = Detail with { Rating = value };
        });
    }

    [RelayCommand]
    private async Task SaveNotesAsync()
    {
        var id = SeriesId;
        if (await TryAsync(() => Service.SetSeriesNotesAsync(id, Notes))) Context.Toasts.Show("Notas guardadas");
    }

    // ===================== Reproducción =====================

    [RelayCommand]
    private Task PlayNextAsync() => Resume is { } n ? PlayAsync(n) : Task.CompletedTask;

    /// <summary>Con el reproductor de Koma (por defecto) o con el externo, según Ajustes del módulo.</summary>
    internal async Task PlayAsync(EpisodeRowViewModel episode)
    {
        if (Context.Player is { } player && await GetModeAsync() == PlaybackMode.Koma)
        {
            if (!episode.HasFile)
            {
                await Context.Dialogs.MessageAsync(episode.FileMissing ? "No se encuentra el archivo" : "Sin archivo",
                    episode.FileMissing ? $"No se encuentra {episode.Episode.File!.FileName}. Escanea tus carpetas o vuelve a asociarlo."
                        : "Este episodio no tiene ningún archivo asociado. Asócialo desde la Biblioteca de video o escanea tus carpetas.",
                    DialogKind.Warning);
                return;
            }
            await TryAsync(() => player.OpenAsync(episode.Id));
            return;
        }
        await PlayExternalAsync(episode);
    }

    private async Task<PlaybackMode> GetModeAsync()
    {
        try { return await Service.GetPlaybackModeAsync(); }
        catch (Exception) { return PlaybackMode.Koma; }
    }

    private async Task PlayExternalAsync(EpisodeRowViewModel episode)
    {
        PlaybackResult? result = null;
        if (!await TryAsync(async () => result = await Service.PlayEpisodeAsync(episode.Id))) return;
        if (result is { Started: true, SessionId: { } session })
        {
            _sessions[session] = episode.Id;
            Context.Toasts.Show($"{episode.Code} abierto en el reproductor externo. Koma registra la sesión; nunca lo marca como visto solo.", ToastKind.Info);
            return;
        }
        var title = result?.Error switch
        {
            PlaybackError.NoFile => "Sin archivo",
            PlaybackError.FileMissing => "No se encuentra el archivo",
            PlaybackError.FolderUnavailable => "Carpeta no disponible",
            PlaybackError.PlayerNotConfigured or PlaybackError.PlayerNotFound => "Reproductor",
            _ => "No se pudo reproducir",
        };
        await Context.Dialogs.MessageAsync(title, result?.Message ?? "No se pudo abrir el reproductor.", DialogKind.Warning);
        if (result?.Error == PlaybackError.FileMissing) await ReloadAsync(SeriesId);
    }

    /// <summary>
    /// El reproductor de Koma guardó la posición: la barra del episodio se mueve sin recargar la ficha; si quedó visto, se
    /// recarga. Con el externo, al cerrarse se ofrece marcar el episodio (nunca se marca solo).
    /// </summary>
    private void OnProgress(object? sender, ProgressNotification n)
    {
        if (n.Operation == SeriesOperations.PlaybackPosition)
        {
            if (!int.TryParse(n.Key, out var id) || Seasons.SelectMany(s => s.Episodes).FirstOrDefault(e => e.Id == id) is not { } episode) return;
            if (n.Message == SeriesOperations.PlaybackWatchedMessage)
            {
                _ = TryAsync(() => ReloadAsync(SeriesId));
                return;
            }
            episode.PositionSeconds = (int)n.Done;
            episode.DurationSeconds = (int)n.Total;
            OnPropertyChanged(nameof(Resume));
            OnPropertyChanged(nameof(HasNext));
            OnPropertyChanged(nameof(NextText));
            return;
        }
        if (n.Operation != SeriesOperations.PlayerClosed || !long.TryParse(n.Key, out var session) || !_sessions.Remove(session, out var episodeId)) return;
        var row = AllEpisodes.Concat(Seasons.SelectMany(s => s.Episodes)).FirstOrDefault(e => e.Id == episodeId);
        if (row is null || row.IsWatched || !row.IsAired) return;
        Context.Toasts.ShowWithAction($"Cerraste el reproductor. ¿Terminaste {row.Code}?", "Marcar visto",
            () => SetWatchedAsync([episodeId], true, WatchSource.Manual));
    }

    // ===================== Metadatos y gestión =====================

    [RelayCommand]
    private async Task RefreshTmdbAsync()
    {
        var id = SeriesId;
        MetadataResult? r = null;
        if (!await TryAsync(async () => r = await Service.RefreshTmdbAsync(id))) return;
        await ReloadAsync(id);
        Context.Toasts.Show($"Actualizada desde TMDB: {r!.EpisodesAdded} episodios nuevos, {r.EpisodesUpdated} actualizados"
                            + (r.EpisodesOrphaned > 0 ? $", {r.EpisodesOrphaned} retirados (se conservan)" : ""));
    }

    [RelayCommand]
    private async Task LinkTmdbAsync()
    {
        if (Detail is not { } d) return;
        var id = await Context.Dialogs.ShowAsync<int?>(new TmdbSearchDialogViewModel(Context, d.Id, d.Title));
        if (id is not null)
        {
            await ReloadAsync(d.Id);
            Context.Toasts.Show("Serie vinculada con TMDB: se completaron sus datos");
        }
    }

    [RelayCommand]
    private async Task LinkAniListAsync()
    {
        if (Detail is not { } d) return;
        var result = await Context.Dialogs.ShowAsync<AniListLinkResult>(new AniListLinkDialogViewModel(Context, d.Id, d.OriginalTitle ?? d.Title));
        if (result is null) return;
        await ReloadAsync(d.Id);
        Context.Toasts.Show($"Enlazada con AniList ({result.Title}): {result.EpisodesAdded} episodios nuevos, {result.DatesUpdated} fechas de emisión"
            + (result.TitlesUpdated > 0 ? $", {result.TitlesUpdated} nombres de episodio" : ""));
    }

    // ===================== Carátula =====================

    /// <summary>Imágenes que se aceptan como carátula (selector y arrastrar y soltar).</summary>
    public static readonly IReadOnlySet<string> PosterExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".webp", ".bmp" };

    public const string PosterFilter = "Imágenes|*.jpg;*.jpeg;*.png;*.webp;*.bmp";

    /// <summary>La carátula la eligió el usuario (TMDB y AniList no la cambian).</summary>
    public bool HasCustomPoster => Detail?.LockedFields?.Contains("PosterPath") == true;

    /// <summary>El fondo lo eligió el usuario (ni TMDB ni el banner de AniList lo cambian).</summary>
    public bool HasCustomBackdrop => Detail?.LockedFields?.Contains("BackdropPath") == true;

    partial void OnDetailChanged(SeriesDetail? value)
    {
        OnPropertyChanged(nameof(HasCustomPoster));
        OnPropertyChanged(nameof(HasCustomBackdrop));
        OnPropertyChanged(nameof(CanTranslate));
    }

    // ===================== Traducir la sinopsis =====================

    /// <summary>La sinopsis está en inglés (la de AniList lo está siempre): se ofrece «Traducir».</summary>
    public bool CanTranslate => Koma.Contracts.TextLanguage.IsEnglish(Overview);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TranslateText))]
    public partial bool IsTranslating { get; private set; }

    public string TranslateText => IsTranslating ? "Traduciendo…" : "Traducir al español";

    [RelayCommand]
    private async Task TranslateOverviewAsync()
    {
        if (Detail is not { } d || IsTranslating) return;
        IsTranslating = true;
        try
        {
            if (!await TryAsync(() => Service.TranslateOverviewAsync(d.Id))) return;
            await ReloadAsync(d.Id);
            Context.Toasts.Show("Sinopsis traducida");
        }
        finally
        {
            IsTranslating = false;
        }
    }

    [RelayCommand]
    private Task ChangePosterAsync() =>
        Context.Dialogs.PickFile("Elegir la carátula", PosterFilter) is { } file ? SetPosterFromFileAsync(file) : Task.CompletedTask;

    /// <summary>Pone como carátula una imagen elegida o soltada sobre el póster (se copia; el archivo original no se toca).</summary>
    public async Task SetPosterFromFileAsync(string file)
    {
        if (Detail is not { } d) return;
        if (!PosterExtensions.Contains(System.IO.Path.GetExtension(file)))
        {
            Context.Toasts.ShowError("La carátula debe ser una imagen JPG, PNG, WebP o BMP.");
            return;
        }
        if (!await TryAsync(() => Service.SetPosterAsync(d.Id, file))) return;
        await ReloadAsync(d.Id);
        Context.Toasts.Show("Carátula cambiada");
    }

    [RelayCommand]
    private async Task RemovePosterAsync()
    {
        if (Detail is not { } d || !HasCustomPoster) return;
        if (!await TryAsync(() => Service.SetPosterAsync(d.Id, null))) return;
        await ReloadAsync(d.Id);
        Context.Toasts.Show("Carátula propia quitada");
    }

    [RelayCommand]
    private async Task ChangeBackdropAsync()
    {
        if (Detail is not { } d || Context.Dialogs.PickFile("Elegir el fondo", PosterFilter) is not { } file) return;
        if (!await TryAsync(() => Service.SetBackdropAsync(d.Id, file))) return;
        await ReloadAsync(d.Id);
        Context.Toasts.Show("Fondo cambiado");
    }

    [RelayCommand]
    private async Task RemoveBackdropAsync()
    {
        if (Detail is not { } d || !HasCustomBackdrop) return;
        if (!await TryAsync(() => Service.SetBackdropAsync(d.Id, null))) return;
        await ReloadAsync(d.Id);
        Context.Toasts.Show("Fondo propio quitado");
    }

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (Detail is not { } d) return;
        if (!await Context.Dialogs.ConfirmAsync("Borrar la serie",
                $"Se borrará «{d.Title}» con sus temporadas, su seguimiento y su historial. Tus archivos de vídeo no se tocan.", "Borrar")) return;
        if (!await TryAsync(() => Service.DeleteSeriesAsync(d.Id))) return;
        Context.Toasts.Show("Serie borrada");
        if (!Context.Navigation.GoBack()) Context.Navigation.NavigateTo(SeriesViews.CatalogKey);
    }

    [RelayCommand]
    private void Back()
    {
        if (!Context.Navigation.GoBack()) Context.Navigation.NavigateTo(SeriesViews.CatalogKey);
    }
}
