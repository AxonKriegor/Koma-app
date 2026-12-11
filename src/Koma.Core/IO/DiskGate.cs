using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Koma.Core.IO;

/// <summary>
/// Cuántas lecturas o escrituras a la vez por unidad. En un disco mecánico, de a una: leer varias carpetas (o muchas
/// páginas) a la vez hace saltar el cabezal y todo va más lento; en orden, va a la velocidad del disco. En un SSD no hay
/// cabezal: de a ocho. La compresión no espera: sigue en todos los núcleos con lo ya leído. Las escrituras pasan antes
/// que las lecturas: un CBZ ya hecho se guarda enseguida (no se acumulan en memoria esperando turno).
/// </summary>
/// <remarks>
/// Los turnos valen para todos los procesos de Koma (D-13, R-17): primero se espera en la fila de este proceso (escrituras
/// primero, por orden de llegada) y después el turno del disco compartido con los demás (<see cref="SharedDiskGate"/>,
/// <c>Local\Koma.Disk.&lt;número de serie del volumen o letra&gt;</c>). Si el sistema no deja crear los objetos con nombre,
/// se coordina solo dentro del proceso, como antes.
/// </remarks>
public static class DiskGate
{
    /// <summary>Turnos de un disco mecánico (o de una unidad que no se sabe qué es): uno, para no mover el cabezal.</summary>
    public const int HardDiskSlots = 1;

    /// <summary>
    /// Turnos de un SSD. Sin cabezal, varias lecturas a la vez llenan mejor su cola (NVMe o SATA) que una sola; el tope
    /// existe para que no se acumulen en memoria demasiadas páginas leídas esperando a ser comprimidas. Ocho es un valor
    /// probado.
    /// </summary>
    public const int SolidStateSlots = 8;

    /// <summary>Prefijo de los nombres de los turnos compartidos entre procesos.</summary>
    internal const string SharedNamePrefix = @"Local\Koma.Disk.";

    private static readonly ConcurrentDictionary<string, Volume> Volumes = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="write">Guardar un CBZ terminado: pasa delante de las lecturas que esperan.</param>
    public static async Task<IDisposable> EnterAsync(string path, CancellationToken ct = default, bool write = false)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(path)) ?? "";
        var volume = Volumes.GetOrAdd(root, Volume.Create);
        await volume.Local.EnterAsync(write, ct);
        IDisposable? shared = null;
        if (volume.Shared is { } gate)
        {
            try
            {
                shared = await gate.EnterAsync(write, ct);
            }
            catch
            {
                volume.Local.Release();
                throw;
            }
        }
        return new Releaser(volume.Local, shared);
    }

    /// <summary>
    /// Nombre del turno compartido de una unidad: el número de serie del volumen (no cambia si se le cambia la letra a un
    /// disco externo) o, si no se puede leer, la letra. Las rutas de red usan el servidor y el recurso.
    /// </summary>
    internal static string SharedName(string root)
    {
        string id;
        if (OperatingSystem.IsWindows() && root.Length >= 2 && root[1] == ':' && TryGetVolumeSerial(root[..2] + @"\") is { } serial)
            id = serial.ToString("X8", System.Globalization.CultureInfo.InvariantCulture);
        else
            id = root.Length >= 2 && root[1] == ':' ? root[..1].ToUpperInvariant() : Sanitize(root);
        return SharedNamePrefix + id;
    }

    private static string Sanitize(string root)
    {
        var chars = root.Trim('\\', '/').Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' ? char.ToUpperInvariant(c) : '_').ToArray();
        return chars.Length == 0 ? "_" : new string(chars);
    }

    /// <summary>Una unidad: la fila de este proceso y el turno compartido con los demás procesos (si se pudo crear).</summary>
    private sealed record Volume(Gate Local, SharedDiskGate? Shared)
    {
        public static Volume Create(string root)
        {
            var slots = IsSolidState(root) ? SolidStateSlots : HardDiskSlots;
            return new Volume(new Gate(slots), SharedDiskGate.TryCreate(SharedName(root), slots));
        }
    }

    /// <summary>Semáforo con dos filas (escrituras primero; dentro de cada una, por orden de llegada).</summary>
    internal sealed class Gate(int slots)
    {
        private readonly Lock _lock = new();
        private readonly LinkedList<TaskCompletionSource> _writers = new();
        private readonly LinkedList<TaskCompletionSource> _readers = new();
        private int _free = slots;

        public async Task EnterAsync(bool write, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            LinkedListNode<TaskCompletionSource> node;
            lock (_lock)
            {
                if (_free > 0 && _writers.Count == 0 && (write || _readers.Count == 0))
                {
                    _free--;
                    return;
                }
                node = (write ? _writers : _readers).AddLast(tcs);
            }
            using (ct.Register(() =>
                   {
                       lock (_lock)
                       {
                           if (node.List is null) return; // ya le había tocado
                           node.List.Remove(node);
                       }
                       tcs.TrySetCanceled(ct);
                   }))
            {
                await tcs.Task;
            }
        }

        public void Release()
        {
            TaskCompletionSource? next = null;
            lock (_lock)
            {
                var queue = _writers.Count > 0 ? _writers : _readers.Count > 0 ? _readers : null;
                if (queue is null)
                {
                    _free++;
                }
                else
                {
                    next = queue.First!.Value;
                    queue.RemoveFirst();
                }
            }
            next?.TrySetResult();
        }
    }

    private sealed class Releaser(Gate gate, IDisposable? shared) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) return;
            // Primero el turno compartido: así otro proceso puede entrar mientras aquí pasa el siguiente de la fila.
            shared?.Dispose();
            gate.Release();
        }
    }

    /// <summary>Lee un archivo entero de una vez, avisando al sistema de que es secuencial.</summary>
    public static byte[] ReadAll(string file)
    {
        // Un archivo recién copiado puede estar abierto un instante por otro programa (el antivirus o el indexador de Windows
        // lo revisan): se permite que lo tenga abierto y, si lo tiene bloqueado del todo, se reintenta un momento.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                // Sin búfer intermedio: se lee directo al arreglo (antes, cada página reservaba 1 MB de búfer y copiaba dos veces).
                using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 0, FileOptions.SequentialScan);
                var bytes = new byte[fs.Length];
                fs.ReadExactly(bytes);
                return bytes;
            }
            catch (IOException e) when (attempt < SharingRetries && IsSharingViolation(e))
            {
                Thread.Sleep(SharingRetryDelay);
            }
        }
    }

    private const int SharingRetries = 10;
    private static readonly TimeSpan SharingRetryDelay = TimeSpan.FromMilliseconds(100);

    /// <summary>ERROR_SHARING_VIOLATION (32) o ERROR_LOCK_VIOLATION (33): otro proceso lo tiene abierto.</summary>
    private static bool IsSharingViolation(IOException e) => (e.HResult & 0xFFFF) is 32 or 33;

    /// <summary>
    /// ¿La unidad es un SSD? Se pregunta a Windows si tiene «penalización por búsqueda» (cabezal), sin permisos de
    /// administrador. Si no se puede saber (red, USB raro, otro sistema), se trata como disco mecánico: es lo prudente.
    /// </summary>
    public static bool IsSolidState(string root)
    {
        if (!OperatingSystem.IsWindows() || root.Length < 2 || root[1] != ':') return false;
        try
        {
            return QueryNoSeekPenalty(root[..2]);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool QueryNoSeekPenalty(string drive)
    {
        using var h = CreateFile(@"\\.\" + drive, 0, 3 /* lectura y escritura compartidas */, IntPtr.Zero, 3 /* OPEN_EXISTING */, 0, IntPtr.Zero);
        if (h.IsInvalid) return false;
        var query = new StoragePropertyQuery { PropertyId = 7 /* StorageDeviceSeekPenaltyProperty */, QueryType = 0 };
        var size = Marshal.SizeOf<SeekPenaltyDescriptor>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!DeviceIoControl(h, 0x2D1400 /* IOCTL_STORAGE_QUERY_PROPERTY */, ref query, Marshal.SizeOf<StoragePropertyQuery>(), buffer, size, out _, IntPtr.Zero))
            {
                return false;
            }
            return !Marshal.PtrToStructure<SeekPenaltyDescriptor>(buffer).IncursSeekPenalty;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>Número de serie del volumen (el de <c>vol C:</c>), o null si no se puede leer (unidad vacía, red).</summary>
    [SupportedOSPlatform("windows")]
    private static uint? TryGetVolumeSerial(string rootWithSlash)
    {
        try
        {
            return GetVolumeInformation(rootWithSlash, IntPtr.Zero, 0, out var serial, out _, out _, IntPtr.Zero, 0) ? serial : null;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", EntryPoint = "GetVolumeInformationW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformation(string rootPathName, IntPtr volumeNameBuffer, int volumeNameSize, out uint volumeSerialNumber,
        out uint maximumComponentLength, out uint fileSystemFlags, IntPtr fileSystemNameBuffer, int fileSystemNameSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct StoragePropertyQuery
    {
        public int PropertyId;
        public int QueryType;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 1)]
        public byte[] AdditionalParameters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SeekPenaltyDescriptor
    {
        public int Version;
        public int Size;
        [MarshalAs(UnmanagedType.U1)]
        public bool IncursSeekPenalty;
    }

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, ref StoragePropertyQuery input, int inputSize,
        IntPtr output, int outputSize, out int returned, IntPtr overlapped);
}
