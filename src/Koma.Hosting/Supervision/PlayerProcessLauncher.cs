using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Koma.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Koma.Hosting.Supervision;

/// <summary>
/// <see cref="IVideoPlayerLauncher"/> del shell: una ventana del reproductor por proceso (<c>Koma.exe --player &lt;episodio&gt;</c>),
/// dentro del Job Object como el lector. Un vídeo dañado tumba solo esa ventana.
/// </summary>
public sealed class PlayerProcessLauncher(string exePath, string? dataDirectory, JobObject? job, ILogger? logger = null) : IVideoPlayerLauncher
{
    private readonly ILogger _log = logger ?? NullLogger.Instance;

    /// <summary>Los argumentos de <c>Koma.exe</c> para abrir el episodio (con la misma carpeta de datos).</summary>
    public static IReadOnlyList<string> Arguments(int episodeId, string? dataDirectory)
    {
        var list = new List<string> { LaunchOptions.PlayerArg, episodeId.ToString(CultureInfo.InvariantCulture) };
        if (dataDirectory is not null) list.AddRange([LaunchOptions.DataDirArg, dataDirectory]);
        return list;
    }

    public Task OpenAsync(int episodeId, CancellationToken cancellationToken = default)
    {
        var psi = new ProcessStartInfo(exePath) { UseShellExecute = false };
        foreach (var a in Arguments(episodeId, dataDirectory)) psi.ArgumentList.Add(a);
        psi.Environment["DOTNET_gcServer"] = "0";
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("No se pudo abrir el reproductor.");
        if (job is not null)
        {
            try { job.Assign(process); }
            catch (Win32Exception e) { _log.LogWarning(e, "El reproductor (pid {Pid}) quedó fuera del Job Object", process.Id); }
        }
        _log.LogInformation("Reproductor abierto: pid {Pid}, episodio {Episode}", process.Id, episodeId);
        return Task.CompletedTask;
    }
}
