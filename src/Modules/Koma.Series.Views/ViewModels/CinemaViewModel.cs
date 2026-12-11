using System.Collections.ObjectModel;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts.Series;
using Koma.UI.Services;

namespace Koma.Series.Views.ViewModels;

/// <summary>Una serie a medio ver para la fila «Continuar viendo»: el episodio que toca y cuánto lleva.</summary>
/// <param name="Percent">Progreso que se dibuja en la tarjeta (0–100).</param>
public sealed record CinemaContinue(int SeriesId, int EpisodeId, int Season, int Number, int Percent);

/// <summary>
/// De dónde sale «Continuar viendo» en el modo cine. Hoy, de Inicio (<see cref="ISeriesService.GetDashboardAsync"/>);
/// con el reproductor propio se cambia por uno que conozca el minuto en que se quedó cada episodio.
/// </summary>
public interface ICinemaContinueSource
{
    Task<IReadOnlyList<CinemaContinue>> GetAsync(ISeriesService service, CancellationToken ct = default);
}

/// <summary>«Continuar viendo» de Inicio: el siguiente episodio de cada serie a medias y el progreso de la serie.</summary>
public sealed class DashboardContinueSource : ICinemaContinueSource
{
    public async Task<IReadOnlyList<CinemaContinue>> GetAsync(ISeriesService service, CancellationToken ct = default)
    {
        var dashboard = await service.GetDashboardAsync(ct);
        return dashboard.Continue.Select(c => new CinemaContinue(c.SeriesId, c.EpisodeId, c.Season, c.Number, c.Percent)).ToList();
    }
}

/// <summary>
/// «Continuar viendo» con el reproductor de Koma: primero los episodios que quedaron a medias (con el minuto guardado, el
/// más reciente arriba) y después el resto de series a medias de Inicio.
/// </summary>
public sealed partial class PlayerContinueSource : ICinemaContinueSource
{
    // «T1E5» o «SP2» (especial, temporada 0), como PlaybackRules.Code.
    [System.Text.RegularExpressions.GeneratedRegex(@"^(?:T(?<s>\d+)E|SP)(?<e>\d+)$")]
    private static partial System.Text.RegularExpressions.Regex Code();

    public async Task<IReadOnlyList<CinemaContinue>> GetAsync(ISeriesService service, CancellationToken ct = default)
    {
        var started = await service.GetContinueWatchingAsync(cancellationToken: ct);
        var list = new List<CinemaContinue>();
        foreach (var item in started)
        {
            var m = Code().Match(item.Code);
            list.Add(new CinemaContinue(item.SeriesId, item.EpisodeId, m.Groups["s"].Success ? int.Parse(m.Groups["s"].Value) : 0,
                m.Success ? int.Parse(m.Groups["e"].Value) : 0, (int)Math.Round(item.Fraction * 100)));
        }
        var seen = list.Select(c => c.SeriesId).ToHashSet();
        IReadOnlyList<CinemaContinue> rest;
        try { rest = await new DashboardContinueSource().GetAsync(service, ct); }
        catch (Exception) when (list.Count > 0) { rest = []; } // sin Inicio quedan los empezados en el reproductor
        list.AddRange(rest.Where(c => seen.Add(c.SeriesId)));
        return list;
    }
}

/// <summary>Una tarjeta del modo cine: la serie y, si lo hay, el episodio que se reproduce al darle.</summary>
public sealed class CinemaCard(SeriesCard card, bool isAnime, int? episodeId, int? season, int? number, int percent)
{
    public SeriesCard Card { get; } = card;
    public int Id => Card.Id;
    public string Title => Card.Title;
    public string? PosterPath => Card.PosterPath;
    public bool IsAnime { get; } = isAnime;
    public int? EpisodeId { get; } = episodeId;
    public int Percent { get; } = percent;
    public bool ShowProgress => Percent is > 0 and < 100;

    /// <summary>«T1E5» del episodio que toca, o vacío si no queda ninguno por ver.</summary>
    public string EpisodeCode { get; } = season is { } s && number is { } n ? SeriesFormat.Code(s, n) : "";

    public string Subtitle => string.Join(" · ", new[]
    {
        Card.FirstAirYear?.ToString(),
        IsAnime ? "Anime" : "Serie",
        EpisodeCode.Length > 0 ? EpisodeCode : null,
    }.Where(t => !string.IsNullOrEmpty(t)));

    /// <summary>La tarjeta de una serie del catálogo: reproduce el siguiente episodio por ver.</summary>
    public static CinemaCard From(SeriesCard card, bool isAnime) =>
        new(card, isAnime, card.Progress.Next?.Id, card.Progress.Next?.Season, card.Progress.Next?.Number, card.Progress.Percent);
}

/// <summary>Una fila con desplazamiento horizontal.</summary>
public sealed class CinemaRow(string title, IReadOnlyList<CinemaCard> items)
{
    public string Title { get; } = title;
    public IReadOnlyList<CinemaCard> Items { get; } = items;

    /// <summary>Última columna enfocada: al volver a la fila se sigue desde ahí.</summary>
    public int Column { get; set; }
}

/// <summary>
/// Modo cine: las series a pantalla completa, con una portada grande arriba (la serie enfocada) y filas que se desplazan
/// hacia el lado. Se maneja entero con el teclado: el foco es lógico (<see cref="FocusRow"/>, <see cref="FocusColumn"/>)
/// y la vista solo lo sigue. La fila −1 es la portada (botón 0 Reproducir, 1 Ficha).
/// </summary>
public sealed partial class CinemaViewModel(SeriesViewsContext context, ICinemaContinueSource? continueSource = null)
    : SeriesPageViewModel(context), IImmersivePage
{
    public const int HeroRow = -1;
    public const int PlayButton = 0;
    public const int EpisodesButton = 1;
    public const int DetailButton = 2;
    public const int RecentLimit = 20;

    private readonly ICinemaContinueSource _continue = continueSource ?? new DashboardContinueSource();
    private readonly Dictionary<int, SeriesDetail?> _details = [];
    private CancellationTokenSource? _heroLoad;

    /// <summary>Espera antes de pedir la ficha de la serie enfocada (al recorrer una fila con las flechas no se pide cada una).</summary>
    public TimeSpan HeroDelay { get; set; } = TimeSpan.FromMilliseconds(220);

    public ObservableCollection<CinemaRow> Rows { get; } = [];

    public bool IsEmpty => !IsBusy && LoadError is null && Rows.Count == 0 && !IsSearching;

    [ObservableProperty]
    public partial CinemaCard? Hero { get; private set; }

    [ObservableProperty]
    public partial string? HeroOverview { get; private set; }

    [ObservableProperty]
    public partial string? HeroBackdropPath { get; private set; }

    [ObservableProperty]
    public partial string HeroMeta { get; private set; } = "";

    [ObservableProperty]
    public partial int FocusRow { get; private set; } = HeroRow;

    [ObservableProperty]
    public partial int FocusColumn { get; private set; }

    public bool CanPlay => Hero?.EpisodeId is not null;

    /// <summary>«Continuar T1E5» si ya empezó la serie; «Reproducir» si no.</summary>
    public string PlayText => Hero is not { EpisodeId: not null } h ? "Sin episodios por ver"
        : h.Card.Progress.Watched > 0 || h.Percent > 0 ? $"Continuar {h.EpisodeCode}" : "Reproducir";

    partial void OnHeroChanged(CinemaCard? value)
    {
        OnPropertyChanged(nameof(CanPlay));
        OnPropertyChanged(nameof(PlayText));
    }

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(IsBusy) or nameof(LoadError)) base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(IsEmpty)));
    }

    public override void OnNavigatedFrom()
    {
        _heroLoad?.Cancel();
        _ = CloseInlineAsync(); // salir del modo cine cierra el vídeo (guardando dónde quedó)
    }

    protected override async Task OnLoadAsync(object? parameter)
    {
        var cards = await Service.GetCatalogAsync();
        IReadOnlyList<AniListLink> links;
        try { links = await Context.ExternalIds.GetAniListLinksAsync(); }
        catch (Exception) { links = []; }
        IReadOnlyList<CinemaContinue> continuing;
        try { continuing = await _continue.GetAsync(Service); }
        catch (Exception) { continuing = []; } // sin «Continuar viendo» el resto sigue valiendo
        var linked = links.Select(l => l.SeriesId).ToHashSet();

        var all = cards.Select(c => CinemaCard.From(c, c.IsAnime || linked.Contains(c.Id))).ToList();
        var byId = all.ToDictionary(c => c.Id);
        var byTitle = StringComparer.CurrentCultureIgnoreCase;

        var cont = continuing.Where(c => byId.ContainsKey(c.SeriesId))
            .Select(c => new CinemaCard(byId[c.SeriesId].Card, byId[c.SeriesId].IsAnime, c.EpisodeId, c.Season, c.Number, c.Percent)).ToList();
        var inProgress = cont.Select(c => c.Id).ToHashSet();

        // Al volver a leer el catálogo se deja la búsqueda.
        _browseRows = null;
        SearchText = "";
        SearchOpen = false;
        SearchResult = "";
        _allCards = all;
        Rows.Clear();
        _details.Clear();
        AddRow("Continuar viendo", cont);
        AddRow("Agregadas recientemente", all.OrderByDescending(c => c.Card.AddedAt).Take(RecentLimit));
        AddRow("Anime", all.Where(c => c.IsAnime).OrderBy(c => c.Title, byTitle));
        AddRow("Series", all.Where(c => !c.IsAnime).OrderBy(c => c.Title, byTitle));
        AddRow("Por terminar", all.Where(c => c.Card.Status is PersonalStatus.Watching or PersonalStatus.Paused && c.Card.Progress.Pending > 0 && !inProgress.Contains(c.Id))
            .OrderByDescending(c => c.Card.LastWatchedAt ?? DateTime.MinValue));
        AddRow("Pendientes", all.Where(c => c.Card.Status == PersonalStatus.Pending).OrderByDescending(c => c.Card.AddedAt));
        OnPropertyChanged(nameof(IsEmpty));

        // Portada: la serie con la que se entró (desde su ficha); si no, lo que se está viendo, lo último visto o lo último agregado.
        var hero = (parameter is int seriesId ? cont.FirstOrDefault(c => c.Id == seriesId) ?? byId.GetValueOrDefault(seriesId) : null)
                   ?? cont.FirstOrDefault()
                   ?? all.Where(c => c.Card.LastWatchedAt is not null).MaxBy(c => c.Card.LastWatchedAt)
                   ?? all.MaxBy(c => c.Card.AddedAt);
        // Los episodios que quedaron abiertos de otra serie no siguen a la vista con la portada nueva.
        if (ShowingEpisodes && hero?.Id != _episodesSeries) CloseEpisodes();
        FocusRow = HeroRow;
        FocusColumn = PlayButton;
        await ShowHeroAsync(hero, TimeSpan.Zero);
    }

    private void AddRow(string title, IEnumerable<CinemaCard> items)
    {
        var list = items.ToList();
        if (list.Count > 0) Rows.Add(new CinemaRow(title, list));
    }

    // ===================== Foco =====================

    /// <summary>La tarjeta enfocada, o null si el foco está en la portada.</summary>
    public CinemaCard? FocusedCard => FocusRow >= 0 && FocusRow < Rows.Count ? Rows[FocusRow].Items.ElementAtOrDefault(FocusColumn) : null;

    /// <summary>Mueve el foco con las flechas. Devuelve si cambió.</summary>
    public bool Move(int dx, int dy)
    {
        int row = FocusRow, col = FocusColumn;
        if (dy != 0)
        {
            row = Math.Clamp(row + dy, HeroRow, Rows.Count - 1);
            if (row == FocusRow) return false;
            if (FocusRow >= 0) Rows[FocusRow].Column = FocusColumn;
            col = row == HeroRow ? PlayButton : Rows[row].Column;
        }
        else
        {
            var max = row == HeroRow ? DetailButton : Rows[row].Items.Count - 1;
            col = Math.Clamp(col + dx, 0, max);
            if (col == FocusColumn) return false;
        }
        SetFocus(row, col);
        return true;
    }

    /// <summary>El ratón (o un clic) puso el foco en una tarjeta o en un botón de la portada.</summary>
    public void FocusAt(int row, int column)
    {
        if (row == FocusRow && column == FocusColumn) return;
        if (row != HeroRow && (row < 0 || row >= Rows.Count || column < 0 || column >= Rows[row].Items.Count)) return;
        SetFocus(row, column);
    }

    private void SetFocus(int row, int column)
    {
        FocusRow = row;
        FocusColumn = column;
        if (row >= 0)
        {
            Rows[row].Column = column;
            _ = ShowHeroAsync(Rows[row].Items[column], HeroDelay);
        }
        OnPropertyChanged(nameof(FocusedCard));
    }

    /// <summary>Enter: en una tarjeta, la sube a la portada y lleva el foco a «Reproducir»; en la portada, pulsa el botón.</summary>
    [RelayCommand]
    private async Task ActivateAsync()
    {
        if (FocusRow == HeroRow)
        {
            switch (FocusColumn)
            {
                case PlayButton: await PlayAsync(); break;
                case EpisodesButton: await OpenEpisodesAsync(); break;
                default: OpenDetail(); break;
            }
            return;
        }
        if (FocusedCard is not { } card) return;
        Rows[FocusRow].Column = FocusColumn;
        FocusRow = HeroRow;
        FocusColumn = PlayButton;
        OnPropertyChanged(nameof(FocusedCard));
        await ShowHeroAsync(card, TimeSpan.Zero);
    }

    /// <summary>Clic en una tarjeta: igual que Enter sobre ella.</summary>
    [RelayCommand]
    private Task SelectAsync(CinemaCard? card)
    {
        if (card is null) return Task.CompletedTask;
        for (var r = 0; r < Rows.Count; r++)
        {
            var c = IndexOf(Rows[r].Items, card);
            if (c < 0) continue;
            FocusRow = r;
            FocusColumn = c;
            break;
        }
        return ActivateAsync();
    }

    private static int IndexOf(IReadOnlyList<CinemaCard> items, CinemaCard card)
    {
        for (var i = 0; i < items.Count; i++) if (ReferenceEquals(items[i], card)) return i;
        return -1;
    }

    // ===================== Portada =====================

    private async Task ShowHeroAsync(CinemaCard? card, TimeSpan delay)
    {
        _heroLoad?.Cancel();
        Hero = card;
        HeroMeta = card is null ? "" : Meta(card, null);
        if (card is null) { HeroOverview = null; HeroBackdropPath = null; return; }
        if (_details.TryGetValue(card.Id, out var cached)) { ApplyDetail(card, cached); return; }
        HeroOverview = null;
        HeroBackdropPath = null;

        var cts = _heroLoad = new CancellationTokenSource();
        try
        {
            if (delay > TimeSpan.Zero) await Task.Delay(delay, cts.Token);
            var detail = await Service.GetSeriesAsync(card.Id, cts.Token);
            _details[card.Id] = detail;
            if (!cts.IsCancellationRequested && ReferenceEquals(Hero, card)) ApplyDetail(card, detail);
        }
        catch (OperationCanceledException) { }
        catch (Exception) { _details[card.Id] = null; } // la portada se queda con lo que ya sabe de la tarjeta
    }

    private void ApplyDetail(CinemaCard card, SeriesDetail? detail)
    {
        HeroOverview = string.IsNullOrWhiteSpace(detail?.Overview) ? null : detail.Overview;
        HeroBackdropPath = detail?.BackdropPath;
        HeroMeta = Meta(card, detail);
    }

    private static string Meta(CinemaCard card, SeriesDetail? detail)
    {
        var seasons = detail?.Seasons.Count(s => s.Number > 0) ?? card.Card.SeasonCount;
        return string.Join(" · ", new[]
        {
            card.Card.FirstAirYear?.ToString(),
            seasons switch { 0 => null, 1 => "1 temporada", _ => $"{seasons} temporadas" },
            card.IsAnime ? "Anime" : "Serie",
            card.Card.Genres.Count > 0 ? string.Join(", ", card.Card.Genres.Take(2)) : null,
        }.Where(t => !string.IsNullOrEmpty(t)));
    }

    // ===================== Acciones =====================

    /// <summary>Reproduce el episodio que toca de la serie de la portada (como «Reproducir» en la ficha).</summary>
    [RelayCommand]
    private async Task PlayAsync()
    {
        if (Hero is not { EpisodeId: { } episodeId } hero)
        {
            Context.Toasts.Show("No quedan episodios por ver de esta serie.", ToastKind.Info);
            return;
        }
        await PlayEpisodeAsync(episodeId, $"{hero.Title} · {hero.EpisodeCode}");
    }

    /// <summary>Reproduce un episodio: en el modo cine con el reproductor de Koma o, si así se eligió, con el externo.</summary>
    /// <param name="label">«Serie · T1E5», para el aviso del reproductor externo.</param>
    private async Task PlayEpisodeAsync(int episodeId, string label)
    {
        // Como la ficha: con el reproductor de Koma salvo que en Ajustes del módulo se haya elegido el externo. En el modo
        // cine, el de Koma se ve aquí mismo (si el shell lo da); si no, en su ventana.
        if ((Context.InlinePlayer is not null || Context.Player is not null) && await GetModeAsync() == PlaybackMode.Koma)
        {
            if (Context.InlinePlayer is { } create) await WatchAsync(create, episodeId);
            else await TryAsync(() => Context.Player!.OpenAsync(episodeId));
            return;
        }
        PlaybackResult? result = null;
        if (!await TryAsync(async () => result = await Service.PlayEpisodeAsync(episodeId))) return;
        if (result is { Started: true })
        {
            Context.Toasts.Show($"{label} abierto en el reproductor externo", ToastKind.Info);
            return;
        }
        // Los mismos avisos que la ficha de la serie.
        var title = result?.Error switch
        {
            PlaybackError.NoFile => "Sin archivo",
            PlaybackError.FileMissing => "No se encuentra el archivo",
            PlaybackError.FolderUnavailable => "Carpeta no disponible",
            PlaybackError.PlayerNotConfigured or PlaybackError.PlayerNotFound => "Reproductor",
            _ => "No se pudo reproducir",
        };
        await Context.Dialogs.MessageAsync(title, result?.Message ?? "No se pudo abrir el reproductor.", DialogKind.Warning);
    }

    private async Task<PlaybackMode> GetModeAsync()
    {
        try { return await Service.GetPlaybackModeAsync(); }
        catch (Exception) { return PlaybackMode.Koma; }
    }

    /// <summary>Sale del modo cine a la ficha de la serie de la portada.</summary>
    [RelayCommand]
    private void OpenDetail()
    {
        if (Hero is { } hero) Context.Navigation.NavigateTo(SeriesViews.DetailKey, hero.Id);
    }

    /// <summary>
    /// Esc: con los episodios abiertos, vuelve a las filas; con una búsqueda, la deja; con un vídeo en pausa detrás del menú, vuelve a él; si no, sale del modo cine a donde estaba (o al catálogo),
    /// cerrando el vídeo (se guarda dónde quedó).
    /// </summary>
    [RelayCommand]
    private async Task ExitAsync()
    {
        if (ShowingEpisodes)
        {
            CloseEpisodes();
            return;
        }
        if (ShowsSearchBar)
        {
            ClearSearch();
            return;
        }
        if (HasPausedVideo)
        {
            ResumeWatching();
            return;
        }
        await LeaveAsync();
    }

    /// <summary>✕ del modo cine: sale siempre (cierra el vídeo, guardando dónde quedó).</summary>
    [RelayCommand]
    private async Task LeaveAsync()
    {
        await CloseInlineAsync();
        if (!Context.Navigation.GoBack()) Context.Navigation.NavigateTo(SeriesViews.CatalogKey);
    }

    // ===================== Reproductor integrado =====================

    /// <summary>El reproductor que se está usando (null: no se mira nada).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPausedVideo), nameof(ActiveView))]
    public partial IInlinePlayer? Inline { get; private set; }

    /// <summary>El vídeo ocupa la pantalla (si no y hay <see cref="Inline"/>, está en pausa detrás del menú).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPausedVideo), nameof(ActiveView))]
    public partial bool IsWatching { get; private set; }

    /// <summary>
    /// La vista del reproductor solo mientras se mira: en el menú se saca de la pantalla (no basta con ocultarla: el vídeo
    /// de LibVLC dibuja sus mandos en una ventana propia que quedaría encima del menú, tapándolo y tragándose los clics).
    /// </summary>
    public object? ActiveView => IsWatching ? Inline?.View : null;

    /// <summary>El fotograma en que se pausó, difuminado detrás del menú.</summary>
    [ObservableProperty]
    public partial ImageSource? PausedFrame { get; private set; }

    /// <summary>«Seguir viendo «Serie · T1E5»».</summary>
    [ObservableProperty]
    public partial string? PausedTitle { get; private set; }

    public bool HasPausedVideo => Inline is not null && !IsWatching;

    private async Task WatchAsync(Func<IInlinePlayer> create, int episodeId)
    {
        await CloseInlineAsync();
        IInlinePlayer player;
        try { player = create(); }
        catch (Exception e)
        {
            Context.Toasts.ShowError("No se pudo abrir el reproductor: " + e.Message);
            return;
        }
        player.MenuRequested += () => _ = ShowMenuAsync();
        Inline = player;
        IsWatching = true;
        PausedFrame = null;
        await player.OpenAsync(episodeId); // si falla, el error se ve en el propio reproductor
    }

    /// <summary>Esc o «Menú» en el vídeo: se pausa y queda detrás del menú, difuminado.</summary>
    [RelayCommand]
    private async Task ShowMenuAsync()
    {
        if (Inline is not { } player || !IsWatching) return;
        // La foto antes de pausar: con el vídeo en marcha LibVLC tiene un fotograma a mano.
        PausedFrame = await player.SnapshotAsync();
        player.Pause();
        PausedTitle = player.Title;
        IsWatching = false;
        await RefreshEpisodesAsync(); // lo visto y dónde quedó, al día en la lista de episodios
    }

    /// <summary>«Seguir viendo»: el vídeo vuelve a ocupar la pantalla y sigue.</summary>
    [RelayCommand]
    private void ResumeWatching()
    {
        if (Inline is not { } player) return;
        IsWatching = true;
        player.Resume();
    }

    private async Task CloseInlineAsync()
    {
        if (Inline is not { } player) return;
        Inline = null;
        IsWatching = false;
        PausedFrame = null;
        PausedTitle = null;
        try { await player.DisposeAsync(); }
        catch (Exception) { /* se guarda lo que se pudo; el cine sigue */ }
    }
}
