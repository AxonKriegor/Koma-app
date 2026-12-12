using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Koma.Reader.Engine;
using Koma.Reader.Input;
using Koma.Reader.Layout;
using Koma.Reader.Services;
using Koma.Reader.ViewModels;

namespace Koma.Reader.Views;

/// <summary>
/// El lector en pantalla: lo usan su ventana (<see cref="ReaderWindow"/>, un proceso por cómic) y el panel de Koma. La
/// vista pone lo que depende de la pantalla: teclado y mando (atajos configurables, por tecla o por el carácter escrito),
/// ratón según el modo elegido (Atrás / Adelante, botones o mitades), arrastrar, la rueda (desplaza y pasa página;
/// Ctrl + rueda: zoom), avanzar con Espacio (desplaza y luego pasa), mover la vista y el zigzag, lupa, las miniaturas al
/// llevar el ratón abajo, pantalla completa, abrir y extraer, y la columna continua con su autodesplazamiento. Todo lo
/// demás es del ViewModel. El teclado se escucha en la ventana que lo contiene mientras está cargado; la pantalla completa
/// y el cierre los resuelve quien lo contiene (<see cref="SetFullscreen"/>, <see cref="CloseRequested"/>).
/// </summary>
public partial class ReaderView : UserControl
{
    /// <summary>Lo que se desplaza con Espacio o B: el 80 % del alto de la vista.</summary>
    internal const double ScreenStep = 0.8;
    /// <summary>Lo que mueven ↑ ↓ (y ← → si se asignan): un paso de barra de desplazamiento.</summary>
    internal const double LineStep = 20;
    /// <summary>Velocidad del stick del mando a fondo en el modo continuo (px por segundo).</summary>
    private const double PadScrollSpeed = 1800;

    private readonly ReaderViewModel _vm;
    private XInputGamepad? _pad;
    private Window? _window;
    private Dictionary<(ModifierKeys, Key), string> _keyActions = [];
    /// <summary>Atajos de un signo («+», «]»…): se reconocen por el carácter escrito.</summary>
    private Dictionary<string, string> _charActions = [];
    private ScrollViewer? _strip;

    public ReaderView(ReaderViewModel vm)
    {
        _vm = vm;
        InitializeComponent();
        DataContext = vm;
        BuildKeyActions();

        vm.ScrollRequested += OnScrollRequested;
        vm.StripScrollRequested += offset => _strip?.ScrollToVerticalOffset(offset);
        vm.CloseRequested += RequestClose;
        vm.FullscreenRequested += ToggleFullscreen;
        vm.ShortcutsChanged += BuildKeyActions;
        vm.PropertyChanged += OnVmChanged;

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        PreviewMouseUp += OnMouseButtonUp;
        Drop += OnDrop;
        PreviewMouseMove += OnMouseMove;
        MorePopup.CustomPopupPlacementCallback = PlaceMore;
        // Si la barra se esconde (pantalla completa, H), su menú «Más» se va con ella.
        Toolbar.IsVisibleChanged += (_, _) => { if (!Toolbar.IsVisible) MorePopup.IsOpen = false; };
        Stage.SizeChanged += (_, _) => UpdateViewport();
        PageHost.SizeChanged += (_, _) => UpdateViewport();
        // Si cambia el área visible (la ventana o el panel cambian de tamaño), se vuelve a ajustar la página: al recibir el
        // SizeChanged, el ScrollViewer todavía puede tener el área de antes.
        PageHost.ScrollChanged += (_, e) =>
        {
            if (e.ViewportHeightChange != 0 || e.ViewportWidthChange != 0) UpdateViewport();
            else FitCanvas();
        };
        PageHost.PreviewMouseLeftButtonDown += OnStageDown;
        PageHost.PreviewMouseMove += OnStageMove;
        PageHost.PreviewMouseLeftButtonUp += OnStageUp;
        PageHost.PreviewMouseWheel += OnPageWheel;
        StripItems.PreviewMouseLeftButtonDown += OnStageDown;
        StripItems.PreviewMouseMove += OnStageMove;
        StripItems.PreviewMouseLeftButtonUp += OnStageUp;
        StripItems.PreviewMouseWheel += OnStripWheel;
        Stage.PreviewMouseRightButtonDown += OnRightDown;
        Stage.PreviewMouseRightButtonUp += OnRightUp;
        Stage.MouseLeave += (_, _) => { if (!_loupeHeld) LoupeLayer.Visibility = Visibility.Collapsed; };
    }

    public ReaderViewModel ViewModel => _vm;

    /// <summary>Sube la prioridad del proceso mientras la ventana tiene el foco (en su proceso propio; las pruebas y el panel de Koma, no).</summary>
    public bool ManagesPriority { get; set; } = true;

    /// <summary>Quien lo contiene pone o quita la pantalla completa (true = ponerla).</summary>
    public Action<bool>? SetFullscreen { get; set; }

    /// <summary>Cerrar el lector (Esc sin nada abierto, «Cerrar»): lo resuelve quien lo contiene.</summary>
    public event Action? CloseRequested;

    private void RequestClose() => CloseRequested?.Invoke();

    private bool _priorityAttached;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_strip is null)
        {
            StripItems.ApplyTemplate();
            _strip = StripItems.Template.FindName("StripScroll", StripItems) as ScrollViewer;
            if (_strip is not null) _strip.ScrollChanged += OnStripScrolled;
        }
        _vm.DpiScale = VisualTreeHelper.GetDpi(this).DpiScaleY;
        UpdateViewport();
        // El teclado y el mando, en la ventana que lo contiene (la suya o la de Koma) mientras está a la vista.
        DetachWindow();
        _window = Window.GetWindow(this);
        if (_window is not null)
        {
            _window.PreviewKeyDown += OnKey;
            _window.PreviewKeyUp += OnKeyUp;
            _window.PreviewTextInput += OnText;
            _window.Activated += OnWindowActivated;
            _window.Deactivated += OnWindowDeactivated;
            if (ManagesPriority && !_priorityAttached)
            {
                FocusPriority.Attach(_window);
                _priorityAttached = true;
            }
        }
        _pad ??= new XInputGamepad(() => _vm.IsContinuous, OnPad);
        if (_window is null || _window.IsActive) _pad.Start();
        Keyboard.Focus(this);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        DetachWindow();
        _pad?.Stop();
        StopRendering();
    }

    private void OnWindowActivated(object? sender, EventArgs e) => _pad?.Start();

    private void OnWindowDeactivated(object? sender, EventArgs e) => _pad?.Stop();

    private void DetachWindow()
    {
        if (_window is null) return;
        _window.PreviewKeyDown -= OnKey;
        _window.PreviewKeyUp -= OnKeyUp;
        _window.PreviewTextInput -= OnText;
        _window.Activated -= OnWindowActivated;
        _window.Deactivated -= OnWindowDeactivated;
        _window = null;
    }

    /// <summary>Al cerrarse: deja de escuchar el mando y el autodesplazamiento. El ViewModel lo libera quien lo creó.</summary>
    public void Shutdown()
    {
        MorePopup.IsOpen = false;
        DetachWindow();
        StopRendering();
        _pad?.Dispose();
        _pad = null;
    }

    private void UpdateViewport()
    {
        // El área sin las barras de desplazamiento: así la vista ajustada no las hace aparecer.
        var w = PageHost.ViewportWidth > 0 ? PageHost.ViewportWidth : Stage.ActualWidth;
        var h = PageHost.ViewportHeight > 0 ? PageHost.ViewportHeight : Stage.ActualHeight;
        if (_vm.IsContinuous || w <= 0)
        {
            w = Stage.ActualWidth;
            h = Stage.ActualHeight;
        }
        _vm.SetViewport(w, h);
        FitCanvas();
    }

    /// <summary>El lienzo ocupa al menos el área visible: la vista más pequeña queda centrada.</summary>
    private void FitCanvas()
    {
        PageCanvas.MinWidth = PageHost.ViewportWidth;
        PageCanvas.MinHeight = PageHost.ViewportHeight;
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ReaderViewModel.LoupeOn):
                if (_vm.LoupeOn) ShowLoupe(); else if (!_loupeHeld) HideLoupe();
                break;
            case nameof(ReaderViewModel.IsContinuous):
                Dispatcher.BeginInvoke(UpdateViewport, DispatcherPriority.Loaded);
                EnsureRendering();
                break;
            case nameof(ReaderViewModel.AutoScrollRunning):
                EnsureRendering();
                break;
            case nameof(ReaderViewModel.ShowGoTo) when _vm.ShowGoTo:
                Dispatcher.BeginInvoke(() =>
                {
                    GoToBox.Focus();
                    GoToBox.SelectAll();
                }, DispatcherPriority.Input);
                break;
            case nameof(ReaderViewModel.ShowGoTo):
                Keyboard.Focus(this);
                break;
        }
    }

    // ------------------------------------------------------------ desplazamiento

    private void OnScrollRequested(ScrollTarget target)
    {
        // Tras el diseño de la vista nueva (si no, el desplazamiento aún es el de la anterior).
        Dispatcher.BeginInvoke(() =>
        {
            PageHost.UpdateLayout();
            if (target == ScrollTarget.End) PageHost.ScrollToVerticalOffset(PageHost.ScrollableHeight);
            else PageHost.ScrollToVerticalOffset(0);
            // En manga se empieza a leer por la derecha.
            PageHost.ScrollToHorizontalOffset(_vm.IsManga ? PageHost.ScrollableWidth : 0);
        }, DispatcherPriority.Loaded);
    }

    private void OnStripScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (_strip is null) return;
        _vm.OnStripScrolled(_strip.VerticalOffset, _strip.ViewportHeight);
        if (_loupeVisible) UpdateLoupe();
    }

    private bool CanScrollDown(ScrollViewer s) => s.VerticalOffset + s.ViewportHeight < s.ExtentHeight - 4;

    private ScrollViewer? Host => _vm.IsContinuous ? _strip : PageHost;

    /// <summary>Espacio: desplaza la vista y, al llegar abajo, pasa página (Viewer::scrollForward).</summary>
    private void Forward()
    {
        if (Host is not { } host) return;
        if (CanScrollDown(host)) host.ScrollToVerticalOffset(host.VerticalOffset + host.ViewportHeight * ScreenStep);
        else _vm.NextCommand.Execute(null);
    }

    /// <summary>B: desplaza hacia arriba y, arriba del todo, va al final de la vista anterior.</summary>
    private void Back()
    {
        if (Host is not { } host) return;
        if (host.VerticalOffset > 4) host.ScrollToVerticalOffset(host.VerticalOffset - host.ViewportHeight * ScreenStep);
        else if (!_vm.IsContinuous) _vm.PrevToEnd();
        else _vm.PrevCommand.Execute(null);
    }

    /// <summary>↑ ↓ ← →: mueven la vista un paso, sin pasar página (Viewer::moveView).</summary>
    private void Move(double dx, double dy)
    {
        if (Host is not { } host) return;
        if (dx != 0) host.ScrollToHorizontalOffset(host.HorizontalOffset + dx);
        if (dy != 0) host.ScrollToVerticalOffset(host.VerticalOffset + dy);
        if (_vm.AutoScrollRunning) _vm.Scroller.Resync();
    }

    private enum Dir { Up, Down, Left, Right }

    private static bool AtEdge(ScrollViewer s, Dir d) => d switch
    {
        Dir.Up => s.VerticalOffset <= 0.5,
        Dir.Down => s.VerticalOffset >= s.ScrollableHeight - 0.5,
        Dir.Left => s.HorizontalOffset <= 0.5,
        _ => s.HorizontalOffset >= s.ScrollableWidth - 0.5,
    };

    /// <summary>
    /// Avanzar o retroceder en zigzag (Viewer::scrollZigzag): primero en <paramref name="d1"/> hasta el borde; luego un
    /// paso en <paramref name="d2"/> volviendo al otro lado; en la esquina, la página siguiente o la anterior. En manga,
    /// el horizontal va de derecha a izquierda.
    /// </summary>
    private void Zigzag(bool forward, bool horizontalFirst)
    {
        if (Host is not { } s) return;
        var across = forward ^ _vm.IsManga ? Dir.Right : Dir.Left;
        var vertical = forward ? Dir.Down : Dir.Up;
        var (d1, d2) = horizontalFirst ? (across, vertical) : (vertical, across);
        double hStep = s.ViewportWidth * ScreenStep, vStep = s.ViewportHeight * ScreenStep;
        if (!AtEdge(s, d1))
        {
            Step(d1);
            return;
        }
        if (!AtEdge(s, d2))
        {
            // Vuelta al principio de d1 y un paso en d2.
            switch (d1)
            {
                case Dir.Up: s.ScrollToVerticalOffset(s.ScrollableHeight); break;
                case Dir.Down: s.ScrollToVerticalOffset(0); break;
                case Dir.Left: s.ScrollToHorizontalOffset(s.ScrollableWidth); break;
                default: s.ScrollToHorizontalOffset(0); break;
            }
            Step(d2);
            return;
        }
        var before = _vm.CurrentPage;
        if (forward) _vm.NextCommand.Execute(null);
        else _vm.PrevCommand.Execute(null);
        if (before != _vm.CurrentPage)
            Dispatcher.BeginInvoke(() => s.ScrollToHorizontalOffset(d1 == Dir.Left || d2 == Dir.Left ? s.ScrollableWidth : 0), DispatcherPriority.Loaded);

        void Step(Dir d)
        {
            switch (d)
            {
                case Dir.Up: s.ScrollToVerticalOffset(s.VerticalOffset - vStep); break;
                case Dir.Down: s.ScrollToVerticalOffset(s.VerticalOffset + vStep); break;
                case Dir.Left: s.ScrollToHorizontalOffset(s.HorizontalOffset - hStep); break;
                default: s.ScrollToHorizontalOffset(s.HorizontalOffset + hStep); break;
            }
        }
    }

    // ------------------------------------------------------------ ratón

    private Point? _down;
    private Point _downOffset;
    private bool _dragged;

    private ScrollViewer? HostOf(object sender) => ReferenceEquals(sender, StripItems) ? _strip : PageHost;

    private void OnStageDown(object sender, MouseButtonEventArgs e)
    {
        if (HostOf(sender) is not { } host || IsOnScrollBar(e.OriginalSource as DependencyObject)) return;
        // Doble clic: pantalla completa, solo con el ratón «normal» (en los otros modos, cada clic pasa página).
        if (e.ClickCount == 2 && _vm.MouseMode == Settings.ReaderMouseMode.Normal)
        {
            ToggleFullscreen();
            _down = null;
            e.Handled = true;
            return;
        }
        _down = e.GetPosition(this);
        _downOffset = new Point(host.HorizontalOffset, host.VerticalOffset);
        _dragged = false;
    }

    private void OnStageMove(object sender, MouseEventArgs e)
    {
        if (_down is not { } start || e.LeftButton != MouseButtonState.Pressed || HostOf(sender) is not { } host) return;
        var p = e.GetPosition(this);
        var (dx, dy) = (p.X - start.X, p.Y - start.Y);
        if (!_dragged && Math.Abs(dx) + Math.Abs(dy) <= 6) return;
        if (!_dragged)
        {
            _dragged = true;
            ((UIElement)sender).CaptureMouse();
            Cursor = Cursors.SizeAll;
        }
        host.ScrollToHorizontalOffset(_downOffset.X - dx);
        host.ScrollToVerticalOffset(_downOffset.Y - dy);
        if (_vm.AutoScrollRunning) _vm.Scroller.Resync();
    }

    private void OnStageUp(object sender, MouseButtonEventArgs e)
    {
        var wasDown = _down is not null;
        _down = null;
        if (_dragged)
        {
            _dragged = false;
            ((UIElement)sender).ReleaseMouseCapture();
            Cursor = null;
            e.Handled = true;
            return;
        }
        if (!wasDown || _vm.LoupeOn || _vm.IsContinuous) return;
        switch (_vm.MouseMode)
        {
            case Settings.ReaderMouseMode.LeftRight:
                _vm.TurnLeftCommand.Execute(null);
                break;
            case Settings.ReaderMouseMode.HotAreas:
                // Clic en la mitad izquierda o derecha: pasar página (según el sentido de lectura).
                var x = e.GetPosition(Stage).X;
                if (x < Stage.ActualWidth / 2) _vm.TurnLeftCommand.Execute(null);
                else _vm.TurnRightCommand.Execute(null);
                break;
        }
    }

    /// <summary>Los botones Atrás y Adelante del ratón pasan página en todos los modos.</summary>
    private void OnMouseButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.XButton1) _vm.TurnLeftCommand.Execute(null);
        else if (e.ChangedButton == MouseButton.XButton2) _vm.TurnRightCommand.Execute(null);
        else return;
        e.Handled = true;
    }

    private static bool IsOnScrollBar(DependencyObject? d)
    {
        for (; d is not null; d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is System.Windows.Controls.Primitives.ScrollBar) return true;
        return false;
    }

    /// <summary>Ya se llegó al borde con la rueda: el paso siguiente pasa página.</summary>
    private bool _wheelStop;

    /// <summary>
    /// La rueda desplaza y, en el borde, pasa página: si la página no cabe,
    /// hace falta un paso más al llegar abajo (o arriba), salvo con «un solo paso»; si cabe entera, pasa al momento.
    /// </summary>
    private void OnPageWheel(object sender, MouseWheelEventArgs e)
    {
        if (LoupeWheel(e) || ZoomWheel(e)) return;
        if (!_vm.TurnPageOnScroll) return;
        var fits = PageHost.ScrollableHeight <= 0.5;
        var atBottom = e.Delta < 0 && !CanScrollDown(PageHost);
        var atTop = e.Delta > 0 && PageHost.VerticalOffset <= 0.5;
        if (!atBottom && !atTop)
        {
            _wheelStop = false;
            return;
        }
        e.Handled = true;
        if (!(fits || _vm.SingleScrollStep || _wheelStop))
        {
            _wheelStop = true;
            return;
        }
        _wheelStop = false;
        if (atBottom) _vm.NextCommand.Execute(null);
        else _vm.PrevToEnd();
    }

    private void OnStripWheel(object sender, MouseWheelEventArgs e)
    {
        if (LoupeWheel(e) || ZoomWheel(e)) return;
        if (_vm.AutoScrollRunning) _vm.StopAutoScroll();
    }

    private bool ZoomWheel(MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return false;
        _vm.WheelZoom(e.Delta > 0);
        e.Handled = true;
        return true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files) _ = _vm.OpenAsync(files[0]);
    }

    /// <summary>Las miniaturas se abrieron por llevar el ratón abajo (y se cierran al sacarlo).</summary>
    private bool _flowByHover;

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (_loupeVisible) UpdateLoupe();
        FlowHover(e);
        // En pantalla completa las barras aparecen al acercarse al borde de arriba (y se quedan mientras «Más» está abierto).
        if (IsFullscreen && !_vm.ShowHelp && !MorePopup.IsOpen)
        {
            var y = e.GetPosition(this).Y;
            var show = y < (Toolbar.IsVisible ? Toolbar.ActualHeight + 8 : 8);
            if (show != _vm.ShowBars) _vm.ShowBars = show;
        }
    }

    /// <summary>
    /// El ratón en los últimos 15 px del área de lectura, en la parte
    /// central, abre las miniaturas; al sacarlo por arriba, se cierran (salvo que se abrieran con su tecla). No con la lupa.
    /// </summary>
    private void FlowHover(MouseEventArgs e)
    {
        if (!_vm.FlowOnHover || _vm.PageCount == 0 || _loupeVisible || e.LeftButton == MouseButtonState.Pressed) return;
        if (_vm.ShowFlow)
        {
            if (_flowByHover && e.GetPosition(FlowBar).Y < 0)
            {
                _flowByHover = false;
                _vm.ShowFlow = false;
            }
            return;
        }
        _flowByHover = false;
        var p = e.GetPosition(Stage);
        var band = Stage.ActualWidth * 0.2;
        if (p.Y > Stage.ActualHeight - 15 && p.Y <= Stage.ActualHeight && p.X > band && p.X < Stage.ActualWidth - band)
        {
            _flowByHover = true;
            _vm.ToggleFlowCommand.Execute(null);
        }
    }

    // ------------------------------------------------------------ lupa

    private bool _loupeHeld;
    private bool _loupeVisible;

    /// <summary>Botón derecho mantenido: lupa (propio de Koma); con el modo «botones», pasa a la derecha.</summary>
    private void OnRightDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_vm.MouseMode == Settings.ReaderMouseMode.LeftRight) return;
        _loupeHeld = true;
        ShowLoupe();
    }

    private void OnRightUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_vm.MouseMode == Settings.ReaderMouseMode.LeftRight)
        {
            if (!_vm.IsContinuous) _vm.TurnRightCommand.Execute(null);
            return;
        }
        _loupeHeld = false;
        if (!_vm.LoupeOn) HideLoupe();
    }

    private void ShowLoupe()
    {
        _loupeVisible = true;
        LoupeLayer.Visibility = Visibility.Visible;
        UpdateLoupe();
    }

    private void HideLoupe()
    {
        _loupeVisible = false;
        LoupeLayer.Visibility = Visibility.Collapsed;
    }

    /// <summary>La lupa sigue al ratón y muestra ampliado lo que hay debajo (con el giro y los ajustes de imagen).</summary>
    private void UpdateLoupe()
    {
        FrameworkElement? target = _vm.IsContinuous ? _strip?.Content as FrameworkElement ?? StripItems : SpreadItems;
        if (target is null || target.ActualWidth <= 0) return;
        var inStage = Mouse.GetPosition(Stage);
        var p = Mouse.GetPosition(target);
        var inside = p.X >= 0 && p.Y >= 0 && p.X <= target.ActualWidth && p.Y <= target.ActualHeight
                     && inStage.X >= 0 && inStage.Y >= 0 && inStage.X <= Stage.ActualWidth && inStage.Y <= Stage.ActualHeight;
        if (!inside)
        {
            Loupe.Visibility = Visibility.Hidden;
            return;
        }
        Loupe.Visibility = Visibility.Visible;
        var (w, h) = (_vm.LoupeShapeWidth, _vm.LoupeShapeHeight);
        Canvas.SetLeft(Loupe, inStage.X - w / 2);
        Canvas.SetTop(Loupe, inStage.Y - h / 2);
        if (!ReferenceEquals(LoupeBrush.Visual, target)) LoupeBrush.Visual = target;
        var (vw, vh) = (w / _vm.LoupeZoom, h / _vm.LoupeZoom);
        LoupeBrush.Viewbox = new Rect(p.X - vw / 2, p.Y - vh / 2, vw, vh);
        LoupeBrush.RelativeTransform = _vm.IsContinuous || _vm.Rotation == 0 ? Transform.Identity : new RotateTransform(_vm.Rotation, 0.5, 0.5);
    }

    /// <summary>
    /// Con la lupa a la vista, la rueda la cambia: sola, el tamaño;
    /// con Ctrl, el alto; con Alt, el ancho; con Mayús, el aumento. Hacia arriba agranda.
    /// </summary>
    private bool LoupeWheel(MouseWheelEventArgs e)
    {
        if (!_loupeVisible) return false;
        var up = e.Delta > 0;
        switch (Modifiers)
        {
            case ModifierKeys.None:
                if (up) _vm.LoupeBiggerCommand.Execute(null); else _vm.LoupeSmallerCommand.Execute(null);
                break;
            case ModifierKeys.Control: _vm.LoupeTaller(up); break;
            case ModifierKeys.Alt: _vm.LoupeWider(up); break;
            case ModifierKeys.Shift:
                if (up) _vm.LoupeZoomInCommand.Execute(null); else _vm.LoupeZoomOutCommand.Execute(null);
                break;
        }
        UpdateLoupe();
        e.Handled = true;
        return true;
    }

    // ------------------------------------------------------------ teclado

    /// <summary>Tecla → acción, comparando por la tecla (no por su nombre: WPF tiene varios nombres para algunas).</summary>
    private void BuildKeyActions()
    {
        var map = new Dictionary<(ModifierKeys, Key), string>();
        var chars = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var action in ReaderActions.All)
            foreach (var gesture in _vm.Shortcuts.KeysOf(action.Id))
            {
                if (KeyGestureText.IsCharacter(gesture)) chars.TryAdd(gesture, action.Id);
                else if (Parse(gesture) is { } k) map.TryAdd(k, action.Id);
            }
        _keyActions = map;
        _charActions = chars;
    }

    internal static (ModifierKeys, Key)? Parse(string gesture)
    {
        if (KeyGestureText.IsCharacter(gesture)) return null;
        var parts = gesture.Split('+');
        if (!Enum.TryParse<Key>(parts[^1], out var key)) return null;
        var mods = ModifierKeys.None;
        foreach (var m in parts[..^1])
            mods |= m switch { "Ctrl" => ModifierKeys.Control, "Alt" => ModifierKeys.Alt, "Shift" => ModifierKeys.Shift, _ => ModifierKeys.None };
        return (mods, key);
    }

    private static ModifierKeys Modifiers => Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift);

    /// <summary>Nombre estable de una tecla (WPF da varios nombres a algunas: PageDown y Next, Oem4 y OemOpenBrackets…).</summary>
    internal static string KeyName(Key key) => key switch
    {
        Key.PageDown => "PageDown",
        Key.PageUp => "PageUp",
        Key.Return => "Enter",
        Key.CapsLock => "CapsLock",
        Key.OemQuestion => "OemQuestion",
        Key.Oem1 => "Oem1",
        Key.Oem3 => "Oem3",
        Key.Oem4 => "Oem4",
        Key.Oem5 => "Oem5",
        Key.Oem6 => "Oem6",
        Key.Oem7 => "Oem7",
        Key.Oem8 => "Oem8",
        Key.Oem102 => "Oem102",
        _ => key.ToString(),
    };

    private static string GestureOf(Key key, ModifierKeys mods) => KeyGestureText.Combine(
        mods.HasFlag(ModifierKeys.Control), mods.HasFlag(ModifierKeys.Alt), mods.HasFlag(ModifierKeys.Shift), KeyName(key));

    internal string? ActionFor(Key key, ModifierKeys mods) =>
        _keyActions.GetValueOrDefault((mods, key))
        // «+» y otros signos necesitan Mayús en algunos teclados: se prueba también sin ella.
        ?? (mods.HasFlag(ModifierKeys.Shift) ? _keyActions.GetValueOrDefault((mods & ~ModifierKeys.Shift, key)) : null);

    internal string? ActionForText(string text) => _charActions.GetValueOrDefault(text);

    private Key? _loupeKey;
    /// <summary>La última tecla ya hizo su acción: el carácter que escriba no hace otra.</summary>
    private bool _keyConsumed;
    /// <summary>La ayuda espera una tecla de signo: se toma el carácter que escriba («]», «*»…).</summary>
    private bool _captureByText;

    /// <summary>Teclas que escriben un signo (cambian según el teclado): su atajo se guarda por el carácter.</summary>
    private static bool WritesSign(Key key) =>
        key is >= Key.Oem1 and <= Key.OemBackslash or Key.OemClear or Key.Add or Key.Subtract or Key.Multiply or Key.Divide or Key.Decimal;

    private void OnKey(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        _keyConsumed = false;
        // La ayuda espera una tecla nueva para una acción: se la queda (sin hacer su acción).
        if (_vm.Capturing is not null)
        {
            if (KeyGestureText.IsModifierKey(key.ToString())) return;
            // Un signo sin Ctrl ni Alt: se espera al carácter que escriba (el atajo vale con cualquier teclado).
            if (WritesSign(key) && (Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == 0)
            {
                _captureByText = true;
                return;
            }
            // Con Ctrl o Alt (también AltGr), vale la tecla con sus modificadores.
            _vm.CaptureKey(GestureOf(key, Modifiers));
            _keyConsumed = true;
            e.Handled = true;
            return;
        }
        if (e.OriginalSource is TextBox)
        {
            if (key == Key.Escape)
            {
                _vm.CloseOverlays();
                Keyboard.Focus(this);
                e.Handled = true;
            }
            return;
        }
        if (e.OriginalSource is ComboBox or ComboBoxItem) return;
        // El carrusel de miniaturas con el foco se maneja con las flechas.
        if (Flow.IsKeyboardFocusWithin && key is Key.Left or Key.Right or Key.Home or Key.End or Key.Enter or Key.PageUp or Key.PageDown) return;
        if (ActionFor(key, Modifiers) is not { } action) return;
        e.Handled = true;
        _keyConsumed = true;
        if (e.IsRepeat && ReaderActions.Find(action) is { Repeats: false }) return;
        if (action == ReaderActions.Loupe && !e.IsRepeat) _loupeKey = key;
        Execute(action);
    }

    private void OnKeyUp(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (_loupeKey == key) _loupeKey = null;
        // El carácter de la tecla llega antes de soltarla: a partir de aquí, el siguiente es de otra pulsación.
        _keyConsumed = false;
    }

    /// <summary>Atajos de un signo: por el carácter escrito, como QKeySequence («*» es Mayús + «+» en un teclado español).</summary>
    private void OnText(object sender, TextCompositionEventArgs e)
    {
        var text = e.Text;
        if (_vm.Capturing is not null)
        {
            if (_captureByText && KeyGestureText.IsCharacter(text))
            {
                _captureByText = false;
                _vm.CaptureKey(text);
                e.Handled = true;
            }
            return;
        }
        if (_keyConsumed)
        {
            _keyConsumed = false;
            return;
        }
        if (e.OriginalSource is TextBox or ComboBox or ComboBoxItem) return;
        if (!KeyGestureText.IsCharacter(text) || ActionForText(text) is not { } action) return;
        e.Handled = true;
        Execute(action);
    }

    /// <summary>Hace una acción del lector (teclado o mando).</summary>
    internal void Execute(string action)
    {
        switch (action)
        {
            case ReaderActions.TurnRight: _vm.TurnRightCommand.Execute(null); break;
            case ReaderActions.TurnLeft: _vm.TurnLeftCommand.Execute(null); break;
            case ReaderActions.Forward: Forward(); break;
            case ReaderActions.Back: Back(); break;
            case ReaderActions.MoveDown: Move(0, LineStep); break;
            case ReaderActions.MoveUp: Move(0, -LineStep); break;
            case ReaderActions.MoveLeft: Move(-LineStep, 0); break;
            case ReaderActions.MoveRight: Move(LineStep, 0); break;
            case ReaderActions.ForwardHorizontal: Zigzag(forward: true, horizontalFirst: true); break;
            case ReaderActions.BackHorizontal: Zigzag(forward: false, horizontalFirst: true); break;
            case ReaderActions.ForwardVertical: Zigzag(forward: true, horizontalFirst: false); break;
            case ReaderActions.BackVertical: Zigzag(forward: false, horizontalFirst: false); break;
            case ReaderActions.Next: _vm.NextCommand.Execute(null); break;
            case ReaderActions.Prev: _vm.PrevCommand.Execute(null); break;
            case ReaderActions.First: _vm.FirstCommand.Execute(null); break;
            case ReaderActions.Last: _vm.LastCommand.Execute(null); break;
            case ReaderActions.GoTo: _vm.OpenGoToCommand.Execute(null); break;
            case ReaderActions.Bookmark: _vm.ToggleBookmarkCommand.Execute(null); break;
            case ReaderActions.Bookmarks: _vm.ToggleBookmarksCommand.Execute(null); break;
            case ReaderActions.OffsetLeft: _vm.OffsetLeftCommand.Execute(null); break;
            case ReaderActions.OffsetRight: _vm.OffsetRightCommand.Execute(null); break;
            case ReaderActions.NextFile: _vm.NextFileCommand.Execute(null); break;
            case ReaderActions.PrevFile: _vm.PrevFileCommand.Execute(null); break;
            case ReaderActions.Open: OpenFile(); break;
            case ReaderActions.OpenFolder: OpenFolder(); break;
            case ReaderActions.Extract: Extract(); break;
            case ReaderActions.FitWidth: _vm.SetFit(FitMode.Width); break;
            case ReaderActions.FitHeight: _vm.SetFit(FitMode.Height); break;
            case ReaderActions.FitPage: _vm.SetFit(FitMode.Page); break;
            case ReaderActions.FitOriginal: _vm.SetFit(FitMode.Original); break;
            case ReaderActions.ToggleFit: _vm.ToggleFitCommand.Execute(null); break;
            case ReaderActions.ZoomIn: _vm.ZoomInCommand.Execute(null); break;
            case ReaderActions.ZoomOut: _vm.ZoomOutCommand.Execute(null); break;
            case ReaderActions.ZoomReset: _vm.ZoomResetCommand.Execute(null); break;
            case ReaderActions.Double: _vm.ToggleDoubleCommand.Execute(null); break;
            case ReaderActions.Manga: _vm.ToggleMangaCommand.Execute(null); break;
            case ReaderActions.Rotate: _vm.RotateCommand.Execute(null); break;
            case ReaderActions.RotateLeft: _vm.RotateLeftCommand.Execute(null); break;
            case ReaderActions.Continuous: _vm.ToggleContinuousCommand.Execute(null); break;
            case ReaderActions.CycleMode: _vm.CycleModeCommand.Execute(null); break;
            case ReaderActions.Fullscreen: ToggleFullscreen(); break;
            case ReaderActions.Bars: _vm.ToggleBarsCommand.Execute(null); break;
            case ReaderActions.Info: _vm.TogglePageInfoCommand.Execute(null); break;
            case ReaderActions.Loupe: _vm.ToggleLoupeCommand.Execute(null); break;
            case ReaderActions.LoupeBigger: _vm.LoupeBiggerCommand.Execute(null); UpdateLoupeIfVisible(); break;
            case ReaderActions.LoupeSmaller: _vm.LoupeSmallerCommand.Execute(null); UpdateLoupeIfVisible(); break;
            case ReaderActions.LoupeZoomIn: _vm.LoupeZoomInCommand.Execute(null); UpdateLoupeIfVisible(); break;
            case ReaderActions.LoupeZoomOut: _vm.LoupeZoomOutCommand.Execute(null); UpdateLoupeIfVisible(); break;
            case ReaderActions.LoupeReset: _vm.LoupeResetCommand.Execute(null); UpdateLoupeIfVisible(); break;
            case ReaderActions.ImageSettings: _vm.ToggleImagePanelCommand.Execute(null); break;
            case ReaderActions.Crop: _vm.ToggleCropCommand.Execute(null); break;
            case ReaderActions.Flow:
                _flowByHover = false;
                _vm.ToggleFlowCommand.Execute(null);
                break;
            case ReaderActions.AutoScroll: _vm.ToggleAutoScrollCommand.Execute(null); break;
            case ReaderActions.Faster: _vm.FasterCommand.Execute(null); break;
            case ReaderActions.Slower: _vm.SlowerCommand.Execute(null); break;
            case ReaderActions.Help: _vm.ToggleHelpCommand.Execute(null); break;
            case ReaderActions.Close:
                // Primero lo que haya encima (el menú «Más», paneles, lupa, miniaturas, pantalla completa); luego, si así se
                // quiere, cerrar.
                if (MorePopup.IsOpen)
                {
                    MorePopup.IsOpen = false;
                    break;
                }
                if (_vm.CloseOverlays()) break;
                if (_loupeVisible)
                {
                    _vm.LoupeOn = false;
                    HideLoupe();
                    break;
                }
                if (_vm.ShowFlow)
                {
                    _vm.ShowFlow = false;
                    break;
                }
                if (IsFullscreen) ToggleFullscreen();
                else if (_vm.EscapeQuits) RequestClose();
                break;
        }
    }

    private void UpdateLoupeIfVisible()
    {
        if (_loupeVisible) UpdateLoupe();
    }

    // ------------------------------------------------------------ abrir y extraer

    /// <summary>O: abrir un cómic (archivo).</summary>
    private void OpenFile()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Abrir un cómic",
            Filter = "Cómics|*.cbz;*.zip;*.cbr;*.rar;*.cb7;*.7z;*.cbt;*.tar;*.pdf;*.epub|Todos los archivos|*.*",
            InitialDirectory = InitialFolder(),
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) _ = _vm.OpenAsync(dialog.FileName);
    }

    /// <summary>Ctrl+O: abrir una carpeta de imágenes.</summary>
    private void OpenFolder()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Abrir una carpeta de imágenes", InitialDirectory = InitialFolder() };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) _ = _vm.OpenAsync(dialog.FolderName);
    }

    /// <summary>Extraer la página o las páginas que se ven a una carpeta.</summary>
    private void Extract()
    {
        if (_vm.PageCount == 0) return;
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Extraer la(s) página(s) a…", InitialDirectory = InitialFolder() };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) _ = _vm.ExtractPagesAsync(dialog.FolderName);
    }

    private string InitialFolder()
    {
        try
        {
            var path = _vm.Target?.Path;
            if (path is null) return "";
            return Directory.Exists(path) ? Path.GetDirectoryName(path.TrimEnd('\\', '/')) ?? "" : Path.GetDirectoryName(path) ?? "";
        }
        catch (Exception e) when (e is ArgumentException or PathTooLongException)
        {
            return "";
        }
    }

    // ------------------------------------------------------------ mando

    private double _padScroll;
    private double _padPosition;
    private TimeSpan? _padLast;

    private void OnPad(PadFrame frame)
    {
        foreach (var action in frame.Actions) Execute(action);
        _padScroll = frame.Scroll;
        // Mover el stick para el autodesplazamiento, como la rueda.
        if (_padScroll != 0 && _vm.AutoScrollRunning) _vm.StopAutoScroll();
        EnsureRendering();
    }

    // ------------------------------------------------------------ autodesplazamiento y stick (fotograma a fotograma)

    private bool _rendering;

    private void EnsureRendering()
    {
        var needed = _vm.IsContinuous && (_vm.AutoScrollRunning || _padScroll != 0);
        if (needed && !_rendering)
        {
            CompositionTarget.Rendering += OnRendering;
            _rendering = true;
        }
        else if (!needed) StopRendering();
    }

    private void StopRendering()
    {
        if (!_rendering) return;
        CompositionTarget.Rendering -= OnRendering;
        _rendering = false;
        _padLast = null;
    }

    /// <summary>
    /// Cada fotograma: el autodesplazamiento avanza según el tiempo real transcurrido (con decimales, sin saltos) y el stick
    /// del mando desplaza proporcional a lo inclinado.
    /// </summary>
    private void OnRendering(object? sender, EventArgs e)
    {
        if (!_vm.IsContinuous || _strip is null || e is not RenderingEventArgs args)
        {
            StopRendering();
            return;
        }
        var time = args.RenderingTime;
        var max = _strip.ScrollableHeight;
        if (_vm.AutoScrollRunning)
        {
            var frame = _vm.Scroller.Tick(time, _strip.VerticalOffset, max);
            if (frame.Moved) _strip.ScrollToVerticalOffset(frame.Offset);
            if (frame.ReachedEnd) _vm.OnAutoScrollEnd();
        }
        if (_padScroll != 0)
        {
            if (_padLast is { } last && time > last)
            {
                var dt = Math.Min(0.1, (time - last).TotalSeconds);
                if (Math.Abs(_strip.VerticalOffset - _padPosition) > AutoScroller.ExternalMoveThreshold) _padPosition = _strip.VerticalOffset;
                // Curva cuadrática: inclinar poco da un desplazamiento lento y preciso.
                _padPosition = Math.Clamp(_padPosition + Math.Sign(_padScroll) * _padScroll * _padScroll * PadScrollSpeed * dt, 0, max);
                _strip.ScrollToVerticalOffset(_padPosition);
            }
            else if (_padLast is null) _padPosition = _strip.VerticalOffset;
            _padLast = time;
        }
        else _padLast = null;
        if (!_vm.AutoScrollRunning && _padScroll == 0) StopRendering();
    }

    // ------------------------------------------------------------ barra

    /// <summary>
    /// Con menos ancho que este, Cerrar y Ventana aparte quedan en su símbolo: dentro de Koma (con Ventana aparte) y en la
    /// ventana propia. Son los anchos en que al título le quedan unos 150 px.
    /// </summary>
    internal const double ToolbarNarrowInKoma = 1000, ToolbarNarrow = 870;

    /// <summary>Con menos ancho que este, el ajuste (Ancho, Alto, Página, 1:1) pasa al menú «Más».</summary>
    internal const double ToolbarTight = 800;

    /// <summary>La barra es de una fila: si el ancho no alcanza, se acortan los textos y después el ajuste pasa a «Más».</summary>
    private void OnToolbarSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;
        var narrow = _vm.CanOpenSeparately ? ToolbarNarrowInKoma : ToolbarNarrow;
        var labels = e.NewSize.Width >= narrow ? Visibility.Visible : Visibility.Collapsed;
        CloseText.Visibility = labels;
        SeparateText.Visibility = labels;
        var fits = e.NewSize.Width >= ToolbarTight;
        FitGroup.Visibility = fits ? Visibility.Visible : Visibility.Collapsed;
        MoreFit.Visibility = fits ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Cuándo se cerró «Más»: el clic que lo cierra sobre su propio botón no debe volver a abrirlo.</summary>
    private DateTime _moreClosed;

    private void OnMoreClick(object sender, RoutedEventArgs e)
    {
        if ((DateTime.UtcNow - _moreClosed).TotalMilliseconds < 250) return;
        MorePopup.IsOpen = !MorePopup.IsOpen;
    }

    private void OnMoreClosed(object? sender, EventArgs e) => _moreClosed = DateTime.UtcNow;

    /// <summary>Elegir algo de «Más» lo cierra, salvo el zoom y girar, que se pulsan varias veces seguidas.</summary>
    private void OnMoreItemClick(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && MoreStay.IsAncestorOf(source)) return;
        MorePopup.IsOpen = false;
    }

    /// <summary>«Más» se abre bajo su botón, alineado a su borde derecho (el margen es el de la sombra).</summary>
    private CustomPopupPlacement[] PlaceMore(Size popup, Size target, Point offset)
    {
        var shadow = MorePanel.Margin.Right * VisualTreeHelper.GetDpi(this).DpiScaleX;
        return [new CustomPopupPlacement(new Point(target.Width - popup.Width + shadow, target.Height - shadow + 6), PopupPrimaryAxis.Vertical)];
    }

    // ------------------------------------------------------------ pantalla completa

    public bool IsFullscreen { get; private set; }

    /// <summary>Pantalla completa (la pone quien lo contiene): sin barras, que vuelven al acercar el ratón arriba.</summary>
    public void ToggleFullscreen()
    {
        if (SetFullscreen is null) return;
        IsFullscreen = !IsFullscreen;
        SetFullscreen(IsFullscreen);
        _vm.ShowBars = IsFullscreen ? false : _vm.BarsPreference;
        _vm.IsFullscreen = IsFullscreen;
    }

    // ------------------------------------------------------------ paneles

    private void OnCoverClick(object sender, RoutedEventArgs e) => _vm.SetCoverAlone(CoverCheck.IsChecked == true);

    private void OnGoToKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _vm.ConfirmGoToCommand.Execute(null);
            Keyboard.Focus(this);
            e.Handled = true;
        }
    }

    private void OnGoToCancel(object sender, RoutedEventArgs e)
    {
        _vm.ShowGoTo = false;
        Keyboard.Focus(this);
    }

    private int _flowDownIndex = -1;

    private void OnFlowDown(object sender, MouseButtonEventArgs e) => _flowDownIndex = Flow.SelectedIndex;

    /// <summary>Un clic en la miniatura central lleva a su página (el doble clic y Intro, también).</summary>
    private void OnFlowUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 1 && _flowDownIndex == Flow.SelectedIndex && _flowDownIndex >= 0) _vm.GoToPage(_flowDownIndex);
        _flowDownIndex = -1;
    }

}
