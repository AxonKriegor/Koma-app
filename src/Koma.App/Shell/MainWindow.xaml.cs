using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace Koma.App.Shell;

public partial class MainWindow : Window
{
    private readonly ShellViewModel _viewModel;

    internal MainWindow(ShellViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;
        Icon = KomaIcon.Window;
        StateChanged += (_, _) => OnStateChanged();
        PreviewKeyDown += OnPreviewKeyDown;
        viewModel.Navigation.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Koma.UI.Services.NavigationService.Current)) ShowCurrent();
        };
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ShellViewModel.IsMenuCompact)) ApplyFullScreen();
        };
        Loaded += (_, _) => ShowCurrent();
        ShowCurrent();
    }

    /// <summary>Ancho del menú lateral: completo y reducido a iconos (mientras se lee dentro de Koma).</summary>
    private const double MenuWidth = 236, CompactMenuWidth = 56;

    // ===================== Pantalla completa (modo cine) =====================

    private (WindowState State, Rect Bounds, ResizeMode Resize, WindowStyle Style, System.Windows.Shell.WindowChrome? Chrome)? _beforeImmersive;

    /// <summary>
    /// Pone la pantalla actual en su sitio: las normales en el panel central; las de pantalla completa
    /// (<see cref="Koma.UI.Services.IImmersivePage"/>) encima de todo, con la ventana ocupando el monitor entero.
    /// </summary>
    private void ShowCurrent()
    {
        var current = _viewModel.Navigation.Current;
        var immersive = current is Koma.UI.Services.IImmersivePage;
        PageHost.Content = immersive ? null : current;
        ImmersiveHost.Content = immersive ? current : null;
        ImmersiveHost.Visibility = immersive ? Visibility.Visible : Visibility.Collapsed;
        // Una pantalla que pasa a pantalla completa cuando se pide (el lector): se la sigue mientras es la actual.
        if (_fullscreenPage is not null) _fullscreenPage.PropertyChanged -= OnFullscreenPageChanged;
        _fullscreenPage = current as Koma.UI.Services.IFullscreenPage;
        if (_fullscreenPage is not null) _fullscreenPage.PropertyChanged += OnFullscreenPageChanged;
        ApplyFullScreen();
    }

    private Koma.UI.Services.IFullscreenPage? _fullscreenPage;

    private void OnFullscreenPageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Koma.UI.Services.IFullscreenPage.IsFullscreen)) ApplyFullScreen();
    }

    /// <summary>
    /// Pantalla completa para el modo cine (la pantalla va encima de todo) o para una pantalla del panel que la pidió: en
    /// ese caso se ocultan la barra de título, el menú y la barra de estado y la pantalla sigue en su sitio.
    /// </summary>
    private void ApplyFullScreen()
    {
        var pageFull = _fullscreenPage is { IsFullscreen: true };
        Root.RowDefinitions[0].Height = new GridLength(pageFull ? 0 : 44);
        Root.RowDefinitions[2].Height = new GridLength(pageFull ? 0 : 26);
        MenuColumn.Width = new GridLength(pageFull ? 0 : _viewModel.IsMenuCompact ? CompactMenuWidth : MenuWidth);
        PageFrame.BorderThickness = new Thickness(pageFull ? 0 : 1, pageFull ? 0 : 1, 0, 0);
        PageFrame.CornerRadius = new CornerRadius(pageFull ? 0 : 12, 0, 0, 0);
        if (!IsLoaded) return; // al cargarse se vuelve a llamar
        if (pageFull || _viewModel.Navigation.Current is Koma.UI.Services.IImmersivePage) EnterFullScreen();
        else LeaveFullScreen();
    }

    private void EnterFullScreen()
    {
        if (_beforeImmersive is not null) return;
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromWindow(handle, 2 /* MONITOR_DEFAULTTONEAREST */), ref info)) return;
        var chrome = System.Windows.Shell.WindowChrome.GetWindowChrome(this);
        _beforeImmersive = (WindowState == WindowState.Minimized ? WindowState.Normal : WindowState, RestoreBounds, ResizeMode, WindowStyle, chrome);
        var dpi = VisualTreeHelper.GetDpi(this);
        WindowState = WindowState.Normal;
        ResizeMode = ResizeMode.NoResize;
        // Sin barra de título ni bordes: con los de siempre, al pasar el ratón por arriba o por los costados Windows dibujaba
        // su botón de cerrar encima del modo cine, y la franja de arrastre se comía los clics de la barra superior.
        WindowStyle = WindowStyle.None;
        System.Windows.Shell.WindowChrome.SetWindowChrome(this, new System.Windows.Shell.WindowChrome
        {
            CaptionHeight = 0, ResizeBorderThickness = new Thickness(0), GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0), UseAeroCaptionButtons = false,
        });
        Left = info.Monitor.Left / dpi.DpiScaleX;
        Top = info.Monitor.Top / dpi.DpiScaleY;
        Width = (info.Monitor.Right - info.Monitor.Left) / dpi.DpiScaleX;
        Height = (info.Monitor.Bottom - info.Monitor.Top) / dpi.DpiScaleY;
    }

    private void LeaveFullScreen()
    {
        if (_beforeImmersive is not { } before) return;
        _beforeImmersive = null;
        // Primero el estilo y después la barra propia, que se vuelve a calcular sobre él: al revés, Windows quedaba con su
        // marco clásico y dibujaba sus botones de minimizar, maximizar y cerrar encima de la barra de Koma.
        System.Windows.Shell.WindowChrome.SetWindowChrome(this, null);
        WindowStyle = before.Style;
        ResizeMode = before.Resize;
        System.Windows.Shell.WindowChrome.SetWindowChrome(this, (System.Windows.Shell.WindowChrome?)before.Chrome?.Clone());
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        SetWindowPos(handle, IntPtr.Zero, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0004 | 0x0010 | 0x0020 /* NOSIZE|NOMOVE|NOZORDER|NOACTIVATE|FRAMECHANGED */);
        if (!before.Bounds.IsEmpty)
        {
            Left = before.Bounds.Left;
            Top = before.Bounds.Top;
            Width = before.Bounds.Width;
            Height = before.Bounds.Height;
        }
        WindowState = before.State;
        // Si Windows alcanzó a pintar su marco en el cambio, esos píxeles quedaban hasta que algo tapara la barra: se
        // redibuja la ventana entera cuando termina de acomodarse.
        Dispatcher.BeginInvoke(() => RedrawWindow(handle, IntPtr.Zero, IntPtr.Zero, 0x0001 | 0x0004 | 0x0080 | 0x0400 | 0x0100 /* INVALIDATE|ERASE|ALLCHILDREN|FRAME|UPDATENOW */),
            System.Windows.Threading.DispatcherPriority.ContextIdle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public NativeRect Monitor; public NativeRect Work; public uint Flags; }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RedrawWindow(IntPtr hwnd, IntPtr rect, IntPtr region, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    /// <summary>Al cerrar con la «X»: el shell decide si sale o se queda en la bandeja (null = salir).</summary>
    internal Func<bool>? HideOnClose { get; set; }

    /// <summary>true mientras se sale de verdad (Salir de la bandeja, cierre de Windows).</summary>
    internal bool IsExiting { get; set; }

    internal event EventHandler? HiddenToTray;

    public void BringToFront()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!IsExiting && HideOnClose?.Invoke() == true)
        {
            e.Cancel = true;
            Hide();
            HiddenToTray?.Invoke(this, EventArgs.Empty);
            return;
        }
        base.OnClosing(e);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _viewModel.Dialogs.Open.Count > 0)
        {
            _viewModel.Dialogs.CancelTop();
            e.Handled = true;
        }
    }

    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximize(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    /// <summary>
    /// Maximizada, una ventana con WindowChrome sobresale de la pantalla tanto como su borde de redimensionar: se compensa
    /// con un margen del mismo tamaño para que no se corten la barra de título ni la de estado.
    /// </summary>
    private void OnStateChanged()
    {
        var maximized = WindowState == WindowState.Maximized;
        MaximizeGlyph.Text = maximized ? "" : "";
        if (!maximized)
        {
            Root.Margin = new Thickness(0);
            return;
        }
        var dpi = VisualTreeHelper.GetDpi(this);
        var frameX = (GetSystemMetrics(32 /* SM_CXSIZEFRAME */) + GetSystemMetrics(92 /* SM_CXPADDEDBORDER */)) / dpi.DpiScaleX;
        var frameY = (GetSystemMetrics(33 /* SM_CYSIZEFRAME */) + GetSystemMetrics(92)) / dpi.DpiScaleY;
        Root.Margin = new Thickness(frameX, frameY, frameX, frameY);
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}
