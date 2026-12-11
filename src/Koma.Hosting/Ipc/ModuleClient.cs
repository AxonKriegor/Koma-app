using System.Collections.Concurrent;
using Koma.Contracts;
using StreamJsonRpc;

namespace Koma.Hosting.Ipc;

/// <summary>
/// Lado del shell de la conexión con un módulo: proxies tipados de los contratos de <c>Koma.Contracts</c> y las
/// notificaciones de progreso. Es lo que reciben las vistas de cada módulo (<c>IModuleUi.ConfigureViews</c>).
/// </summary>
public interface IModuleClient : IAsyncDisposable
{
    string ModuleId { get; }

    /// <summary>Proceso del módulo al otro lado (lo dice el saludo).</summary>
    int ServerProcessId { get; }

    /// <summary>Contrato base: latido, estado y cierre.</summary>
    IModuleService Module { get; }

    /// <summary>Proxy de otra interfaz del contrato (<c>IMangaService</c>, <c>IEchoService</c>…).</summary>
    T GetService<T>() where T : class;

    event EventHandler<ProgressNotification>? Progress;

    /// <summary>Termina cuando se corta la conexión (el módulo se cerró o se cayó).</summary>
    Task Completion { get; }

    bool IsConnected { get; }
}

/// <summary>Se rechazó la conexión porque el shell y el módulo no tienen la misma versión del contrato.</summary>
public sealed class ContractMismatchException(string moduleId, int localVersion, int remoteVersion)
    : Exception($"El módulo «{moduleId}» tiene la versión {remoteVersion} del contrato y este proceso la {localVersion}.")
{
    public string ModuleId { get; } = moduleId;
    public int LocalVersion { get; } = localVersion;
    public int RemoteVersion { get; } = remoteVersion;
}

public sealed class ModuleClient : IModuleClient
{
    private readonly JsonRpc _rpc;
    private readonly ConcurrentDictionary<Type, object> _proxies = new();

    private ModuleClient(string moduleId, JsonRpc rpc)
    {
        ModuleId = moduleId;
        _rpc = rpc;
    }

    public string ModuleId { get; }
    public int ServerProcessId { get; private set; }
    public IModuleService Module => GetService<IModuleService>();
    public Task Completion => _rpc.Completion;
    public bool IsConnected => !_rpc.IsDisposed && !_rpc.Completion.IsCompleted;

    public event EventHandler<ProgressNotification>? Progress;

    /// <summary>Conecta con el pipe del módulo (<see cref="PipeNames.ForModule"/>) y saluda.</summary>
    /// <exception cref="TimeoutException">Nadie atendió el pipe a tiempo.</exception>
    /// <exception cref="ContractMismatchException">El módulo tiene otra versión del contrato.</exception>
    public static Task<ModuleClient> ConnectAsync(string moduleId, TimeSpan timeout, string clientName = "shell",
        CancellationToken cancellationToken = default) =>
        ConnectAsync(moduleId, PipeNames.ForModule(moduleId), timeout, clientName, ContractInfo.Version, cancellationToken);

    /// <summary>Con un pipe y una versión del contrato concretos (pruebas).</summary>
    internal static async Task<ModuleClient> ConnectAsync(string moduleId, string pipeName, TimeSpan timeout, string clientName,
        int contractVersion, CancellationToken cancellationToken)
    {
        var pipe = PipeNames.CreateClient(pipeName);
        try
        {
            await pipe.ConnectAsync((int)Math.Clamp(timeout.TotalMilliseconds, 1, int.MaxValue), cancellationToken);
        }
        catch
        {
            await pipe.DisposeAsync();
            throw;
        }

        var rpc = new JsonRpc(new HeaderDelimitedMessageHandler(pipe, pipe, new SystemTextJsonFormatter()))
        {
            // Las notificaciones se atienden de a una y en orden (el progreso no llega desordenado).
            SynchronizationContext = new Microsoft.VisualStudio.Threading.NonConcurrentSynchronizationContext(sticky: false),
        };
        var client = new ModuleClient(moduleId, rpc);
        rpc.AddLocalRpcMethod(RpcMethodNames.Progress, new Action<ProgressNotification>(client.OnProgress));
        rpc.StartListening();
        try
        {
            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            handshakeCts.CancelAfter(timeout);
            var reply = await rpc.InvokeWithCancellationAsync<HandshakeReply>(RpcMethodNames.Handshake,
                [new HandshakeRequest(contractVersion, clientName, Environment.ProcessId)], handshakeCts.Token);
            if (!reply.Accepted || reply.ContractVersion != contractVersion)
                throw new ContractMismatchException(moduleId, contractVersion, reply.ContractVersion);
            client.ServerProcessId = reply.ProcessId;
            return client;
        }
        catch
        {
            rpc.Dispose();
            throw;
        }
    }

    public T GetService<T>() where T : class => (T)_proxies.GetOrAdd(typeof(T), _ => _rpc.Attach<T>());

    private void OnProgress(ProgressNotification progress) => Progress?.Invoke(this, progress);

    public ValueTask DisposeAsync()
    {
        _rpc.Dispose();
        return ValueTask.CompletedTask;
    }
}
