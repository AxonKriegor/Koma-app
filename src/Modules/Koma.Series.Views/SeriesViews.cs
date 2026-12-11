using System.Windows;
using Koma.Contracts;
using Koma.Contracts.Series;
using Koma.Series.Views.ViewModels;
using Koma.UI.Services;

namespace Koma.Series.Views;

/// <summary>Una pantalla del módulo para el menú lateral del shell.</summary>
/// <param name="Key">Clave de navegación (<see cref="INavigationService.NavigateTo"/>).</param>
/// <param name="IconKey">Recurso del icono en Koma.UI (Themes/Icons.xaml).</param>
/// <param name="InMenu">false = pantalla interna (la ficha se abre desde el catálogo con el id de la serie).</param>
public sealed record SeriesScreen(string Key, string Title, string IconKey, bool InMenu = true);

/// <summary>
/// Puente con core.db para los identificadores externos (la tabla <c>ExternalIds</c> la escribe el shell, D-02). Las
/// vistas lo usan para guardar el enlace con AniList que devuelve el módulo y para pedirle el calendario de emisión.
/// </summary>
public interface ISeriesExternalIds
{
    /// <summary>Los enlaces <c>("series", id, "anilist", …)</c> guardados.</summary>
    Task<IReadOnlyList<AniListLink>> GetAniListLinksAsync(CancellationToken ct = default);

    /// <summary>Guarda (o sustituye) un identificador: una fila por serie y proveedor.</summary>
    Task SaveAsync(ExternalIdRecord record, CancellationToken ct = default);
}

/// <summary>En memoria: para las pruebas y mientras el shell no conecte core.db.</summary>
public sealed class InMemorySeriesExternalIds : ISeriesExternalIds
{
    private readonly Dictionary<(long, string), ExternalIdRecord> _rows = [];
    private readonly Lock _lock = new();

    public Task<IReadOnlyList<AniListLink>> GetAniListLinksAsync(CancellationToken ct = default)
    {
        lock (_lock)
        {
            IReadOnlyList<AniListLink> links = _rows.Values
                .Where(r => r.Module == SeriesModule.ExternalIdModule && r.Provider == SeriesModule.AniListProvider && int.TryParse(r.ExternalId, out _))
                .Select(r => new AniListLink((int)r.LocalId, int.Parse(r.ExternalId, System.Globalization.CultureInfo.InvariantCulture))).ToList();
            return Task.FromResult(links);
        }
    }

    public Task SaveAsync(ExternalIdRecord record, CancellationToken ct = default)
    {
        lock (_lock) _rows[(record.LocalId, record.Provider)] = record;
        return Task.CompletedTask;
    }
}

/// <summary>
/// Reparte las notificaciones de progreso del módulo (las que llegan por <c>IModuleClient.Progress</c>) a los
/// ViewModels, en el hilo de la interfaz.
/// </summary>
public sealed class SeriesProgressHub(Action<Action>? dispatch = null)
{
    private readonly Action<Action> _dispatch = dispatch ?? DispatchToUi;

    public event EventHandler<ProgressNotification>? Received;

    /// <summary>Lo llama el shell con cada notificación del módulo Series (las de otros módulos se ignoran).</summary>
    public void Publish(ProgressNotification notification)
    {
        if (notification.ModuleId != SeriesModule.Id) return;
        _dispatch(() => Received?.Invoke(this, notification));
    }

    private static void DispatchToUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(action);
    }
}

/// <summary>Lo que comparten los ViewModels del módulo: el servicio (en el shell, el proxy IPC) y los del shell.</summary>
public sealed class SeriesViewsContext(ISeriesService service, INavigationService navigation, IDialogService dialogs, IToastService toasts,
    ISeriesExternalIds externalIds, SeriesProgressHub progress, Func<DateOnly>? today = null, IVideoPlayerLauncher? player = null)
{
    public ISeriesService Service { get; } = service;
    public INavigationService Navigation { get; } = navigation;
    public IDialogService Dialogs { get; } = dialogs;
    public IToastService Toasts { get; } = toasts;
    public ISeriesExternalIds ExternalIds { get; } = externalIds;
    public SeriesProgressHub Progress { get; } = progress;

    /// <summary>El reproductor de Koma (D-17); null = solo el reproductor externo.</summary>
    public IVideoPlayerLauncher? Player { get; } = player;

    /// <summary>El reproductor de Koma dentro del modo cine (null: el modo cine abre la ventana del reproductor).</summary>
    public Func<IInlinePlayer>? InlinePlayer { get; init; }

    /// <summary>Miniaturas de los episodios para el modo cine (null: las tarjetas muestran el fondo de la serie).</summary>
    public IEpisodeThumbnails? Thumbnails { get; init; }

    /// <summary>Hoy (día local); las pruebas lo fijan.</summary>
    public Func<DateOnly> Today { get; } = today ?? (() => DateOnly.FromDateTime(DateTime.Now));

    /// <summary>Búsqueda de carátulas en AniList en segundo plano, común a todas las pantallas (una sola a la vez).</summary>
    public CoverSearch Covers => _covers ??= new CoverSearch(this);
    private CoverSearch? _covers;
}

/// <summary>
/// Punto de enchufe de las vistas de Series en el shell:
/// <code>
/// // 1. Recursos (plantillas ViewModel → vista y diálogos), después de KomaTheme.Load:
/// Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = SeriesViews.TemplatesSource });
/// // 2. Pantallas, con el proxy IPC del módulo:
/// var series = SeriesViews.Register(navigation, client.GetService&lt;ISeriesService&gt;(), dialogs, toasts, externalIds);
/// client.Progress += (_, n) =&gt; series.Progress.Publish(n);
/// // 3. Menú lateral: SeriesViews.Screens (grupo «Series»).
/// </code>
/// </summary>
public static class SeriesViews
{
    public const string GroupTitle = "Series";

    public const string CatalogKey = "series.catalogo";
    public const string DetailKey = "series.ficha";
    public const string LibraryKey = "series.biblioteca";
    public const string CalendarKey = "series.calendario";
    public const string StatisticsKey = "series.estadisticas";
    /// <summary>Modo cine: las series a pantalla completa (se abre desde el Catálogo).</summary>
    public const string CinemaKey = "series.cine";

    /// <summary>Las pantallas del grupo Series (las mismas del menú de koma-demo.html), en orden.</summary>
    public static IReadOnlyList<SeriesScreen> Screens { get; } =
    [
        new(CatalogKey, "Catálogo", "IconTv"),
        new(LibraryKey, "Biblioteca de video", "IconFolder"),
        new(CalendarKey, "Calendario", "IconCalendar"),
        new(StatisticsKey, "Estadísticas", "IconChart"),
        new(DetailKey, "Ficha de la serie", "IconTv", InMenu: false),
        new(CinemaKey, "Modo cine", "IconFull", InMenu: false),
    ];

    /// <summary>Plantillas de las pantallas y de los diálogos del módulo (fusionarlas en los recursos de la aplicación).</summary>
    public static Uri TemplatesSource
    {
        get
        {
            // Las direcciones «pack://» las registra Application; sin ella (pruebas) hay que tocar la clase antes (como KomaTheme).
            if (!UriParser.IsKnownScheme("pack")) _ = Application.Current;
            if (!UriParser.IsKnownScheme("pack")) _ = System.IO.Packaging.PackUriHelper.UriSchemePack;
            return new Uri("pack://application:,,,/Koma.Series.Views;component/SeriesTemplates.xaml", UriKind.Absolute);
        }
    }

    /// <summary>
    /// Registra las pantallas en la navegación del shell. Los ViewModels son únicos (se recargan al mostrarse); la ficha
    /// recibe el id de la serie como parámetro de <see cref="INavigationService.NavigateTo"/>.
    /// </summary>
    /// <param name="externalIds">core.db › ExternalIds (enlaces con AniList); null = en memoria.</param>
    /// <param name="dispatch">Cómo pasar al hilo de la interfaz (null = el Dispatcher de la aplicación).</param>
    /// <param name="player">El reproductor de Koma (<c>Koma.exe --player</c>); null = solo el externo.</param>
    public static SeriesViewsContext Register(INavigationService navigation, ISeriesService service, IDialogService dialogs, IToastService toasts,
        ISeriesExternalIds? externalIds = null, Action<Action>? dispatch = null, IVideoPlayerLauncher? player = null,
        Func<IInlinePlayer>? inlinePlayer = null, IEpisodeThumbnails? thumbnails = null)
    {
        var context = new SeriesViewsContext(service, navigation, dialogs, toasts, externalIds ?? new InMemorySeriesExternalIds(),
            new SeriesProgressHub(dispatch), player: player) { InlinePlayer = inlinePlayer, Thumbnails = thumbnails };
        Register(context);
        return context;
    }

    public static void Register(SeriesViewsContext context)
    {
        var catalog = new Lazy<CatalogViewModel>(() => new CatalogViewModel(context));
        var detail = new Lazy<SeriesDetailViewModel>(() => new SeriesDetailViewModel(context));
        var library = new Lazy<LibraryViewModel>(() => new LibraryViewModel(context));
        var calendar = new Lazy<CalendarViewModel>(() => new CalendarViewModel(context));
        var statistics = new Lazy<StatisticsViewModel>(() => new StatisticsViewModel(context));
        var cinema = new Lazy<CinemaViewModel>(() => new CinemaViewModel(context, new PlayerContinueSource()));
        context.Navigation.Register(CatalogKey, () => catalog.Value);
        context.Navigation.Register(DetailKey, () => detail.Value);
        context.Navigation.Register(LibraryKey, () => library.Value);
        context.Navigation.Register(CalendarKey, () => calendar.Value);
        context.Navigation.Register(StatisticsKey, () => statistics.Value);
        context.Navigation.Register(CinemaKey, () => cinema.Value);
    }
}
