using System.Windows;
using Koma.Contracts;
using Koma.Contracts.Manga;
using Koma.Manga.Views.ViewModels;
using Koma.UI.Services;

namespace Koma.Manga.Views;

/// <summary>Una pantalla del módulo Manga para el menú lateral del shell.</summary>
/// <param name="Key">Clave de navegación estable (<see cref="INavigationService.NavigateTo"/> y <c>--page</c>).</param>
/// <param name="Group">Grupo del menú lateral («Manga», «Herramientas», «Sistema»).</param>
/// <param name="IconKey">Recurso del icono en Koma.UI (Themes/Icons.xaml).</param>
/// <param name="InMenu">false = pantalla interna (la ficha se abre con el id de la serie; Fuentes va en Ajustes).</param>
public sealed record MangaScreen(string Key, string Group, string Title, string IconKey, string Description, bool InMenu = true);

/// <summary>
/// Punto de enchufe de las vistas de Manga en el shell:
/// <code>
/// // 1. Recursos (plantillas ViewModel → vista y diálogos), después de KomaTheme.Load:
/// Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = MangaViews.TemplatesSource });
/// // 2. Pantallas, con los proxies IPC del módulo:
/// var manga = MangaViews.Register(navigation, client.GetService&lt;IMangaService&gt;(), client.GetService&lt;IMangaDownloadsService&gt;(),
///     client.GetService&lt;IMangaDiscoverService&gt;(), client.GetService&lt;IMangaToolsService&gt;(), dialogs, toasts, readerLauncher, animeLinks);
/// client.Progress += (_, n) =&gt; manga.OnProgress(n);
/// // 3. Menú lateral: MangaViews.Screens.
/// </code>
/// </summary>
public static class MangaViews
{
    public const string GroupTitle = "Manga";

    public const string HomeKey = "manga.inicio";
    public const string LibraryKey = "manga.biblioteca";
    public const string ReadyKey = "manga.listas";
    public const string DetailKey = "manga.ficha";
    public const string AddKey = "manga.anadir";
    public const string DownloadsKey = "manga.descargas";
    public const string ExploreKey = "manga.explorar";
    public const string NewsKey = "manga.novedades";
    public const string HealthKey = "manga.salud";
    public const string HistoryKey = "manga.historial";
    public const string SourcesKey = "manga.fuentes";

    /// <summary>Las pantallas del módulo, en el orden del menú de koma-demo.html.</summary>
    public static IReadOnlyList<MangaScreen> Screens { get; } =
    [
        new(HomeKey, "General", "Inicio", "IconHome", "Continuar leyendo, ¿Dónde sigue el anime?, novedades y la semana."),
        // Mi Biblioteca: todos los mangas, descargados o copiados a mano, cada uno con su ficha.
        new(LibraryKey, GroupTitle, "Mi Biblioteca", "IconBookshelf", "Todos tus mangas, descargados o copiados a mano, cada uno con su ficha y su carátula."),
        // Listas se abre desde Mi Biblioteca.
        new(ReadyKey, GroupTitle, "Listas", "IconShelf", "Series terminadas y archivadas (la segunda raíz de la biblioteca).", InMenu: false),
        new(AddKey, GroupTitle, "Añadir", "IconPlus", "Pega la URL de una ficha o de un capítulo de cualquiera de las fuentes."),
        new(DownloadsKey, GroupTitle, "Descargas", "IconDownload", "Dos carriles, descargas y disco, con el progreso en vivo."),
        new(ExploreKey, GroupTitle, "Explorar", "IconCompass", "El catálogo y el índice completo de cada fuente."),
        // Novedades vive en Inicio; la pantalla completa (con cómo se buscan) se abre desde «Ver todas».
        new(NewsKey, GroupTitle, "Novedades", "IconSparkle", "Capítulos nuevos de las series que sigues.", InMenu: false),
        new(HealthKey, "Herramientas", "Salud", "IconPulse", "Incompletos, repetidos, series parecidas y otras observaciones de la biblioteca."),
        new(HistoryKey, "Herramientas", "Historial", "IconClock", "Descargas y lecturas."),
        new(SourcesKey, "Sistema", "Fuentes", "IconWifi", "Ajustes › Fuentes: activar, cambiar de dominio, probar y Madara.", InMenu: false),
        new(DetailKey, GroupTitle, "Ficha de la serie", "IconBook", "Capítulos, línea de la historia, anime, catálogo y reglas.", InMenu: false),
    ];

    /// <summary>Plantillas de las pantallas, de los diálogos y del estante del módulo (fusionarlas en los recursos de la aplicación).</summary>
    public static Uri TemplatesSource
    {
        get
        {
            // Las direcciones «pack://» las registra Application; sin ella (pruebas) hay que tocar la clase antes (como KomaTheme).
            if (!UriParser.IsKnownScheme("pack")) _ = Application.Current;
            if (!UriParser.IsKnownScheme("pack")) _ = System.IO.Packaging.PackUriHelper.UriSchemePack;
            return new Uri("pack://application:,,,/Koma.Manga.Views;component/Themes/MangaTemplates.xaml", UriKind.Absolute);
        }
    }

    /// <summary>Fusiona las plantillas en <paramref name="target"/> (normalmente <c>Application.Current.Resources</c>, después de Koma.UI).</summary>
    public static ResourceDictionary LoadTemplates(ResourceDictionary target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var templates = new ResourceDictionary { Source = TemplatesSource };
        target.MergedDictionaries.Add(templates);
        return templates;
    }

    /// <summary>
    /// Registra las pantallas en la navegación del shell. Los ViewModels son únicos (se crean al entrar por primera vez y
    /// se recargan al mostrarse); la ficha recibe el id de la serie como parámetro de <see cref="INavigationService.NavigateTo"/>
    /// y Añadir, opcionalmente, una URL para analizarla.
    /// </summary>
    /// <param name="reader">Abre el lector en su propio proceso (<c>Koma.exe --reader serie:capítulo[:página]</c>).</param>
    /// <param name="anime">Lado anime (core.db + Series); null = sin enlaces.</param>
    /// <param name="dispatch">Cómo pasar al hilo de la interfaz (null = el Dispatcher de la aplicación).</param>
    /// <param name="compressor">El Compresor, para «Crear CBZ del tomo» (null = sin esa opción).</param>
    /// <param name="files">Copiar mangas a la biblioteca y abrir archivos sueltos (null = sin esas opciones).</param>
    public static MangaViewsHost Register(INavigationService navigation, IMangaService library, IMangaDownloadsService downloads,
        IMangaDiscoverService discover, IMangaToolsService tools, IDialogService dialogs, IToastService toasts, IReaderLauncher reader,
        IAnimeLinkProvider? anime = null, Action<Action>? dispatch = null, Koma.Contracts.Compressor.ICompressorService? compressor = null,
        ILibraryFiles? files = null)
    {
        ArgumentNullException.ThrowIfNull(navigation);
        var context = new MangaViewsContext(library, downloads, discover, tools, navigation, dialogs, toasts, reader, anime ?? NoAnimeLinks.Instance,
            new MangaProgressHub(dispatch)) { Compressor = compressor, Files = files ?? NoLibraryFiles.Instance };
        var host = new MangaViewsHost(context);
        navigation.Register(HomeKey, () => host.Home);
        navigation.Register(LibraryKey, () => host.MySeries);
        navigation.Register(ReadyKey, () => host.Ready);
        navigation.Register(DetailKey, () => host.Detail);
        navigation.Register(AddKey, () => host.Add);
        navigation.Register(DownloadsKey, () => host.DownloadsScreen);
        navigation.Register(ExploreKey, () => host.Explore);
        navigation.Register(NewsKey, () => host.News);
        navigation.Register(HealthKey, () => host.Health);
        navigation.Register(HistoryKey, () => host.History);
        navigation.Register(SourcesKey, () => host.Sources);
        return host;
    }
}

/// <summary>
/// Los ViewModels del módulo (creados al usarse por primera vez) y lo que el shell les pasa desde fuera: las
/// notificaciones del proceso Manga y el aviso de reinicio.
/// </summary>
public sealed class MangaViewsHost
{
    private readonly Lazy<HomeViewModel> _home;
    private readonly Lazy<LibraryViewModel> _mySeries;
    private readonly Lazy<LibraryViewModel> _ready;
    private readonly Lazy<SeriesDetailViewModel> _detail;
    private readonly Lazy<AddViewModel> _add;
    private readonly Lazy<DownloadsViewModel> _downloads;
    private readonly Lazy<ExploreViewModel> _explore;
    private readonly Lazy<NewsViewModel> _news;
    private readonly Lazy<HealthViewModel> _health;
    private readonly Lazy<HistoryViewModel> _history;
    private readonly Lazy<SourcesViewModel> _sources;

    public MangaViewsHost(MangaViewsContext context)
    {
        Context = context ?? throw new ArgumentNullException(nameof(context));
        _home = new(() => new HomeViewModel(context));
        _mySeries = new(() => new LibraryViewModel(context, MangaRoot.Downloads));
        _ready = new(() => new LibraryViewModel(context, MangaRoot.Ready));
        _detail = new(() => new SeriesDetailViewModel(context));
        _add = new(() => new AddViewModel(context));
        _downloads = new(() => new DownloadsViewModel(context));
        _explore = new(() => new ExploreViewModel(context));
        _news = new(() => new NewsViewModel(context));
        _health = new(() => new HealthViewModel(context));
        _history = new(() => new HistoryViewModel(context));
        _sources = new(() => new SourcesViewModel(context));
    }

    public MangaViewsContext Context { get; }

    public HomeViewModel Home => _home.Value;
    public LibraryViewModel MySeries => _mySeries.Value;
    public LibraryViewModel Ready => _ready.Value;
    public SeriesDetailViewModel Detail => _detail.Value;
    public AddViewModel Add => _add.Value;
    public DownloadsViewModel DownloadsScreen => _downloads.Value;
    public ExploreViewModel Explore => _explore.Value;
    public NewsViewModel News => _news.Value;
    public HealthViewModel Health => _health.Value;
    public HistoryViewModel History => _history.Value;
    public SourcesViewModel Sources => _sources.Value;

    /// <summary>El módulo pidió reiniciarse (tras restaurar una copia de manga.db): el shell reinicia el proceso Manga.</summary>
    public event EventHandler? RestartRequested
    {
        add => Context.RestartRequested += value;
        remove => Context.RestartRequested -= value;
    }

    /// <summary>
    /// Notificación de progreso de cualquier módulo (desde cualquier hilo): las del módulo Manga se pasan al hilo de la
    /// interfaz y llegan a las pantallas (Descargas actualiza sus filas en su sitio, la ficha y Mis series se refrescan…).
    /// </summary>
    public void OnProgress(ProgressNotification notification) => Context.Progress.Publish(notification);

    /// <summary><c>--page manga.ficha:12</c> o un aviso de la campana («series:12»): abre la ficha de esa serie.</summary>
    public bool OpenSeries(int seriesId) => Context.Navigation.NavigateTo(MangaViews.DetailKey, seriesId);
}
