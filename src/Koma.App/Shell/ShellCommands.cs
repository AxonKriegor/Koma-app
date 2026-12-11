using System.Diagnostics;
using System.IO;
using Serilog;

namespace Koma.App.Shell;

/// <summary>Acciones del sistema que usan varias pantallas.</summary>
internal static class ShellCommands
{
    /// <summary>Abre la carpeta en el Explorador (la crea si todavía no existe).</summary>
    public static void OpenFolder(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            using var _ = Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { folder }, UseShellExecute = false });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Log.Warning(e, "No se pudo abrir {Folder}", folder);
        }
    }

    /// <summary>Abre un archivo con su programa (un .txt, con el Bloc de notas).</summary>
    public static void OpenFile(string file) => Shell(file);

    /// <summary>Abre una dirección en el navegador.</summary>
    public static void OpenUrl(string url) => Shell(url);

    private static void Shell(string target)
    {
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            Log.Warning(e, "No se pudo abrir {Target}", target);
        }
    }
}
