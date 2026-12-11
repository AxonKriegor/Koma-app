using System.ComponentModel;
using System.Diagnostics;
using Koma.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Koma.Hosting.Supervision;

/// <summary>
/// <see cref="IReaderLauncher"/> del shell: una ventana del lector por proceso (<c>Koma.exe --reader …</c>), sin límite
/// de instancias y dentro del Job Object. Un CBZ dañado tumba solo esa ventana.
/// </summary>
public sealed class ReaderProcessLauncher(string exePath, string? dataDirectory, JobObject? job, ILogger? logger = null) : IReaderLauncher
{
    private readonly ILogger _log = logger ?? NullLogger.Instance;

    public Task OpenAsync(ReadRequest request, CancellationToken cancellationToken = default)
    {
        var psi = new ProcessStartInfo(exePath) { UseShellExecute = false };
        psi.ArgumentList.Add(LaunchOptions.ReaderArg);
        psi.ArgumentList.Add(ReaderArgument.Format(request));
        if (dataDirectory is not null)
        {
            psi.ArgumentList.Add(LaunchOptions.DataDirArg);
            psi.ArgumentList.Add(dataDirectory);
        }
        psi.Environment["DOTNET_gcServer"] = "0";
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("No se pudo abrir el lector.");
        if (job is not null)
        {
            try { job.Assign(process); }
            catch (Win32Exception e) { _log.LogWarning(e, "El lector (pid {Pid}) quedó fuera del Job Object", process.Id); }
        }
        _log.LogInformation("Lector abierto: pid {Pid}, {Request}", process.Id, request);
        return Task.CompletedTask;
    }
}
