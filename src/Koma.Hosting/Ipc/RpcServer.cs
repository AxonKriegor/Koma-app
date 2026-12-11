using System.Collections.Concurrent;
using System.IO.Pipes;
using Koma.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using StreamJsonRpc;

namespace Koma.Hosting.Ipc;

/// <summary>Un objeto que atiende las llamadas de una interfaz de <c>Koma.Contracts</c>.</summary>
public sealed record RpcTarget(Type Contract, object Implementation)
{
    public static RpcTarget For<T>(T implementation) where T : class => new(typeof(T), implementation);
}

/// <summary>
/// Servidor JSON-RPC (StreamJsonRpc, JSON) de un proceso de módulo sobre su named pipe. Acepta varios clientes a la
/// vez (el shell, el servidor de Compartir…), cada uno en su instancia del pipe. El primer mensaje de cada cliente es
/// el saludo con la versión del contrato: si no coincide se le responde que no y se corta la conexión. Las
/// notificaciones (<see cref="NotifyAsync"/>) van a todos los clientes aceptados.
/// </summary>
public sealed class RpcServer : IAsyncDisposable
{
    private readonly string _pipeName;
    private readonly string _moduleId;
    private readonly IReadOnlyList<RpcTarget> _targets;
    private readonly ILogger _log;
    private readonly int _contractVersion;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<Connection, byte> _connections = new();
    private Task? _acceptLoop;

    public RpcServer(string pipeName, string moduleId, IEnumerable<RpcTarget> targets, ILogger? logger = null)
        : this(pipeName, moduleId, targets, logger, ContractInfo.Version)
    {
    }

    /// <summary>Con otra versión del contrato: solo para probar el rechazo.</summary>
    internal RpcServer(string pipeName, string moduleId, IEnumerable<RpcTarget> targets, ILogger? logger, int contractVersion)
    {
        _pipeName = pipeName;
        _moduleId = moduleId;
        _targets = [.. targets];
        _log = logger ?? NullLogger.Instance;
        _contractVersion = contractVersion;
    }

    public string PipeName => _pipeName;

    /// <summary>Clientes conectados (también los que aún no saludaron).</summary>
    public int ConnectionCount => _connections.Count;

    public event EventHandler? ConnectionsChanged;

    /// <summary>
    /// Crea la primera instancia del pipe antes de volver (así un cliente ya puede conectar) y empieza a aceptar.
    /// Falla si otro proceso ya tiene un pipe con ese nombre (<see cref="PipeOptions.FirstPipeInstance"/>).
    /// </summary>
    public void Start()
    {
        if (_acceptLoop is not null) throw new InvalidOperationException("El servidor ya está escuchando.");
        var first = NamedPipeServerStreamAcl.Create(_pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, PipeNames.CurrentUserOnly());
        _acceptLoop = Task.Run(() => AcceptLoopAsync(first, _cts.Token));
    }

    private async Task AcceptLoopAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        while (true)
        {
            try
            {
                await pipe.WaitForConnectionAsync(ct);
            }
            catch (OperationCanceledException)
            {
                await pipe.DisposeAsync();
                return;
            }
            catch (IOException e)
            {
                _log.LogDebug(e, "Conexión fallida en {Pipe}", _pipeName);
                await pipe.DisposeAsync();
                if (ct.IsCancellationRequested) return;
                pipe = PipeNames.CreateServer(_pipeName);
                continue;
            }
            Serve(pipe);
            if (ct.IsCancellationRequested) return;
            try
            {
                pipe = PipeNames.CreateServer(_pipeName);
            }
            catch (IOException e)
            {
                _log.LogError(e, "No se pudo abrir otra instancia de {Pipe}", _pipeName);
                return;
            }
        }
    }

    private void Serve(NamedPipeServerStream pipe)
    {
        var rpc = new JsonRpc(new HeaderDelimitedMessageHandler(pipe, pipe, new SystemTextJsonFormatter()));
        var connection = new Connection(rpc);
        rpc.AddLocalRpcMethod(RpcMethodNames.Handshake, new Func<HandshakeRequest, HandshakeReply>(r => Handshake(connection, r)));
        var options = new JsonRpcTargetOptions { DisposeOnDisconnect = false };
        foreach (var t in _targets) rpc.AddLocalRpcTarget(t.Contract, t.Implementation, options);
        rpc.Disconnected += (_, e) =>
        {
            if (_connections.TryRemove(connection, out byte _))
            {
                _log.LogDebug("Cliente {Client} desconectado de {Module}: {Reason}", connection.ClientName ?? "?", _moduleId, e.Reason);
                ConnectionsChanged?.Invoke(this, EventArgs.Empty);
            }
            rpc.Dispose();
        };
        _connections[connection] = 0;
        ConnectionsChanged?.Invoke(this, EventArgs.Empty);
        rpc.StartListening();
    }

    private HandshakeReply Handshake(Connection connection, HandshakeRequest request)
    {
        connection.ClientName = request.ClientName;
        var accepted = request.ContractVersion == _contractVersion;
        if (accepted)
        {
            connection.Accepted = true;
            _log.LogInformation("Cliente {Client} (pid {Pid}) conectado a {Module}", request.ClientName, request.ProcessId, _moduleId);
        }
        else
        {
            _log.LogWarning("Cliente {Client} (pid {Pid}) rechazado: contrato {Theirs}, el de este módulo es {Ours}",
                request.ClientName, request.ProcessId, request.ContractVersion, _contractVersion);
            // Se le deja leer la respuesta y se corta.
            _ = Task.Delay(500).ContinueWith(_ => connection.Rpc.Dispose(), TaskScheduler.Default);
        }
        return new HandshakeReply(accepted, _contractVersion, _moduleId, Environment.ProcessId);
    }

    /// <summary>Notificación a todos los clientes aceptados. Uno que se cortó a mitad no impide llegar a los demás.</summary>
    public async Task NotifyAsync(string method, object? argument)
    {
        foreach (var c in _connections.Keys)
        {
            if (!c.Accepted) continue;
            try
            {
                await c.Rpc.NotifyAsync(method, argument);
            }
            catch (Exception e) when (e is ConnectionLostException or ObjectDisposedException or IOException)
            {
                // se va a desconectar sola
            }
        }
    }

    public Task NotifyProgressAsync(ProgressNotification progress) => NotifyAsync(RpcMethodNames.Progress, progress);

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_acceptLoop is not null)
        {
            try { await _acceptLoop; }
            catch (Exception e) { _log.LogDebug(e, "Al cerrar el pipe {Pipe}", _pipeName); }
        }
        foreach (var c in _connections.Keys) c.Rpc.Dispose();
        _connections.Clear();
        _cts.Dispose();
    }

    private sealed class Connection(JsonRpc rpc)
    {
        public JsonRpc Rpc { get; } = rpc;
        public volatile bool Accepted;
        public string? ClientName { get; set; }
    }
}
