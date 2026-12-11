using System.IO.Pipes;
using System.Text;
using Koma.Hosting.Ipc;

namespace Koma.Hosting;

/// <summary>
/// Un solo shell: con varios archivos elegidos, el Explorador abre un proceso por cada uno; los que
/// llegan después mandan sus argumentos al primero por un pipe solo del usuario actual y se cierran antes de cargar
/// WPF. El mutex <c>Koma.SingleInstance</c> es solo del shell; los módulos tienen el suyo y los lectores, ninguno.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    public const string DefaultMutexName = @"Local\Koma.SingleInstance";

    private readonly Mutex _mutex;
    private readonly string _pipeName;
    private readonly CancellationTokenSource _cts = new();
    private readonly int _ownerThread;

    public SingleInstance() : this(DefaultMutexName, PipeNames.Shell)
    {
    }

    /// <summary>Con otros nombres (pruebas).</summary>
    internal SingleInstance(string mutexName, string pipeName)
    {
        _pipeName = pipeName;
        _mutex = new Mutex(true, mutexName, out var first);
        IsFirst = first;
        _ownerThread = Environment.CurrentManagedThreadId;
    }

    public bool IsFirst { get; }

    public string PipeName => _pipeName;

    /// <summary>Manda los argumentos al shell que ya está abierto. false si no responde (entonces se abre otro).</summary>
    public static bool Send(IReadOnlyList<string> args) => Send(PipeNames.Shell, args);

    internal static bool Send(string pipeName, IReadOnlyList<string> args)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                using var pipe = PipeNames.CreateClient(pipeName, PipeDirection.Out);
                pipe.Connect(250);
                var bytes = Encoding.UTF8.GetBytes(string.Join('\n', args));
                pipe.Write(bytes);
                pipe.Flush();
                return true;
            }
            catch (Exception e) when (e is TimeoutException or IOException)
            {
                Thread.Sleep(150); // el primero aún está arrancando
            }
        }
        return false;
    }

    /// <summary>Escucha lo que mandan los demás (en segundo plano) y lo entrega a <paramref name="received"/>.</summary>
    public void Listen(Action<string[]> received)
    {
        _ = Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    await using var pipe = PipeNames.CreateServer(_pipeName, PipeDirection.In);
                    await pipe.WaitForConnectionAsync(_cts.Token);
                    using var ms = new MemoryStream();
                    await pipe.CopyToAsync(ms, _cts.Token);
                    var text = Encoding.UTF8.GetString(ms.ToArray());
                    if (text.Length > 0) received(text.Split('\n', StringSplitOptions.RemoveEmptyEntries));
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (IOException)
                {
                    // un cliente que se cortó: se sigue escuchando
                }
            }
        });
    }

    public void Dispose()
    {
        _cts.Cancel();
        // El mutex solo se puede soltar desde el hilo que lo tomó; si no, se libera al cerrar el handle.
        if (IsFirst && Environment.CurrentManagedThreadId == _ownerThread) _mutex.ReleaseMutex();
        _mutex.Dispose();
        _cts.Dispose();
    }
}
