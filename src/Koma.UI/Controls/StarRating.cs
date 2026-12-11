using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Input;
using System.Windows.Media;

namespace Koma.UI.Controls;

/// <summary>
/// Valoración de 1 a 5 estrellas con medias. <see cref="Value"/> va de 0 (sin valorar) a 10 (cada punto, media
/// estrella), como se guarda. Clic en la mitad izquierda de una estrella: media; en la derecha: entera; clic sobre la
/// valoración actual: la quita. Teclado: flechas (media estrella), 1–5 (estrellas enteras), 0 o Supr (quitar).
/// </summary>
public sealed class StarRating : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(nameof(Value), typeof(int), typeof(StarRating),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault | FrameworkPropertyMetadataOptions.AffectsRender, OnValueChanged, Coerce));

    public static readonly DependencyProperty StarSizeProperty = DependencyProperty.Register(nameof(StarSize), typeof(double), typeof(StarRating),
        new FrameworkPropertyMetadata(20d, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(nameof(Fill), typeof(Brush), typeof(StarRating),
        new FrameworkPropertyMetadata(Brushes.Gold, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty EmptyProperty = DependencyProperty.Register(nameof(Empty), typeof(Brush), typeof(StarRating),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsReadOnlyProperty = DependencyProperty.Register(nameof(IsReadOnly), typeof(bool), typeof(StarRating),
        new FrameworkPropertyMetadata(false));

    private const double Gap = 3;
    private int? _hover;

    static StarRating()
    {
        FocusableProperty.OverrideMetadata(typeof(StarRating), new FrameworkPropertyMetadata(true));
        CursorProperty.OverrideMetadata(typeof(StarRating), new FrameworkPropertyMetadata(Cursors.Hand));
    }

    /// <summary>0 = sin valorar; 1–10 = medias estrellas.</summary>
    public int Value
    {
        get => (int)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public double StarSize
    {
        get => (double)GetValue(StarSizeProperty);
        set => SetValue(StarSizeProperty, value);
    }

    public Brush Fill
    {
        get => (Brush)GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    public Brush Empty
    {
        get => (Brush)GetValue(EmptyProperty);
        set => SetValue(EmptyProperty, value);
    }

    public bool IsReadOnly
    {
        get => (bool)GetValue(IsReadOnlyProperty);
        set => SetValue(IsReadOnlyProperty, value);
    }

    private static object Coerce(DependencyObject d, object value) => Math.Clamp((int)value, 0, 10);

    private static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var r = (StarRating)d;
        r.ToolTip = Describe((int)e.NewValue);
        (UIElementAutomationPeer.FromElement(r) as Peer)?.Changed((int)e.OldValue, (int)e.NewValue);
    }

    /// <summary>«3,5 de 5 estrellas» o «Sin valorar».</summary>
    public static string Describe(int value) => value <= 0 ? "Sin valorar"
        : $"{(value / 2.0).ToString("0.#", System.Globalization.CultureInfo.GetCultureInfo("es-ES"))} de 5 estrellas";

    protected override Size MeasureOverride(Size availableSize) => new(StarSize * 5 + Gap * 4, StarSize);

    protected override void OnRender(DrawingContext dc)
    {
        // Fondo transparente: toda la franja responde al ratón, también entre estrellas.
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        var shown = _hover ?? Value;
        var pen = new Pen(Empty, 1.3) { LineJoin = PenLineJoin.Round };
        for (var i = 0; i < 5; i++)
        {
            var x = i * (StarSize + Gap);
            var star = Star(x, StarSize);
            var units = shown - i * 2; // 2 = entera, 1 = media
            if (units >= 2) dc.DrawGeometry(Fill, null, star);
            else
            {
                dc.DrawGeometry(null, pen, star);
                if (units == 1)
                {
                    dc.PushClip(new RectangleGeometry(new Rect(x, 0, StarSize / 2, StarSize)));
                    dc.DrawGeometry(Fill, null, star);
                    dc.Pop();
                }
            }
        }
        if (IsKeyboardFocused) dc.DrawRoundedRectangle(null, new Pen(Fill, 1) { DashStyle = DashStyles.Dot }, new Rect(-3, -3, RenderSize.Width + 6, RenderSize.Height + 6), 4, 4);
    }

    private static readonly Dictionary<double, Geometry> Shapes = [];

    /// <summary>Estrella de cinco puntas en un cuadrado de lado <paramref name="size"/>.</summary>
    private static Geometry Star(double x, double size)
    {
        if (!Shapes.TryGetValue(size, out var shape))
        {
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                var c = new Point(size / 2, size * 0.54);
                double outer = size * 0.5, inner = size * 0.21;
                for (var k = 0; k < 10; k++)
                {
                    var angle = -Math.PI / 2 + k * Math.PI / 5;
                    var r = k % 2 == 0 ? outer : inner;
                    var p = new Point(c.X + r * Math.Cos(angle), c.Y + r * Math.Sin(angle));
                    if (k == 0) ctx.BeginFigure(p, true, true); else ctx.LineTo(p, true, true);
                }
            }
            g.Freeze();
            Shapes[size] = shape = g;
        }
        var moved = shape.Clone();
        moved.Transform = new TranslateTransform(x, 0);
        moved.Freeze();
        return moved;
    }

    private int ValueAt(Point p)
    {
        var step = StarSize + Gap;
        var i = Math.Clamp((int)(p.X / step), 0, 4);
        var within = p.X - i * step;
        return i * 2 + (within < StarSize / 2 ? 1 : 2);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (IsReadOnly) return;
        var v = ValueAt(e.GetPosition(this));
        if (_hover == v) return;
        _hover = v;
        ToolTip = Describe(v);
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = null;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (IsReadOnly) return;
        Focus();
        var v = ValueAt(e.GetPosition(this));
        Value = v == Value ? 0 : v;
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (IsReadOnly) return;
        int? v = e.Key switch
        {
            Key.Left or Key.Down => Math.Max(0, Value - 1),
            Key.Right or Key.Up => Math.Min(10, Value + 1),
            Key.Home or Key.D0 or Key.NumPad0 or Key.Delete or Key.Back => 0,
            Key.End => 10,
            >= Key.D1 and <= Key.D5 => (e.Key - Key.D0) * 2,
            >= Key.NumPad1 and <= Key.NumPad5 => (e.Key - Key.NumPad0) * 2,
            _ => null,
        };
        if (v is null) return;
        Value = v.Value;
        e.Handled = true;
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        InvalidateVisual();
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        InvalidateVisual();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    /// <summary>Accesibilidad: un valor de 0 a 10 que los lectores de pantalla leen y pueden cambiar.</summary>
    private sealed class Peer(StarRating owner) : FrameworkElementAutomationPeer(owner), IRangeValueProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Slider;
        protected override string GetClassNameCore() => nameof(StarRating);
        public override object? GetPattern(PatternInterface patternInterface) => patternInterface == PatternInterface.RangeValue ? this : base.GetPattern(patternInterface);
        protected override string GetItemStatusCore() => Describe(owner.Value);

        public double Value => owner.Value;
        public bool IsReadOnly => owner.IsReadOnly;
        public double Maximum => 10;
        public double Minimum => 0;
        public double LargeChange => 2;
        public double SmallChange => 1;
        public void SetValue(double value) => owner.Value = (int)Math.Round(value);

        public void Changed(int oldValue, int newValue) =>
            RaisePropertyChangedEvent(RangeValuePatternIdentifiers.ValueProperty, (double)oldValue, (double)newValue);
    }
}
