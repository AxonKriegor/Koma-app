using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace Koma.Data;

/// <summary>
/// Compresión de NTFS (como «Comprimir el contenido para ahorrar espacio» de Windows) para la carpeta de copias de
/// seguridad: los archivos nuevos se comprimen solos y los existentes se comprimen una vez. Es transparente (se leen y
/// restauran igual) y, si el disco no la admite (FAT, exFAT, red), no hace nada.
/// </summary>
public static class NtfsCompression
{
    private const uint FsctlSetCompression = 0x9C040;
    private const short CompressionFormatDefault = 1;
    private const uint FileFlagBackupSemantics = 0x02000000;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, ref short input, int inputSize, IntPtr output, int outputSize,
        out int returned, IntPtr overlapped);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    /// <summary>Activa la compresión en la carpeta y en sus archivos que aún no la tienen. Devuelve si se pudo.</summary>
    public static bool TryEnable(string folder, ILogger? logger = null)
    {
        if (!OperatingSystem.IsWindows() || !Directory.Exists(folder)) return false;
        try
        {
            if (!Compress(folder, directory: true)) return false;
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                if ((File.GetAttributes(file) & FileAttributes.Compressed) != 0) continue;
                Compress(file, directory: false);
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
        {
            logger?.LogInformation("No se pudo comprimir {Folder}: {Message}", folder, e.Message);
            return false;
        }
    }

    private static bool Compress(string path, bool directory)
    {
        // GENERIC_READ | GENERIC_WRITE; compartido para lectura y escritura; OPEN_EXISTING.
        using var handle = CreateFile(path, 0x80000000 | 0x40000000, 0x1 | 0x2, IntPtr.Zero, 3, directory ? FileFlagBackupSemantics : 0, IntPtr.Zero);
        if (handle.IsInvalid) return false;
        var format = CompressionFormatDefault;
        return DeviceIoControl(handle, FsctlSetCompression, ref format, sizeof(short), IntPtr.Zero, 0, out _, IntPtr.Zero);
    }
}
