using System.ComponentModel;
using System.Diagnostics;
using Koma.Hosting.Ipc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Koma.Hosting.Supervision;

/// <summary>CPU acumulada y memoria de un proceso en un momento dado.</summary>
public readonly record struct ProcessSample(TimeSpan TotalProcessorTime, long WorkingSetBytes, long PrivateBytes);

/// <summary>Un proceso de módulo visto por el supervisor (el real o uno falso en las pruebas).</summary>
public interface IModuleProcess : IDisposable
{
    int Id { get; }
    bool HasExited { get; }

    /// <summary>null mientras sigue vivo.</summary>
    int? ExitCode { get; }

    Task WaitForExitAsync(CancellationToken cancellationToken = default);

    /// <summary>Lo termina de golpe (TerminateProcess, código −1).</summary>
    void Kill();

    /// <summary>null si ya terminó.</summary>
    ProcessSample? Sample();
}

/// <summary>Arranca el proceso de un módulo.</summary>
public interface IModuleProcessLauncher
{
    IModuleProcess Start(ModulePolicy policy);
}

/// <summary>Conecta con el pipe de un proceso recién lanzado (reintenta hasta que lo abre o se cierra).</summary>
public interface IModuleConnector
{
    Task<IModuleClient> ConnectAsync(ModulePolicy policy, IModuleProcess process, CancellationToken cancellationToken);
}

/// <summary>El módulo no llegó a atender su pipe.</summary>
public sealed class ModuleStartException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Lanza <c>Koma.exe --module &lt;id&gt; --data-dir …</c> (el mismo exe que el shell, como los ayudantes de
/// PDF), lo mete en el Job Object y le aplica su prioridad, el modo eficiencia y el tipo de GC.
/// </summary>
public sealed class ProcessModuleLauncher(string exePath, string? dataDirectory, JobObject? job, ILogger? logger = null) : IModuleProcessLauncher
{
    private readonly ILogger _log = logger ?? NullLogger.Instance;

    public IModuleProcess Start(ModulePolicy policy)
    {
        var psi = new ProcessStartInfo(exePath) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in LaunchOptions.ForModule(policy.ModuleId, dataDirectory, policy.IdleTimeout)) psi.ArgumentList.Add(a);
        psi.Environment["DOTNET_gcServer"] = policy.ServerGc ? "1" : "0";
        var process = Process.Start(psi) ?? throw new ModuleStartException($"No se pudo lanzar el módulo {policy.ModuleId}.");
        // Lo antes posible: lo que este proceso lance después (ayudantes de PDF) ya nace dentro del job.
        if (job is not null)
        {
            try { job.Assign(process); }
            catch (Win32Exception e) { _log.LogWarning(e, "El módulo {Module} (pid {Pid}) quedó fuera del Job Object", policy.ModuleId, process.Id); }
        }
        try
        {
            process.PriorityClass = policy.Priority;
            if (policy.EcoQoS && !ProcessTuning.TryEnableEcoQoS(process))
                _log.LogInformation("Modo eficiencia no disponible para {Module}", policy.ModuleId);
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException)
        {
            _log.LogWarning(e, "No se pudo ajustar la prioridad de {Module}", policy.ModuleId);
        }
        _log.LogInformation("Lanzado {Module}: pid {Pid}, prioridad {Priority}", policy.ModuleId, process.Id, policy.PriorityText);
        return new SystemModuleProcess(process);
    }
}

internal sealed class SystemModuleProcess(Process process) : IModuleProcess
{
    public int Id { get; } = process.Id;
    public bool HasExited => process.HasExited;
    public int? ExitCode => process.HasExited ? process.ExitCode : null;
    public Process Process => process;

    public Task WaitForExitAsync(CancellationToken cancellationToken = default) => process.WaitForExitAsync(cancellationToken);

    public void Kill()
    {
        try { process.Kill(entireProcessTree: true); }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or NotSupportedException) { /* ya había terminado */ }
    }

    public ProcessSample? Sample()
    {
        try
        {
            process.Refresh();
            if (process.HasExited) return null;
            return new ProcessSample(process.TotalProcessorTime, process.WorkingSet64, process.PrivateMemorySize64);
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }

    public void Dispose() => process.Dispose();
}

/// <summary>
/// Conecta con el pipe del módulo reintentando mientras arranca. Comprueba que quien atiende sea el proceso recién
/// lanzado (por el pid del saludo) y no otra copia que siguiera viva.
/// </summary>
public sealed class PipeModuleConnector(string clientName = "shell") : IModuleConnector
{
    public async Task<IModuleClient> ConnectAsync(ModulePolicy policy, IModuleProcess process, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (process.HasExited)
                throw new ModuleStartException($"El módulo {policy.ModuleId} se cerró al arrancar (código {process.ExitCode}).");
            ModuleClient client;
            try
            {
                client = await ModuleClient.ConnectAsync(policy.ModuleId, TimeSpan.FromMilliseconds(500), clientName, cancellationToken);
            }
            catch (TimeoutException)
            {
                continue;
            }
            catch (IOException)
            {
                await Task.Delay(100, cancellationToken);
                continue;
            }
            if (client.ServerProcessId == process.Id) return client;
            await client.DisposeAsync();
            await Task.Delay(200, cancellationToken);
        }
    }
}

/// <summary>Porcentaje de CPU de un proceso entre dos muestras (100 % = todos los núcleos ocupados).</summary>
public sealed class CpuMeter
{
    private TimeSpan _lastCpu;
    private DateTimeOffset _lastTime;
    private bool _hasLast;

    public double? Percent { get; private set; }

    public double? Update(TimeSpan totalProcessorTime, DateTimeOffset now)
    {
        if (_hasLast && now > _lastTime)
        {
            var wall = (now - _lastTime).TotalMilliseconds * Environment.ProcessorCount;
            Percent = Math.Clamp((totalProcessorTime - _lastCpu).TotalMilliseconds / wall * 100, 0, 100);
        }
        _lastCpu = totalProcessorTime;
        _lastTime = now;
        _hasLast = true;
        return Percent;
    }

    public void Reset()
    {
        _hasLast = false;
        Percent = null;
    }
}
