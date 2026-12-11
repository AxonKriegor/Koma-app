using System.Runtime.InteropServices;

namespace Koma.Compressor.Pipeline;

/// <summary>
/// La papelera de Windows. <c>Microsoft.VisualBasic.FileIO.FileSystem</c> en .NET vive con
/// Windows Forms y el módulo no tiene ventana, así que se pide directamente al Shell (<c>SHFileOperation</c> con
/// «permitir deshacer»), sin preguntas ni diálogos de progreso.
/// </summary>
public static class Recycler
{
    private const uint FoDelete = 3;
    private const ushort FofSilent = 0x0004;
    private const ushort FofNoConfirmation = 0x0010;
    private const ushort FofAllowUndo = 0x0040;
    private const ushort FofNoErrorUi = 0x0400;

    /// <summary>Manda el archivo o la carpeta a la papelera.</summary>
    /// <exception cref="IOException">Windows no pudo (en uso, sin permiso, unidad sin papelera…).</exception>
    public static void SendToRecycleBin(string path)
    {
        var full = Path.GetFullPath(path);
        if (!File.Exists(full) && !Directory.Exists(full)) return;
        var op = new ShFileOpStruct
        {
            wFunc = FoDelete,
            pFrom = full + "\0\0", // lista terminada en dos nulos
            fFlags = (ushort)(FofAllowUndo | FofNoConfirmation | FofSilent | FofNoErrorUi),
        };
        var result = SHFileOperationW(ref op);
        if (result != 0 || op.fAnyOperationsAborted)
        {
            throw new IOException($"No se pudo mandar a la papelera: {Path.GetFileName(full)} (código {result}).");
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileOpStruct
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref ShFileOpStruct lpFileOp);
}
