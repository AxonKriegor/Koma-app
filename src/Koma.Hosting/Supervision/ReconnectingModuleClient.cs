using System.Collections.Concurrent;
using System.Reflection;
using Koma.Contracts;
using Koma.Hosting.Ipc;
using StreamJsonRpc;

namespace Koma.Hosting.Supervision;

/// <summary>De dónde saca un cliente el proxy que se reconecta: el <see cref="Supervisor"/> (o un falso en las pruebas).</summary>
public interface IModuleClientSource
{
    /// <summary>El cliente del módulo, arrancándolo o adelantando su reinicio si hace falta.</summary>
    Task<IModuleClient> GetClientAsync(string moduleId, CancellationToken cancellationToken = default);

    /// <summary>El módulo volvió a arrancar tras una caída o un reinicio pedido: el cliente anterior ya no sirve.</summary>
    event EventHandler<ModuleEvent>? ModuleRestarted;
}

/// <summary>
/// Cliente de un módulo para las vistas del shell que sobrevive a los reinicios del módulo: cuando el supervisor avisa de
/// que lo reinició (<see cref="IModuleClientSource.ModuleRestarted"/>), o cuando una llamada falla porque se cortó la
/// conexión, vuelve a pedir el cliente (<see cref="IModuleClientSource.GetClientAsync"/>) y repite la llamada, hasta
/// <see cref="MaxAttempts"/> intentos. Las notificaciones de progreso siguen llegando por el mismo evento, venga del
/// proceso que venga. Los proxies de <see cref="GetService{T}"/> hacen lo mismo en cada método.
/// </summary>
/// <remarks>
/// Si la conexión se corta a mitad de una llamada no se sabe si el módulo llegó a hacerla: los contratos tienen que ser
/// idempotentes (encolar por id, marcar como leído…) o la vista debe usar <see cref="InvokeAsync{TService}"/> con un solo
/// intento. Los clientes son del supervisor: este objeto nunca los cierra.
/// </remarks>
public sealed class ReconnectingModuleClient : IModuleClient
{
    private readonly IModuleClientSource _source;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<Type, object> _proxies = new();
    private readonly CancellationTokenSource _disposed = new();
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IModuleClient? _current;
    private bool _everConnected;

    /// <param name="maxAttempts">Intentos de cada llamada (el primero más los reintentos tras una desconexión), de 1 a 10.</param>
    public ReconnectingModuleClient(IModuleClientSource source, string moduleId, int maxAttempts = 3)
    {
        _source = source;
        ModuleId = moduleId;
        MaxAttempts = Math.Clamp(maxAttempts, 1, 10);
        _source.ModuleRestarted += OnModuleRestarted;
    }

    public string ModuleId { get; }

    public int MaxAttempts { get; }

    /// <summary>Proceso del módulo con el que habla ahora (0 si todavía no se conectó).</summary>
    public int ServerProcessId => Volatile.Read(ref _current)?.ServerProcessId ?? 0;

    public IModuleService Module => GetService<IModuleService>();

    public bool IsConnected => Volatile.Read(ref _current) is { IsConnected: true };

    /// <summary>Solo termina al desechar este objeto: una caída del módulo no lo cierra.</summary>
    public Task Completion => _completion.Task;

    public event EventHandler<ProgressNotification>? Progress;

    /// <summary>Se conectó a un proceso nuevo del módulo (no se avisa la primera conexión).</summary>
    public event EventHandler<IModuleClient>? Reconnected;

    /// <summary>Proxy de <typeparamref name="T"/> que se reconecta en cada llamada (solo métodos que devuelven Task o Task&lt;T&gt;).</summary>
    public T GetService<T>() where T : class =>
        (T)_proxies.GetOrAdd(typeof(T), _ => ReconnectingProxy<T>.Create(this));

    /// <summary>El cliente conectado ahora, o uno nuevo del supervisor si el anterior se cortó.</summary>
    public async Task<IModuleClient> GetClientAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed.IsCancellationRequested, this);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_current is { IsConnected: true } ready) return ready;
            var fresh = await _source.GetClientAsync(ModuleId, cancellationToken);
            Attach(fresh);
            return fresh;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Llama al servicio y, si se cortó la conexión, se reconecta y repite (hasta <see cref="MaxAttempts"/>).</summary>
    public async Task<TResult> InvokeAsync<TService, TResult>(Func<TService, Task<TResult>> call, CancellationToken cancellationToken = default)
        where TService : class
    {
        for (var attempt = 1; ; attempt++)
        {
            var client = await GetClientAsync(cancellationToken);
            try
            {
                return await call(client.GetService<TService>());
            }
            catch (Exception e) when (attempt < MaxAttempts && IsDisconnection(e, client, cancellationToken))
            {
                await DropAsync(client);
            }
        }
    }

    /// <inheritdoc cref="InvokeAsync{TService, TResult}"/>
    /// <param name="call">La llamada.</param>
    /// <param name="cancellationToken">Cancela la espera del cliente y la llamada.</param>
    /// <param name="retry">false = un solo intento (llamadas que no se pueden repetir sin riesgo).</param>
    public async Task InvokeAsync<TService>(Func<TService, Task> call, CancellationToken cancellationToken = default, bool retry = true)
        where TService : class
    {
        var max = retry ? MaxAttempts : 1;
        for (var attempt = 1; ; attempt++)
        {
            var client = await GetClientAsync(cancellationToken);
            try
            {
                await call(client.GetService<TService>());
                return;
            }
            catch (Exception e) when (attempt < max && IsDisconnection(e, client, cancellationToken))
            {
                await DropAsync(client);
            }
        }
    }

    /// <summary>¿Falló por la conexión (y no por el propio servicio ni porque se canceló)?</summary>
    internal static bool IsDisconnection(Exception e, IModuleClient client, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return false;
        if (e is ConnectionLostException or ObjectDisposedException) return true;
        // Un error del módulo llega como RemoteInvocationException con la conexión viva: no se repite.
        return e is not RemoteInvocationException && !client.IsConnected;
    }

    private async Task DropAsync(IModuleClient client)
    {
        await _gate.WaitAsync();
        try
        {
            if (ReferenceEquals(_current, client)) Detach();
        }
        finally
        {
            _gate.Release();
        }
    }

    private void OnModuleRestarted(object? sender, ModuleEvent e)
    {
        if (e.ModuleId != ModuleId || _disposed.IsCancellationRequested) return;
        // Solo si alguien lo estaba usando: un módulo al que nadie mira no se vuelve a conectar por esto.
        if (Volatile.Read(ref _current) is null && Progress is null) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await _gate.WaitAsync(_disposed.Token);
                try
                {
                    Detach();
                }
                finally
                {
                    _gate.Release();
                }
                await GetClientAsync(_disposed.Token);
            }
            catch (Exception)
            {
                // Sin cliente por ahora: la próxima llamada lo vuelve a intentar.
            }
        });
    }

    /// <summary>Con <see cref="_gate"/> tomado.</summary>
    private void Attach(IModuleClient client)
    {
        Detach();
        client.Progress += OnProgress;
        Volatile.Write(ref _current, client);
        var again = _everConnected;
        _everConnected = true;
        if (again) Reconnected?.Invoke(this, client);
    }

    /// <summary>Con <see cref="_gate"/> tomado.</summary>
    private void Detach()
    {
        var old = Volatile.Read(ref _current);
        if (old is null) return;
        old.Progress -= OnProgress;
        Volatile.Write(ref _current, null);
    }

    private void OnProgress(object? sender, ProgressNotification progress) => Progress?.Invoke(this, progress);

    public ValueTask DisposeAsync()
    {
        if (_disposed.IsCancellationRequested) return ValueTask.CompletedTask;
        _source.ModuleRestarted -= OnModuleRestarted;
        _disposed.Cancel();
        var old = Volatile.Read(ref _current);
        if (old is not null) old.Progress -= OnProgress;
        Volatile.Write(ref _current, null);
        _completion.TrySetResult();
        return ValueTask.CompletedTask;
    }
}

/// <summary>Proxy de un contrato que pasa cada llamada por <see cref="ReconnectingModuleClient.InvokeAsync{TService, TResult}"/>.</summary>
internal class ReconnectingProxy<T> : DispatchProxy where T : class
{
    private static readonly ConcurrentDictionary<MethodInfo, Func<ReconnectingProxy<T>, object?[]?, object?>> Calls = new();
    private static readonly MethodInfo TypedCall = typeof(ReconnectingProxy<T>).GetMethod(nameof(CallTyped), BindingFlags.NonPublic | BindingFlags.Instance)!;

    private ReconnectingModuleClient? _owner;

    internal static T Create(ReconnectingModuleClient owner)
    {
        var proxy = Create<T, ReconnectingProxy<T>>();
        ((ReconnectingProxy<T>)(object)proxy)._owner = owner;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        return Calls.GetOrAdd(targetMethod, Build)(this, args);
    }

    private static Func<ReconnectingProxy<T>, object?[]?, object?> Build(MethodInfo method)
    {
        var type = method.ReturnType;
        if (type == typeof(Task)) return (proxy, args) => proxy.CallVoid(method, args);
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))
        {
            var typed = TypedCall.MakeGenericMethod(type.GetGenericArguments()[0]);
            return (proxy, args) => typed.Invoke(proxy, [method, args]);
        }
        return (_, _) => throw new NotSupportedException($"{typeof(T).Name}.{method.Name}: solo se admiten métodos que devuelven Task o Task<T>.");
    }

    private Task CallVoid(MethodInfo method, object?[]? args) =>
        _owner!.InvokeAsync<T>(service => Call<Task>(method, service, args), TokenOf(args));

    private Task<TResult> CallTyped<TResult>(MethodInfo method, object?[]? args) =>
        _owner!.InvokeAsync<T, TResult>(service => Call<Task<TResult>>(method, service, args), TokenOf(args));

    /// <summary>Llama al proxy real; si lanza al instante (conexión cerrada), la excepción va dentro de la tarea.</summary>
    private static TTask Call<TTask>(MethodInfo method, T service, object?[]? args) where TTask : Task
    {
        try
        {
            return (TTask)method.Invoke(service, args)!;
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
    }

    private static CancellationToken TokenOf(object?[]? args) =>
        args?.OfType<CancellationToken>().FirstOrDefault() ?? default;
}
