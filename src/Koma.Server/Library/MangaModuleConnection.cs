using Koma.Contracts;
using Koma.Contracts.Manga;
using Koma.Hosting.Ipc;
using Koma.Hosting.Supervision;
using Microsoft.Extensions.Logging;

namespace Koma.Server.Library;

/// <summary>
/// Conexión del proceso Compartir con el módulo Manga, por su pipe (<c>\\.\pipe\Koma.&lt;SID&gt;.manga</c>). Compartir no es
/// el supervisor: no arranca el módulo, solo se conecta (el shell lo arranca antes, ver la política de Compartir). Mientras
/// está conectado, el módulo Manga no se cierra por inactividad (tiene un cliente). Si el módulo se reinicia, la llamada
/// siguiente vuelve a conectar (<see cref="ReconnectingModuleClient"/>).
/// </summary>
public sealed class MangaModuleConnection : IModuleClientSource, IAsyncDisposable
{
    private readonly ILogger<MangaModuleConnection> _logger;
    private readonly Func<CancellationToken, Task<IModuleClient>> _connect;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IModuleClient? _client;

    public MangaModuleConnection(ILogger<MangaModuleConnection> logger, Func<CancellationToken, Task<IModuleClient>>? connect = null)
    {
        _logger = logger;
        _connect = connect ?? (async ct => await ModuleClient.ConnectAsync(ModuleIds.Manga, TimeSpan.FromSeconds(5), "server", ct));
        Client = new ReconnectingModuleClient(this, ModuleIds.Manga);
    }

    /// <summary>Cliente que se reconecta solo; <c>Client.GetService&lt;IMangaService&gt;()</c> es lo que usa la biblioteca.</summary>
    public ReconnectingModuleClient Client { get; }

    public IMangaService Manga => Client.GetService<IMangaService>();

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
            if (_client is { IsConnected: true } ready) return ready;
            if (_client is not null) await _client.DisposeAsync();
            _client = null;
            var fresh = await _connect(cancellationToken);
            _logger.LogInformation("Compartir: conectado al módulo Manga (pid {Pid})", fresh.ServerProcessId);
            return _client = fresh;
        }
        catch (TimeoutException e)
        {
            throw new InvalidOperationException("El módulo Manga no está en marcha: la biblioteca no está disponible.", e);
        }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await Client.DisposeAsync();
        if (_client is not null) await _client.DisposeAsync();
        _gate.Dispose();
    }
}
