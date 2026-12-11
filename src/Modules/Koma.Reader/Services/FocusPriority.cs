using System.ComponentModel;
using System.Diagnostics;
using System.Windows;

namespace Koma.Reader.Services;

/// <summary>
/// Prioridad del proceso del lector (arquitectura.md, «Modelo de procesos»): por encima de lo normal mientras su ventana
/// tiene el foco, para pasar página sin tirones aunque el Compresor esté usando todos los núcleos; normal cuando no.
/// </summary>
public static class FocusPriority
{
    public static ProcessPriorityClass For(bool focused) => focused ? ProcessPriorityClass.AboveNormal : ProcessPriorityClass.Normal;

    public static void Attach(Window window)
    {
        window.Activated += (_, _) => Set(For(focused: true));
        window.Deactivated += (_, _) => Set(For(focused: false));
        if (window.IsActive) Set(For(focused: true));
    }

    private static void Set(ProcessPriorityClass priority)
    {
        try
        {
            using var p = Process.GetCurrentProcess();
            if (p.PriorityClass != priority) p.PriorityClass = priority;
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            // sin permiso para cambiarla: sigue en normal
        }
    }
}
