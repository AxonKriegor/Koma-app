using System.Runtime.InteropServices;

namespace Koma.App.Explorer;

/// <summary>
/// El menú de Windows 11 sin nada instalado aparte: el Explorador le pide el menú a Koma.exe misma, que arranca sin
/// ventana con <c>--menu-server</c> (servidor COM fuera de proceso, declarado como «ExeServer» en el paquete sparse
/// <c>Koma-menu.msix</c>) y le entrega <see cref="KomaRootCommand"/>. El proceso termina solo cuando el Explorador soltó
/// todo lo que pidió.
/// </summary>
internal static class MenuServer
{
    private const uint ClsctxLocalServer = 4;
    private const uint RegclsMultipleUse = 1;
    private const int ClassNoAggregation = unchecked((int)0x80040110);

    private static readonly List<WeakReference> Live = [];
    private static long _lastCall = Environment.TickCount64;
    private static int _locks;

    /// <summary>
    /// Desde <c>Program.Main</c>, con lo que va detrás de <c>--menu-server</c> (COM agrega «-Embedding»). Las pruebas pasan
    /// «{clsid} segundos»: otra clase que la del menú instalado (para no cruzarse con él) y otra espera.
    /// </summary>
    public static int RunFromArgs(IReadOnlyList<string> args)
    {
        var rest = args.Where(a => !a.StartsWith('-') && !a.StartsWith('/')).ToList();
        var clsid = rest.Count > 0 && Guid.TryParse(rest[0], out var g) ? g : typeof(KomaRootCommand).GUID;
        var idle = rest.Count > 1 && int.TryParse(rest[1], out var s) && s > 0 ? TimeSpan.FromSeconds(s) : TimeSpan.FromSeconds(20);
        return Run(clsid, idle);
    }

    /// <summary>Hubo una llamada del Explorador.</summary>
    public static void Touch() => Volatile.Write(ref _lastCall, Environment.TickCount64);

    /// <summary>Anota un objeto entregado al Explorador: mientras lo tenga, el proceso sigue.</summary>
    public static T Track<T>(T o) where T : class
    {
        lock (Live) Live.Add(new WeakReference(o));
        return o;
    }

    /// <summary>Un trabajo propio en curso (mandar rutas al shell): el proceso no termina hasta <see cref="EndWork"/>.</summary>
    public static void BeginWork()
    {
        Touch();
        Interlocked.Increment(ref _locks);
    }

    public static void EndWork()
    {
        Touch();
        Interlocked.Decrement(ref _locks);
    }

    /// <param name="clsid">El de la clase que se ofrece.</param>
    /// <param name="idle">Sin llamadas ni objetos en uso durante este tiempo, termina.</param>
    public static int Run(Guid clsid, TimeSpan idle)
    {
        var result = 0;
        // Apartamento multihilo: las llamadas llegan por los hilos de COM, sin bucle de mensajes.
        var thread = new Thread(() =>
        {
            _ = CoInitializeEx(IntPtr.Zero, 0 /* COINIT_MULTITHREADED */);
            var hr = CoRegisterClassObject(ref clsid, new Factory(), ClsctxLocalServer, RegclsMultipleUse, out var cookie);
            if (hr < 0)
            {
                result = hr;
                return;
            }
            try
            {
                while (!Idle(idle)) Thread.Sleep(1000);
            }
            finally
            {
                _ = CoRevokeClassObject(cookie);
            }
        });
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        thread.Join();
        return result;
    }

    /// <summary>Nada en uso: sin bloqueos, sin objetos que el Explorador siga teniendo y sin llamadas hace un rato.</summary>
    private static bool Idle(TimeSpan idle)
    {
        var quiet = TimeSpan.FromMilliseconds(Environment.TickCount64 - Volatile.Read(ref _lastCall));
        if (quiet < idle) return false;
        if (quiet > TimeSpan.FromMinutes(15)) return true; // por las dudas: nunca queda para siempre
        // Lo que el Explorador todavía tiene no se recolecta (COM lo retiene): al soltarlo, desaparece.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        lock (Live)
        {
            Live.RemoveAll(w => !w.IsAlive);
            return Live.Count == 0 && Volatile.Read(ref _locks) == 0;
        }
    }

    [ComImport, Guid("00000001-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IClassFactory
    {
        [PreserveSig] int CreateInstance(IntPtr outer, ref Guid riid, out IntPtr obj);
        [PreserveSig] int LockServer([MarshalAs(UnmanagedType.Bool)] bool doLock);
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class Factory : IClassFactory
    {
        public int CreateInstance(IntPtr outer, ref Guid riid, out IntPtr obj)
        {
            Touch();
            obj = IntPtr.Zero;
            if (outer != IntPtr.Zero) return ClassNoAggregation;
            var unk = Marshal.GetIUnknownForObject(Track(new KomaRootCommand()));
            try
            {
                return Marshal.QueryInterface(unk, in riid, out obj);
            }
            finally
            {
                Marshal.Release(unk);
            }
        }

        public int LockServer(bool doLock)
        {
            Touch();
            if (doLock) Interlocked.Increment(ref _locks);
            else Interlocked.Decrement(ref _locks);
            return 0;
        }
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    [DllImport("ole32.dll")]
    private static extern int CoRegisterClassObject(ref Guid clsid, [MarshalAs(UnmanagedType.IUnknown)] object unk, uint context, uint flags, out uint cookie);

    [DllImport("ole32.dll")]
    private static extern int CoRevokeClassObject(uint cookie);
}
