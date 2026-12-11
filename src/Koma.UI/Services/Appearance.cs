using System.ComponentModel;
using System.Windows.Media;

namespace Koma.UI.Services;

/// <summary>Tema de la interfaz: fijo o el de Windows («Como Windows», y cambia solo si se cambia en Windows).</summary>
public enum KomaThemeMode
{
    Dark,
    Light,
    System,
}

/// <summary>Acentos de Koma. «Koma» (verde azulado, decisión D-14) es el de la marca y el de por defecto.</summary>
public enum KomaAccent
{
    /// <summary>Verde azulado de la marca: #326A62 en claro y #6FB3A6 en oscuro.</summary>
    Koma = 0,
    Sakura = 1,
    Indigo = 2,
    Amber = 3,
    Teal = 4,

    /// <summary>
    /// El antiguo «Verde Koma» (#3FB51E). Ya no se ofrece: solo existe para que las preferencias guardadas con el
    /// nombre «Green» se sigan leyendo; <see cref="AppearanceSettings.Normalized"/> lo convierte en <see cref="Koma"/>.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    Green = 5,

    // Los vivos: un solo color saturado; sus tonos (texto encima, hover, pulsado, como texto) se calculan para que se
    // lean bien en los dos temas.
    Crimson = 6,
    Fire = 7,
    Gold = 8,
    Toxic = 9,
    Neon = 10,
    Electric = 11,
    Violet = 12,
    Magenta = 13,

    /// <summary>El color que elige el usuario (<see cref="AppearanceSettings.CustomAccent"/>).</summary>
    Custom = 14,
}

/// <summary>Fondo del tema oscuro: superficies, líneas y barra de título. En el tema claro no cambia nada.</summary>
public enum KomaBackdrop
{
    /// <summary>El azul marino de siempre (Tokens.xaml).</summary>
    Midnight,

    /// <summary>Negro casi puro: el acento resalta más.</summary>
    Black,

    /// <summary>Gris neutro, sin tinte.</summary>
    Charcoal,

    /// <summary>Oscuro teñido con el tono del acento.</summary>
    Tinted,
}

/// <summary>Densidad de filas y tarjetas.</summary>
public enum Density
{
    Comfortable,
    Compact,
}

/// <summary>Preferencias visuales.</summary>
/// <param name="Theme">Oscuro (por defecto), claro o como Windows.</param>
/// <param name="Accent">Color de acento.</param>
/// <param name="Density">Cómoda o compacta.</param>
/// <param name="CoverWidth">Ancho de las portadas en las cuadrículas, en píxeles (110–230; 160 por defecto).</param>
/// <param name="BlurAdult">Portadas +18 difuminadas (por defecto, sí).</param>
/// <param name="Backdrop">Fondo del tema oscuro.</param>
/// <param name="CustomAccent">Color propio («#RRGGBB») de <see cref="KomaAccent.Custom"/>; se conserva al elegir otro acento.</param>
public sealed record AppearanceSettings(
    KomaThemeMode Theme = KomaThemeMode.Dark,
    KomaAccent Accent = KomaAccent.Koma,
    Density Density = Density.Comfortable,
    double CoverWidth = AppearanceSettings.DefaultCoverWidth,
    bool BlurAdult = true,
    KomaBackdrop Backdrop = KomaBackdrop.Midnight,
    string? CustomAccent = null)
{
    public const double DefaultCoverWidth = 160;
    public const double MinCoverWidth = 110;
    public const double MaxCoverWidth = 230;

    public static AppearanceSettings Default { get; } = new();

    /// <summary>
    /// Convierte preferencias guardadas con valores antiguos: tema «oscuro»/«claro» o «system», «light» o «dark»; acento
    /// «verde», «rosa», «azul», «turquesa», «ambar» o «violeta»; densidad «comoda»/«compacta» y portadas «s», «m» o «l».
    /// El «verde» era el de la marca, así que pasa al acento de la marca actual (Koma).
    /// </summary>
    public static AppearanceSettings FromLegacy(string? theme, string? accent, string? density, string? covers, bool blurAdult = true) => new(
        theme?.ToLowerInvariant() switch
        {
            "claro" or "light" => KomaThemeMode.Light,
            "system" or "sistema" => KomaThemeMode.System,
            _ => KomaThemeMode.Dark,
        },
        accent?.ToLowerInvariant() switch
        {
            "rosa" or "sakura" => KomaAccent.Sakura,
            "azul" or "violeta" or "indigo" => KomaAccent.Indigo,
            "ambar" or "ámbar" or "amber" => KomaAccent.Amber,
            "turquesa" or "teal" => KomaAccent.Teal,
            _ => KomaAccent.Koma,
        },
        density?.ToLowerInvariant() is "compacta" or "compact" ? Density.Compact : Density.Comfortable,
        covers?.ToLowerInvariant() switch { "s" => 128, "l" => 196, _ => DefaultCoverWidth },
        blurAdult);

    /// <summary>
    /// Los mismos valores dentro de los límites (un archivo de preferencias editado a mano no rompe nada). El antiguo
    /// «Verde Koma» (<see cref="KomaAccent.Green"/>) pasa al acento actual de la marca, y «Personalizado» sin un color
    /// válido, también.
    /// </summary>
    public AppearanceSettings Normalized()
    {
        var custom = ColorMath.TryParseHex(CustomAccent, out var c) ? ColorMath.ToHex(c) : null;
        var accent = Enum.IsDefined(Accent) && Accent != KomaAccent.Green && (Accent != KomaAccent.Custom || custom is not null) ? Accent : KomaAccent.Koma;
        return this with
        {
            Theme = Enum.IsDefined(Theme) ? Theme : KomaThemeMode.Dark,
            Accent = accent,
            Density = Enum.IsDefined(Density) ? Density : Density.Comfortable,
            CoverWidth = double.IsFinite(CoverWidth) ? Math.Clamp(CoverWidth, MinCoverWidth, MaxCoverWidth) : DefaultCoverWidth,
            Backdrop = Enum.IsDefined(Backdrop) ? Backdrop : KomaBackdrop.Midnight,
            CustomAccent = custom,
        };
    }
}

/// <summary>Los tonos de un acento en un tema.</summary>
/// <param name="Accent">Relleno de botones, casillas, interruptores (AccentBrush).</param>
/// <param name="Hover">Relleno al pasar el ratón (AccentHoverBrush).</param>
/// <param name="Pressed">Relleno al pulsar (AccentPressedBrush).</param>
/// <param name="OnAccent">Texto e iconos sobre el acento, el de hover y el de pulsado (OnAccentBrush).</param>
/// <param name="Soft">Fondo suave: elemento seleccionado, chip marcado (AccentSoftBrush).</param>
/// <param name="SoftText">Texto sobre el fondo suave (AccentSoftTextBrush).</param>
/// <param name="Hi">Acento como texto o icono sobre las superficies del tema: enlaces, icono activo, foco (AccentHiBrush).</param>
public sealed record AccentTones(Color Accent, Color Hover, Color Pressed, Color OnAccent, Color Soft, Color SoftText, Color Hi);

/// <summary>Un acento con su nombre para la interfaz y los tonos que usa en cada tema.</summary>
/// <param name="Accent">El acento.</param>
/// <param name="Name">Nombre que se muestra («Koma», «Sakura»…).</param>
/// <param name="Dark">Tonos en el tema oscuro.</param>
/// <param name="Light">Tonos en el tema claro.</param>
/// <param name="Second">Segundo color de los degradados (barras de progreso, anillos).</param>
public sealed record AccentPalette(KomaAccent Accent, string Name, AccentTones Dark, AccentTones Light, Color Second)
{
    /// <summary>Color de la muestra en Ajustes › Apariencia (el del tema oscuro, el de por defecto).</summary>
    public Color Color => Dark.Accent;

    /// <summary>Los tonos del tema claro u oscuro.</summary>
    public AccentTones Tones(bool light) => light ? Light : Dark;

    /// <summary>Los acentos con nombre, en el orden de Ajustes › Apariencia. El primero es el de por defecto.</summary>
    public static IReadOnlyList<AccentPalette> All { get; } =
    [
        // Koma (D-14): valores exactos aprobados. Contraste WCAG del texto sobre el acento: claro, blanco sobre
        // #326A62 = 6,2:1 (hover 7,8:1, pulsado 9,9:1); oscuro, #141817 sobre #6FB3A6 = 7,4:1 (hover 8,8:1, pulsado
        // 5,9:1); el blanco sobre #6FB3A6 daría 2,4:1, por eso en oscuro el texto es oscuro. Fondo suave con su texto,
        // 5,1:1 en los dos temas. #6FB3A6 como texto sobre Surface oscuro (#11182B), 7,3:1.
        new(KomaAccent.Koma, "Koma",
            Dark: new(Hex("#6FB3A6"), Hex("#83C2B6"), Hex("#5CA093"), Hex("#141817"), Hex("#1E3A35"), Hex("#6FB3A6"), Hex("#6FB3A6")),
            Light: new(Hex("#326A62"), Hex("#2A5A53"), Hex("#224A44"), Hex("#FFFFFF"), Hex("#DCEBE7"), Hex("#326A62"), Hex("#326A62")),
            Second: Hex("#4C8A7E")),
        Legacy(KomaAccent.Sakura, "Sakura", "#E86A92", "#FF9EBB", "#B8395F", "#2A0714", "#9B7BFF"),
        // Índigo: con un solo relleno y texto blanco daba 3,5:1. Ahora, en oscuro el mismo #6C7CFF con texto oscuro
        // #0E1226 (5,3:1; hover 6,5:1; pulsado 4,7:1) y en claro un índigo más oscuro, #4A5AD8, con texto blanco (5,6:1;
        // hover 6,5:1; pulsado 7,2:1).
        new(KomaAccent.Indigo, "Índigo",
            Dark: new(Hex("#6C7CFF"), Hex("#8290FF"), Hex("#6474F5"), Hex("#0E1226"), Color.FromArgb(0x26, 0x6C, 0x7C, 0xFF), Hex("#A3AEFF"), Hex("#A3AEFF")),
            Light: new(Hex("#4A5AD8"), Hex("#3F4FD0"), Hex("#3A49C4"), Hex("#FFFFFF"), Color.FromArgb(0x1F, 0x4A, 0x5A, 0xD8), Hex("#4453D6"), Hex("#4453D6")),
            Second: Hex("#19D3C5")),
        Legacy(KomaAccent.Amber, "Ámbar", "#E8A33A", "#FFC277", "#A5600C", "#1F1303", "#9B7BFF"),
        Legacy(KomaAccent.Teal, "Turquesa", "#2BB3C0", "#6FE3D8", "#0B7F75", "#03201C", "#5B95FF"),
        // Los vivos, con el segundo color del degradado elegido para que combine.
        Generated(KomaAccent.Crimson, "Carmesí", Hex("#FF2D55"), Hex("#FF8A00")),
        Generated(KomaAccent.Fire, "Fuego", Hex("#FF5A1F"), Hex("#FFC400")),
        Generated(KomaAccent.Gold, "Oro", Hex("#FFC400"), Hex("#FF6A00")),
        Generated(KomaAccent.Toxic, "Tóxico", Hex("#9BFF1F"), Hex("#00E0A4")),
        Generated(KomaAccent.Neon, "Neón", Hex("#00E5FF"), Hex("#7A5CFF")),
        Generated(KomaAccent.Electric, "Eléctrico", Hex("#2F7DFF"), Hex("#00E5FF")),
        Generated(KomaAccent.Violet, "Violeta", Hex("#9B5CFF"), Hex("#FF3DCB")),
        Generated(KomaAccent.Magenta, "Magenta", Hex("#FF2BD1"), Hex("#7A5CFF")),
    ];

    public static AccentPalette For(KomaAccent accent) => All.FirstOrDefault(a => a.Accent == accent) ?? All[0];

    /// <summary>El acento de unas preferencias: uno con nombre o el color propio.</summary>
    public static AccentPalette For(AppearanceSettings settings) =>
        settings.Accent == KomaAccent.Custom && ColorMath.TryParseHex(settings.CustomAccent, out var color) ? Custom(color) : For(settings.Accent);

    /// <summary>«Personalizado»: el color elegido, con el segundo del degradado a 40° de tono.</summary>
    public static AccentPalette Custom(Color color)
    {
        var (h, s, v) = ColorMath.ToHsv(color);
        return Generated(KomaAccent.Custom, "Personalizado", color, ColorMath.FromHsv(h + 40, s, Math.Max(v, 0.6)));
    }

    // Superficies de referencia para el acento como texto: la más clara de los fondos oscuros (Surface3 de Medianoche)
    // y la gris clara del tema claro (Surface2). Son propiedades: «All» se inicializa antes que cualquier campo de abajo.
    private static Color DarkReference => Hex("#1D2844");
    private static Color LightReference => Hex("#F5F7FB");
    private static Color DarkText => Hex("#0B0B10");

    /// <summary>
    /// Tonos calculados a partir de un solo color, con contraste AA (4,5:1) en todo: el texto sobre el relleno (blanco
    /// o casi negro, el que más contraste dé) en el relleno, el hover y el pulsado; y el acento como texto sobre las
    /// superficies y sobre su fondo suave (más claro en oscuro, más oscuro en claro).
    /// </summary>
    private static AccentPalette Generated(KomaAccent accent, string name, Color color, Color second)
    {
        var on = ColorMath.Contrast(color, Colors.White) >= ColorMath.Contrast(color, DarkText) ? Colors.White : DarkText;
        // Un tono medio no llega a 4,5:1 con ninguno de los dos: se aclara (texto oscuro) o se oscurece (texto blanco) lo justo.
        var away = on == Colors.White ? Colors.Black : Colors.White;
        var fill = ColorMath.WithContrast(color, on, 4.6, away);

        AccentTones Tones(bool light)
        {
            var hover = ColorMath.WithContrast(ColorMath.Mix(fill, light ? Colors.Black : Colors.White, 0.12), on, 4.6, away);
            var pressed = ColorMath.WithContrast(ColorMath.Mix(fill, Colors.Black, 0.16), on, 4.6, away);
            var soft = Color.FromArgb(light ? (byte)0x24 : (byte)0x2E, fill.R, fill.G, fill.B);
            var surface = light ? LightReference : DarkReference;
            var hi = ColorMath.WithContrast(color, ColorMath.Over(soft, surface), 4.6, light ? Colors.Black : Colors.White);
            return new AccentTones(fill, hover, pressed, on, soft, hi, hi);
        }

        return new(accent, name, Tones(light: false), Tones(light: true), second);
    }

    /// <summary>
    /// Los acentos opcionales de las apps de origen: un solo relleno en los dos temas, fondo suave translúcido y hover
    /// y pulsado mezclando el relleno con blanco o negro.
    /// </summary>
    private static AccentPalette Legacy(KomaAccent accent, string name, string color, string hiDark, string hiLight, string onAccent, string second)
    {
        var c = Hex(color);
        var on = Hex(onAccent);
        // Con texto oscuro, oscurecer al pulsar baja el contraste (Sakura y Turquesa en claro quedaban por debajo de
        // 4,5:1): se corrige lo justo hacia el lado contrario, igual que en los acentos calculados.
        var away = ColorMath.Luminance(on) < 0.5 ? Colors.White : Colors.Black;
        Color Keep(Color fill) => ColorMath.WithContrast(fill, on, 4.6, away);
        var dark = new AccentTones(c, Keep(Mix(c, Colors.White, 0.14)), Keep(Mix(c, Colors.Black, 0.14)), on, Color.FromArgb(0x26, c.R, c.G, c.B), Hex(hiDark), Hex(hiDark));
        var lightSoft = Color.FromArgb(0x1F, c.R, c.G, c.B);
        var lightHi = ColorMath.WithContrast(Hex(hiLight), ColorMath.Over(lightSoft, LightReference), 4.6, Colors.Black);
        var light = new AccentTones(c, Keep(Mix(c, Colors.Black, 0.12)), Keep(Mix(c, Colors.Black, 0.24)), on, lightSoft, lightHi, lightHi);
        return new(accent, name, dark, light, Hex(second));
    }

    private static Color Mix(Color a, Color b, double t) => Color.FromRgb(
        (byte)Math.Round(a.R + (b.R - a.R) * t), (byte)Math.Round(a.G + (b.G - a.G) * t), (byte)Math.Round(a.B + (b.B - a.B) * t));

    private static Color Hex(string hex) => (Color)ColorConverter.ConvertFromString(hex);
}

/// <summary>Dónde se guardan las preferencias (lo implementa la aplicación, p. ej. con el SettingsService de Koma.Data).</summary>
public interface IAppearanceStore
{
    /// <summary>Las preferencias guardadas, o null si no hay (o están dañadas).</summary>
    AppearanceSettings? Load();

    Task SaveAsync(AppearanceSettings settings);
}
