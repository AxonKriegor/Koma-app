using System.IO;
using Koma.Contracts;
using Koma.Contracts.Series;
using Koma.Hosting.Ipc;
using Koma.Hosting.Supervision;
using Koma.Player;
using Serilog;

namespace Koma.App.Player;

/// <summary>
/// Series vista desde el proceso del reproductor (<c>Koma.exe --player &lt;episodio&gt;</c>): cliente IPC del módulo Series,
/// que es el único que abre series.db. Como el lector con Manga, no arranca el módulo (lo arranca el shell antes de abrir
/// el reproductor): solo se conecta, reintentando unos segundos por si todavía está arrancando.
/// </summary>
internal sealed class SeriesPlayerLibrary : IPlayerLibrary, IModuleClientSource, IAsyncDisposable
{
    private readonly Func<CancellationToken, Task<IModuleClient>> _connect;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ReconnectingModuleClient _client;
    private IModuleClient? _current;

    public SeriesPlayerLibrary(Func<CancellationToken, Task<IModuleClient>>? connect = null)
    {
        _connect = connect ?? ConnectWithRetriesAsync;
        _client = new ReconnectingModuleClient(this, ModuleIds.Series);
    }

    private ISeriesService Series => _client.GetService<ISeriesService>();

    /// <summary>Nunca lo avisa (no supervisa): la reconexión la dispara el fallo de una llamada.</summary>
    public event EventHandler<ModuleEvent>? ModuleRestarted
    {
        add { }
        remove { }
    }

    public async Task<IModuleClient> GetClientAsync(string moduleId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_current is { IsConnected: true } ready) return ready;
            if (_current is not null) await _current.DisposeAsync();
            _current = null;
            return _current = await _connect(cancellationToken);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Hasta unos 20 s: el shell arranca el módulo justo antes de abrir el reproductor y puede estar migrando series.db.</summary>
    private static async Task<IModuleClient> ConnectWithRetriesAsync(CancellationToken ct)
    {
        var limit = DateTime.UtcNow.AddSeconds(20);
        while (true)
        {
            try
            {
                return await ModuleClient.ConnectAsync(ModuleIds.Series, TimeSpan.FromSeconds(3), "player", ct);
            }
            catch (Exception e) when (e is TimeoutException or IOException && DateTime.UtcNow < limit)
            {
                await Task.Delay(500, ct);
            }
            catch (Exception e) when (e is TimeoutException or IOException)
            {
                throw new InvalidOperationException("El módulo Series no responde: abre Koma y vuelve a intentarlo.", e);
            }
        }
    }

    public Task<EpisodePlayback> GetAsync(int episodeId, CancellationToken cancellationToken = default) =>
        CallAsync(() => Series.GetEpisodePlaybackAsync(episodeId, cancellationToken));

    public Task<PlaybackPositionResult> SavePositionAsync(PlaybackPosition position, CancellationToken cancellationToken = default) =>
        CallAsync(() => Series.SavePlaybackPositionAsync(position, cancellationToken));

    /// <summary>Lo que falle por la conexión o en el módulo llega como <see cref="InvalidOperationException"/> con un mensaje para mostrar.</summary>
    private static async Task<T> CallAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (Exception e) when (e is not (OperationCanceledException or InvalidOperationException))
        {
            Log.Warning(e, "El reproductor no pudo hablar con el módulo Series");
            throw new InvalidOperationException(e.Message, e);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _client.DisposeAsync();
        if (_current is not null) await _current.DisposeAsync();
        _gate.Dispose();
    }
}
