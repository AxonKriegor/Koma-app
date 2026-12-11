using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Koma.UI.Services;

namespace Koma.UI.Controls;

/// <summary>
/// Selector de color: un cuadro de saturación (horizontal) y brillo (vertical) y debajo una barra con el tono. Ratón:
/// clic o arrastre en el cuadro o en la barra. Teclado: flechas (saturación y brillo; con Mayús, de 10 en 10) y Re Pág /
/// Av Pág (tono). <see cref="Color"/> se actualiza mientras se arrastra.
/// </summary>
public sealed class ColorPicker : FrameworkElement
{
    public static readonly DependencyProperty ColorProperty = DependencyProperty.Register(nameof(Color), typeof(Color), typeof(ColorPicker),
        new FrameworkPropertyMetadata(Colors.Red, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault | FrameworkPropertyMetadataOptions.AffectsRender, OnColorChanged));

    private const double HueHeight = 14;
    private const double Gap = 10;
    private const double Radius = 6;

    private static readonly Brush Rainbow = Freeze(new LinearGradientBrush(new GradientStopCollection(
        Enumerable.Range(0, 7).Select(i => new GradientStop(ColorMath.FromHsv(i * 60, 1, 1), i / 6.0))), new Point(0, 0), new Point(1, 0)));
    private static readonly Brush ToBlack = Freeze(new LinearGradientBrush(Color.FromArgb(0, 0, 0, 0), Colors.Black, new Point(0, 0), new Point(0, 1)));
    private static readonly Pen ThumbOuter = Freeze(new Pen(Brushes.White, 2.5));
    private static readonly Pen ThumbInner = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0x99, 0, 0, 0)), 1));

    private double _h, _s = 1, _v = 1;
    private bool _setting;
    private bool _draggingHue;

    static ColorPicker()
    {
        FocusableProperty.OverrideMetadata(typeof(ColorPicker), new FrameworkPropertyMetadata(true));
        CursorProperty.OverrideMetadata(typeof(ColorPicker), new FrameworkPropertyMetadata(Cursors.Cross));
    }

    public Color Color
    {
        get => (Color)GetValue(ColorProperty);
        set => SetValue(ColorProperty, value);
    }

    private static void OnColorChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var p = (ColorPicker)d;
        var color = (Color)e.NewValue;
        p.ToolTip = ColorMath.ToHex(color);
        if (p._setting) return;
        // Sin saturación o sin brillo el tono no se ve: se conserva el que había para que la barra no salte al rojo.
        var (h, s, v) = ColorMath.ToHsv(color);
        if (s > 0 && v > 0) p._h = h;
        (p._s, p._v) = (s, v);
    }

    private Rect Square => new(0, 0, Math.Max(0, ActualWidth), Math.Max(0, ActualHeight - HueHeight - Gap));
    private Rect HueBar => new(0, Math.Max(0, ActualHeight - HueHeight), Math.Max(0, ActualWidth), HueHeight);

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 260 : Math.Min(availableSize.Width, 260), double.IsInfinity(availableSize.Height) ? 172 : Math.Min(availableSize.Height, 172));

    protected override void OnRender(DrawingContext dc)
    {
        var sq = Square;
        var bar = HueBar;
        if (sq.Width <= 0 || sq.Height <= 0) return;

        // Cuadro: del blanco al tono puro (saturación) y, encima, de transparente a negro (brillo).
        var hue = new LinearGradientBrush(Colors.White, ColorMath.FromHsv(_h, 1, 1), new Point(0, 0), new Point(1, 0));
        hue.Freeze();
        dc.DrawRoundedRectangle(hue, null, sq, Radius, Radius);
        dc.DrawRoundedRectangle(ToBlack, null, sq, Radius, Radius);
        var at = new Point(sq.X + _s * sq.Width, sq.Y + (1 - _v) * sq.Height);
        dc.DrawEllipse(null, ThumbInner, at, 8.5, 8.5);
        dc.DrawEllipse(null, ThumbOuter, at, 7, 7);

        // Barra de tono con su marca.
        dc.DrawRoundedRectangle(Rainbow, null, bar, HueHeight / 2, HueHeight / 2);
        var x = bar.X + _h / 360 * bar.Width;
        var mark = new Rect(Math.Clamp(x - 4, bar.X, bar.Right - 8), bar.Y - 3, 8, bar.Height + 6);
        dc.DrawRoundedRectangle(null, ThumbInner, mark, 3, 3);
        dc.DrawRoundedRectangle(null, ThumbOuter, new Rect(mark.X + 1, mark.Y + 1, mark.Width - 2, mark.Height - 2), 2.5, 2.5);

        if (IsKeyboardFocused)
            dc.DrawRoundedRectangle(null, new Pen(TryFindResource("FgBrush") as Brush ?? Brushes.White, 1) { DashStyle = DashStyles.Dot },
                new Rect(-3, -3, ActualWidth + 6, ActualHeight + 6), 8, 8);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        var p = e.GetPosition(this);
        _draggingHue = p.Y > Square.Bottom + Gap / 2;
        CaptureMouse();
        Pick(p);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (IsMouseCaptured) Pick(e.GetPosition(this));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    private void Pick(Point p)
    {
        if (_draggingHue)
        {
            var bar = HueBar;
            if (bar.Width > 0) _h = Math.Clamp((p.X - bar.X) / bar.Width, 0, 1) * 359.9;
        }
        else
        {
            var sq = Square;
            if (sq.Width <= 0 || sq.Height <= 0) return;
            _s = Math.Clamp((p.X - sq.X) / sq.Width, 0, 1);
            _v = 1 - Math.Clamp((p.Y - sq.Y) / sq.Height, 0, 1);
        }
        Push();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 0.1 : 0.02;
        switch (e.Key)
        {
            case Key.Left: _s = Math.Max(0, _s - step); break;
            case Key.Right: _s = Math.Min(1, _s + step); break;
            case Key.Up: _v = Math.Min(1, _v + step); break;
            case Key.Down: _v = Math.Max(0, _v - step); break;
            case Key.PageUp: _h = (_h + 360 - step * 250) % 360; break;
            case Key.PageDown: _h = (_h + step * 250) % 360; break;
            default: return;
        }
        Push();
        e.Handled = true;
    }

    /// <summary>Pasa el tono, la saturación y el brillo de ahora a <see cref="Color"/>.</summary>
    private void Push()
    {
        _setting = true;
        try { Color = ColorMath.FromHsv(_h, _s, _v); }
        finally { _setting = false; }
        InvalidateVisual();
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

    /// <summary>Visible para los lectores de pantalla con su nombre (AutomationProperties.Name) y el color como texto de ayuda.</summary>
    protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(ColorPicker owner) : System.Windows.Automation.Peers.FrameworkElementAutomationPeer(owner)
    {
        protected override string GetClassNameCore() => nameof(ColorPicker);

        protected override System.Windows.Automation.Peers.AutomationControlType GetAutomationControlTypeCore() =>
            System.Windows.Automation.Peers.AutomationControlType.Custom;

        protected override string GetHelpTextCore() => ColorMath.ToHex(owner.Color);
    }

    private static T Freeze<T>(T value) where T : Freezable
    {
        value.Freeze();
        return value;
    }
}
