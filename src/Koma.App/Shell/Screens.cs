namespace Koma.App.Shell;

/// <summary>Una pantalla del menú lateral (tabla «Pantallas del shell» de arquitectura.md).</summary>
/// <param name="Key">Clave de navegación («manga.series», «ajustes»…); también vale para <c>--page</c>.</param>
/// <param name="Icon">Clave del icono de Koma.UI (Icons.xaml).</param>
/// <param name="Description">Qué será la pantalla, para la página «Próximamente».</param>
/// <param name="Highlights">Lo principal que traerá (unas pocas líneas).</param>
/// <param name="Origin">De qué app de origen sale.</param>
/// <param name="Arrives">Cuándo llega («Fase 3 · módulo Manga»…).</param>
/// <param name="Target">Si no es null, el elemento lleva a otra pantalla con un parámetro (Copias → Ajustes › Copias).</param>
/// <param name="Ready">Pantalla real (de un módulo ya enchufado o del shell): la registra quien la da, no es «Próximamente».</param>
/// <param name="InMenu">false = pantalla interna (la ficha de una serie): vale para navegar y para <c>--page</c>, no sale en el menú.</param>
/// <param name="Subgroup">Submenú dentro del grupo (Herramientas › «Compresor» o «Descargas»), o null.</param>
internal sealed record ScreenInfo(
    string Key,
    string Group,
    string Title,
    string Icon,
    string Description = "",
    IReadOnlyList<string>? Highlights = null,
    string Origin = "",
    string Arrives = "",
    (string Key, string Parameter)? Target = null,
    bool Ready = false,
    bool InMenu = true,
    string? Subgroup = null)
{
    public bool IsComingSoon => Target is null && Key != ScreenKeys.Settings && !Ready;
}

internal static class ScreenKeys
{
    public const string Home = "inicio";
    public const string Settings = "ajustes";
    /// <summary>Manga › Mi Biblioteca (las carpetas reales de la biblioteca).</summary>
    public const string Library = "biblioteca";
    /// <summary>La antigua pantalla Lector: lleva a Mi Biblioteca (--page lector).</summary>
    public const string Reader = "lector";
    public const string Recent = "lector.recientes";
    public const string Share = "compartir";
    public const string Diagnostics = "diagnostico";
    public const string Help = "ayuda";
}

/// <summary>
/// El menú del shell: grupos y pantallas. Todos los módulos están enchufados: sus pantallas las dan sus vistas (Manga,
/// Series, el Compresor) o el shell (Inicio común, Lector, Recientes, Compartir, Ajustes, Diagnóstico).
/// </summary>
internal static class Screens
{
    /// <summary>Las del módulo Manga de un grupo del menú, tal como las da <c>Koma.Manga.Views</c> (su Inicio es el Inicio común).</summary>
    private static IEnumerable<ScreenInfo> MangaScreens(string group) =>
        Koma.Manga.Views.MangaViews.Screens.Where(s => s.Group == group && s.Key != Koma.Manga.Views.MangaViews.HomeKey)
            .Select(s => new ScreenInfo(s.Key, s.Group, s.Title, s.IconKey, s.Description, Ready: true, InMenu: s.InMenu));

    /// <summary>Las pantallas del grupo Series, tal como las da <c>Koma.Series.Views</c>.</summary>
    private static IEnumerable<ScreenInfo> SeriesScreens =>
        Koma.Series.Views.SeriesViews.Screens.Select(s => new ScreenInfo(s.Key, Koma.Series.Views.SeriesViews.GroupTitle, s.Title, s.IconKey,
            Ready: true, InMenu: s.InMenu));

    /// <summary>Las del Compresor (Comprimir, Revisar y el editor de CBZ), tal como las da <c>Koma.Compressor.Views</c>.</summary>
    private static IEnumerable<ScreenInfo> CompressorScreens =>
        Koma.Compressor.Views.CompressorUi.Screens.Select(s => new ScreenInfo(s.Key, s.Group, s.Title, s.Icon, s.Description, Ready: true));

    /// <summary>Herramientas: dos submenús, en este orden, con su icono.</summary>
    public static IReadOnlyList<(string Title, string Icon)> Subgroups { get; } = [("Compresor", "IconCompress"), ("Descargas", "IconDownload")];

    // Orden dentro del submenú «Descargas».
    private static readonly string[] DownloadsOrder =
    [
        Koma.Manga.Views.MangaViews.AddKey, Koma.Manga.Views.MangaViews.DownloadsKey, Koma.Manga.Views.MangaViews.ExploreKey,
        Koma.Manga.Views.MangaViews.HistoryKey, Koma.Manga.Views.MangaViews.HealthKey,
    ];

    /// <summary>
    /// Dónde va cada pantalla de los módulos en el menú: Añadir, Descargas, Explorar, Historial y Salud en Herramientas ›
    /// Descargas; las del Compresor en Herramientas › Compresor; Novedades (en Inicio) y Listas (en Mi Biblioteca), fuera del menú.
    /// </summary>
    private static ScreenInfo Place(ScreenInfo s)
    {
        if (DownloadsOrder.Contains(s.Key)) return s with { Group = "Herramientas", Subgroup = "Descargas" };
        // Dentro del submenú «Compresor», su primera pantalla se llama «Comprimir» (no «Compresor › Compresor»).
        if (s.Key == Koma.Compressor.Views.CompressorUi.CompressKey) return s with { Group = "Herramientas", Subgroup = "Compresor", Title = "Comprimir" };
        if (Koma.Compressor.Views.CompressorUi.Screens.Any(c => c.Key == s.Key)) return s with { Group = "Herramientas", Subgroup = "Compresor" };
        if (s.Key is Koma.Manga.Views.MangaViews.NewsKey or Koma.Manga.Views.MangaViews.ReadyKey) return s with { InMenu = false };
        return s;
    }

    private static IEnumerable<ScreenInfo> Tools =>
        [.. CompressorScreens.Select(Place),
         .. Koma.Manga.Views.MangaViews.Screens.Select(s => new ScreenInfo(s.Key, s.Group, s.Title, s.IconKey, s.Description, Ready: true, InMenu: s.InMenu))
             .Select(Place).Where(s => s.Subgroup == "Descargas").OrderBy(s => Array.IndexOf(DownloadsOrder, s.Key))];

    public static IReadOnlyList<ScreenInfo> All { get; } =
    [
        new(ScreenKeys.Home, "General", "Inicio", "IconHome",
            "Tu punto de partida: lo que estabas leyendo y viendo, los estrenos de la semana y las novedades de tus series, todo junto.",
            Ready: true),
        // El Inicio propio de Manga es el mismo Inicio común (vale para navegar, no sale en el menú).
        new(Koma.Manga.Views.MangaViews.HomeKey, "General", "Inicio", "IconHome", Ready: true, InMenu: false),

        // «biblioteca» (la vista por carpetas hasta la 0.8): lleva a Mi Biblioteca, que está en el menú con la clave de Manga.
        new(ScreenKeys.Library, Koma.Manga.Views.MangaViews.GroupTitle, "Mi Biblioteca", "IconBookshelf", Ready: true, InMenu: false),
        .. MangaScreens(Koma.Manga.Views.MangaViews.GroupTitle).Select(Place).Where(s => s.Subgroup is null),

        // Fuera del menú: «lector» lleva a Mi Biblioteca y Recientes está en Inicio (valen para --page y la búsqueda).
        new(ScreenKeys.Reader, Koma.Manga.Views.MangaViews.GroupTitle, "Lector", "IconBookOpen", Ready: true, InMenu: false),
        new(ScreenKeys.Recent, Koma.Manga.Views.MangaViews.GroupTitle, "Recientes", "IconClock", "Lo último que leíste, desde la biblioteca o desde el Explorador.",
            Ready: true, InMenu: false),

        .. SeriesScreens,

        .. Tools,

        new(ScreenKeys.Share, "Sistema", "Compartir", "IconWifi", "Tu biblioteca en el móvil o la tablet de casa, por OPDS y con un lector web.",
            Ready: true),
        new("copias", "Sistema", "Copias", "IconArchive", Target: (ScreenKeys.Settings, SettingsSections.Backups)),
        new(ScreenKeys.Settings, "Sistema", "Ajustes", "IconSliders"),
        new(ScreenKeys.Diagnostics, "Sistema", "Diagnóstico", "IconShield", "Registros, estado de las bases y de los módulos, y un informe para cuando algo falla.",
            Ready: true),
        new(ScreenKeys.Help, "Sistema", "Preguntas frecuentes", "IconHelp", "Dónde se guarda todo, cómo traer lo que ya tienes y qué hace cada herramienta.",
            Ready: true),
        // Fuentes de Manga: también como sección de Ajustes; aquí, para navegar y para --page.
        .. MangaScreens("Sistema"),
    ];

    public static IReadOnlyList<string> Groups { get; } = ["General", "Manga", "Series", "Herramientas", "Sistema"];

    /// <summary>La pantalla de una clave o de un nombre de <c>--page</c> («Inicio», «MisSeries», «Procesos»…).</summary>
    public static (ScreenInfo Screen, string? Parameter)? Find(string? page, string? parameter = null)
    {
        if (string.IsNullOrWhiteSpace(page)) return null;
        var p = page.Trim();
        // Las secciones de Ajustes también valen sueltas: «--page Procesos» = Ajustes › Procesos.
        if (SettingsSections.All.Any(s => string.Equals(s, p, StringComparison.OrdinalIgnoreCase)))
            return (All.First(s => s.Key == ScreenKeys.Settings), p.ToLowerInvariant());
        var screen = All.FirstOrDefault(s => string.Equals(s.Key, p, StringComparison.OrdinalIgnoreCase))
                     ?? All.FirstOrDefault(s => string.Equals(Compact(s.Title), Compact(p), StringComparison.OrdinalIgnoreCase));
        return screen is null ? null : (screen, parameter);
    }

    private static string Compact(string text) =>
        new string(text.Normalize(System.Text.NormalizationForm.FormD)
            .Where(c => char.IsLetterOrDigit(c)).ToArray());
}

/// <summary>Secciones de Ajustes (el parámetro de la pantalla «ajustes»).</summary>
internal static class SettingsSections
{
    public const string Paths = "rutas";
    public const string Processes = "procesos";
    public const string Appearance = "apariencia";
    public const string Backups = "copias";
    public const string Sources = "fuentes";
    public const string About = "acerca";

    public static IReadOnlyList<string> All { get; } = [Paths, Processes, Appearance, Backups, Sources, About];
}
