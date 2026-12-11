using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Koma.App.Shell;
using Koma.Data;
using Koma.UI.Services;
using Microsoft.Extensions.Logging;

namespace Koma.App.Settings;

/// <summary>Una opción que se marca con un clic (muestra de acento, estilo): avisa al elegirla, no al sincronizarla.</summary>
internal abstract class ChoiceOption<T>(Action<T> select) : ObservableObject where T : ChoiceOption<T>
{
    private bool _isSelected;
    private bool _syncing;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (!SetProperty(ref _isSelected, value) || !value || _syncing) return;
            select((T)this);
        }
    }

    public void Sync(bool selected)
    {
        _syncing = true;
        try { IsSelected = selected; }
        finally { _syncing = false; }
    }

    protected static TBrush Frozen<TBrush>(TBrush brush) where TBrush : Freezable
    {
        brush.Freeze();
        return brush;
    }
}

/// <summary>Una muestra de acento (Ajustes › Apariencia).</summary>
internal sealed class AccentOption(AccentPalette palette, Action<AccentOption> select) : ChoiceOption<AccentOption>(select)
{
    public AccentPalette Palette { get; } = palette;
    public KomaAccent Accent => Palette.Accent;
    public string Name => Palette.Name;
    public Brush Brush { get; } = Frozen(new SolidColorBrush(palette.Color));
}

/// <summary>Un estilo: un fondo del tema oscuro con un acento, con su vista previa en miniatura.</summary>
internal sealed class StyleOption : ChoiceOption<StyleOption>
{
    public StyleOption(string name, KomaBackdrop backdrop, KomaAccent accent, Action<StyleOption> select) : base(select)
    {
        Name = name;
        Backdrop = backdrop;
        Accent = accent;
        var palette = AccentPalette.For(accent);
        var colors = BackdropPalette.Colors(backdrop, palette.Dark.Accent);
        Background = Frozen(new SolidColorBrush(colors["BgColor"]));
        Surface = Frozen(new SolidColorBrush(colors["Surface2Color"]));
        Line = Frozen(new SolidColorBrush(colors["LineColor"]));
        AccentBrush = Frozen(new SolidColorBrush(palette.Dark.Accent));
        OnAccent = Frozen(new SolidColorBrush(palette.Dark.OnAccent));
        Gradient = Frozen(new LinearGradientBrush(palette.Dark.Accent, palette.Second, 0));
    }

    public string Name { get; }
    public KomaBackdrop Backdrop { get; }
    public KomaAccent Accent { get; }
    public Brush Background { get; }
    public Brush Surface { get; }
    public Brush Line { get; }
    public Brush AccentBrush { get; }
    public Brush OnAccent { get; }
    public Brush Gradient { get; }
}

/// <summary>
/// Ajustes › Apariencia: estilo, tema, fondo del oscuro, acento (con nombre o un color propio), densidad, tamaño de
/// portada y portadas +18 (con <see cref="ThemeService"/>, que lo guarda en <c>core.db › appearance</c>), y si la
/// ventana sigue en la bandeja al cerrarla (<c>core.db › shell</c>).
/// </summary>
internal sealed partial class AppearanceSettingsViewModel : ObservableObject, ISettingsSection
{
    private readonly ThemeService _theme;
    private readonly ISettingsStore _settings;
    private readonly ShellState _shell;
    private readonly ILogger _log;
    private readonly DispatcherTimer _saveLater;
    private bool _loading;

    public AppearanceSettingsViewModel(ThemeService theme, ISettingsStore settings, ShellState shell, ILogger<AppearanceSettingsViewModel> log)
    {
        _theme = theme;
        _settings = settings;
        _shell = shell;
        _log = log;
        Accents = [.. AccentPalette.All.Select(p => new AccentOption(p, a => _ = SaveAsync(_theme.Current with { Accent = a.Accent })))];
        Styles = [.. StylePresets.Select(s => new StyleOption(s.Name, s.Backdrop, s.Accent, ChooseStyle))];
        // El deslizador y el selector de color cambian al momento; se guarda cuando dejan de moverse.
        _saveLater = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _saveLater.Tick += async (_, _) =>
        {
            _saveLater.Stop();
            await SaveAsync(_theme.Current);
        };
        _theme.Changed += _ => Load();
        Load();
    }

    /// <summary>Los estilos: el de siempre y otros más vivos, cada uno un fondo oscuro con un acento.</summary>
    internal static IReadOnlyList<(string Name, KomaBackdrop Backdrop, KomaAccent Accent)> StylePresets { get; } =
    [
        ("Koma", KomaBackdrop.Midnight, KomaAccent.Koma),
        ("Neón", KomaBackdrop.Black, KomaAccent.Neon),
        ("Sangre", KomaBackdrop.Tinted, KomaAccent.Crimson),
        ("Tóxico", KomaBackdrop.Black, KomaAccent.Toxic),
        ("Volcán", KomaBackdrop.Tinted, KomaAccent.Fire),
        ("Synthwave", KomaBackdrop.Tinted, KomaAccent.Magenta),
        ("Tormenta", KomaBackdrop.Charcoal, KomaAccent.Electric),
        ("Oro negro", KomaBackdrop.Black, KomaAccent.Gold),
    ];

    public string Key => SettingsSections.Appearance;
    public string Title => "Apariencia";
    public string Icon => "IconPalette";

    public IReadOnlyList<AccentOption> Accents { get; }

    /// <summary>Primera fila: los acentos de siempre (la muestra «Personalizado» va al final de esta fila).</summary>
    public IEnumerable<AccentOption> SoftAccents => Accents.Take(5);

    /// <summary>Segunda fila: los vivos.</summary>
    public IEnumerable<AccentOption> VividAccents => Accents.Skip(5);

    public IReadOnlyList<StyleOption> Styles { get; }

    /// <summary>Los fondos del tema oscuro, para el selector.</summary>
    public IReadOnlyList<(KomaBackdrop Backdrop, string Name)> Backdrops => BackdropPalette.All;

    [ObservableProperty]
    public partial KomaBackdrop Backdrop { get; set; }

    /// <summary>El fondo solo cambia en el tema oscuro (también con «Como Windows» si Windows está en oscuro).</summary>
    [ObservableProperty]
    public partial bool CanChooseBackdrop { get; private set; }

    /// <summary>«Sangre», «Neón»… o «A tu gusto» si la combinación no es la de un estilo.</summary>
    [ObservableProperty]
    public partial string StyleName { get; private set; } = "";

    /// <summary>La muestra «Personalizado» está elegida: se ve el selector de color.</summary>
    [ObservableProperty]
    public partial bool IsCustom { get; set; }

    [ObservableProperty]
    public partial Color CustomColor { get; set; }

    /// <summary>El color propio en «#RRGGBB» (se puede escribir o pegar).</summary>
    [ObservableProperty]
    public partial string CustomHex { get; set; } = "";

    /// <summary>La muestra «Personalizado»: el color propio o, si todavía no hay, un arcoíris.</summary>
    [ObservableProperty]
    public partial Brush CustomBrush { get; private set; } = Rainbow;

    private static readonly Brush Rainbow = Freeze(new LinearGradientBrush(new GradientStopCollection(
        Enumerable.Range(0, 7).Select(i => new GradientStop(ColorMath.FromHsv(i * 60, 0.85, 1), i / 6.0))), 45));

    public double MinCover => AppearanceSettings.MinCoverWidth;
    public double MaxCover => AppearanceSettings.MaxCoverWidth;

    [ObservableProperty]
    public partial KomaThemeMode Theme { get; set; }

    [ObservableProperty]
    public partial Density Density { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CoverText))]
    public partial double CoverWidth { get; set; }

    [ObservableProperty]
    public partial bool BlurAdult { get; set; }

    [ObservableProperty]
    public partial bool CloseToTray { get; set; }

    [ObservableProperty]
    public partial string AccentName { get; private set; } = "";

    public string CoverText => $"{CoverWidth:0} px";

    public void OnShown() => Load();

    public void OnHidden() { }

    private void Load()
    {
        _loading = true;
        try
        {
            var c = _theme.Current;
            Theme = c.Theme;
            Density = c.Density;
            CoverWidth = c.CoverWidth;
            BlurAdult = c.BlurAdult;
            CloseToTray = _shell.Preferences.CloseToTray;
            Backdrop = c.Backdrop;
            CanChooseBackdrop = !_theme.IsLight;
            var palette = AccentPalette.For(c);
            IsCustom = c.Accent == KomaAccent.Custom;
            AccentName = IsCustom ? $"{palette.Name} · {c.CustomAccent}" : palette.Name;
            foreach (var a in Accents) a.Sync(a.Accent == c.Accent);
            // El selector parte del color propio o, si todavía no hay, del acento de ahora.
            var custom = ColorMath.TryParseHex(c.CustomAccent, out var own) ? own : palette.Dark.Accent;
            CustomColor = custom;
            if (!ColorMath.TryParseHex(CustomHex, out var typed) || typed != custom) CustomHex = ColorMath.ToHex(custom);
            CustomBrush = c.CustomAccent is null ? Rainbow : Freeze(new SolidColorBrush(own));
            var style = Styles.FirstOrDefault(s => !_theme.IsLight && s.Backdrop == c.Backdrop && s.Accent == c.Accent);
            foreach (var s in Styles) s.Sync(s == style);
            StyleName = style?.Name ?? "A tu gusto";
        }
        finally
        {
            _loading = false;
        }
    }

    /// <summary>Un estilo pone su fondo y su acento; son oscuros, así que en el tema claro se pasa al oscuro.</summary>
    private void ChooseStyle(StyleOption style)
    {
        var c = _theme.Current;
        _ = SaveAsync(c with { Theme = _theme.IsLight ? KomaThemeMode.Dark : c.Theme, Backdrop = style.Backdrop, Accent = style.Accent });
    }

    partial void OnBackdropChanged(KomaBackdrop value)
    {
        if (!_loading) _ = SaveAsync(_theme.Current with { Backdrop = value });
    }

    partial void OnIsCustomChanged(bool value)
    {
        if (_loading || !value) return;
        _ = SaveAsync(_theme.Current with { Accent = KomaAccent.Custom, CustomAccent = ColorMath.ToHex(CustomColor) });
    }

    partial void OnCustomColorChanged(Color value)
    {
        if (_loading) return;
        _theme.Apply(_theme.Current with { Accent = KomaAccent.Custom, CustomAccent = ColorMath.ToHex(value) });
        _saveLater.Stop();
        _saveLater.Start();
    }

    partial void OnCustomHexChanged(string value)
    {
        if (!_loading && ColorMath.TryParseHex(value, out var color) && color != CustomColor) CustomColor = color;
    }

    private static T Freeze<T>(T value) where T : Freezable
    {
        value.Freeze();
        return value;
    }

    partial void OnThemeChanged(KomaThemeMode value)
    {
        if (!_loading) _ = SaveAsync(_theme.Current with { Theme = value });
    }

    partial void OnDensityChanged(Density value)
    {
        if (!_loading) _ = SaveAsync(_theme.Current with { Density = value });
    }

    partial void OnCoverWidthChanged(double value)
    {
        if (_loading) return;
        _theme.Apply(_theme.Current with { CoverWidth = Math.Round(value) });
        _saveLater.Stop();
        _saveLater.Start();
    }

    partial void OnBlurAdultChanged(bool value)
    {
        if (!_loading) _ = SaveAsync(_theme.Current with { BlurAdult = value });
    }

    partial void OnCloseToTrayChanged(bool value)
    {
        if (_loading) return;
        _shell.Preferences = _shell.Preferences with { CloseToTray = value };
        _ = SavePreferencesAsync();
    }

    private async Task SaveAsync(AppearanceSettings value)
    {
        try
        {
            await _theme.SetAsync(value);
        }
        catch (Exception e)
        {
            _log.LogError(e, "No se pudo guardar la apariencia");
        }
    }

    private async Task SavePreferencesAsync()
    {
        try
        {
            await _settings.SetAsync(ShellPreferences.Key, _shell.Preferences, SettingsJson.Options);
        }
        catch (Exception e)
        {
            _log.LogError(e, "No se pudieron guardar las preferencias del shell");
        }
    }
}

/// <summary>Estado compartido del shell (preferencias ya cargadas de <c>core.db</c>).</summary>
internal sealed class ShellState
{
    public ShellPreferences Preferences { get; set; } = new();

    /// <summary>El <c>--data-dir</c> con que se abrió Koma (null: el de siempre), para volver a abrirlo igual.</summary>
    public string? DataDirectoryArgument { get; set; }

    /// <summary>Cierra Koma del todo (como bandeja › Salir). Lo pone el shell al arrancar.</summary>
    public Action? Exit { get; set; }
}
