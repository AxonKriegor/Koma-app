using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Koma.UI.Controls;

/// <summary>
/// Lomo de un tomo en el estante: título en vertical, número de tomo y una franja de la portada, con el color de la
/// portada de fondo. Se puede enfocar; clic o Intro lo abren, clic derecho, Mayús+F10 o el botón «⋯» piden el menú de
/// la serie. Al pasar el ratón (o con el foco) el tomo se adelanta un poco. El aspecto está en Themes/Library.xaml.
/// </summary>
public class BookSpine : Control
{
    /// <summary>Formato de los datos al arrastrar un lomo (el id de la serie).</summary>
    public const string DragFormat = "Koma.SeriesId";

    public static readonly RoutedEvent OpenRequestedEvent =
        EventManager.RegisterRoutedEvent(nameof(OpenRequested), RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(BookSpine));
    public static readonly RoutedEvent MenuRequestedEvent =
        EventManager.RegisterRoutedEvent(nameof(MenuRequested), RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(BookSpine));
    /// <summary>El lomo se ha cargado sin portada: la vista la pide (carga perezosa, como las tarjetas).</summary>
    public static readonly RoutedEvent CoverNeededEvent =
        EventManager.RegisterRoutedEvent(nameof(CoverNeeded), RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(BookSpine));

    public event RoutedEventHandler OpenRequested { add => AddHandler(OpenRequestedEvent, value); remove => RemoveHandler(OpenRequestedEvent, value); }
    public event RoutedEventHandler MenuRequested { add => AddHandler(MenuRequestedEvent, value); remove => RemoveHandler(MenuRequestedEvent, value); }
    public event RoutedEventHandler CoverNeeded { add => AddHandler(CoverNeededEvent, value); remove => RemoveHandler(CoverNeededEvent, value); }

    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(nameof(Title), typeof(string), typeof(BookSpine),
        new PropertyMetadata("", (d, _) => ((BookSpine)d).UpdateTitle()));
    public static readonly DependencyProperty VolumeProperty = DependencyProperty.Register(nameof(Volume), typeof(int), typeof(BookSpine),
        new PropertyMetadata(1, (d, _) => ((BookSpine)d).UpdateArt()));
    public static readonly DependencyProperty SeriesIdProperty = DependencyProperty.Register(nameof(SeriesId), typeof(int), typeof(BookSpine),
        new PropertyMetadata(0, (d, _) => ((BookSpine)d).UpdateArt()));
    public static readonly DependencyProperty CoverPathProperty = DependencyProperty.Register(nameof(CoverPath), typeof(string), typeof(BookSpine),
        new PropertyMetadata(null, (d, _) => ((BookSpine)d).UpdateArt()));
    public static readonly DependencyProperty IsAdultProperty = DependencyProperty.Register(nameof(IsAdult), typeof(bool), typeof(BookSpine),
        new PropertyMetadata(false));
    public static readonly DependencyProperty ArtHeightProperty = DependencyProperty.Register(nameof(ArtHeight), typeof(double), typeof(BookSpine),
        new PropertyMetadata(56d, (d, _) =>
        {
            ((BookSpine)d).UpdateArt();
            ((BookSpine)d).UpdateTitleSize();
        }));
    private static readonly DependencyPropertyKey TitleFontSizePropertyKey = DependencyProperty.RegisterReadOnly(nameof(TitleFontSize), typeof(double), typeof(BookSpine),
        new PropertyMetadata(12d));
    public static readonly DependencyProperty TitleFontSizeProperty = TitleFontSizePropertyKey.DependencyProperty;
    /// <summary>Tamaño del título: <see cref="Control.FontSize"/>, o menos si el título es largo.</summary>
    public double TitleFontSize => (double)GetValue(TitleFontSizeProperty);
    public static readonly DependencyProperty AllowDragProperty = DependencyProperty.Register(nameof(AllowDrag), typeof(bool), typeof(BookSpine),
        new PropertyMetadata(false));
    public static readonly DependencyProperty IsDropTargetProperty = DependencyProperty.Register(nameof(IsDropTarget), typeof(bool), typeof(BookSpine),
        new PropertyMetadata(false));

    private static readonly DependencyPropertyKey DisplayTitlePropertyKey = DependencyProperty.RegisterReadOnly(nameof(DisplayTitle), typeof(string), typeof(BookSpine),
        new PropertyMetadata(""));
    public static readonly DependencyProperty DisplayTitleProperty = DisplayTitlePropertyKey.DependencyProperty;
    private static readonly DependencyPropertyKey ArtBrushPropertyKey = DependencyProperty.RegisterReadOnly(nameof(ArtBrush), typeof(Brush), typeof(BookSpine),
        new PropertyMetadata(null));
    public static readonly DependencyProperty ArtBrushProperty = ArtBrushPropertyKey.DependencyProperty;
    private static readonly DependencyPropertyKey NumberBrushPropertyKey = DependencyProperty.RegisterReadOnly(nameof(NumberBrush), typeof(Brush), typeof(BookSpine),
        new PropertyMetadata(Brushes.White));
    public static readonly DependencyProperty NumberBrushProperty = NumberBrushPropertyKey.DependencyProperty;
    private static readonly DependencyPropertyKey HasArtPropertyKey = DependencyProperty.RegisterReadOnly(nameof(HasArt), typeof(bool), typeof(BookSpine),
        new PropertyMetadata(false));
    public static readonly DependencyProperty HasArtProperty = HasArtPropertyKey.DependencyProperty;

    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    /// <summary>Número de tomo (desde 1): decide qué trozo de la portada se ve.</summary>
    public int Volume { get => (int)GetValue(VolumeProperty); set => SetValue(VolumeProperty, value); }
    /// <summary>Para el color neutro mientras no hay portada.</summary>
    public int SeriesId { get => (int)GetValue(SeriesIdProperty); set => SetValue(SeriesIdProperty, value); }
    public string? CoverPath { get => (string?)GetValue(CoverPathProperty); set => SetValue(CoverPathProperty, value); }
    /// <summary>+18: la franja de portada se difumina (recurso AdultCoverEffect, como las portadas).</summary>
    public bool IsAdult { get => (bool)GetValue(IsAdultProperty); set => SetValue(IsAdultProperty, value); }
    public double ArtHeight { get => (double)GetValue(ArtHeightProperty); set => SetValue(ArtHeightProperty, value); }
    /// <summary>Se puede arrastrar para reordenar (solo en los estantes del usuario).</summary>
    public bool AllowDrag { get => (bool)GetValue(AllowDragProperty); set => SetValue(AllowDragProperty, value); }
    /// <summary>Se está arrastrando otra serie encima: la vista marca dónde caerá.</summary>
    public bool IsDropTarget { get => (bool)GetValue(IsDropTargetProperty); set => SetValue(IsDropTargetProperty, value); }

    public string DisplayTitle => (string)GetValue(DisplayTitleProperty);
    public Brush? ArtBrush => (Brush?)GetValue(ArtBrushProperty);
    public Brush NumberBrush => (Brush)GetValue(NumberBrushProperty);
    public bool HasArt => (bool)GetValue(HasArtProperty);

    private readonly TranslateTransform _lift = new();
    private readonly ScaleTransform _scale = new();
    private UIElement? _shadow;
    private Point? _pressAt;
    private bool _lifted;

    static BookSpine()
    {
        FocusableProperty.OverrideMetadata(typeof(BookSpine), new FrameworkPropertyMetadata(true));
        KeyboardNavigation.IsTabStopProperty.OverrideMetadata(typeof(BookSpine), new FrameworkPropertyMetadata(true));
    }

    public BookSpine()
    {
        RenderTransformOrigin = new Point(0.5, 1);
        RenderTransform = new TransformGroup { Children = { _scale, _lift } };
        Loaded += (_, _) =>
        {
            if (CoverPath is null) RaiseEvent(new RoutedEventArgs(CoverNeededEvent, this));
        };
        Unloaded += (_, _) => Lift(false, animate: false);
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _shadow = GetTemplateChild("PART_Shadow") as UIElement;
        if (GetTemplateChild("PART_More") is ButtonBase more)
            more.Click += (_, e) =>
            {
                e.Handled = true;
                RaiseEvent(new RoutedEventArgs(MenuRequestedEvent, this));
            };
        UpdateTitle();
        UpdateArt();
    }

    private void UpdateTitle()
    {
        SetValue(DisplayTitlePropertyKey, (Title ?? "").ToUpper(CultureInfo.GetCultureInfo("es-ES")));
        UpdateTitleSize();
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == HeightProperty || e.Property == FontSizeProperty) UpdateTitleSize();
    }

    private static readonly Dictionary<(string Text, double Size), double> TextWidths = [];

    /// <summary>
    /// Un título largo se encoge hasta caber en el lomo (como mucho a dos tercios del tamaño); si aun así no cabe, se
    /// recorta con puntos suspensivos.
    /// </summary>
    private void UpdateTitleSize()
    {
        var size = FontSize;
        var height = !double.IsNaN(Height) && Height > 0 ? Height : ActualHeight;
        var text = DisplayTitle;
        if (height > 0 && !string.IsNullOrEmpty(text))
        {
            // Lo que queda arriba: el alto menos la ilustración, el número de tomo y los filetes.
            var available = height - ArtHeight - (size * 1.35 + 6) - 4 - 9 - 12;
            var width = MeasureTitle(text, size);
            if (width > available && available > 0) size = Math.Max(size * 0.66, size * available / width);
        }
        SetValue(TitleFontSizePropertyKey, Math.Round(size, 1));
    }

    private double MeasureTitle(string text, double size)
    {
        if (TextWidths.TryGetValue((text, size), out var width)) return width;
        var family = TryFindResource("DisplayFont") as FontFamily ?? FontFamily;
        var formatted = new FormattedText(text, CultureInfo.GetCultureInfo("es-ES"), FlowDirection.LeftToRight,
            new Typeface(family, FontStyles.Normal, FontWeights.ExtraBold, FontStretches.Normal), size, Brushes.Black, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        width = formatted.WidthIncludingTrailingWhitespace;
        if (TextWidths.Count > 8000) TextWidths.Clear();
        TextWidths[(text, size)] = width;
        return width;
    }

    private string? _shownPath;

    /// <summary>Colores y franja de portada: de la caché si ya está; si no, color neutro hasta que se decodifique.</summary>
    private void UpdateArt()
    {
        var path = CoverPath;
        if (string.IsNullOrEmpty(path))
        {
            _shownPath = null;
            Apply(null);
            return;
        }
        var cached = SpineArt.TryGet(path);
        if (cached is { Image: not null })
        {
            _shownPath = path;
            Apply(cached);
            return;
        }
        // Mientras se decodifica: el color ya conocido (si lo hay) o el neutro.
        if (_shownPath != path) Apply(cached);
        _ = LoadAsync(path);
    }

    private async Task LoadAsync(string path)
    {
        var info = await SpineArt.GetAsync(path);
        if (CoverPath != path) return; // el lomo se recicló para otra serie
        _shownPath = path;
        Apply(info);
    }

    private void Apply(SpineArtInfo? info)
    {
        var colors = info?.Colors ?? BookcaseLayout.Readable(BookcaseLayout.NeutralFor(SeriesId));
        Background = Solid(colors.Background);
        Foreground = Solid(colors.Title);
        SetValue(NumberBrushPropertyKey, Solid(colors.Number));
        if (info?.Image is { } image && ActualOrDesired(out var width) && ArtHeight > 0)
        {
            var w = BookcaseLayout.ArtWindowFor(Volume, width / ArtHeight, image.PixelWidth / (double)Math.Max(1, image.PixelHeight));
            var brush = new ImageBrush(image)
            {
                Stretch = Stretch.Fill, ViewboxUnits = BrushMappingMode.RelativeToBoundingBox, Viewbox = new Rect(w.X, w.Y, w.Width, w.Height),
            };
            RenderOptions.SetBitmapScalingMode(brush, BitmapScalingMode.HighQuality);
            brush.Freeze();
            SetValue(ArtBrushPropertyKey, brush);
            SetValue(HasArtPropertyKey, true);
        }
        else
        {
            SetValue(ArtBrushPropertyKey, null);
            SetValue(HasArtPropertyKey, false);
        }
    }

    private bool ActualOrDesired(out double width)
    {
        width = !double.IsNaN(Width) && Width > 0 ? Width : ActualWidth > 0 ? ActualWidth : BookcaseLayout.BaseSpineWidth;
        return true;
    }

    private static readonly Dictionary<Color, SolidColorBrush> BrushCache = [];

    private static SolidColorBrush Solid(Color c)
    {
        if (BrushCache.TryGetValue(c, out var brush)) return brush;
        brush = new SolidColorBrush(c);
        brush.Freeze();
        if (BrushCache.Count < 4096) BrushCache[c] = brush;
        return brush;
    }

    // ===== Adelantar el tomo (ratón o foco). Solo transformaciones de render.

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        Lift(true);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _pressAt = null;
        if (!IsKeyboardFocusWithin) Lift(false);
    }

    protected override void OnIsKeyboardFocusWithinChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnIsKeyboardFocusWithinChanged(e);
        Lift(IsKeyboardFocusWithin || IsMouseOver);
    }

    private void Lift(bool up, bool animate = true)
    {
        if (up == _lifted && animate) return;
        _lifted = up;
        // El tomo adelantado se dibuja encima de sus vecinos (su sombra cae sobre ellos).
        if (VisualTreeHelper.GetParent(this) is UIElement container && VisualTreeHelper.GetParent(container) is Panel) Panel.SetZIndex(container, up ? 1 : 0);
        else Panel.SetZIndex(this, up ? 1 : 0);
        var duration = animate ? TimeSpan.FromMilliseconds(up ? 170 : 220) : TimeSpan.Zero;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        Animate(_lift, TranslateTransform.YProperty, up ? -9 : 0, duration, ease);
        Animate(_lift, TranslateTransform.XProperty, up ? -1.5 : 0, duration, ease);
        Animate(_scale, ScaleTransform.ScaleXProperty, up ? 1.06 : 1, duration, ease);
        Animate(_scale, ScaleTransform.ScaleYProperty, up ? 1.025 : 1, duration, ease);
        _shadow?.BeginAnimation(OpacityProperty, new DoubleAnimation(up ? 1 : 0, duration) { EasingFunction = ease });
    }

    private static void Animate(Animatable target, DependencyProperty property, double to, TimeSpan duration, IEasingFunction ease) =>
        target.BeginAnimation(property, duration == TimeSpan.Zero ? null : new DoubleAnimation(to, duration) { EasingFunction = ease },
            HandoffBehavior.SnapshotAndReplace);

    // ===== Ratón y teclado

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        _pressAt = e.GetPosition(this);
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_pressAt is null) return;
        _pressAt = null;
        e.Handled = true;
        RaiseEvent(new RoutedEventArgs(OpenRequestedEvent, this));
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_pressAt is not { } start || e.LeftButton != MouseButtonState.Pressed || !AllowDrag || SeriesId == 0) return;
        var p = e.GetPosition(this);
        if (Math.Abs(p.X - start.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(p.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _pressAt = null;
        DragDrop.DoDragDrop(this, new DataObject(DragFormat, SeriesId), DragDropEffects.Move);
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        e.Handled = true;
        Focus();
        RaiseEvent(new RoutedEventArgs(MenuRequestedEvent, this));
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        switch (key)
        {
            case Key.Enter or Key.Space:
                RaiseEvent(new RoutedEventArgs(OpenRequestedEvent, this));
                e.Handled = true;
                break;
            case Key.Apps:
            case Key.F10 when Keyboard.Modifiers.HasFlag(ModifierKeys.Shift):
                RaiseEvent(new RoutedEventArgs(MenuRequestedEvent, this));
                e.Handled = true;
                break;
            case Key.Left or Key.Right or Key.Up or Key.Down:
                var direction = key switch
                {
                    Key.Left => FocusNavigationDirection.Left, Key.Right => FocusNavigationDirection.Right,
                    Key.Up => FocusNavigationDirection.Up, _ => FocusNavigationDirection.Down,
                };
                if (MoveFocus(new TraversalRequest(direction)))
                {
                    (Keyboard.FocusedElement as FrameworkElement)?.BringIntoView();
                    e.Handled = true;
                }
                break;
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new BookSpineAutomationPeer(this);

    internal void Invoke() => RaiseEvent(new RoutedEventArgs(OpenRequestedEvent, this));

    private sealed class BookSpineAutomationPeer(BookSpine owner) : FrameworkElementAutomationPeer(owner), IInvokeProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Button;
        protected override string GetClassNameCore() => nameof(BookSpine);

        public override object? GetPattern(PatternInterface patternInterface) =>
            patternInterface == PatternInterface.Invoke ? this : base.GetPattern(patternInterface);

        public void Invoke() => ((BookSpine)Owner).Invoke();
    }
}
