using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Reader.Engine;
using Koma.Reader.Input;
using Koma.Reader.Layout;
using Koma.Reader.Library;
using Koma.Reader.Rendering;
using Koma.Reader.Settings;

namespace Koma.Reader.ViewModels;

/// <summary>
/// Las funciones del lector alrededor de la página: ajustes y zoom, giro, doble página, modo manga, lupa, ajustes de
/// imagen y fondo, miniaturas, ir a página, marcadores, información, atajos y fin del archivo o capítulo.
/// </summary>
/// <summary>Una opción del modo nocturno.</summary>
public sealed record NightOption(string Key, string Label);

public sealed partial class ReaderViewModel
{
    // ------------------------------------------------------------ ajustes guardados

    private bool _applying;

    private void ApplySettings(ReaderSettings s)
    {
        _applying = true;
        Mode = s.Mode;
        Fit = s.Fit;
        IsDouble = s.Double;
        CoverAlone = s.CoverAlone;
        AutoCrop = s.AutoCrop;
        Brightness = s.Image.Brightness;
        Contrast = s.Image.Contrast;
        Gamma = s.Image.Gamma;
        Sharpness = s.Image.Sharpness;
        Night = s.Image.Night;
        BackgroundColor = s.Background;
        LoupeWidth = s.LoupeWidth;
        LoupeHeight = s.LoupeHeight;
        LoupeZoom = s.LoupeZoom;
        LoupeCircular = s.LoupeCircular;
        EnlargeImages = s.EnlargeImages;
        MouseMode = s.MouseMode;
        TurnPageOnScroll = s.TurnPageOnScroll;
        SingleScrollStep = s.SingleScrollStep;
        ShowPageInfo = s.ShowPageInfo;
        ShowTimeInInfo = s.ShowTimeInInfo;
        BarsPreference = s.ShowBars;
        if (!IsFullscreen) ShowBars = s.ShowBars;
        FlowOnHover = s.FlowOnHover;
        EscapeQuits = s.EscapeQuits;
        OpenNextAtEnd = s.OpenNextAtEnd;
        CacheMegabytes = s.CacheMegabytes;
        StageBackground = BrushOf(s.Background);
        UpdateEffect();
        _applying = false;
    }

    private static Brush BrushOf(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }

    /// <summary>Los ajustes tal como están ahora (lo que se guarda).</summary>
    public ReaderSettings CurrentSettings() => (_settings with
    {
        Mode = Mode,
        Fit = Fit,
        Double = IsDouble,
        CoverAlone = CoverAlone,
        AutoCrop = AutoCrop,
        Image = Adjustments,
        Background = BackgroundColor,
        LoupeWidth = LoupeWidth,
        LoupeHeight = LoupeHeight,
        LoupeZoom = LoupeZoom,
        LoupeCircular = LoupeCircular,
        EnlargeImages = EnlargeImages,
        MouseMode = MouseMode,
        TurnPageOnScroll = TurnPageOnScroll,
        SingleScrollStep = SingleScrollStep,
        ShowPageInfo = ShowPageInfo,
        ShowTimeInInfo = ShowTimeInInfo,
        ShowBars = BarsPreference,
        FlowOnHover = FlowOnHover,
        EscapeQuits = EscapeQuits,
        OpenNextAtEnd = OpenNextAtEnd,
        CacheMegabytes = CacheMegabytes,
        ScrollSpeed = Scroller.Speed,
        Shortcuts = Shortcuts.Overrides() is { Count: > 0 } o ? o : null,
    }).Normalize();

    [ObservableProperty] public partial bool OpenNextAtEnd { get; set; } = true;
    [ObservableProperty] public partial int CacheMegabytes { get; set; } = 512;

    partial void OnOpenNextAtEndChanged(bool value) => ScheduleSettings();

    partial void OnCacheMegabytesChanged(int value)
    {
        _cache.BudgetBytes = (long)Math.Clamp(value, 64, 8192) * 1024 * 1024;
        ScheduleSettings();
    }

    // ------------------------------------------------------------ opciones del lector

    /// <summary>Ajustar al ancho o al alto también agranda las páginas pequeñas.</summary>
    [ObservableProperty] public partial bool EnlargeImages { get; set; } = true;
    [ObservableProperty] public partial ReaderMouseMode MouseMode { get; set; }
    [ObservableProperty] public partial bool TurnPageOnScroll { get; set; } = true;
    [ObservableProperty] public partial bool SingleScrollStep { get; set; }
    [ObservableProperty] public partial bool ShowTimeInInfo { get; set; } = true;
    [ObservableProperty] public partial bool FlowOnHover { get; set; } = true;
    [ObservableProperty] public partial bool EscapeQuits { get; set; } = true;
    /// <summary>Las barras que quiere el usuario (la pantalla completa las oculta sin cambiar esto).</summary>
    public bool BarsPreference { get; private set; } = true;

    public IReadOnlyList<NightOption> MouseModes { get; } =
    [
        new(nameof(ReaderMouseMode.Normal), "Solo Atrás / Adelante pasan página"),
        new(nameof(ReaderMouseMode.LeftRight), "Botón izquierdo / derecho pasan página"),
        new(nameof(ReaderMouseMode.HotAreas), "Clic en la mitad izquierda o derecha"),
    ];

    /// <summary>El modo del ratón como texto (para el desplegable).</summary>
    public string MouseModeKey
    {
        get => MouseMode.ToString();
        set
        {
            if (Enum.TryParse<ReaderMouseMode>(value, out var m)) MouseMode = m;
        }
    }

    partial void OnEnlargeImagesChanged(bool value)
    {
        Relayout();
        ScheduleSettings();
    }

    partial void OnMouseModeChanged(ReaderMouseMode value)
    {
        OnPropertyChanged(nameof(MouseModeKey));
        ScheduleSettings();
    }

    partial void OnTurnPageOnScrollChanged(bool value) => ScheduleSettings();
    partial void OnSingleScrollStepChanged(bool value) => ScheduleSettings();
    partial void OnFlowOnHoverChanged(bool value) => ScheduleSettings();
    partial void OnEscapeQuitsChanged(bool value) => ScheduleSettings();

    partial void OnShowTimeInInfoChanged(bool value)
    {
        UpdatePageInfo();
        ScheduleSettings();
    }

    // ------------------------------------------------------------ información de la página (I)

    /// <summary>Número de página (y hora) sobre la página.</summary>
    [ObservableProperty] public partial bool ShowPageInfo { get; set; }
    [ObservableProperty] public partial string PageInfoText { get; private set; } = "";

    partial void OnShowPageInfoChanged(bool value)
    {
        UpdatePageInfo();
        ScheduleSettings();
    }

    private void UpdatePageInfo()
    {
        if (_spreads.Count == 0 || PageCount == 0)
        {
            PageInfoText = "";
            return;
        }
        var s = _spreads[Math.Clamp(CurrentIndex, 0, _spreads.Count - 1)];
        var pages = s.Second is { } b ? $"{s.First + 1}-{b + 1}/{PageCount}" : $"{s.First + 1}/{PageCount}";
        PageInfoText = ShowTimeInInfo ? $"{pages} - {DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture)}" : pages;
    }

    [RelayCommand] private void TogglePageInfo() => ShowPageInfo = !ShowPageInfo;

    // ------------------------------------------------------------ ajuste, zoom, giro

    /// <summary>Elegir un ajuste deja el zoom en el 100 %.</summary>
    [RelayCommand]
    public void SetFit(FitMode fit)
    {
        Fit = fit;
        Zoom = 1;
        Relayout();
        ScheduleSettings();
    }

    /// <summary>A: de «ancho» a «alto»; desde cualquier otro, a «ancho» (MainWindowViewer::toggleWidthHeight).</summary>
    [RelayCommand] private void ToggleFit() => SetFit(Fit == FitMode.Width ? FitMode.Height : FitMode.Width);

    [RelayCommand] private void ZoomIn() => SetZoom(PageFit.StepZoom(Zoom, zoomIn: true));

    [RelayCommand] private void ZoomOut() => SetZoom(PageFit.StepZoom(Zoom, zoomIn: false));

    [RelayCommand] private void ZoomReset() => SetZoom(1);

    /// <summary>Ctrl + rueda.</summary>
    public void WheelZoom(bool zoomIn) => SetZoom(PageFit.StepZoom(Zoom, zoomIn, PageFit.WheelStep));

    public void SetZoom(double zoom)
    {
        zoom = PageFit.ClampZoom(zoom);
        if (Math.Abs(zoom - Zoom) < 0.0001) return;
        Zoom = zoom;
        Relayout();
    }

    [RelayCommand]
    private void Rotate() => SetRotation(PageFit.Rotate(Rotation));

    [RelayCommand]
    private void RotateLeft() => SetRotation(PageFit.RotateLeft(Rotation));

    /// <summary>Girar de lado cambia qué páginas van juntas en doble página.</summary>
    private void SetRotation(int rotation)
    {
        var wasTurned = PageFit.IsTurned(Rotation);
        Rotation = rotation;
        if (IsDouble && !IsContinuous && wasTurned != PageFit.IsTurned(rotation)) Rebuild();
        else Relayout();
    }

    private void Relayout()
    {
        if (IsContinuous) ApplyColumn();
        else Layout();
        OnPropertyChanged(nameof(StatusText));
    }

    // ------------------------------------------------------------ doble página y manga

    [RelayCommand]
    private void ToggleDouble()
    {
        IsDouble = !IsDouble;
        if (IsContinuous)
        {
            ShowToast("La doble página es del modo página a página");
            ScheduleSettings();
            return;
        }
        Rebuild();
        ShowToast(IsDouble ? "Doble página" : "Página simple");
        ScheduleSettings();
    }

    /// <summary>Portada sola en doble página (casilla del panel de imagen).</summary>
    public void SetCoverAlone(bool value)
    {
        if (CoverAlone == value) return;
        CoverAlone = value;
        if (IsDouble) Rebuild();
        ScheduleSettings();
    }

    [RelayCommand] private void ToggleCover() => SetCoverAlone(!CoverAlone);

    /// <summary>Ctrl+Mayús+←: la doble página se corre una página (en manga, al revés).</summary>
    [RelayCommand] private void OffsetLeft() => OffsetDouble(IsManga ? -1 : 1);

    /// <summary>Ctrl+Mayús+→.</summary>
    [RelayCommand] private void OffsetRight() => OffsetDouble(IsManga ? 1 : -1);

    /// <summary>
    /// Desplazar la doble página (tomos desalineados; Render::offsetDoublePage): la vista pasa a empezar una página
    /// después (+1) o antes (−1) y los pares siguientes se recolocan desde ahí. Solo en doble página; es de este cómic.
    /// </summary>
    public void OffsetDouble(int delta)
    {
        if (!IsDouble || IsContinuous || _spreads.Count == 0) return;
        var current = _spreads[Math.Clamp(CurrentIndex, 0, _spreads.Count - 1)];
        var target = Math.Clamp(current.First + delta, 0, PageCount - 1);
        if (target == current.First)
        {
            ShowToast(delta > 0 ? "Última página" : "Portada");
            return;
        }
        _starts.Add(target);
        _starts.Remove(target + 1);
        _anchorPage = target;
        BuildSpreads();
        CurrentIndex = BookSpreads.IndexOf(_spreads, target);
        _lastWarned = _coverWarned = false;
        UpdateIndicator();
        _ = Show(ScrollTarget.Keep);
    }

    /// <summary>Desplazamiento continuo: alterna entre página a página y el modo continuo.</summary>
    [RelayCommand] private void ToggleContinuous() => SetMode(IsContinuous ? ReadingMode.Page : ReadingMode.Continuous);

    [RelayCommand]
    private void ToggleManga()
    {
        IsManga = !IsManga;
        if (!IsContinuous) _ = Show(ScrollTarget.Start);
        ShowToast(IsManga ? "Modo manga (derecha a izquierda)" : "Izquierda a derecha");
    }

    [RelayCommand]
    private void ToggleCrop()
    {
        AutoCrop = !AutoCrop;
        // Otra decodificación: las páginas cambian de proporción.
        Array.Clear(_aspects);
        Array.Clear(_natural);
        if (IsContinuous)
        {
            foreach (var item in Strip)
            {
                item.Image = null;
                item.DecodedHeight = 0;
            }
            ApplyColumn();
            LoadStrip();
        }
        else
        {
            Rebuild(show: false);
            _ = Show(ScrollTarget.Keep);
        }
        ShowToast(AutoCrop ? "Recorte de bordes activado" : "Recorte de bordes desactivado");
        ScheduleSettings();
    }

    // ------------------------------------------------------------ lupa

    [ObservableProperty] public partial bool LoupeOn { get; set; }
    [ObservableProperty] public partial double LoupeWidth { get; set; } = LoupeMath.DefaultWidth;
    [ObservableProperty] public partial double LoupeHeight { get; set; } = LoupeMath.DefaultHeight;
    [ObservableProperty] public partial double LoupeZoom { get; set; } = LoupeMath.DefaultZoom;
    [ObservableProperty] public partial bool LoupeCircular { get; set; }

    /// <summary>Lado de la lupa redonda (el menor de los dos).</summary>
    public double LoupeShapeWidth => LoupeCircular ? Math.Min(LoupeWidth, LoupeHeight) : LoupeWidth;
    public double LoupeShapeHeight => LoupeCircular ? Math.Min(LoupeWidth, LoupeHeight) : LoupeHeight;
    public System.Windows.CornerRadius LoupeCorner => new(LoupeCircular ? LoupeShapeWidth / 2 : 6);

    [RelayCommand]
    private void ToggleLoupe()
    {
        LoupeOn = !LoupeOn;
        ShowToast(LoupeOn ? "Lupa activada (rueda: tamaño; Mayús + rueda: aumento)" : "Lupa desactivada");
    }

    partial void OnLoupeWidthChanged(double value) => LoupeShapeChanged();
    partial void OnLoupeHeightChanged(double value) => LoupeShapeChanged();
    partial void OnLoupeCircularChanged(bool value) => LoupeShapeChanged();

    partial void OnLoupeZoomChanged(double value)
    {
        OnPropertyChanged(nameof(LoupeZoomText));
        ScheduleSettings();
    }

    private void LoupeShapeChanged()
    {
        OnPropertyChanged(nameof(LoupeShapeWidth));
        OnPropertyChanged(nameof(LoupeShapeHeight));
        OnPropertyChanged(nameof(LoupeCorner));
        OnPropertyChanged(nameof(LoupeSizeText));
        ScheduleSettings();
    }

    /// <summary>«]» o la rueda: más ancha y más alta (hasta el 90 % del área de lectura).</summary>
    [RelayCommand]
    private void LoupeBigger()
    {
        LoupeWidth = LoupeMath.GrowWidth(LoupeWidth, ViewportWidth);
        LoupeHeight = LoupeMath.GrowHeight(LoupeHeight, ViewportHeight);
    }

    [RelayCommand]
    private void LoupeSmaller()
    {
        LoupeWidth = LoupeMath.ShrinkWidth(LoupeWidth);
        LoupeHeight = LoupeMath.ShrinkHeight(LoupeHeight);
    }

    /// <summary>Alt + rueda: solo el ancho; Ctrl + rueda: solo el alto.</summary>
    public void LoupeWider(bool grow) => LoupeWidth = grow ? LoupeMath.GrowWidth(LoupeWidth, ViewportWidth) : LoupeMath.ShrinkWidth(LoupeWidth);

    public void LoupeTaller(bool grow) => LoupeHeight = grow ? LoupeMath.GrowHeight(LoupeHeight, ViewportHeight) : LoupeMath.ShrinkHeight(LoupeHeight);

    [RelayCommand] private void LoupeZoomIn() => LoupeZoom = LoupeMath.ZoomIn(LoupeZoom);

    [RelayCommand] private void LoupeZoomOut() => LoupeZoom = LoupeMath.ZoomOut(LoupeZoom);

    /// <summary>«/»: 350 × 175 y 2 aumentos.</summary>
    [RelayCommand]
    private void LoupeReset()
    {
        LoupeWidth = LoupeMath.DefaultWidth;
        LoupeHeight = LoupeMath.DefaultHeight;
        LoupeZoom = LoupeMath.DefaultZoom;
    }

    // ------------------------------------------------------------ ajustes de imagen y fondo

    [ObservableProperty] public partial double Brightness { get; set; } = 100;
    [ObservableProperty] public partial double Contrast { get; set; } = 100;
    [ObservableProperty] public partial double Gamma { get; set; } = 1;
    [ObservableProperty] public partial double Sharpness { get; set; }
    [ObservableProperty] public partial string Night { get; set; } = "off";
    [ObservableProperty] public partial string BackgroundColor { get; set; } = ReaderSettings.DefaultBackground;

    public IReadOnlyList<string> BackgroundPresets => ReaderSettings.BackgroundPresets;

    public IReadOnlyList<NightOption> NightModes { get; } = [new("off", "No"), new("invert", "Invertir"), new("dim", "Atenuar")];

    public ImageAdjustments Adjustments => new ImageAdjustments
    {
        Brightness = Brightness,
        Contrast = Contrast,
        Gamma = Gamma,
        Sharpness = Sharpness,
        Night = Night,
    }.Normalize();

    public string BrightnessText => $"{Brightness:0} %";
    public string ContrastText => $"{Contrast:0} %";
    public string GammaText => Gamma.ToString("0.00", CultureInfo.CurrentCulture);
    public string SharpnessText => $"{Sharpness * 100:0} %";
    public string LoupeSizeText => $"{LoupeWidth:0} × {LoupeHeight:0} px";
    public string LoupeZoomText => LoupeZoom.ToString("0.##", CultureInfo.CurrentCulture) + "×";

    partial void OnBrightnessChanged(double value) => AdjustmentsChanged(nameof(BrightnessText));
    partial void OnContrastChanged(double value) => AdjustmentsChanged(nameof(ContrastText));
    partial void OnGammaChanged(double value) => AdjustmentsChanged(nameof(GammaText));
    partial void OnSharpnessChanged(double value) => AdjustmentsChanged(nameof(SharpnessText));
    partial void OnNightChanged(string value) => AdjustmentsChanged(null);

    private void AdjustmentsChanged(string? text)
    {
        if (text is not null) OnPropertyChanged(text);
        UpdateEffect();
        ScheduleSettings();
    }

    private void UpdateEffect()
    {
        PageEffect = PageFilterEffect.For(Adjustments);
        OnPropertyChanged(nameof(LoupeSizeText));
        OnPropertyChanged(nameof(LoupeZoomText));
    }

    partial void OnBackgroundColorChanged(string value)
    {
        if (!ReaderSettings.IsColor(value)) return;
        StageBackground = BrushOf(value);
        ScheduleSettings();
    }

    [RelayCommand]
    private void SetBackground(string color)
    {
        if (ReaderSettings.IsColor(color)) BackgroundColor = color.ToUpperInvariant();
    }

    /// <summary>Restablecer (panel de imagen): brillo, contraste, gamma, nitidez, modo nocturno, fondo y lupa de fábrica.</summary>
    [RelayCommand]
    private void ResetImage()
    {
        var d = ReaderSettings.Default;
        Brightness = d.Image.Brightness;
        Contrast = d.Image.Contrast;
        Gamma = d.Image.Gamma;
        Sharpness = d.Image.Sharpness;
        Night = d.Image.Night;
        BackgroundColor = d.Background;
        LoupeWidth = d.LoupeWidth;
        LoupeHeight = d.LoupeHeight;
        LoupeZoom = d.LoupeZoom;
    }

    // ------------------------------------------------------------ paneles

    [ObservableProperty] public partial bool ShowImagePanel { get; set; }
    [ObservableProperty] public partial bool ShowInfo { get; set; }
    [ObservableProperty] public partial bool ShowFlow { get; set; }
    [ObservableProperty] public partial bool ShowGoTo { get; set; }
    [ObservableProperty] public partial bool ShowHelp { get; set; }
    [ObservableProperty] public partial bool ShowEnd { get; set; }
    [ObservableProperty] public partial bool ShowBars { get; set; } = true;

    [RelayCommand]
    private void ToggleImagePanel()
    {
        ShowImagePanel = !ShowImagePanel;
        if (ShowImagePanel) ShowInfo = false;
    }

    [RelayCommand]
    private void ToggleInfo()
    {
        ShowInfo = !ShowInfo;
        if (ShowInfo)
        {
            ShowImagePanel = false;
            RefreshInfo();
        }
    }

    [RelayCommand]
    private void ToggleHelp()
    {
        ShowHelp = !ShowHelp;
        CancelCapture();
    }

    /// <summary>M (ver los marcadores): el panel de información y marcadores.</summary>
    [RelayCommand] private void ToggleBookmarks() => ToggleInfo();

    /// <summary>H: barras a la vista u ocultas (se recuerda, como SHOW_TOOLBARS).</summary>
    [RelayCommand]
    private void ToggleBars()
    {
        ShowBars = !ShowBars;
        if (!IsFullscreen)
        {
            BarsPreference = ShowBars;
            ScheduleSettings();
        }
    }

    // ------------------------------------------------------------ extraer páginas

    /// <summary>
    /// Extraer la página o las páginas que se ven (tal cual están en el archivo, sin recomprimir) a una carpeta:
    /// «&lt;cómic&gt;-&lt;página&gt;.&lt;ext&gt;». Si el nombre ya existe, se le añade un número
    /// (no se pisa nada). Devuelve los archivos escritos.
    /// </summary>
    public async Task<IReadOnlyList<string>> ExtractPagesAsync(string folder)
    {
        var written = new List<string>();
        if (_source is not { } source || PageCount == 0) return written;
        int[] positions = IsContinuous ? [CurrentPage] : Visible.Select(v => v.Position).Order().ToArray();
        if (positions.Length == 0) positions = [CurrentPage];
        var baseName = string.Join("_", source.Title.Split(Path.GetInvalidFileNameChars()));
        if (baseName.Length == 0) baseName = "pagina";
        try
        {
            Directory.CreateDirectory(folder);
            foreach (var p in positions)
            {
                var index = _map[p];
                var ext = Path.GetExtension(source.Pages[index].Name);
                if (string.IsNullOrEmpty(ext)) ext = ".jpg";
                var file = Path.Combine(folder, $"{baseName}-{p + 1}{ext}");
                for (var n = 2; File.Exists(file); n++) file = Path.Combine(folder, $"{baseName}-{p + 1} ({n}){ext}");
                await using var input = await source.OpenAsync(index, _session.Token);
                await using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await input.CopyToAsync(output, _session.Token);
                written.Add(file);
            }
            ShowToast(written.Count == 1 ? $"Página extraída: {Path.GetFileName(written[0])}" : $"{written.Count} páginas extraídas");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or OperationCanceledException)
        {
            ShowToast("No se pudo extraer: " + e.Message);
        }
        return written;
    }

    /// <summary>Esc: cierra lo que haya abierto encima de la página. Devuelve si había algo.</summary>
    public bool CloseOverlays()
    {
        var any = ShowImagePanel || ShowInfo || ShowGoTo || ShowHelp || ShowEnd || Capturing is not null;
        ShowImagePanel = ShowInfo = ShowGoTo = ShowHelp = ShowEnd = false;
        CancelCapture();
        return any;
    }

    // ------------------------------------------------------------ ir a página

    [ObservableProperty] public partial string GoToText { get; set; } = "";

    [RelayCommand]
    private void OpenGoTo()
    {
        GoToText = (CurrentPage + 1).ToString(CultureInfo.CurrentCulture);
        ShowGoTo = true;
    }

    [RelayCommand]
    private void ConfirmGoTo()
    {
        ShowGoTo = false;
        if (int.TryParse(GoToText.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out var page) && page >= 1)
            GoToPage(Math.Min(page, PageCount) - 1);
    }

    // ------------------------------------------------------------ marcadores

    [ObservableProperty] public partial bool IsBookmarked { get; private set; }

    public ObservableCollection<BookmarkItem> Bookmarks { get; } = [];

    public string BookmarksText => Bookmarks.Count switch { 0 => "", 1 => "1 marcador", var n => $"{n} marcadores" };

    [RelayCommand]
    private async Task ToggleBookmark()
    {
        if (PageCount == 0 || _key.Length == 0) return;
        var page = CurrentPage;
        var on = !_bookmarks.Contains(page);
        if (on) _bookmarks.Add(page); else _bookmarks.Remove(page);
        RefreshBookmarks();
        ShowToast(on ? $"Marcador en la página {page + 1}" : "Marcador quitado");
        try { await _store.SetBookmarkAsync(_key, page, on); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ShowToast("No se pudo guardar el marcador: " + e.Message);
        }
    }

    [RelayCommand]
    private void GoToBookmark(BookmarkItem? item)
    {
        if (item is not null) GoToPage(item.Page);
    }

    [RelayCommand]
    private async Task RemoveBookmark(BookmarkItem? item)
    {
        if (item is null || !_bookmarks.Remove(item.Page)) return;
        RefreshBookmarks();
        try { await _store.SetBookmarkAsync(_key, item.Page, false); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private void RefreshBookmarks()
    {
        Bookmarks.Clear();
        foreach (var b in _bookmarks) Bookmarks.Add(new BookmarkItem(b));
        foreach (var t in Thumbs) t.IsBookmarked = _bookmarks.Contains(t.Position);
        if (_spreads.Count > 0)
        {
            var s = _spreads[Math.Clamp(CurrentIndex, 0, _spreads.Count - 1)];
            IsBookmarked = _bookmarks.Contains(s.First) || s.Second is { } x && _bookmarks.Contains(x);
        }
        OnPropertyChanged(nameof(BookmarksText));
    }

    // ------------------------------------------------------------ información

    [ObservableProperty] public partial IReadOnlyList<InfoRow> InfoRows { get; private set; } = [];

    private void RefreshInfo()
    {
        if (Target is not { } t) return;
        var rows = Details.Rows(t.Path, Kind, PageCount, CurrentPage).ToList();
        if (t.Chapter is { } c)
        {
            rows.Insert(0, new InfoRow("Capítulo", c.Label));
            rows.Insert(0, new InfoRow("Serie", c.SeriesTitle));
        }
        InfoRows = rows;
    }

    // ------------------------------------------------------------ miniaturas

    [ObservableProperty] public partial IReadOnlyList<ThumbItem> Thumbs { get; private set; } = [];
    /// <summary>Miniatura central del carrusel (sigue a la página actual; elegir otra lleva a ella).</summary>
    [ObservableProperty] public partial int FlowIndex { get; set; }

    [RelayCommand]
    private void ToggleFlow()
    {
        ShowFlow = !ShowFlow;
        if (ShowFlow) LoadThumbs();
    }

    partial void OnFlowIndexChanged(int value)
    {
        if (ShowFlow) LoadThumbs();
    }

    /// <summary>Elegir una miniatura (clic, Intro o doble clic en la central).</summary>
    [RelayCommand]
    private void OpenThumb(object? item)
    {
        var page = item switch { ThumbItem t => t.Position, int i => i, _ => FlowIndex };
        GoToPage(page);
    }

    /// <summary>Las miniaturas cerca de la central (el carrusel solo muestra unas pocas).</summary>
    private void LoadThumbs()
    {
        if (_thumbs is not { } loader || Thumbs.Count == 0) return;
        for (var i = Math.Max(0, FlowIndex - 8); i <= Math.Min(Thumbs.Count - 1, FlowIndex + 8); i++)
        {
            var t = Thumbs[i];
            if (t.Requested) continue;
            t.Requested = true;
            _ = LoadThumbAsync(loader, t);
        }
    }

    private async Task LoadThumbAsync(PageLoader<PageImage> loader, ThumbItem t)
    {
        try
        {
            var img = await loader.GetAsync(Req(t.Position, ThumbHeight, CropMode.None), LoadPriority.Background);
            if (img is not null && ReferenceEquals(loader, _thumbs)) t.Image = img.Source;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or ObjectDisposedException)
        {
            t.Requested = false;
        }
    }

    // ------------------------------------------------------------ atajos

    public ObservableCollection<ShortcutRow> HelpRows { get; } = [];

    /// <summary>La fila que espera una tecla nueva (o null).</summary>
    [ObservableProperty] public partial ShortcutRow? Capturing { get; private set; }

    private void BuildHelp()
    {
        HelpRows.Clear();
        foreach (var a in ReaderActions.All)
            HelpRows.Add(new ShortcutRow(a.Id, a.Label, a.Group) { Keys = KeysText(a.Id) });
    }

    private string KeysText(string action)
    {
        var keys = Shortcuts.KeysOf(action);
        return keys.Count == 0 ? "—" : string.Join(" / ", keys.Select(k => KeyGestureText.Display(k)));
    }

    [RelayCommand]
    private void StartCapture(ShortcutRow? row)
    {
        CancelCapture();
        if (row is null) return;
        row.Capturing = true;
        row.Keys = "Pulsa la nueva tecla… (Esc: cancelar)";
        Capturing = row;
    }

    private void CancelCapture()
    {
        if (Capturing is not { } row) return;
        row.Capturing = false;
        row.Keys = KeysText(row.Id);
        Capturing = null;
    }

    /// <summary>Tecla pulsada mientras una fila espera: pasa a ser la tecla de esa acción (la pierde quien la tuviera).</summary>
    public void CaptureKey(string gesture)
    {
        if (Capturing is not { } row) return;
        if (gesture == "Escape")
        {
            CancelCapture();
            return;
        }
        foreach (var k in Shortcuts.KeysOf(row.Id).ToList()) Shortcuts.Remove(row.Id, k);
        var loser = Shortcuts.Assign(row.Id, gesture);
        row.Capturing = false;
        Capturing = null;
        foreach (var r in HelpRows) r.Keys = KeysText(r.Id);
        if (loser is not null && ReaderActions.Find(loser) is { } info) ShowToast($"«{KeyGestureText.Display(gesture)}» ya no es «{info.Label}»");
        ShortcutsChanged?.Invoke();
        ScheduleSettings();
    }

    [RelayCommand]
    private void ResetShortcut(ShortcutRow? row)
    {
        if (row is null) return;
        Shortcuts.Reset(row.Id);
        foreach (var r in HelpRows) r.Keys = KeysText(r.Id);
        ShortcutsChanged?.Invoke();
        ScheduleSettings();
    }

    [RelayCommand]
    private void ResetAllShortcuts()
    {
        CancelCapture();
        Shortcuts = ShortcutMap.Default;
        foreach (var r in HelpRows) r.Keys = KeysText(r.Id);
        ShortcutsChanged?.Invoke();
        ScheduleSettings();
    }

    /// <summary>Cambiaron los atajos: la vista rehace su tabla de teclas.</summary>
    public event Action? ShortcutsChanged;

    // ------------------------------------------------------------ autodesplazamiento

    [ObservableProperty] public partial bool AutoScrollRunning { get; private set; }

    [RelayCommand]
    private void ToggleAutoScroll()
    {
        if (!IsContinuous)
        {
            ShowToast("El autodesplazamiento es de los modos continuo y webtoon (V)");
            return;
        }
        if (AutoScrollRunning) StopAutoScroll();
        else
        {
            Scroller.Start();
            AutoScrollRunning = true;
            ShowToast($"Autodesplazamiento · {Scroller.Speed:0} px/s");
        }
    }

    [RelayCommand]
    private void Faster()
    {
        Scroller.Faster();
        ShowToast($"Velocidad: {Scroller.Speed:0} px/s");
        ScheduleSettings();
    }

    [RelayCommand]
    private void Slower()
    {
        Scroller.Slower();
        ShowToast($"Velocidad: {Scroller.Speed:0} px/s");
        ScheduleSettings();
    }

    public void StopAutoScroll()
    {
        Scroller.Stop();
        AutoScrollRunning = false;
    }

    /// <summary>El autodesplazamiento llegó al final de la columna.</summary>
    public void OnAutoScrollEnd()
    {
        StopAutoScroll();
        _ = EndOfFileAsync();
    }

    // ------------------------------------------------------------ fin del archivo o capítulo

    [ObservableProperty] public partial string EndTitle { get; private set; } = "";
    [ObservableProperty] public partial string EndMessage { get; private set; } = "";
    [ObservableProperty] public partial string? DownloadLabel { get; private set; }
    [ObservableProperty] public partial bool CanOpenNext { get; private set; }

    private IReadOnlyList<string> _downloadable = [];

    /// <summary>
    /// Pasar de la última página: se marca como leído y se abre el siguiente (archivo de la carpeta o capítulo en el
    /// disco). Si no hay, se avisa; un capítulo de la biblioteca ofrece descargar los que faltan.
    /// </summary>
    public async Task EndOfFileAsync()
    {
        if (Target is not { } t || _opening) return;
        AtEnd = true;
        await FlushProgressAsync(finished: true);
        ReaderTarget? next = null;
        try { next = await NeighbourAsync(+1); }
        catch (Exception e) when (e is IOException or InvalidOperationException or TimeoutException) { }
        if (next is not null && OpenNextAtEnd)
        {
            ShowToast(next.Chapter?.Label ?? Path.GetFileName(next.Path.TrimEnd('\\', '/')));
            _nextTarget = _prevTarget = null;
            await OpenTargetAsync(next, next.Chapter?.SavedPage, null);
            return;
        }
        CanOpenNext = next is not null;
        _downloadable = [];
        DownloadLabel = null;
        if (t.Chapter is { } c)
        {
            EndTitle = $"Fin de {c.Label.ToLower(CultureInfo.CurrentCulture)}";
            if (next is null)
            {
                try
                {
                    var end = await _library.EndOfChapterAsync(c.SeriesId, c.Chapter);
                    EndMessage = end.Message;
                    _downloadable = end.Downloadable;
                    DownloadLabel = end.Downloadable.Count switch
                    {
                        0 => null,
                        1 => $"Descargar cap. {end.Downloadable[0]}",
                        _ => $"Descargar caps. {end.Downloadable[0]}–{end.Downloadable[^1]}",
                    };
                }
                catch (Exception e) when (e is IOException or InvalidOperationException or TimeoutException)
                {
                    EndMessage = "No se pudo consultar la biblioteca.";
                }
            }
            else EndMessage = $"Siguiente: {next.Chapter?.Label}";
        }
        else
        {
            EndTitle = $"Fin de «{_source?.Title}»";
            EndMessage = next is null ? "No hay más cómics en esta carpeta." : $"Siguiente: {Path.GetFileName(next.Path.TrimEnd('\\', '/'))}";
        }
        ShowEnd = true;
    }

    [RelayCommand]
    private async Task EndOpenNext()
    {
        ShowEnd = false;
        await OpenNeighbourAsync(+1);
    }

    [RelayCommand]
    private async Task EndDownload()
    {
        if (Target?.Chapter is not { } c || _downloadable.Count == 0) return;
        ShowEnd = false;
        try
        {
            await _library.RequestDownloadAsync(c.SeriesId, _downloadable);
            ShowToast("Añadido a Descargas");
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or TimeoutException)
        {
            ShowToast("No se pudo pedir la descarga: " + e.Message);
        }
    }

    [RelayCommand] private void EndClose() => ShowEnd = false;
}
