using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Koma.Hosting.Supervision;

/// <summary>
/// Lanza un programa externo fuera del Job Object de Koma (R-18): el reproductor que abre el módulo Series
/// es del usuario y no tiene que cerrarse cuando se cierra Koma. Usa <c>CreateProcess</c> con
/// CREATE_BREAKAWAY_FROM_JOB (el job del shell lleva BREAKAWAY_OK) y prioridad normal (el módulo corre por debajo de lo
/// normal y el vídeo daría tirones). Si un job de fuera (otro programa que lanzó Koma) no deja salir, se lanza igual,
/// dentro, y se avisa con <see cref="DetachedStart.BrokeAway"/> = false.
/// </summary>
public static class DetachedProcess
{
    /// <summary>Lanza <paramref name="executable"/> con sus argumentos (cada uno se entrecomilla como espera Windows).</summary>
    /// <exception cref="Win32Exception">El programa no existe o no se pudo lanzar.</exception>
    public static DetachedStart Start(string executable, IReadOnlyList<string> arguments, string? workingDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        var commandLine = BuildCommandLine(executable, arguments);
        var directory = string.IsNullOrEmpty(workingDirectory) ? null : workingDirectory;
        const uint baseFlags = NativeMethods.CREATE_UNICODE_ENVIRONMENT | NativeMethods.NORMAL_PRIORITY_CLASS;
        if (TryCreate(executable, commandLine, baseFlags | NativeMethods.CREATE_BREAKAWAY_FROM_JOB, directory, out var info, out var error))
            return Wrap(info, brokeAway: true);
        // ACCESS_DENIED: estamos en un job (de otro programa) que no permite salir. Mejor abrirlo dentro que no abrirlo.
        if (error == NativeMethods.ERROR_ACCESS_DENIED && TryCreate(executable, commandLine, baseFlags, directory, out info, out error))
            return Wrap(info, brokeAway: false);
        throw new Win32Exception(error, $"No se pudo lanzar «{executable}».");
    }

    private static bool TryCreate(string executable, string commandLine, uint flags, string? directory, out NativeMethods.PROCESS_INFORMATION info, out int error)
    {
        var startup = new NativeMethods.STARTUPINFO { cb = Marshal.SizeOf<NativeMethods.STARTUPINFO>() };
        // CreateProcessW puede escribir en la línea de órdenes: va en un búfer propio terminado en nulo.
        var buffer = new char[commandLine.Length + 1];
        commandLine.CopyTo(0, buffer, 0, commandLine.Length);
        var ok = NativeMethods.CreateProcessW(executable, buffer, IntPtr.Zero, IntPtr.Zero, false, flags, IntPtr.Zero, directory, ref startup, out info);
        error = ok ? 0 : Marshal.GetLastWin32Error();
        return ok;
    }

    private static DetachedStart Wrap(NativeMethods.PROCESS_INFORMATION info, bool brokeAway)
    {
        try
        {
            // Mientras tengamos su handle, el pid no se puede reutilizar: Process abre el suyo antes de soltar el nuestro.
            var process = Process.GetProcessById(info.dwProcessId);
            _ = process.SafeHandle;
            return new DetachedStart(process, brokeAway);
        }
        finally
        {
            NativeMethods.CloseHandle(info.hThread);
            NativeMethods.CloseHandle(info.hProcess);
        }
    }

    /// <summary>La línea de órdenes de Windows: el programa y cada argumento entrecomillados según las reglas de CommandLineToArgvW.</summary>
    public static string BuildCommandLine(string executable, IReadOnlyList<string> arguments)
    {
        var sb = new StringBuilder();
        // El nombre del programa no admite barras invertidas escapadas: solo comillas alrededor.
        sb.Append('"').Append(executable.Replace("\"", "", StringComparison.Ordinal)).Append('"');
        foreach (var a in arguments)
        {
            sb.Append(' ');
            AppendQuoted(sb, a);
        }
        return sb.ToString();
    }

    private static void AppendQuoted(StringBuilder sb, string argument)
    {
        if (argument.Length > 0 && argument.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0)
        {
            sb.Append(argument);
            return;
        }
        sb.Append('"');
        var backslashes = 0;
        foreach (var c in argument)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }
            // Las barras antes de una comilla se duplican y la comilla se escapa.
            if (c == '"') sb.Append('\\', backslashes * 2 + 1);
            else sb.Append('\\', backslashes);
            backslashes = 0;
            sb.Append(c);
        }
        // Las del final van antes de la comilla de cierre: también se duplican.
        sb.Append('\\', backslashes * 2).Append('"');
    }
}

/// <summary>El proceso lanzado y si quedó fuera del Job Object de Koma.</summary>
public sealed record DetachedStart(Process Process, bool BrokeAway);
