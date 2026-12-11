using System.Windows;
using System.Windows.Media;
using Koma.Player;
using Koma.Player.Engine;
using Koma.Player.ViewModels;
using Koma.Player.Views;
using Koma.Series.Views;

namespace Koma.App.Player;

/// <summary>
/// El reproductor de Koma dentro del modo cine (en el proceso del shell): el mismo ViewModel y el mismo motor (LibVLC) que la
/// ventana del reproductor, con <see cref="EmbeddedPlayerView"/> como vista. Guarda la posición en series.db por la
/// biblioteca del reproductor (IPC del módulo Series), como la ventana.
/// </summary>
internal sealed class InlineSeriesPlayer : IInlinePlayer
{
    private readonly PlayerViewModel _vm;
    private readonly EmbeddedPlayerView _view;
    private readonly Func<Task> _ensureModule;
    private bool _disposed;

    /// <param name="ensureModule">Arranca el módulo Series si hace falta (la biblioteca solo se conecta).</param>
    public InlineSeriesPlayer(IPlayerLibrary library, Func<Task> ensureModule)
    {
        _ensureModule = ensureModule;
        _vm = new PlayerViewModel(new VlcMediaEngine(), library);
        _view = new EmbeddedPlayerView(_vm);
        _view.MenuRequested += () => MenuRequested?.Invoke();
    }

    public FrameworkElement View => _view;

    public string Title => string.Join(" · ", new[] { _vm.SeriesTitle, _vm.EpisodeText }.Where(s => !string.IsNullOrWhiteSpace(s)));

    public event Action? MenuRequested;

    public async Task<bool> OpenAsync(int episodeId)
    {
        await _ensureModule();
        return await _vm.OpenAsync(episodeId);
    }

    public void Pause()
    {
        if (_vm.IsPlaying) _vm.TogglePlayCommand.Execute(null); // también guarda la posición
    }

    public void Resume()
    {
        if (!_vm.IsPlaying) _vm.TogglePlayCommand.Execute(null);
    }

    public Task<ImageSource?> SnapshotAsync() => _view.SnapshotAsync();

    /// <summary>Guarda dónde quedó (con un tope: no se queda colgado si el módulo no responde) y suelta LibVLC.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _view.Shutdown();
        try { await _vm.CloseAsync().WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (TimeoutException) { }
        _vm.Dispose();
    }
}
