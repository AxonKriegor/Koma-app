using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Koma.Hosting.Supervision;

/// <summary>
/// Job Object con KILL_ON_JOB_CLOSE: los procesos que se le asignan (y los que ellos lancen después) mueren cuando
/// se cierra el último handle del job, o sea, cuando el shell termina aunque sea de golpe. Así no quedan módulos
/// huérfanos.
/// </summary>
/// <remarks>
/// Lleva también BREAKAWAY_OK (R-18): un programa externo que lance un módulo a propósito fuera del job
/// (<see cref="DetachedProcess"/>, p. ej. el reproductor externo desde Series) no muere al cerrar Koma. Lo que se lanza de forma normal
/// (ayudantes de PDF, lectores) sigue naciendo dentro.
/// </remarks>
public sealed class JobObject : IDisposable
{
    private readonly SafeJobHandle _handle;

    /// <summary>Los límites con los que se crea: matar al cerrar y permitir salir a propósito.</summary>
    public const uint LimitFlags = NativeMethods.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | NativeMethods.JOB_OBJECT_LIMIT_BREAKAWAY_OK;

    public JobObject() : this(LimitFlags) { }

    /// <param name="limitFlags">JOB_OBJECT_LIMIT_* (las pruebas crean jobs sin KILL_ON_JOB_CLOSE).</param>
    internal JobObject(uint limitFlags)
    {
        _handle = NativeMethods.CreateJobObjectW(IntPtr.Zero, null);
        if (_handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), "No se pudo crear el Job Object.");
        var info = new NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new NativeMethods.JOBOBJECT_BASIC_LIMIT_INFORMATION
            {
                LimitFlags = limitFlags,
            },
        };
        if (!NativeMethods.SetInformationJobObject(_handle, NativeMethods.JobObjectExtendedLimitInformation, ref info,
                (uint)Marshal.SizeOf<NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
        {
            var error = Marshal.GetLastWin32Error();
            _handle.Dispose();
            throw new Win32Exception(error, "No se pudo configurar el Job Object.");
        }
    }

    public void Assign(Process process)
    {
        if (!NativeMethods.AssignProcessToJobObject(_handle, process.SafeHandle))
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"No se pudo meter el proceso {process.Id} en el Job Object.");
    }

    public bool Contains(Process process) =>
        NativeMethods.IsProcessInJob(process.SafeHandle, _handle, out var result) && result;

    /// <summary>Los JOB_OBJECT_LIMIT_* que tiene ahora el job.</summary>
    public uint QueryLimitFlags()
    {
        if (!NativeMethods.QueryInformationJobObject(_handle, NativeMethods.JobObjectExtendedLimitInformation, out var info,
                (uint)Marshal.SizeOf<NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>(), IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "No se pudo leer el Job Object.");
        return info.BasicLimitInformation.LimitFlags;
    }

    /// <summary>Mete en el job al proceso actual (solo para las pruebas: no se puede deshacer).</summary>
    internal void AssignCurrentProcess()
    {
        using var self = Process.GetCurrentProcess();
        Assign(self);
    }

    public void Dispose() => _handle.Dispose();
}

/// <summary>Ajustes de un proceso que .NET no expone: el modo eficiencia (EcoQoS) de Windows 11.</summary>
public static class ProcessTuning
{
    /// <summary>
    /// Modo eficiencia: Windows pone el proceso en los núcleos de eficiencia y a menor frecuencia
    /// (<c>SetProcessInformation(ProcessPowerThrottling)</c> con EXECUTION_SPEED). En el Administrador de tareas sale
    /// la hoja verde. false si el sistema no lo admite (Windows 10 antiguo).
    /// </summary>
    public static bool TryEnableEcoQoS(Process process)
    {
        var state = new NativeMethods.PROCESS_POWER_THROTTLING_STATE
        {
            Version = NativeMethods.PROCESS_POWER_THROTTLING_CURRENT_VERSION,
            ControlMask = NativeMethods.PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
            StateMask = NativeMethods.PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
        };
        return NativeMethods.SetProcessInformation(process.SafeHandle, NativeMethods.ProcessPowerThrottling, ref state,
            (uint)Marshal.SizeOf<NativeMethods.PROCESS_POWER_THROTTLING_STATE>());
    }

    /// <summary>¿Tiene el proceso el modo eficiencia activado?</summary>
    public static bool IsEcoQoS(Process process)
    {
        var state = new NativeMethods.PROCESS_POWER_THROTTLING_STATE { Version = NativeMethods.PROCESS_POWER_THROTTLING_CURRENT_VERSION };
        return NativeMethods.GetProcessInformation(process.SafeHandle, NativeMethods.ProcessPowerThrottling, ref state,
                   (uint)Marshal.SizeOf<NativeMethods.PROCESS_POWER_THROTTLING_STATE>())
               && (state.StateMask & NativeMethods.PROCESS_POWER_THROTTLING_EXECUTION_SPEED) != 0;
    }
}

internal sealed class SafeJobHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
{
    protected override bool ReleaseHandle() => NativeMethods.CloseHandle(handle);
}

internal static class NativeMethods
{
    public const int JobObjectExtendedLimitInformation = 9;
    public const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;
    public const uint JOB_OBJECT_LIMIT_BREAKAWAY_OK = 0x800;

    public const uint CREATE_UNICODE_ENVIRONMENT = 0x400;
    public const uint CREATE_BREAKAWAY_FROM_JOB = 0x01000000;
    public const uint NORMAL_PRIORITY_CLASS = 0x20;
    public const int ERROR_ACCESS_DENIED = 5;

    public const int ProcessPowerThrottling = 4;
    public const uint PROCESS_POWER_THROTTLING_CURRENT_VERSION = 1;
    public const uint PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    public struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PROCESS_POWER_THROTTLING_STATE
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern SafeJobHandle CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetInformationJobObject(SafeJobHandle hJob, int infoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool QueryInformationJobObject(SafeJobHandle hJob, int infoClass, out JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, uint length, IntPtr returnLength);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct STARTUPINFO
    {
        public int cb;
        public IntPtr lpReserved;
        public IntPtr lpDesktop;
        public IntPtr lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CreateProcessW(string? lpApplicationName, [In, Out] char[] lpCommandLine, IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles, uint dwCreationFlags, IntPtr lpEnvironment,
        string? lpCurrentDirectory, ref STARTUPINFO lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool AssignProcessToJobObject(SafeJobHandle hJob, SafeProcessHandle hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsProcessInJob(SafeProcessHandle hProcess, SafeJobHandle hJob, [MarshalAs(UnmanagedType.Bool)] out bool result);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetProcessInformation(SafeProcessHandle hProcess, int infoClass, ref PROCESS_POWER_THROTTLING_STATE info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetProcessInformation(SafeProcessHandle hProcess, int infoClass, ref PROCESS_POWER_THROTTLING_STATE info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CloseHandle(IntPtr handle);
}
