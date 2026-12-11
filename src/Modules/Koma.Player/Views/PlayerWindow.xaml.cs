using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Shell;
using System.Windows.Threading;
using Koma.Player.Engine;
using Koma.Player.ViewModels;

namespace Koma.Player.Views;

/// <summary>
/// Ventana del reproductor. Lleva el reloj del ViewModel (<see cref="PlayerViewModel.Tick"/> cada segundo), esconde los
/// mandos tras 3 s sin mover el ratón mientras se reproduce y atiende el teclado: Espacio, ←/→, ↑/↓, F, P (imagen en imagen),
/// doble clic, Esc y N.
/// </summary>
public partial class PlayerWindow : Window
{
    private const int HideAfterSeconds = 3;

    private readonly PlayerViewModel _vm;
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private int _idle;
    private bool _closing;
    private WindowState _restoreState;
    private WindowStyle _restoreStyle;
    private ResizeMode _restoreResize;

    public PlayerWindow(PlayerViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        Overlay.DataContext = vm;

        _clock.Tick += (_, _) => OnTick();
        Loaded += (_, _) =>
        {
            if (vm.Engine is VlcMediaEngine vlc) Video.MediaPlayer = vlc.Player;
            _clock.Start();
            Overlay.Focus();
        };
        PreviewKeyDown += OnKey;
        Overlay.PreviewKeyDown += OnKey;
        Overlay.MouseMove += (_, _) => ShowControls();
        Overlay.MouseMove += OnOverlayDrag;
        Overlay.MouseLeftButtonDown += OnOverlayClick;
        Overlay.MouseLeftButtonUp += OnOverlayRelease;
        Timeline.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((_, _) => _vm.IsSeeking = true));
        Timeline.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => _vm.CommitSeek()));
        Closing += OnClosing;
    }

    public bool IsFullscreen { get; private set; }

    public void ToggleFullscreen()
    {
        if (IsPip) TogglePip();
        if (!IsFullscreen)
        {
            (_restoreState, _restoreStyle, _restoreResize) = (WindowState, WindowStyle, ResizeMode);
            IsFullscreen = true;
            // Maximizar sin bordes: hay que pasar por Normal para que cubra también la barra de tareas.
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
        }
        else
        {
            IsFullscreen = false;
            WindowStyle = _restoreStyle;
            ResizeMode = _restoreResize;
            WindowState = _restoreState;
        }
        ShowControls();
    }

    private void OnFullscreenClick(object sender, RoutedEventArgs e) => ToggleFullscreen();

    // ===================== Imagen en imagen =====================

    /// <summary>Marco alrededor del vídeo en imagen en imagen: por ahí se agarra para cambiar el tamaño.</summary>
    private const double PipFrame = 5;

    private (WindowState State, WindowStyle Style, ResizeMode Resize, Rect Bounds)? _beforePip;
    private Rect? _pipBounds;
    private Point? _dragStart;
    private Point _dragOrigin;
    private bool _dragged;

    public bool IsPip { get; private set; }

    /// <summary>
    /// Imagen en imagen: una ventana pequeña, sin bordes y siempre encima, abajo a la derecha (o donde la dejaste la última
    /// vez). Se arrastra desde el vídeo, se agranda desde el borde y vuelve con doble clic, Esc o P.
    /// </summary>
    public void TogglePip()
    {
        if (!IsPip)
        {
            if (IsFullscreen) ToggleFullscreen();
            _beforePip = (WindowState, WindowStyle, ResizeMode, RestoreBounds);
            IsPip = true;
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.CanResize;
            WindowChrome.SetWindowChrome(this, new WindowChrome
            {
                CaptionHeight = 0, ResizeBorderThickness = new Thickness(PipFrame), GlassFrameThickness = new Thickness(0),
                CornerRadius = new CornerRadius(0), UseAeroCaptionButtons = false,
            });
            Video.Margin = new Thickness(PipFrame);
            (MinWidth, MinHeight) = (280, 160);
            var bounds = _pipBounds ?? DefaultPipBounds();
            (Left, Top, Width, Height) = (bounds.Left, bounds.Top, bounds.Width, bounds.Height);
            Topmost = true;
        }
        else
        {
            _pipBounds = new Rect(Left, Top, Width, Height);
            IsPip = false;
            Topmost = false;
            WindowChrome.SetWindowChrome(this, null);
            Video.Margin = new Thickness(0);
            (MinWidth, MinHeight) = (640, 400);
            if (_beforePip is { } before)
            {
                WindowStyle = before.Style;
                ResizeMode = before.Resize;
                if (!before.Bounds.IsEmpty) (Left, Top, Width, Height) = (before.Bounds.Left, before.Bounds.Top, before.Bounds.Width, before.Bounds.Height);
                WindowState = before.State;
            }
            _beforePip = null;
        }
        // En la ventana pequeña quedan los mandos justos: reproducir, saltar, silenciar, la línea de tiempo y volver.
        var full = IsPip ? Visibility.Collapsed : Visibility.Visible;
        TopBar.Visibility = VolumeSlider.Visibility = TrackPicker.Visibility = FullscreenButton.Visibility = full;
        BottomBar.Padding = IsPip ? new Thickness(10, 24, 10, 6) : new Thickness(22, 40, 22, 14);
        ShowControls();
        Overlay.Focus();
    }

    private void OnPipClick(object sender, RoutedEventArgs e) => TogglePip();

    /// <summary>Un cuarto del ancho del monitor donde está la ventana, en 16:9, abajo a la derecha.</summary>
    private Rect DefaultPipBounds()
    {
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        var handle = new WindowInteropHelper(this).Handle;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        var work = GetMonitorInfo(MonitorFromWindow(handle, 2 /* MONITOR_DEFAULTTONEAREST */), ref info)
            ? new Rect(info.Work.Left / dpi.DpiScaleX, info.Work.Top / dpi.DpiScaleY,
                (info.Work.Right - info.Work.Left) / dpi.DpiScaleX, (info.Work.Bottom - info.Work.Top) / dpi.DpiScaleY)
            : SystemParameters.WorkArea;
        var width = Math.Max(MinWidth, work.Width / 4);
        var height = width * 9 / 16 + 2 * PipFrame;
        return new Rect(work.Right - width - 24, work.Bottom - height - 24, width, height);
    }

    /// <summary>Posición del ratón en la pantalla, en unidades de la ventana (el vídeo se mueve con ella).</summary>
    private Point CursorOnScreen(MouseEventArgs e)
    {
        var pixels = Overlay.PointToScreen(e.GetPosition(Overlay));
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        return new Point(pixels.X / dpi.DpiScaleX, pixels.Y / dpi.DpiScaleY);
    }

    private void OnOverlayDrag(object sender, MouseEventArgs e)
    {
        if (_dragStart is not { } start || e.LeftButton != MouseButtonState.Pressed) return;
        var delta = CursorOnScreen(e) - start;
        if (!_dragged && Math.Abs(delta.X) < 4 && Math.Abs(delta.Y) < 4) return;
        _dragged = true;
        Left = _dragOrigin.X + delta.X;
        Top = _dragOrigin.Y + delta.Y;
    }

    private void OnOverlayRelease(object sender, MouseButtonEventArgs e)
    {
        if (_dragStart is null) return;
        _dragStart = null;
        Overlay.ReleaseMouseCapture();
        if (!_dragged) _vm.TogglePlayCommand.Execute(null); // un clic sin arrastrar pausa, como en la ventana grande
        e.Handled = true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public NativeRect Monitor; public NativeRect Work; public uint Flags; }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    private void OnTick()
    {
        _vm.Tick();
        // Los mandos se esconden solos mientras se reproduce; en pausa quedan a la vista.
        if (!_vm.IsPlaying || _vm.IsSeeking || BottomBar.IsMouseOver) _idle = 0;
        else if (++_idle >= HideAfterSeconds) SetControls(false);
    }

    private void ShowControls()
    {
        _idle = 0;
        SetControls(true);
    }

    private void SetControls(bool visible)
    {
        TopBar.Opacity = BottomBar.Opacity = visible ? 1 : 0;
        BottomBar.IsHitTestVisible = visible;
        Overlay.Cursor = visible ? null : Cursors.None;
    }

    private void OnOverlayClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource != Overlay) return; // los mandos atienden sus clics
        e.Handled = true;
        if (e.ClickCount == 2)
        {
            if (IsPip) TogglePip();
            else ToggleFullscreen();
        }
        else if (IsPip)
        {
            // En imagen en imagen el vídeo se arrastra; si no se mueve, al soltar pausa (OnOverlayRelease).
            _dragStart = CursorOnScreen(e);
            _dragOrigin = new Point(Left, Top);
            _dragged = false;
            Overlay.CaptureMouse();
        }
        else _vm.TogglePlayCommand.Execute(null);
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        switch (e.Key)
        {
            case Key.Space: _vm.TogglePlayCommand.Execute(null); break;
            case Key.Left: _vm.SeekBackCommand.Execute(null); break;
            case Key.Right: _vm.SeekForwardCommand.Execute(null); break;
            case Key.Up: _vm.VolumeUpCommand.Execute(null); break;
            case Key.Down: _vm.VolumeDownCommand.Execute(null); break;
            case Key.F: ToggleFullscreen(); break;
            case Key.P: TogglePip(); break;
            case Key.N: _vm.PlayNextCommand.Execute(null); break;
            case Key.M: _vm.ToggleMuteCommand.Execute(null); break;
            case Key.Escape:
                if (IsPip) TogglePip();
                else if (IsFullscreen) ToggleFullscreen();
                else Close();
                break;
            default: return;
        }
        ShowControls();
        e.Handled = true;
    }

    /// <summary>Antes de cerrar se guarda la posición (por el módulo); después se cierra de verdad.</summary>
    private async void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_closing) return;
        e.Cancel = true;
        _closing = true;
        _clock.Stop();
        try { await _vm.CloseAsync().WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (TimeoutException) { /* sin respuesta del módulo: se cierra igual */ }
        Video.MediaPlayer = null;
        _vm.Dispose();
        Close();
    }
}
