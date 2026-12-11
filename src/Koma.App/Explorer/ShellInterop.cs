using System.IO;
using System.Runtime.InteropServices;

namespace Koma.App.Explorer;

// Interfaces del Explorador (shobjidl_core.h).

[ComImport, Guid("a08ce4d0-fa25-44ab-b57c-c7b1c323e0b9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IExplorerCommand
{
    [PreserveSig] int GetTitle(IShellItemArray? items, out IntPtr name);
    [PreserveSig] int GetIcon(IShellItemArray? items, out IntPtr icon);
    [PreserveSig] int GetToolTip(IShellItemArray? items, out IntPtr infoTip);
    [PreserveSig] int GetCanonicalName(out Guid name);
    [PreserveSig] int GetState(IShellItemArray? items, [MarshalAs(UnmanagedType.Bool)] bool okToBeSlow, out uint state);
    [PreserveSig] int Invoke(IShellItemArray? items, IntPtr bindContext);
    [PreserveSig] int GetFlags(out uint flags);
    [PreserveSig] int EnumSubCommands(out IEnumExplorerCommand? commands);
}

[ComImport, Guid("a88826f8-186f-4987-aade-ea0cef8fbfe8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IEnumExplorerCommand
{
    [PreserveSig] int Next(uint count, [Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.Interface, SizeParamIndex = 0)] IExplorerCommand?[] commands, out uint fetched);
    [PreserveSig] int Skip(uint count);
    [PreserveSig] int Reset();
    [PreserveSig] int Clone(out IEnumExplorerCommand? copy);
}

[ComImport, Guid("b63ea76d-1f85-456f-a19c-48159efa858b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IShellItemArray
{
    [PreserveSig] int BindToHandler(IntPtr bc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
    [PreserveSig] int GetPropertyStore(int flags, ref Guid riid, out IntPtr ppv);
    [PreserveSig] int GetPropertyDescriptionList(IntPtr keyType, ref Guid riid, out IntPtr ppv);
    [PreserveSig] int GetAttributes(int attribFlags, uint sfgaoMask, out uint attribs);
    [PreserveSig] int GetCount(out uint count);
    [PreserveSig] int GetItemAt(uint index, out IShellItem item);
    [PreserveSig] int EnumItems(out IntPtr enumShellItems);
}

[ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IShellItem
{
    [PreserveSig] int BindToHandler(IntPtr bc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
    [PreserveSig] int GetParent(out IShellItem parent);
    [PreserveSig] int GetDisplayName(uint sigdn, out IntPtr name);
    [PreserveSig] int GetAttributes(uint mask, out uint attribs);
    [PreserveSig] int Compare(IShellItem other, uint hint, out int order);
}

/// <summary>Códigos de COM y ayudas para hablar con el Explorador.</summary>
internal static class Hr
{
    public const int Ok = 0;
    public const int False = 1;
    public const int NotImpl = unchecked((int)0x80004001);
    public const int Fail = unchecked((int)0x80004005);

    public const uint StateEnabled = 0;
    public const uint StateHidden = 2;
    public const uint FlagHasSubCommands = 1;

    private const uint SigdnFileSysPath = 0x80058000;

    /// <summary>Texto para el Explorador (memoria de COM: la libera él).</summary>
    public static IntPtr Str(string s)
    {
        MenuServer.Touch();
        return Marshal.StringToCoTaskMemUni(s);
    }

    /// <summary>Rutas de lo elegido (solo las del sistema de archivos; lo virtual, como «Este equipo», se ignora).</summary>
    public static List<string> Paths(IShellItemArray? items)
    {
        MenuServer.Touch();
        var list = new List<string>();
        if (items is null || items.GetCount(out var count) != Ok) return list;
        for (uint i = 0; i < count; i++)
        {
            if (items.GetItemAt(i, out var item) != Ok) continue;
            try
            {
                if (item.GetDisplayName(SigdnFileSysPath, out var p) == Ok && p != IntPtr.Zero)
                {
                    list.Add(Marshal.PtrToStringUni(p)!);
                    Marshal.FreeCoTaskMem(p);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(item);
            }
        }
        return list;
    }

    /// <summary>Koma.exe: el menú corre dentro de la app misma, en un proceso sin ventana.</summary>
    public static string Exe => Path.Combine(AppContext.BaseDirectory, "Koma.exe");
}
