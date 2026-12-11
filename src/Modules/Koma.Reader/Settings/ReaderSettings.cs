using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Koma.Reader.Engine;
using Koma.Reader.Input;
using Koma.Reader.Layout;
using Koma.Reader.Rendering;

namespace Koma.Reader.Settings;

/// <summary>Cómo se recorren las páginas.</summary>
public enum ReadingMode
{
    /// <summary>Página a página (simple o doble), con los ajustes W/H/P/O, zoom y giro.</summary>
    Page,
    /// <summary>Todas en una columna, con separación entre páginas.</summary>
    Continuous,
    /// <summary>Continuo sin separación (tiras de manhwa seguidas).</summary>
    Webtoon,
}

/// <summary>Qué hacen los clics sobre la página.</summary>
public enum ReaderMouseMode
{
    /// <summary>Solo los botones Atrás / Adelante del ratón pasan página; el doble clic pone la pantalla completa (lo de fábrica).</summary>
    Normal,
    /// <summary>Botón izquierdo: página a la izquierda; botón derecho: a la derecha.</summary>
    LeftRight,
    /// <summary>Clic en la mitad izquierda o derecha de la ventana.</summary>
    HotAreas,
}

/// <summary>
/// Ajustes del lector (los recuerda para todos los cómics: ajuste, doble página, portada sola, imagen,
/// fondo, lupa, barras, información, ratón y rueda, modos continuo y webtoon,
/// recorte de bordes, autodesplazamiento, atajos). El modo manga, el zoom y el giro no se guardan: salen de cada cómic.
/// </summary>
public sealed partial record ReaderSettings
{
    public ReadingMode Mode { get; init; } = ReadingMode.Page;
    public FitMode Fit { get; init; } = FitMode.Page;
    public bool Double { get; init; }
    /// <summary>Doble página: la portada va sola.</summary>
    public bool CoverAlone { get; init; } = true;
    /// <summary>Ajustar al ancho o al alto también agranda las páginas más pequeñas que la ventana (ENLARGE_IMAGES).</summary>
    public bool EnlargeImages { get; init; } = true;
    public ImageAdjustments Image { get; init; } = ImageAdjustments.None;
    /// <summary>Color de fondo del área de lectura («#RRGGBB»).</summary>
    public string Background { get; init; } = DefaultBackground;
    /// <summary>Ancho de la lupa (px; de fábrica, 350).</summary>
    public double LoupeWidth { get; init; } = LoupeMath.DefaultWidth;
    /// <summary>Alto de la lupa (px; de fábrica, 175).</summary>
    public double LoupeHeight { get; init; } = LoupeMath.DefaultHeight;
    /// <summary>Aumento de la lupa (2 es el doble).</summary>
    public double LoupeZoom { get; init; } = LoupeMath.DefaultZoom;
    /// <summary>Lupa redonda (si no, rectangular, la de fábrica).</summary>
    public bool LoupeCircular { get; init; }
    /// <summary>Qué hacen los clics sobre la página.</summary>
    public ReaderMouseMode MouseMode { get; init; } = ReaderMouseMode.Normal;
    /// <summary>La rueda pasa página al llegar arriba o abajo (DO_NOT_TURN_PAGE_ON_SCROLL al revés).</summary>
    public bool TurnPageOnScroll { get; init; } = true;
    /// <summary>Basta un paso de la rueda para pasar página (si no, hace falta uno más al llegar al borde).</summary>
    public bool SingleScrollStep { get; init; }
    /// <summary>Número de página (y hora) sobre la página (SHOW_INFO, tecla I).</summary>
    public bool ShowPageInfo { get; init; }
    /// <summary>La información de la página lleva también la hora.</summary>
    public bool ShowTimeInInfo { get; init; } = true;
    /// <summary>Barras de herramientas y de estado a la vista (SHOW_TOOLBARS, tecla H).</summary>
    public bool ShowBars { get; init; } = true;
    /// <summary>Go to Flow aparece al llevar el ratón al borde de abajo (DISABLE_MOUSE_OVER_GOTO_FLOW al revés).</summary>
    public bool FlowOnHover { get; init; } = true;
    /// <summary>Esc, sin nada que cerrar, cierra el lector; si no, solo cancela.</summary>
    public bool EscapeQuits { get; init; } = true;
    /// <summary>Recorte automático de los bordes blancos o negros (el archivo no se toca).</summary>
    public bool AutoCrop { get; init; }
    /// <summary>Tope de la caché de páginas decodificadas (MB).</summary>
    public int CacheMegabytes { get; init; } = 512;
    /// <summary>Ancho de la columna en los modos continuo y webtoon (px).</summary>
    public int ColumnWidth { get; init; } = 900;
    /// <summary>Velocidad del autodesplazamiento (px por segundo).</summary>
    public double ScrollSpeed { get; init; } = AutoScroller.DefaultSpeed;
    /// <summary>Al pasar de la última página se abre el archivo o capítulo siguiente (si no hay, se avisa).</summary>
    public bool OpenNextAtEnd { get; init; } = true;
    /// <summary>El lector se abre a pantalla completa.</summary>
    public bool Fullscreen { get; init; }
    /// <summary>Atajos cambiados por el usuario (acción → teclas); las acciones que no están usan los de fábrica.</summary>
    public Dictionary<string, string[]>? Shortcuts { get; init; }

    public const string DefaultBackground = "#15171C";

    /// <summary>Colores de fondo predefinidos (los de la demo).</summary>
    public static readonly string[] BackgroundPresets = ["#15171C", "#000000", "#3A3D44", "#7A7D85", "#FFFFFF", "#F3ECD9"];

    public static ReaderSettings Default { get; } = new();

    [GeneratedRegex("^#[0-9A-Fa-f]{6}$")]
    private static partial Regex HexColor();

    public static bool IsColor(string? value) => value is not null && HexColor().IsMatch(value);

    /// <summary>Corrige lo que esté fuera de rango en vez de descartar todo.</summary>
    public ReaderSettings Normalize() => this with
    {
        Mode = Enum.IsDefined(Mode) ? Mode : ReadingMode.Page,
        Fit = Enum.IsDefined(Fit) ? Fit : FitMode.Page,
        Image = (Image ?? ImageAdjustments.None).Normalize(),
        Background = IsColor(Background) ? Background.ToUpperInvariant() : DefaultBackground,
        LoupeWidth = Math.Round(Clean(LoupeWidth, LoupeMath.MinStoredWidth, LoupeMath.MaxStoredSide, LoupeMath.DefaultWidth)),
        LoupeHeight = Math.Round(Clean(LoupeHeight, LoupeMath.MinStoredHeight, LoupeMath.MaxStoredSide, LoupeMath.DefaultHeight)),
        LoupeZoom = Math.Round(Clean(LoupeZoom, LoupeMath.MinZoom, LoupeMath.MaxZoom, LoupeMath.DefaultZoom), 3),
        MouseMode = Enum.IsDefined(MouseMode) ? MouseMode : ReaderMouseMode.Normal,
        CacheMegabytes = Math.Clamp(CacheMegabytes, 64, 8192),
        ColumnWidth = Math.Clamp(ColumnWidth, 300, 2400),
        ScrollSpeed = AutoScroller.ClampSpeed(ScrollSpeed),
        Shortcuts = Shortcuts is null ? null : ShortcutMap.FromOverrides(Shortcuts).Overrides() is { Count: > 0 } o ? o : null,
    };

    private static double Clean(double v, double min, double max, double fallback) =>
        double.IsNaN(v) || double.IsInfinity(v) ? fallback : Math.Clamp(v, min, max);
}

/// <summary>
/// Dónde se guardan los ajustes del lector. Hoy, <see cref="JsonReaderSettingsStore"/>; más adelante, core.db por IPC.
/// </summary>
public interface IReaderSettingsStore
{
    ReaderSettings Load();
    void Save(ReaderSettings settings);
}

/// <summary>Ajustes en <c>&lt;datos&gt;\Reader\settings.json</c> (escritura atómica; si está dañado, los de fábrica).</summary>
public sealed class JsonReaderSettingsStore(string file) : IReaderSettingsStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly object _gate = new();

    public string FilePath { get; } = file;

    public ReaderSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return ReaderSettings.Default;
            // Por flujo: así se salta la marca BOM si el archivo se editó a mano.
            using var fs = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return (JsonSerializer.Deserialize<ReaderSettings>(fs, Json) ?? ReaderSettings.Default).Normalize();
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return ReaderSettings.Default;
        }
    }

    public void Save(ReaderSettings settings)
    {
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var tmp = FilePath + "." + Environment.ProcessId + ".tmp";
                File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(settings.Normalize(), Json));
                File.Move(tmp, FilePath, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // otro lector lo está escribiendo: se guarda en el próximo cambio
            }
        }
    }
}

/// <summary>Ajustes solo en memoria (pruebas).</summary>
public sealed class MemoryReaderSettingsStore(ReaderSettings? initial = null) : IReaderSettingsStore
{
    public ReaderSettings Current { get; private set; } = initial ?? ReaderSettings.Default;
    public int Saves { get; private set; }
    public ReaderSettings Load() => Current;

    public void Save(ReaderSettings settings)
    {
        Current = settings.Normalize();
        Saves++;
    }
}
