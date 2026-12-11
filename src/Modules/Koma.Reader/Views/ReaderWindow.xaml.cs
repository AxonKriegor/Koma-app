using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Koma.Reader.ViewModels;

namespace Koma.Reader.Views;

/// <summary>
/// Ventana del lector (una por proceso): contiene <see cref="ReaderView"/>, que es el lector en sí, y le pone lo que es de
/// la ventana: la pantalla completa (sin bordes y sobre la barra de tareas) y el cierre guardando la posición.
/// </summary>
public partial class ReaderWindow : Window
{
    /// <summary>Lo que se desplaza con Espacio o B (ver <see cref="ReaderView.ScreenStep"/>).</summary>
    internal const double ScreenStep = ReaderView.ScreenStep;
    /// <summary>Lo que mueven ↑ ↓ (ver <see cref="ReaderView.LineStep"/>).</summary>
    internal const double LineStep = ReaderView.LineStep;

    private readonly ReaderViewModel _vm;
    private bool _closing;
    private bool _closed;

    public ReaderWindow(ReaderViewModel vm)
    {
        _vm = vm;
        InitializeComponent();
        DataContext = vm;
        View = new ReaderView(vm) { SetFullscreen = ApplyFullscreen };
        View.CloseRequested += Close;
        Content = View;
    }

    /// <summary>El lector que muestra la ventana.</summary>
    public ReaderView View { get; }

    public ReaderViewModel ViewModel => _vm;

    /// <summary>Sube la prioridad del proceso mientras la ventana tiene el foco (en su proceso propio; las pruebas, no).</summary>
    public bool ManagesPriority
    {
        get => View.ManagesPriority;
        init => View.ManagesPriority = value;
    }

    internal Grid Stage => View.Stage;
    internal ScrollViewer PageHost => View.PageHost;

    public bool IsFullscreen => View.IsFullscreen;

    public void ToggleFullscreen() => View.ToggleFullscreen();

    private WindowState _restoreState;
    private WindowStyle _restoreStyle;
    private ResizeMode _restoreResize;

    private void ApplyFullscreen(bool on)
    {
        if (on)
        {
            (_restoreState, _restoreStyle, _restoreResize) = (WindowState, WindowStyle, ResizeMode);
            // Maximizar sin bordes: hay que pasar por Normal para que cubra también la barra de tareas.
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
        }
        else
        {
            WindowStyle = _restoreStyle;
            ResizeMode = _restoreResize;
            WindowState = _restoreState;
        }
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_closed || e.Cancel) return;
        // Se guarda la posición y se cierra el archivo antes de irse (con un tope: la ventana no se queda colgada).
        e.Cancel = true;
        if (_closing) return;
        _closing = true;
        View.Shutdown();
        try { await _vm.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (Exception ex) when (ex is TimeoutException or IOException or ObjectDisposedException) { }
        _closed = true;
        Close();
    }
}
