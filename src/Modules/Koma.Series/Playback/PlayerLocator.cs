using System.Diagnostics;
using Koma.Contracts.Series;
using Microsoft.Win32;

namespace Koma.Series.Playback;

/// <summary>Busca reproductores instalados (registro de Windows y carpetas habituales). Solo lectura.</summary>
public class PlayerLocator
{
    public virtual string? Find(PlayerKind kind) => kind switch
    {
        PlayerKind.Vlc => FirstExisting(
            FromRegistry(RegistryHive.LocalMachine, @"SOFTWARE\VideoLAN\VLC", null),
            FromRegistry(RegistryHive.LocalMachine, @"SOFTWARE\VideoLAN\VLC", "InstallDir", "vlc.exe"),
            FromRegistry(RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\VideoLAN\VLC", null),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "VideoLAN", "VLC", "vlc.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "VideoLAN", "VLC", "vlc.exe")),
        PlayerKind.MpcHc => FirstExisting(
            FromRegistry(RegistryHive.CurrentUser, @"Software\MPC-HC\MPC-HC", "ExePath"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "MPC-HC", "mpc-hc64.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "MPC-HC", "mpc-hc.exe")),
        _ => null,
    };

    private static string? FirstExisting(params string?[] paths) =>
        paths.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p));

    private static string? FromRegistry(RegistryHive hive, string key, string? valueName, string? append = null)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var k = root.OpenSubKey(key);
            if (k?.GetValue(valueName) is not string value || value.Length == 0) return null;
            return append is null ? value : Path.Combine(value, append);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }
}

/// <summary>Proceso del reproductor en ejecución.</summary>
public interface IRunningProcess : IDisposable
{
    /// <summary>Se completa cuando el proceso termina.</summary>
    Task WaitForExitAsync();
}

/// <summary>Abstracción del arranque de procesos para poder probar sin abrir programas reales.</summary>
public interface IProcessLauncher
{
    IRunningProcess Start(string executable, IReadOnlyList<string> arguments);
}

/// <summary>
/// Arranque real: sin pasar por la shell y con cada argumento entrecomillado, así ninguna entrada se interpreta como
/// parte de una línea de comandos. El reproductor es del usuario: se lanza fuera del Job Object de Koma
/// (<see cref="Koma.Hosting.Supervision.DetachedProcess"/>, R-18), así no se cierra con Koma, y con prioridad normal (el
/// módulo corre «por debajo de lo normal» y el vídeo daría tirones).
/// </summary>
public sealed class ProcessLauncher : IProcessLauncher
{
    public IRunningProcess Start(string executable, IReadOnlyList<string> arguments)
    {
        Process process;
        try
        {
            process = Koma.Hosting.Supervision.DetachedProcess.Start(executable, arguments, Path.GetDirectoryName(executable)).Process;
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new InvalidOperationException("El sistema no ha iniciado el proceso.", e);
        }
        return new RunningProcess(process);
    }

    private sealed class RunningProcess(Process process) : IRunningProcess
    {
        public Task WaitForExitAsync() => process.WaitForExitAsync();
        public void Dispose() => process.Dispose();
    }
}
