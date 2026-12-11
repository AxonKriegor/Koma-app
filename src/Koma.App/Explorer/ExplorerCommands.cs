using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Koma.Hosting;

namespace Koma.App.Explorer;

/// <summary>
/// «Koma» en el menú contextual de Windows 11, con un submenú que solo muestra lo que sirve para lo elegido. El CLSID es
/// propio de Koma.
/// </summary>
[ComVisible(true), Guid(ClassId), ClassInterface(ClassInterfaceType.None)]
public sealed class KomaRootCommand : IExplorerCommand
{
    /// <summary>El mismo que declara <c>installer\sparse\AppxManifest.xml</c>.</summary>
    public const string ClassId = "ACF9865D-A01B-4891-86D8-4465D0B9403F";

    public int GetTitle(IShellItemArray? items, out IntPtr name)
    {
        name = Hr.Str("Koma");
        return Hr.Ok;
    }

    public int GetIcon(IShellItemArray? items, out IntPtr icon)
    {
        icon = Hr.Str(Hr.Exe + ",0");
        return Hr.Ok;
    }

    public int GetToolTip(IShellItemArray? items, out IntPtr infoTip)
    {
        infoTip = IntPtr.Zero;
        return Hr.NotImpl;
    }

    public int GetCanonicalName(out Guid name)
    {
        name = typeof(KomaRootCommand).GUID;
        return Hr.Ok;
    }

    public int GetState(IShellItemArray? items, bool okToBeSlow, out uint state)
    {
        try
        {
            state = ExplorerMenuPlan.For(Hr.Paths(items)).Count > 0 ? Hr.StateEnabled : Hr.StateHidden;
        }
        catch (Exception)
        {
            state = Hr.StateHidden; // nunca tumbar el Explorador
        }
        return Hr.Ok;
    }

    public int Invoke(IShellItemArray? items, IntPtr bindContext) => Hr.NotImpl;

    public int GetFlags(out uint flags)
    {
        flags = Hr.FlagHasSubCommands;
        return Hr.Ok;
    }

    public int EnumSubCommands(out IEnumExplorerCommand? commands)
    {
        MenuServer.Touch();
        commands = MenuServer.Track(new KomaCommandEnumerator(
            ExplorerMenuPlan.All.Select(c => (IExplorerCommand)MenuServer.Track(new KomaSubCommand(c))).ToList()));
        return Hr.Ok;
    }
}

/// <summary>Una opción del submenú: se muestra solo si sirve para lo elegido.</summary>
[ComVisible(true), Guid("855ABA2B-237D-4147-80E5-9AC495920E21"), ClassInterface(ClassInterfaceType.None)]
public sealed class KomaSubCommand(ExplorerMenuCommand command) : IExplorerCommand
{
    public int GetTitle(IShellItemArray? items, out IntPtr name)
    {
        name = Hr.Str(command.Title);
        return Hr.Ok;
    }

    public int GetIcon(IShellItemArray? items, out IntPtr icon)
    {
        icon = IntPtr.Zero;
        return Hr.NotImpl;
    }

    public int GetToolTip(IShellItemArray? items, out IntPtr infoTip)
    {
        infoTip = IntPtr.Zero;
        return Hr.NotImpl;
    }

    public int GetCanonicalName(out Guid name)
    {
        name = Guid.Empty;
        return Hr.NotImpl;
    }

    public int GetState(IShellItemArray? items, bool okToBeSlow, out uint state)
    {
        try
        {
            state = ExplorerMenuPlan.For(Hr.Paths(items)).Contains(command) ? Hr.StateEnabled : Hr.StateHidden;
        }
        catch (Exception)
        {
            state = Hr.StateHidden;
        }
        return Hr.Ok;
    }

    public int Invoke(IShellItemArray? items, IntPtr bindContext)
    {
        try
        {
            var paths = Hr.Paths(items);
            if (paths.Count == 0 || !ExplorerMenuPlan.For(paths).Contains(command)) return Hr.Ok;
            MenuLauncher.Launch(ExplorerMenuPlan.Batches(command, paths));
            return Hr.Ok;
        }
        catch (Exception)
        {
            return Hr.Fail; // nunca tumbar el proceso del Explorador
        }
    }

    public int GetFlags(out uint flags)
    {
        flags = 0;
        return Hr.Ok;
    }

    public int EnumSubCommands(out IEnumExplorerCommand? commands)
    {
        commands = null;
        return Hr.NotImpl;
    }
}

[ComVisible(true), Guid("677A16A8-2E70-41C6-BD40-657BAE016816"), ClassInterface(ClassInterfaceType.None)]
public sealed class KomaCommandEnumerator(List<IExplorerCommand> commands) : IEnumExplorerCommand
{
    private int _index;

    public int Next(uint count, IExplorerCommand?[] output, out uint fetched)
    {
        MenuServer.Touch();
        fetched = 0;
        while (fetched < count && _index < commands.Count)
        {
            output[fetched++] = commands[_index++];
        }
        return fetched == count ? Hr.Ok : Hr.False;
    }

    public int Skip(uint count)
    {
        _index = Math.Min(commands.Count, _index + (int)count);
        return _index < commands.Count ? Hr.Ok : Hr.False;
    }

    public int Reset()
    {
        _index = 0;
        return Hr.Ok;
    }

    public int Clone(out IEnumExplorerCommand? copy)
    {
        copy = MenuServer.Track(new KomaCommandEnumerator(commands) { _index = _index });
        return Hr.Ok;
    }
}

/// <summary>
/// Lanza Koma.exe con lo elegido. La primera tanda arranca el proceso (si ya hay un shell abierto, Koma.exe le pasa los
/// argumentos y sale); si hubo que repartir las rutas, el resto va directo al shell por su named pipe, que no tiene el
/// límite de la línea de comandos. Esto último va en un hilo aparte para no hacer esperar al Explorador.
/// </summary>
internal static class MenuLauncher
{
    public static void Launch(IReadOnlyList<IReadOnlyList<string>> batches)
    {
        if (batches.Count == 0) return;
        Process.Start(new ProcessStartInfo(Hr.Exe, ExplorerMenuPlan.CommandLine(batches[0])) { UseShellExecute = false })?.Dispose();
        if (batches.Count == 1) return;

        MenuServer.BeginWork();
        var thread = new Thread(() =>
        {
            try
            {
                foreach (var batch in batches.Skip(1))
                {
                    // El shell recién lanzado puede tardar en abrir su pipe: se reintenta hasta un minuto.
                    var deadline = DateTime.UtcNow.AddMinutes(1);
                    while (!SingleInstance.Send(batch) && DateTime.UtcNow < deadline)
                    {
                        MenuServer.Touch();
                        Thread.Sleep(500);
                    }
                }
            }
            catch (Exception e) when (e is IOException or Win32Exception or InvalidOperationException or UnauthorizedAccessException)
            {
                // sin shell que responda: lo que faltó no se manda
            }
            finally
            {
                MenuServer.EndWork();
            }
        })
        { IsBackground = true };
        thread.Start();
    }
}
