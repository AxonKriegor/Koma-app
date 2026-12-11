using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts;
using Koma.Contracts.Manga;

namespace Koma.Manga.Views.ViewModels;

/// <summary>Una novedad de Inicio: una serie con capítulos nuevos.</summary>
public sealed partial class HomeNewsItem(MangaNewsSeries series) : ObservableObject
{
    public MangaNewsSeries Series { get; } = series;
    public int SeriesId => Series.SeriesId;
    public string Title => Series.Title;
    public string? CoverPath => Series.CoverPath;
    public bool IsAdult => Series.IsAdult;

    public string Detail => Series.Items.Count == 1
        ? $"Cap. {Series.Items[0].Number}" + (Series.Items[0].Group is { } g ? $" · {g}" : "")
        : $"Caps. {Series.Items[^1].Number}–{Series.Items[0].Number} · {Series.Items.Count} nuevos";

    /// <summary>Ya se puso en cola desde aquí (se ve «En cola» en lugar del botón).</summary>
    [ObservableProperty]
    public partial bool IsQueued { get; set; }
}

/// <summary>Un acontecimiento de un día de «Esta semana».</summary>
/// <param name="Kind">Color de la etiqueta: «info» (capítulo nuevo), «accent» (lectura) o «good» (estreno de un episodio).</param>
/// <param name="SeriesId">Serie de manga a la que lleva (ficha), o null.</param>
/// <param name="TargetKey">Otra pantalla a la que lleva (la ficha de Series para un estreno), en lugar de la de manga.</param>
/// <param name="TargetParameter">Parámetro de <paramref name="TargetKey"/>.</param>
public sealed record WeekEvent(string Text, string Detail, string Kind, int? SeriesId, string? TargetKey = null, object? TargetParameter = null);

/// <summary>Un acontecimiento de otro módulo para «Esta semana» (estrenos de Series).</summary>
public sealed record HomeWeekEntry(DateOnly Date, WeekEvent Event);

/// <summary>Lo que el compañero de Inicio aporta a las viñetas comunes.</summary>
/// <param name="Numbers">Cifras para «Koma en números» (episodios vistos…).</param>
public sealed record HomeCompanionData(IReadOnlyList<HomeWeekEntry> Week, IReadOnlyList<HomeNumber> Numbers);

/// <summary>
/// El otro lado de Inicio común (lo pone el shell con el módulo Series): su propia viñeta («Continuar viendo», que la
/// vista dibuja con la plantilla del shell para su tipo) y lo que suma a «Esta semana» y a «Koma en números». Si falla,
/// Inicio sigue con lo de manga.
/// </summary>
public interface IHomeCompanion
{
    /// <summary>Carga su viñeta y devuelve lo de la semana que empieza el lunes <paramref name="monday"/>.</summary>
    Task<HomeCompanionData> LoadAsync(DateOnly monday, CancellationToken cancellationToken = default);
}

/// <summary>Un día de «Esta semana».</summary>
public sealed record WeekDay(DateOnly Date, bool IsToday, IReadOnlyList<WeekEvent> Events)
{
    public string Label => $"{MangaFormat.DayName(Date)} {Date.Day}";
    public IReadOnlyList<WeekEvent> Visible => Events.Take(3).ToList();
    public int Hidden => Math.Max(0, Events.Count - 3);
}

/// <summary>Una cifra de «Koma en números».</summary>
/// <param name="Area">Color de su área: «Leer» (manga), «Ver» (series), «Taller» (herramientas) o «Koma».</param>
public sealed record HomeNumber(string Value, string Label, string Area = "Koma");

/// <summary>Un archivo suelto (fuera de la biblioteca) abierto con el lector, para «Recientes».</summary>
public sealed record HomeRecentFile(string Path, string Name, int Page, int PageCount, bool Finished, DateTime UpdatedAt);

/// <summary>
/// Los archivos sueltos de «Recientes» (los guarda el lector, no el módulo Manga): los pone el shell. Sin él, Recientes
/// muestra solo los capítulos de la biblioteca.
/// </summary>
public interface IHomeRecentFiles
{
    Task<IReadOnlyList<HomeRecentFile>> LoadAsync(CancellationToken cancellationToken = default);

    /// <summary>Abre el archivo en el lector.</summary>
    Task OpenAsync(string path);
}

/// <summary>Una entrada de «Recientes»: un capítulo de la biblioteca o un archivo suelto.</summary>
public sealed record HomeRecentItem(string Title, string Detail, string State, string When, double Fraction, bool Finished, DateTime At,
    int? LocalChapterId = null, string? FilePath = null)
{
    public bool IsFile => FilePath is not null;
}

/// <summary>
/// Inicio: una portada con el saludo y Koma en números; Continuar leyendo, Novedades (todas las series con capítulos
/// nuevos, con buscar, descargar y descartar), Recientes (capítulos y archivos sueltos), ¿Dónde sigue el anime? y Esta
/// semana. «Continuar viendo» lo pone el módulo Series en su propia viñeta (<see cref="Companion"/>), junto con sus
/// estrenos de la semana. En una instalación nueva muestra por dónde empezar.
/// </summary>
public sealed partial class HomeViewModel(MangaViewsContext context) : MangaPageViewModel(context)
{
    public const int ContinueCount = 6;
    public const int NewsCount = 6;
    public const int RecentCount = 7;

    /// <summary>El lado Series de Inicio común (null = solo manga). La vista lo muestra en su viñeta.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCompanion))]
    public partial IHomeCompanion? Companion { get; set; }

    public bool HasCompanion => Companion is not null;

    /// <summary>Los archivos sueltos de Recientes (los pone el shell; null = solo capítulos de la biblioteca).</summary>
    public IHomeRecentFiles? RecentFiles { get; set; }

    public ObservableCollection<SeriesCardViewModel> ContinueReading { get; } = [];
    public ObservableCollection<HomeNewsItem> News { get; } = [];
    public ObservableCollection<HomeRecentItem> Recent { get; } = [];
    public ObservableCollection<WeekDay> Week { get; } = [];
    public ObservableCollection<HomeNumber> Numbers { get; } = [];

    /// <summary>Primer uso: sin series ni lecturas. Inicio muestra por dónde empezar.</summary>
    [ObservableProperty]
    public partial bool IsFresh { get; private set; }

    /// <summary>La frase de la portada («3 capítulos nuevos · 2 series a medias»).</summary>
    [ObservableProperty]
    public partial string Summary { get; private set; } = "";

    /// <summary>Series con capítulos nuevos en total (puede haber más de las que se ven).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MoreNewsText), nameof(HasMoreNews))]
    public partial int NewsTotal { get; private set; }

    /// <summary>Capítulos nuevos en total.</summary>
    [ObservableProperty]
    public partial int NewChapters { get; private set; }

    public bool HasMoreNews => NewsTotal > News.Count;
    public string MoreNewsText => $"Ver las {NewsTotal}";

    [ObservableProperty]
    public partial bool IsCheckingNews { get; private set; }

    /// <summary>Resultado de «Buscar ahora» (o su avance).</summary>
    [ObservableProperty]
    public partial string? NewsStatus { get; private set; }

    public bool HasRecent => Recent.Count > 0;

    [ObservableProperty]
    public partial string Greeting { get; private set; } = "Hola";

    [ObservableProperty]
    public partial string DateText { get; private set; } = "";

    /// <summary>«¿Dónde sigue el anime?» (null si no hay ningún anime enlazado con tramos).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWhere))]
    public partial WhereNextInfo? Where { get; private set; }

    [ObservableProperty]
    public partial string? WhereSeriesTitle { get; private set; }

    [ObservableProperty]
    public partial string? WhereCoverPath { get; private set; }

    /// <summary>La línea de la historia en pequeño de «¿Dónde sigue el anime?» (null si no hay <see cref="Where"/>).</summary>
    [ObservableProperty]
    public partial MiniStory? Story { get; private set; }

    public bool HasWhere => Where is not null;
    public bool HasContinue => ContinueReading.Count > 0;
    public bool HasNews => News.Count > 0;

    private string? _wherePreferredGroup;

    protected override async Task OnLoadAsync(object? parameter)
    {
        var now = Context.Now();
        Greeting = now.Hour switch { < 6 => "Buenas noches", < 13 => "Buenos días", < 21 => "Buenas tardes", _ => "Buenas noches" };
        DateText = now.ToString("dddd, d 'de' MMMM", System.Globalization.CultureInfo.GetCultureInfo("es-ES"));

        await LoadContinueAsync();
        await LoadWhereAsync();
        var news = await Discover.GetNewsAsync();
        ShowNews(news);

        var reading = await Library.GetReadingOverviewAsync(60, 12);
        await LoadRecentAsync(reading, now);
        var today = DateOnly.FromDateTime(now);
        var companion = await LoadCompanionAsync(Monday(today));
        BuildWeek(today, news, reading, companion?.Week);

        var overview = await Library.GetOverviewAsync();
        Numbers.Clear();
        Numbers.Add(new(MangaFormat.Number(overview.MySeries + overview.ReadySeries), "series de manga", "Leer"));
        Numbers.Add(new(MangaFormat.Number(overview.LocalChapters), "capítulos en disco", "Leer"));
        Numbers.Add(new(MangaFormat.Plural(reading.CurrentStreak, "día", "días"), reading.ReadToday ? "de racha (hoy ya leíste)" : "de racha de lectura", "Leer"));
        Numbers.Add(new(MangaFormat.Number(overview.NewChapters), "capítulos nuevos sin descargar"));
        Numbers.Add(new(MangaFormat.Number(overview.ActiveQueues), "colas de descarga activas", "Taller"));
        Numbers.Add(new(MangaFormat.Size(overview.Bytes), "ocupa la biblioteca", "Taller"));
        foreach (var n in companion?.Numbers ?? []) Numbers.Add(n);

        IsFresh = overview.MySeries + overview.ReadySeries == 0 && reading.Recent.Count == 0 && Recent.Count == 0;
        Summary = BuildSummary();
    }

    /// <summary>La frase de la portada: lo que hay de nuevo y lo que quedó a medias, o por dónde empezar.</summary>
    private string BuildSummary()
    {
        if (IsFresh) return "Bienvenido. Trae tus mangas desde una fuente o ábrelos desde tu biblioteca, y Koma se ocupa del resto.";
        var parts = new List<string>();
        if (NewChapters > 0) parts.Add($"{MangaFormat.Plural(NewChapters, "capítulo nuevo", "capítulos nuevos")} en {MangaFormat.Plural(NewsTotal, "serie", "series")}");
        if (ContinueReading.Count > 0) parts.Add($"{MangaFormat.Plural(ContinueReading.Count, "serie", "series")} a medias");
        return parts.Count == 0 ? "Estás al día." : string.Join(" · ", parts) + ".";
    }

    private void ShowNews(IReadOnlyList<MangaNewsSeries> news)
    {
        News.Clear();
        foreach (var n in news.Take(NewsCount)) News.Add(new HomeNewsItem(n));
        NewsTotal = news.Count;
        NewChapters = news.Sum(n => n.Items.Count);
        OnPropertyChanged(nameof(HasNews));
        OnPropertyChanged(nameof(HasMoreNews));
    }

    /// <summary>Recientes: los capítulos del historial (uno por capítulo) y los archivos sueltos del lector, lo último primero.</summary>
    private async Task LoadRecentAsync(MangaReadingOverview reading, DateTime now)
    {
        var items = reading.Recent.DistinctBy(e => e.LocalChapterId)
            .Select(e => new HomeRecentItem(e.Series, e.Label, e.Finished ? "Leído" : $"Pág. {e.Page} de {e.Pages}", Ago(e.ViewedAt, now),
                e.Finished ? 1 : e.Pages <= 0 ? 0 : Math.Clamp((double)e.Page / e.Pages, 0, 1), e.Finished, e.ViewedAt, LocalChapterId: e.LocalChapterId))
            .ToList();
        if (RecentFiles is { } files)
        {
            try
            {
                foreach (var f in await files.LoadAsync())
                {
                    var at = f.UpdatedAt.Kind == DateTimeKind.Utc ? f.UpdatedAt.ToLocalTime() : f.UpdatedAt;
                    var state = f.Finished ? "Leído" : f.PageCount > 0 ? $"Pág. {f.Page + 1} de {f.PageCount}" : "";
                    var fraction = f.Finished ? 1 : f.PageCount <= 0 ? 0 : Math.Clamp((double)(f.Page + 1) / f.PageCount, 0, 1);
                    items.Add(new HomeRecentItem(f.Name, "Archivo", state, Ago(at, now), fraction, f.Finished, at, FilePath: f.Path));
                }
            }
            catch (Exception)
            {
                // Sin los archivos sueltos, Recientes sigue con los capítulos.
            }
        }
        Recent.Clear();
        foreach (var item in items.OrderByDescending(i => i.At).Take(RecentCount)) Recent.Add(item);
        OnPropertyChanged(nameof(HasRecent));
    }

    /// <summary>«hace 5 min», «hoy, 18:20», «ayer, 22:10», «12 oct».</summary>
    internal static string Ago(DateTime when, DateTime now)
    {
        var local = when.Kind == DateTimeKind.Utc ? when.ToLocalTime() : when;
        var span = now - local;
        if (span < TimeSpan.FromMinutes(1)) return "ahora";
        if (span < TimeSpan.FromHours(1)) return $"hace {(int)span.TotalMinutes} min";
        if (local.Date == now.Date) return $"hoy, {local:HH:mm}";
        if (local.Date == now.Date.AddDays(-1)) return $"ayer, {local:HH:mm}";
        return local.ToString("d MMM", System.Globalization.CultureInfo.GetCultureInfo("es-ES"));
    }

    private static DateOnly Monday(DateOnly day) => day.AddDays(-(((int)day.DayOfWeek + 6) % 7));

    /// <summary>El lado Series (si lo hay); un fallo suyo no tumba Inicio: se queda sin sus datos.</summary>
    private async Task<HomeCompanionData?> LoadCompanionAsync(DateOnly monday)
    {
        if (Companion is not { } companion) return null;
        try { return await companion.LoadAsync(monday); }
        catch (Exception) { return null; }
    }

    private async Task LoadContinueAsync()
    {
        var page = await Library.GetSeriesPageAsync(new MangaSeriesQuery(MangaRoot.Downloads, Sort: MangaSeriesSort.LastRead, Descending: true, Count: 24));
        ContinueReading.Clear();
        foreach (var card in page.Items.Where(c => c.LastReadAt is not null && c.Unread > 0 && c.ReadStatus != MangaReadStatus.Completed).Take(ContinueCount))
            ContinueReading.Add(new SeriesCardViewModel(card, false));
        OnPropertyChanged(nameof(HasContinue));
    }

    private async Task LoadWhereAsync()
    {
        Where = null;
        Story = null;
        var hero = WhereNext.PickHero(await Context.Anime.GetLinksAsync());
        if (hero is null || hero.AdaptedTo is not { } adapted || hero.NextChapter is not { } next) return;
        var detail = await Library.GetSeriesDetailAsync(hero.MangaSeriesId);
        if (detail is null) return;
        WhereSeriesTitle = detail.Title;
        WhereCoverPath = detail.CoverPath;
        _wherePreferredGroup = detail.Rules.PreferredGroup ?? detail.PreferredGroup;
        // El mismo catálogo guardado sirve para el botón (leer o descargar) y para la línea de la historia en pequeño.
        var catalog = await Library.GetCatalogAsync(hero.MangaSeriesId, 0, WhereNext.CatalogPage);
        Where = WhereNext.FromCatalog(hero, adapted, next, catalog, detail.SourceName);
        Story = MiniStory.Build(catalog, hero.Ranges, next);
    }

    /// <summary>
    /// La semana de lunes a domingo: estrenos de Series (<paramref name="extra"/>, primero), capítulos nuevos (Novedades) y
    /// lecturas de cada día.
    /// </summary>
    internal void BuildWeek(DateOnly today, IReadOnlyList<MangaNewsSeries> news, MangaReadingOverview reading, IReadOnlyList<HomeWeekEntry>? extra = null)
    {
        var monday = Monday(today);
        var events = new Dictionary<DateOnly, List<WeekEvent>>();
        foreach (var e in extra ?? []) Add(e.Date, e.Event);
        foreach (var series in news)
            foreach (var item in series.Items)
            {
                var day = item.PublishedAt ?? DateOnly.FromDateTime(item.DetectedAt);
                Add(day, new WeekEvent(series.Title, $"Cap. {item.Number} nuevo", "info", series.SeriesId));
            }
        foreach (var entry in reading.Recent)
            Add(DateOnly.FromDateTime(entry.ViewedAt), new WeekEvent(entry.Series, entry.Finished ? $"Leíste {entry.Label}" : $"{entry.Label} · pág. {entry.Page}", "accent", entry.SeriesId));

        Week.Clear();
        for (var i = 0; i < 7; i++)
        {
            var date = monday.AddDays(i);
            Week.Add(new WeekDay(date, date == today, events.TryGetValue(date, out var list) ? list : []));
        }

        void Add(DateOnly day, WeekEvent e)
        {
            if (day < monday || day > monday.AddDays(6)) return;
            if (!events.TryGetValue(day, out var list)) events[day] = list = [];
            list.Add(e);
        }
    }

    [RelayCommand]
    private Task ContinueAsync(SeriesCardViewModel? card) => card is null ? Task.CompletedTask : ContinueSeriesAsync(card.Id);

    [RelayCommand]
    private void Open(int seriesId) => OpenSeries(seriesId);

    [RelayCommand]
    private void OpenWeekEvent(WeekEvent? e)
    {
        if (e?.TargetKey is { } key) Context.Navigation.NavigateTo(key, e.TargetParameter);
        else if (e?.SeriesId is { } id) OpenSeries(id);
    }

    /// <summary>Botón de «¿Dónde sigue el anime?»: leer desde ese capítulo o descargarlo hasta el último de la fuente.</summary>
    [RelayCommand]
    private async Task WhereActionAsync()
    {
        if (Where is not { } where) return;
        var seriesId = where.Link.MangaSeriesId;
        if (where.Action == WhereNextAction.Read) await OpenChapterAsync(seriesId, where.NextText);
        else if (where.Action == WhereNextAction.Download)
        {
            var to = MangaFormat.ChapterValue(where.LatestInSource) ?? where.Next;
            if (await EnqueueRangeAsync(seriesId, WhereSeriesTitle ?? where.Link.AnimeTitle, where.Next, to, _wherePreferredGroup) is not null)
                await TryAsync(LoadWhereAsync);
        }
    }

    [RelayCommand]
    private void WhereStory()
    {
        if (Where is { } where) Context.Navigation.NavigateTo(MangaViews.DetailKey, new SeriesDetailRequest(where.Link.MangaSeriesId, SeriesDetailTab.Story));
    }

    [RelayCommand]
    private async Task DownloadNewsAsync(HomeNewsItem? item)
    {
        if (item is null || item.IsQueued) return;
        MangaEnqueueResult? result = null;
        if (!await TryAsync(async () => result = await Discover.DownloadNewsAsync(item.SeriesId))) return;
        item.IsQueued = true;
        if (result is not null) ShowEnqueued(result, item.Title);
    }

    [RelayCommand]
    private async Task DownloadAllNewsAsync()
    {
        var pending = News.Where(i => !i.IsQueued).ToList();
        if (pending.Count == 0) return;
        var added = 0;
        foreach (var item in pending)
            if (await TryAsync(async () => added += (await Discover.DownloadNewsAsync(item.SeriesId))?.Added ?? 0)) item.IsQueued = true;
        Toasts.Show($"{MangaFormat.Plural(added, "capítulo", "capítulos")} a la cola");
    }

    /// <summary>Descarta las novedades de una serie (no se descargan y dejan de aparecer).</summary>
    [RelayCommand]
    private async Task DismissNewsAsync(HomeNewsItem? item)
    {
        if (item is null) return;
        if (!await TryAsync(() => Discover.DismissNewsAsync(item.SeriesId))) return;
        await TryAsync(async () => ShowNews(await Discover.GetNewsAsync()));
        Summary = BuildSummary();
    }

    /// <summary>«Buscar ahora»: el avance llega por notificación; al terminar se releen las novedades.</summary>
    [RelayCommand]
    private async Task CheckNewsAsync()
    {
        if (IsCheckingNews) return;
        IsCheckingNews = true;
        NewsStatus = "Buscando…";
        try
        {
            MangaNewsCheck? check = null;
            if (!await TryAsync(async () => check = await Discover.CheckNewsAsync()))
            {
                NewsStatus = null;
                return;
            }
            NewsStatus = check!.NewChapters == 0 ? "No hay capítulos nuevos." : $"{MangaFormat.Plural(check.NewChapters, "capítulo nuevo", "capítulos nuevos")}";
            await TryAsync(async () => ShowNews(await Discover.GetNewsAsync()));
            Summary = BuildSummary();
        }
        finally { IsCheckingNews = false; }
    }

    /// <summary>Sigue con lo reciente: el capítulo en su página (desde el principio si ya se leyó) o el archivo suelto.</summary>
    [RelayCommand]
    private async Task OpenRecentAsync(HomeRecentItem? item)
    {
        if (item is null) return;
        if (item.FilePath is { } path)
        {
            if (RecentFiles is { } files) await TryAsync(() => files.OpenAsync(path));
            return;
        }
        if (item.LocalChapterId is not { } id) return;
        MangaReadTarget? target = null;
        if (!await TryAsync(async () => target = await Library.ResolveChapterAsync(id))) return;
        await OpenTargetAsync(item.Finished ? target! with { StartPage = 1 } : target!);
    }

    [RelayCommand]
    private void Go(string key) => Context.Navigation.NavigateTo(key);

    protected override void OnProgress(ProgressNotification n)
    {
        if (n.Operation == MangaOperations.News && n.Message is null && n.Total > 0 && IsCheckingNews)
            NewsStatus = $"Buscando… {n.Done} de {n.Total}";
        // De la búsqueda de novedades solo cuenta el final (trae el resumen); el avance no cambia Inicio.
        var relevant = n.Operation is MangaOperations.ChapterFinished or MangaOperations.LibraryChanged
                       || (n.Operation == MangaOperations.News && n.Message is not null);
        if (relevant && IsVisible && !IsBusy && !IsCheckingNews) _ = LoadAsync();
    }
}
