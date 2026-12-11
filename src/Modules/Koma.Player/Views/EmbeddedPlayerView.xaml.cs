using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Koma.Player.Engine;
using Koma.Player.ViewModels;

namespace Koma.Player.Views;

/// <summary>
/// El reproductor dentro de una pantalla (el modo cine). Como <see cref="PlayerWindow"/>: lleva el reloj del ViewModel
/// (<see cref="PlayerViewModel.Tick"/> cada segundo), esconde los mandos tras 3 s sin mover el ratón mientras se reproduce y
/// atiende el teclado (Espacio, ←/→, ↑/↓, M, N). Esc o «Menú» piden volver al menú (<see cref="MenuRequested"/>); quien lo
/// contiene decide (el modo cine lo pausa y lo deja difuminado detrás). El teclado se escucha en la ventana mientras está
/// a la vista.
/// </summary>
public partial class EmbeddedPlayerView : UserControl
{
    private const int HideAfterSeconds = 3;

    private readonly PlayerViewModel _vm;
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private Window? _window;
    private int _idle;

    public EmbeddedPlayerView(PlayerViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        Overlay.DataContext = vm;
        _clock.Tick += (_, _) => OnTick();
        Loaded += OnLoaded;
        Unloaded += (_, _) => Detach();
        Overlay.PreviewKeyDown += OnKey;
        Overlay.MouseMove += (_, _) => ShowControls();
        Overlay.MouseLeftButtonDown += OnOverlayClick;
        Timeline.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((_, _) => _vm.IsSeeking = true));
        Timeline.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => _vm.CommitSeek()));
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) return;
            ShowControls();
            Overlay.Focus();
        };
    }

    /// <summary>Esc o «Menú»: volver al menú de la pantalla que lo contiene.</summary>
    public event Action? MenuRequested;

    public PlayerViewModel ViewModel => _vm;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // Al volver del menú la vista se carga de nuevo (con otra ventana de vídeo): se vuelve a conectar el reproductor.
        if (_vm.Engine is VlcMediaEngine vlc)
        {
            if (Video.MediaPlayer is not null) Video.MediaPlayer = null;
            Video.MediaPlayer = vlc.Player;
        }
        Detach();
        _window = Window.GetWindow(this);
        if (_window is not null) _window.PreviewKeyDown += OnKey;
        _clock.Start();
        ShowControls();
        Overlay.Focus();
    }

    private void Detach()
    {
        if (_window is not null) _window.PreviewKeyDown -= OnKey;
        _window = null;
    }

    /// <summary>Al cerrarlo: deja de escuchar y suelta el vídeo (el ViewModel lo libera quien lo creó).</summary>
    public void Shutdown()
    {
        _clock.Stop();
        Detach();
        Video.MediaPlayer = null;
    }

    /// <summary>El fotograma que se ve, para dejarlo difuminado detrás del menú; null si no se pudo.</summary>
    public async Task<ImageSource?> SnapshotAsync()
    {
        if (_vm.Engine is not VlcMediaEngine vlc) return null;
        var file = Path.Combine(Path.GetTempPath(), $"koma-fotograma-{Guid.NewGuid():N}.png");
        try
        {
            if (!await vlc.SnapshotAsync(file, TimeSpan.FromSeconds(2))) return null;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad; // se lee entero: el archivo se puede borrar
            image.DecodePixelWidth = 960;                 // va difuminado: no hace falta más
            image.UriSource = new Uri(file);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception e) when (e is IOException or NotSupportedException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
        finally
        {
            try { File.Delete(file); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private void OnTick()
    {
        _vm.Tick();
        if (!IsVisible) return;
        // Los mandos se esconden solos mientras se reproduce; en pausa quedan a la vista.
        if (!_vm.IsPlaying || _vm.IsSeeking || BottomBar.IsMouseOver || TopBar.IsMouseOver) _idle = 0;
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
        TopBar.IsHitTestVisible = BottomBar.IsHitTestVisible = visible;
        Overlay.Cursor = visible ? null : Cursors.None;
    }

    private void OnMenuClick(object sender, RoutedEventArgs e) => MenuRequested?.Invoke();

    private void OnOverlayClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource != Overlay) return; // los mandos atienden sus clics
        _vm.TogglePlayCommand.Execute(null);
        e.Handled = true;
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Handled || !IsVisible) return;
        if (e.OriginalSource is ComboBox or ComboBoxItem or TextBox) return;
        switch (e.Key)
        {
            case Key.Space: _vm.TogglePlayCommand.Execute(null); break;
            case Key.Left: _vm.SeekBackCommand.Execute(null); break;
            case Key.Right: _vm.SeekForwardCommand.Execute(null); break;
            case Key.Up: _vm.VolumeUpCommand.Execute(null); break;
            case Key.Down: _vm.VolumeDownCommand.Execute(null); break;
            case Key.N: _vm.PlayNextCommand.Execute(null); break;
            case Key.M: _vm.ToggleMuteCommand.Execute(null); break;
            case Key.Escape or Key.Back: MenuRequested?.Invoke(); break;
            default: return;
        }
        ShowControls();
        e.Handled = true;
    }
}
