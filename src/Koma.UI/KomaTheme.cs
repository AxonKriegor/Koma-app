using System.Windows;

namespace Koma.UI;

/// <summary>
/// Punto de entrada del sistema de diseño. La aplicación llama a <see cref="Load"/> con <c>Application.Resources</c>
/// antes de crear la primera ventana (o fusiona <c>/Koma.UI;component/Themes/Koma.xaml</c> en su App.xaml) y después
/// aplica las preferencias con <see cref="Services.ThemeService"/>.
/// </summary>
public static class KomaTheme
{
    /// <summary>Diccionario que fusiona tokens, iconos, convertidores, estilos, biblioteca y diálogos (tema oscuro).</summary>
    public static Uri Source => Pack("Themes/Koma.xaml");

    /// <summary>Paleta del tema claro (solo colores y pinceles).</summary>
    public static Uri LightSource => Pack("Themes/Light.xaml");

    /// <summary>Tokens con los valores del tema oscuro (también es la paleta oscura).</summary>
    public static Uri TokensSource => Pack("Themes/Tokens.xaml");

    /// <summary>Símbolo M2 de Koma como <c>DrawingImage</c> (clave <see cref="SimboloKey"/>); lo fusiona Koma.xaml.</summary>
    public static Uri SimboloSource => Pack("Assets/Logo/koma-simbolo.xaml");

    /// <summary>Logotipo (símbolo, «Koma» y «コマ») claro y oscuro como <c>DrawingImage</c>; lo fusiona Koma.xaml.</summary>
    public static Uri LogoSource => Pack("Assets/Logo/koma-logotipo.xaml");

    /// <summary>Símbolo M2 (igual en los dos temas): barra de título, bandeja, «Acerca de».</summary>
    public const string SimboloKey = "KomaSimbolo";

    /// <summary>Logotipo para fondos claros: «Koma» en #141817 y «コマ» en #326A62.</summary>
    public const string LogotipoClaroKey = "KomaLogotipoClaro";

    /// <summary>Logotipo para fondos oscuros: «Koma» en #F3F2E9 y «コマ» en #6FB3A6.</summary>
    public const string LogotipoOscuroKey = "KomaLogotipoOscuro";

    /// <summary>El logotipo del tema actual (ThemeService lo cambia con el tema; úsese como DynamicResource).</summary>
    public const string LogotipoKey = "KomaLogotipo";

    /// <summary>
    /// Claves principales que usan las pantallas. Las pruebas comprueban que existen en los dos temas.
    /// </summary>
    public static IReadOnlyList<string> CoreKeys { get; } =
    [
        // Pinceles del tema
        "BgBrush", "ChromeBrush", "SurfaceBrush", "Surface2Brush", "Surface3Brush", "HoverBrush", "LineBrush", "LineSoftBrush", "AxisBrush",
        "ScrimBrush", "TooltipBrush", "FgBrush", "Fg2Brush", "MutedBrush",
        "AccentBrush", "AccentHiBrush", "Accent2Brush", "OnAccentBrush", "AccentSoftBrush", "AccentGradientBrush",
        "AccentHoverBrush", "AccentPressedBrush", "AccentSoftTextBrush",
        "AreaKomaBrush", "AreaVerBrush", "AreaLeerBrush", "AreaTallerBrush", "AreaTallerTextBrush",
        "GoodBrush", "WarnBrush", "BadBrush", "InfoBrush", "GoodSoftBrush", "WarnSoftBrush", "BadSoftBrush", "InfoSoftBrush",
        "GridLineBrush", "Chart1Brush", "Chart2Brush",
        // Tipografía y medidas
        "DisplayFont", "BodyFont", "MonoFont", "FontSizeBody", "FontSizeSmall", "FontSizeH1", "FontSizeH2", "FontSizeKpi",
        "TitleBarHeight", "SidebarWidth", "RadiusCard", "RadiusControl", "PagePadding", "CardPadding", "Gap",
        "RowMinHeight", "RowPadding", "CoverItemWidth", "CoverItemHeight",
        // Estilos
        "KomaWindow", "Page", "H1", "H2", "Eyebrow", "Body", "Muted", "Mono", "Card", "Note", "FocusRing",
        "Btn", "BtnPrimary", "BtnGhost", "BtnDanger", "BtnIcon", "BtnLink", "KpiButton", "CaptionButton", "CaptionCloseButton",
        "NavItem", "SearchBox", "Chip", "Segment", "SegmentHost", "Tab", "StatusOption", "Switch", "OptionCard", "AccentSwatch",
        "Bar", "MonoInput", "FieldLabel", "Pill", "PillText",
        "StatePill", "StatePillText", "Kpi", "KpiValue", "KpiLabel", "PlainButton", "TableRow", "TableHeader",
        "CoverBadge", "CoverBadgeText", "CarouselArrow", "AdultCover", "AdultCoverEffect", "BareList", "RowHoverActions",
        "DialogLayer", "ToastHost",
        // Iconos y convertidores
        "IconHome", "IconSearch", "IconCheck", "IconClose", "IconFolder", "IconBooks", "IconDownload", "IconSliders",
        "BoolToVisibility", "NotNullToVisibility", "EqualsTo", "KindToBrush", "PathToImage",
        // Logo
        SimboloKey, LogotipoClaroKey, LogotipoOscuroKey, LogotipoKey,
    ];

    /// <summary>Fusiona Koma.xaml en <paramref name="target"/> (normalmente <c>Application.Current.Resources</c>) y lo devuelve.</summary>
    public static ResourceDictionary Load(ResourceDictionary target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var theme = Create(Source);
        target.MergedDictionaries.Add(theme);
        // Por defecto, las portadas +18 se ven difuminadas (ThemeService lo quita si se desactiva).
        target[AdultCoverEffectKey] = CreateAdultBlur();
        // El logotipo del tema oscuro (el de por defecto); ThemeService lo cambia con el tema.
        target[LogotipoKey] = theme[LogotipoOscuroKey];
        return theme;
    }

    /// <summary>Efecto de las portadas +18 (estilo «AdultCover», lomos y tomo 3D).</summary>
    public const string AdultCoverEffectKey = "AdultCoverEffect";

    internal static System.Windows.Media.Effects.BlurEffect CreateAdultBlur()
    {
        var blur = new System.Windows.Media.Effects.BlurEffect { Radius = 28, KernelType = System.Windows.Media.Effects.KernelType.Gaussian };
        blur.Freeze();
        return blur;
    }

    /// <summary>Carga un diccionario de Koma.UI por su dirección pack://.</summary>
    public static ResourceDictionary Create(Uri source)
    {
        EnsurePackScheme();
        return new ResourceDictionary { Source = source };
    }

    /// <summary>
    /// Las direcciones «pack://application:» las registra el constructor estático de <see cref="Application"/>; sin una
    /// aplicación (pruebas, herramientas) hay que tocar la clase antes de usarlas.
    /// </summary>
    private static void EnsurePackScheme()
    {
        if (!UriParser.IsKnownScheme("pack")) _ = Application.Current;
        if (!UriParser.IsKnownScheme("pack")) _ = System.IO.Packaging.PackUriHelper.UriSchemePack;
    }

    private static Uri Pack(string path)
    {
        // Se registra antes de crear la Uri: si no, se analizaría como una dirección genérica.
        EnsurePackScheme();
        return new Uri($"pack://application:,,,/Koma.UI;component/{path}", UriKind.Absolute);
    }
}
