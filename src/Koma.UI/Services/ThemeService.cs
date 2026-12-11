using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace Koma.UI.Services;

/// <summary>
/// Aplica la apariencia sustituyendo recursos:
/// tema oscuro, claro o como Windows, fondo del oscuro, acento (con nombre o propio), densidad, tamaño de
/// portada y portadas +18 difuminadas. Los
/// estilos usan DynamicResource, así que los cambios se ven al momento sin reiniciar. También pone la barra de título
/// de cada ventana en oscuro o claro y, en «Como Windows», sigue los cambios del sistema.
/// </summary>
public sealed class ThemeService
{
    private static readonly Lazy<IReadOnlyDictionary<string, Color>> LightPalette = new(() => ReadColors(KomaTheme.LightSource, null));
    private static readonly Lazy<IReadOnlyDictionary<string, Color>> DarkPalette = new(() => ReadColors(KomaTheme.TokensSource, LightPalette.Value.Keys.ToHashSet()));
    // Congelados: se crean una vez y valen para cualquier hilo (cada ventana o prueba puede tener el suyo).
    private static readonly Lazy<(ImageSource Claro, ImageSource Oscuro)> Logotipos = new(() =>
    {
        var logo = KomaTheme.Create(KomaTheme.LogoSource);
        return (Frozen((ImageSource)logo[KomaTheme.LogotipoClaroKey]), Frozen((ImageSource)logo[KomaTheme.LogotipoOscuroKey]));
    });

    private readonly IAppearanceStore? _store;
    private readonly ResourceDictionary? _target;
    private readonly List<WeakReference<Window>> _windows = [];

    /// <param name="store">Dónde se guardan las preferencias; sin él, solo se aplican.</param>
    /// <param name="target">Recursos que se sustituyen; por defecto, los de la aplicación.</param>
    public ThemeService(IAppearanceStore? store = null, ResourceDictionary? target = null)
    {
        _store = store;
        _target = target;
    }

    public AppearanceSettings Current { get; private set; } = AppearanceSettings.Default;

    /// <summary>El tema que se ve ahora (con «Como Windows», el del sistema).</summary>
    public bool IsLight { get; private set; }

    public event Action<AppearanceSettings>? Changed;

    /// <summary>Se llama al arrancar, antes de mostrar la ventana, para que no se vea un cambio de colores.</summary>
    public void LoadAndApply()
    {
        AppearanceSettings? stored;
        try
        {
            stored = _store?.Load();
        }
        catch (System.Text.Json.JsonException)
        {
            stored = null; // preferencia dañada: se usan los valores por defecto
        }
        Apply(stored ?? AppearanceSettings.Default);
    }

    /// <summary>Aplica y guarda.</summary>
    public async Task SetAsync(AppearanceSettings value)
    {
        Apply(value);
        if (_store is not null) await _store.SaveAsync(Current);
    }

    /// <summary>Aplica sin guardar (vista previa, pruebas).</summary>
    public void Apply(AppearanceSettings value)
    {
        value = value.Normalized();
        Current = value;
        IsLight = value.Theme == KomaThemeMode.Light || (value.Theme == KomaThemeMode.System && !SystemIsDark());
        var r = Resources;

        var accent = AccentPalette.For(value);
        // En oscuro, el fondo elegido pisa las superficies de Tokens.xaml (el claro tiene uno solo).
        var palette = IsLight ? LightPalette.Value
            : DarkPalette.Value.Concat(BackdropPalette.Colors(value.Backdrop, accent.Dark.Accent))
                .GroupBy(x => x.Key).ToDictionary(g => g.Key, g => g.Last().Value, StringComparer.Ordinal);
        foreach (var (key, color) in palette)
        {
            r[key] = color;
            r[key[..^"Color".Length] + "Brush"] = Frozen(new SolidColorBrush(color));
        }

        var tones = accent.Tones(IsLight);
        foreach (var (key, color) in new[]
        {
            ("Accent", tones.Accent), ("AccentHover", tones.Hover), ("AccentPressed", tones.Pressed), ("AccentHi", tones.Hi),
            ("Accent2", accent.Second), ("OnAccent", tones.OnAccent), ("AccentSoft", tones.Soft), ("AccentSoftText", tones.SoftText),
        })
        {
            r[key + "Color"] = color;
            r[key + "Brush"] = Frozen(new SolidColorBrush(color));
        }
        r["AccentGradientBrush"] = Frozen(new LinearGradientBrush(tones.Accent, accent.Second, new Point(0, 0), new Point(1, 1)));

        // Logotipo con «コマ» del color del tema (el símbolo es el mismo en los dos).
        r[KomaTheme.LogotipoKey] = IsLight ? Logotipos.Value.Claro : Logotipos.Value.Oscuro;

        var compact = value.Density == Density.Compact;
        r["CardPadding"] = new Thickness(compact ? 14 : 20);
        r["RowMinHeight"] = compact ? 40d : 50d;
        r["RowPadding"] = compact ? new Thickness(14, 4, 14, 4) : new Thickness(14, 6, 14, 6);

        r["CoverItemWidth"] = value.CoverWidth;
        r["CoverItemHeight"] = Math.Round(value.CoverWidth * 1.5);

        // Portadas +18: el estilo «AdultCover» (y los lomos) les ponen este efecto; sin el recurso se ven normales (se
        // quita en vez de poner null: un null no taparía otro valor de un diccionario fusionado).
        if (value.BlurAdult) r[KomaTheme.AdultCoverEffectKey] = KomaTheme.CreateAdultBlur();
        else r.Remove(KomaTheme.AdultCoverEffectKey);

        foreach (var window in Windows()) ApplyTitleBar(window);
        Changed?.Invoke(value);
    }

    /// <summary>
    /// Barra de título acorde con el tema en <paramref name="window"/> y, con «Como Windows», cambio automático cuando
    /// cambia el tema del sistema (Windows avisa a cada ventana con WM_SETTINGCHANGE «ImmersiveColorSet»).
    /// </summary>
    public void Attach(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        _windows.Add(new WeakReference<Window>(window));
        if (new WindowInteropHelper(window).Handle != IntPtr.Zero) Hook(window);
        else window.SourceInitialized += (_, _) => Hook(window);
    }

    private void Hook(Window window)
    {
        ApplyTitleBar(window);
        if (HwndSource.FromHwnd(new WindowInteropHelper(window).Handle) is not { } source) return;
        source.AddHook((IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if (msg == 0x001A /* WM_SETTINGCHANGE */ && Current.Theme == KomaThemeMode.System && lParam != IntPtr.Zero
                && Marshal.PtrToStringUni(lParam) == "ImmersiveColorSet" && SystemIsDark() == IsLight)
            {
                window.Dispatcher.BeginInvoke(() => Apply(Current));
            }
            return IntPtr.Zero;
        });
    }

    /// <summary>Barra de título oscura o clara (y del color del fondo en Windows 11).</summary>
    public void ApplyTitleBar(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        var dark = IsLight ? 0 : 1;
        _ = DwmSetWindowAttribute(hwnd, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref dark, sizeof(int));
        if (Resources["BgColor"] is Color c)
        {
            var colorRef = c.R | c.G << 8 | c.B << 16;
            _ = DwmSetWindowAttribute(hwnd, 35 /* DWMWA_CAPTION_COLOR (Windows 11) */, ref colorRef, sizeof(int));
        }
    }

    /// <summary>¿Windows usa el modo oscuro para las apps?</summary>
    public static bool SystemIsDark()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
    }

    private ResourceDictionary Resources => _target ?? Application.Current?.Resources
        ?? throw new InvalidOperationException("No hay una aplicación WPF: indique el diccionario de recursos de destino.");

    private IEnumerable<Window> Windows()
    {
        _windows.RemoveAll(w => !w.TryGetTarget(out _));
        foreach (var weak in _windows.ToList())
            if (weak.TryGetTarget(out var window)) yield return window;
    }

    /// <summary>Los «XColor» de un diccionario de Koma.UI (solo las claves de <paramref name="only"/>, si se indica).</summary>
    private static Dictionary<string, Color> ReadColors(Uri source, IReadOnlySet<string>? only)
    {
        var dictionary = KomaTheme.Create(source);
        var colors = new Dictionary<string, Color>(StringComparer.Ordinal);
        foreach (var key in dictionary.Keys.OfType<string>().Order(StringComparer.Ordinal))
        {
            if (!key.EndsWith("Color", StringComparison.Ordinal) || (only is not null && !only.Contains(key))) continue;
            if (dictionary[key] is Color color) colors[key] = color;
        }
        return colors;
    }

    private static T Frozen<T>(T value) where T : Freezable
    {
        if (!value.IsFrozen) value.Freeze();
        return value;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
