using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts.Series;
using Koma.UI.Services;

namespace Koma.Series.Views.ViewModels;

/// <summary>Un episodio en la lista del modo cine: «3. Título», duración, fecha, sinopsis y cuánto se vio.</summary>
public sealed partial class CinemaEpisode(EpisodeDetail episode) : ObservableObject
{
    public EpisodeDetail Episode { get; } = episode;
    public int Id => Episode.Id;
    public int Number => Episode.Number;
    public string Title => $"{Episode.Number}. {Episode.Title}";
    public string? Overview => string.IsNullOrWhiteSpace(Episode.Overview) ? null : Episode.Overview;
    public bool IsWatched => Episode.WatchedAt is not null;
    public bool HasFile => Episode.File is { Status: FileStatus.Present };

    /// <summary>Lo visto de un episodio empezado (0–100); 0 si no se empezó o ya está visto.</summary>
    public int Percent => !IsWatched && Episode is { PositionSeconds: > 0 and var p, DurationSeconds: > 0 and var d } ? Math.Clamp(p * 100 / d, 1, 99) : 0;

    public bool ShowProgress => Percent > 0;

    public string Meta => string.Join(" · ", new[]
    {
        Episode.RuntimeMinutes is > 0 and var m ? $"{m} min" : null,
        Episode.AirDate is { } date ? SeriesFormat.Date(date) : null,
        IsWatched ? "Visto" : Percent > 0 ? $"Quedan {SeriesFormat.Clock((Episode.DurationSeconds ?? 0) - (Episode.PositionSeconds ?? 0))}" : null,
        !Episode.IsAired ? "Por emitir" : !HasFile ? "Sin archivo" : null,
    }.Where(t => t is not null));

    /// <summary>Un fotograma del episodio (de la caché de miniaturas); null mientras no hay.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasThumbnail))]
    public partial System.Windows.Media.ImageSource? Thumbnail { get; set; }

    public bool HasThumbnail => Thumbnail is not null;

    /// <summary>Marcado por el teclado (o el ratón): se ve con el borde del acento.</summary>
    [ObservableProperty]
    public partial bool IsFocused { get; set; }
}

/// <summary>Una temporada en el selector del modo cine.</summary>
public sealed partial class CinemaSeason(SeasonDetail season, IReadOnlyList<CinemaEpisode> episodes) : ObservableObject
{
    public int Number => season.Number;
    public string Name => season.Number == 0 ? "Especiales" : $"Temporada {season.Number}";
    public IReadOnlyList<CinemaEpisode> Episodes { get; } = episodes;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    /// <summary>Elegida y con el teclado en la fila de temporadas: se ve con el borde del acento.</summary>
    [ObservableProperty]
    public partial bool IsFocused { get; set; }
}

/// <summary>
/// Temporadas y episodios de la serie de la portada, como en las plataformas de video: los episodios en cuadrícula (las
/// flechas se mueven por ella) y, con ↑ desde la primera fila, las temporadas (←/→ cambian). Enter reproduce; Esc vuelve.
/// </summary>
public sealed partial class CinemaViewModel
{
    /// <summary>La lista de episodios tapa las filas.</summary>
    [ObservableProperty]
    public partial bool ShowingEpisodes { get; private set; }

    public ObservableCollection<CinemaSeason> Seasons { get; } = [];

    [ObservableProperty]
    public partial CinemaSeason? SelectedSeason { get; private set; }

    /// <summary>El episodio marcado de la temporada elegida.</summary>
    [ObservableProperty]
    public partial CinemaEpisode? FocusedEpisode { get; private set; }

    /// <summary>El teclado está en la fila de temporadas (no en la cuadrícula).</summary>
    [ObservableProperty]
    public partial bool SeasonsFocused { get; private set; }

    partial void OnSeasonsFocusedChanged(bool value) => ShowFocus();

    private int _episodesSeries;

    /// <summary>«Episodios» en la portada: abre la lista en la temporada del episodio que toca (o la primera).</summary>
    [RelayCommand]
    private async Task OpenEpisodesAsync()
    {
        if (Hero is not { } hero) return;
        if (!await LoadEpisodesAsync(hero.Id, hero.EpisodeId)) return;
        if (Seasons.Count == 0)
        {
            Context.Toasts.Show("Esta serie todavía no tiene episodios.", ToastKind.Info);
            return;
        }
        SeasonsFocused = false;
        ShowingEpisodes = true;
    }

    /// <summary>Arma las temporadas de la serie y marca <paramref name="focusEpisodeId"/> (si no, el primero por ver).</summary>
    private async Task<bool> LoadEpisodesAsync(int seriesId, int? focusEpisodeId)
    {
        SeriesDetail? detail = null;
        if (!await TryAsync(async () => detail = await Service.GetSeriesAsync(seriesId))) return false;
        if (detail is null) return false;
        _details[seriesId] = detail;
        _episodesSeries = seriesId;

        Seasons.Clear();
        // Las regulares en orden; los especiales al final.
        foreach (var s in detail.Seasons.Where(s => s.Episodes.Count > 0).OrderBy(s => s.Number == 0).ThenBy(s => s.Number))
            Seasons.Add(new CinemaSeason(s, s.Episodes.OrderBy(e => e.Number).Select(e => new CinemaEpisode(e)).ToList()));

        var all = Seasons.SelectMany(s => s.Episodes).ToList();
        var focus = all.FirstOrDefault(e => e.Id == focusEpisodeId)
                    ?? all.FirstOrDefault(e => !e.IsWatched && e.Episode.IsAired)
                    ?? all.FirstOrDefault();
        SelectSeason(Seasons.FirstOrDefault(s => focus is not null && s.Episodes.Contains(focus)) ?? Seasons.FirstOrDefault(), focus);
        return true;
    }

    /// <summary>De vuelta del vídeo: lo visto y dónde quedó, al día, sin perder la temporada ni el episodio marcados.</summary>
    private async Task RefreshEpisodesAsync()
    {
        if (!ShowingEpisodes || _episodesSeries == 0) return;
        var focus = FocusedEpisode?.Id;
        try { await LoadEpisodesAsync(_episodesSeries, focus); }
        catch (Exception) { /* se queda la lista de antes */ }
    }

    private void SelectSeason(CinemaSeason? season, CinemaEpisode? focus = null)
    {
        if (SelectedSeason is { } old) old.IsSelected = false;
        SelectedSeason = season;
        if (season is null)
        {
            SetEpisodeFocus(null);
            return;
        }
        season.IsSelected = true;
        ShowFocus();
        SetEpisodeFocus(focus is not null && season.Episodes.Contains(focus) ? focus
            : season.Episodes.FirstOrDefault(e => !e.IsWatched && e.Episode.IsAired) ?? season.Episodes.FirstOrDefault());
        LoadThumbnails(season);
    }

    private void SetEpisodeFocus(CinemaEpisode? episode)
    {
        if (FocusedEpisode is { } old) old.IsFocused = false;
        FocusedEpisode = episode;
        ShowFocus();
    }

    /// <summary>El borde va en la temporada o en el episodio, según dónde esté el teclado.</summary>
    private void ShowFocus()
    {
        foreach (var s in Seasons) s.IsFocused = SeasonsFocused && s.IsSelected;
        if (FocusedEpisode is { } e) e.IsFocused = !SeasonsFocused;
    }

    /// <summary>Clic en una temporada.</summary>
    [RelayCommand]
    private void ChooseSeason(CinemaSeason? season)
    {
        if (season is not null && season != SelectedSeason) SelectSeason(season);
    }

    /// <summary>
    /// Flechas. En la cuadrícula (de <paramref name="columns"/> columnas) se mueven por los episodios; ↑ desde la primera
    /// fila sube a las temporadas, donde ←/→ cambian de temporada y ↓ vuelve a los episodios. Devuelve si cambió algo.
    /// </summary>
    public bool MoveEpisode(int dx, int dy, int columns = 1)
    {
        if (SelectedSeason is not { } season) return false;
        if (SeasonsFocused)
        {
            if (dy > 0)
            {
                SeasonsFocused = false;
                return true;
            }
            var i = Seasons.IndexOf(season) + dx;
            if (dx == 0 || i < 0 || i >= Seasons.Count) return false;
            SelectSeason(Seasons[i]);
            return true;
        }
        columns = Math.Max(1, columns);
        var count = season.Episodes.Count;
        var at = FocusedEpisode is { } f ? IndexOf(season.Episodes, f) : -1;
        int next;
        if (dx != 0)
        {
            next = at + dx;
            if (next < 0 || next >= count) return false;
        }
        else if (dy < 0)
        {
            if (at < columns)
            {
                SeasonsFocused = true;
                return true;
            }
            next = at - columns;
        }
        else
        {
            // Hacia abajo: a la misma columna o, si la última fila es más corta, a su último episodio.
            if (at / columns == (count - 1) / columns) return false;
            next = Math.Min(at + columns, count - 1);
        }
        SetEpisodeFocus(season.Episodes[next]);
        return true;
    }

    private static int IndexOf(IReadOnlyList<CinemaEpisode> items, CinemaEpisode episode)
    {
        for (var i = 0; i < items.Count; i++) if (ReferenceEquals(items[i], episode)) return i;
        return -1;
    }

    /// <summary>El ratón pasó por un episodio: queda marcado.</summary>
    public void FocusEpisode(CinemaEpisode episode)
    {
        if (SelectedSeason?.Episodes.Contains(episode) != true) return;
        SeasonsFocused = false;
        SetEpisodeFocus(episode);
    }

    /// <summary>Enter o clic en un episodio: lo reproduce.</summary>
    [RelayCommand]
    private async Task PlayFocusedEpisodeAsync(CinemaEpisode? episode)
    {
        if (episode is null && SeasonsFocused)
        {
            SeasonsFocused = false; // Enter en las temporadas: baja a los episodios
            return;
        }
        episode ??= FocusedEpisode;
        if (episode is null) return;
        SeasonsFocused = false;
        SetEpisodeFocus(episode);
        if (!episode.Episode.IsAired && !episode.HasFile)
        {
            Context.Toasts.Show("Este episodio todavía no se emitió.", ToastKind.Info);
            return;
        }
        var title = Hero?.Id == _episodesSeries ? Hero.Title : _details.GetValueOrDefault(_episodesSeries)?.Title ?? "";
        await PlayEpisodeAsync(episode.Id, $"{title} · {SeriesFormat.Code(episode.Episode.Season, episode.Number)}");
    }

    // ===================== Miniaturas =====================

    private CancellationTokenSource? _thumbnails;

    /// <summary>Pide las miniaturas de la temporada elegida (las de la anterior dejan de generarse).</summary>
    private void LoadThumbnails(CinemaSeason season)
    {
        _thumbnails?.Cancel();
        _thumbnails = null;
        if (Context.Thumbnails is not { } source) return;
        var cts = _thumbnails = new CancellationTokenSource();
        _ = LoadThumbnailsAsync(source, season, cts.Token);
    }

    /// <summary>Del episodio marcado en adelante y después los anteriores, de dos en dos; cada una aparece al estar lista.</summary>
    private async Task LoadThumbnailsAsync(IEpisodeThumbnails source, CinemaSeason season, CancellationToken ct)
    {
        var start = FocusedEpisode is { } f ? Math.Max(0, IndexOf(season.Episodes, f)) : 0;
        var pending = season.Episodes.Skip(start).Concat(season.Episodes.Take(start))
            .Where(e => e.Thumbnail is null && e.Episode.File is { Status: FileStatus.Present }).ToList();
        for (var i = 0; i < pending.Count && !ct.IsCancellationRequested; i += 2)
            await Task.WhenAll(pending.Skip(i).Take(2).Select(e => LoadThumbnailAsync(source, e, ct)));
    }

    private static async Task LoadThumbnailAsync(IEpisodeThumbnails source, CinemaEpisode episode, CancellationToken ct)
    {
        try
        {
            if (await source.GetAsync(episode.Episode.File!, ct) is not { } path || ct.IsCancellationRequested) return;
            episode.Thumbnail = await Koma.UI.Imaging.ImageCache.LoadAsync(path, 400);
        }
        catch (Exception) { /* sin miniatura queda el fondo de la serie */ }
    }

    private void CloseEpisodes()
    {
        _thumbnails?.Cancel();
        _thumbnails = null;
        ShowingEpisodes = false;
        // El foco vuelve a «Episodios» en la portada.
        FocusRow = HeroRow;
        FocusColumn = EpisodesButton;
        OnPropertyChanged(nameof(FocusedCard));
    }

    [RelayCommand]
    private void BackFromEpisodes() => CloseEpisodes();
}
