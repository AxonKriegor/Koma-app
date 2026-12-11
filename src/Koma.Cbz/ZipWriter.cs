using System.Buffers.Binary;
using System.Text;

namespace Koma.Cbz;

/// <summary>Una entrada ya preparada: los bytes tal cual van al ZIP (guardados o comprimidos con Deflate).</summary>
/// <param name="Deflated">true: <paramref name="Data"/> es Deflate (método 8); false: sin comprimir (método 0).</param>
public sealed record ZipEntryData(string Name, byte[] Data, bool Deflated, uint Crc, long Size, DateTime Modified);

/// <summary>
/// Escritor de ZIP mínimo y estándar: solo los métodos 0 (guardado) y 8 (Deflate), que abre cualquier lector de CBZ,
/// nombres UTF-8 y ZIP64 si el archivo pasa de 4 GB o de
/// 65 535 entradas. Recibe los datos ya comprimidos, así las páginas se comprimen en paralelo con todos los núcleos.
/// Admite el comentario del archivo (la exportación de capítulos guarda ahí de qué versión del capítulo salió).
/// </summary>
public sealed class ZipWriter(Stream output) : IDisposable
{
    private readonly List<(ZipEntryData Entry, long Offset, byte[] Name)> _written = [];
    private bool _finished;

    /// <summary>Comentario del archivo (UTF-8, hasta 65 535 bytes); null = sin comentario.</summary>
    public string? Comment { get; set; }

    public void Add(ZipEntryData e)
    {
        var name = Encoding.UTF8.GetBytes(e.Name);
        var offset = output.Position;
        var (time, date) = DosTime(e.Modified);
        Span<byte> h = stackalloc byte[30];
        BinaryPrimitives.WriteUInt32LittleEndian(h, 0x04034b50);
        BinaryPrimitives.WriteUInt16LittleEndian(h[4..], e.Deflated ? (ushort)20 : (ushort)10);
        BinaryPrimitives.WriteUInt16LittleEndian(h[6..], 0x0800); // nombres en UTF-8
        BinaryPrimitives.WriteUInt16LittleEndian(h[8..], e.Deflated ? (ushort)8 : (ushort)0);
        BinaryPrimitives.WriteUInt16LittleEndian(h[10..], time);
        BinaryPrimitives.WriteUInt16LittleEndian(h[12..], date);
        BinaryPrimitives.WriteUInt32LittleEndian(h[14..], e.Crc);
        BinaryPrimitives.WriteUInt32LittleEndian(h[18..], checked((uint)e.Data.LongLength));
        BinaryPrimitives.WriteUInt32LittleEndian(h[22..], checked((uint)e.Size));
        BinaryPrimitives.WriteUInt16LittleEndian(h[26..], (ushort)name.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(h[28..], 0);
        output.Write(h);
        output.Write(name);
        output.Write(e.Data);
        _written.Add((e, offset, name));
    }

    /// <summary>Directorio central y final del archivo (con ZIP64 solo si hace falta).</summary>
    public void Finish()
    {
        if (_finished) return;
        _finished = true;
        var cdStart = output.Position;
        // Fuera del bucle: un stackalloc dentro se acumula en la pila con cada entrada.
        Span<byte> h = stackalloc byte[46];
        Span<byte> x = stackalloc byte[12];
        foreach (var (e, offset, name) in _written)
        {
            var big = offset >= 0xFFFFFFFF;
            var (time, date) = DosTime(e.Modified);
            BinaryPrimitives.WriteUInt32LittleEndian(h, 0x02014b50);
            BinaryPrimitives.WriteUInt16LittleEndian(h[4..], big ? (ushort)45 : (ushort)20); // creado en MS-DOS/Windows
            BinaryPrimitives.WriteUInt16LittleEndian(h[6..], big ? (ushort)45 : e.Deflated ? (ushort)20 : (ushort)10);
            BinaryPrimitives.WriteUInt16LittleEndian(h[8..], 0x0800);
            BinaryPrimitives.WriteUInt16LittleEndian(h[10..], e.Deflated ? (ushort)8 : (ushort)0);
            BinaryPrimitives.WriteUInt16LittleEndian(h[12..], time);
            BinaryPrimitives.WriteUInt16LittleEndian(h[14..], date);
            BinaryPrimitives.WriteUInt32LittleEndian(h[16..], e.Crc);
            BinaryPrimitives.WriteUInt32LittleEndian(h[20..], (uint)e.Data.LongLength);
            BinaryPrimitives.WriteUInt32LittleEndian(h[24..], (uint)e.Size);
            BinaryPrimitives.WriteUInt16LittleEndian(h[28..], (ushort)name.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(h[30..], big ? (ushort)12 : (ushort)0);
            BinaryPrimitives.WriteUInt16LittleEndian(h[32..], 0); // comentario
            BinaryPrimitives.WriteUInt16LittleEndian(h[34..], 0); // disco
            BinaryPrimitives.WriteUInt16LittleEndian(h[36..], 0); // atributos internos
            BinaryPrimitives.WriteUInt32LittleEndian(h[38..], 0x20); // archivo normal
            BinaryPrimitives.WriteUInt32LittleEndian(h[42..], big ? 0xFFFFFFFF : (uint)offset);
            output.Write(h);
            output.Write(name);
            if (big)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(x, 0x0001);
                BinaryPrimitives.WriteUInt16LittleEndian(x[2..], 8);
                BinaryPrimitives.WriteUInt64LittleEndian(x[4..], (ulong)offset);
                output.Write(x);
            }
        }
        var cdEnd = output.Position;
        var cdSize = cdEnd - cdStart;
        var count = _written.Count;
        var zip64 = count >= 0xFFFF || cdStart >= 0xFFFFFFFF || cdSize >= 0xFFFFFFFF;
        if (zip64)
        {
            Span<byte> r = stackalloc byte[56];
            BinaryPrimitives.WriteUInt32LittleEndian(r, 0x06064b50);
            BinaryPrimitives.WriteUInt64LittleEndian(r[4..], 44);
            BinaryPrimitives.WriteUInt16LittleEndian(r[12..], 45);
            BinaryPrimitives.WriteUInt16LittleEndian(r[14..], 45);
            BinaryPrimitives.WriteUInt32LittleEndian(r[16..], 0);
            BinaryPrimitives.WriteUInt32LittleEndian(r[20..], 0);
            BinaryPrimitives.WriteUInt64LittleEndian(r[24..], (ulong)count);
            BinaryPrimitives.WriteUInt64LittleEndian(r[32..], (ulong)count);
            BinaryPrimitives.WriteUInt64LittleEndian(r[40..], (ulong)cdSize);
            BinaryPrimitives.WriteUInt64LittleEndian(r[48..], (ulong)cdStart);
            output.Write(r);
            Span<byte> l = stackalloc byte[20];
            BinaryPrimitives.WriteUInt32LittleEndian(l, 0x07064b50);
            BinaryPrimitives.WriteUInt32LittleEndian(l[4..], 0);
            BinaryPrimitives.WriteUInt64LittleEndian(l[8..], (ulong)cdEnd);
            BinaryPrimitives.WriteUInt32LittleEndian(l[16..], 1);
            output.Write(l);
        }
        var comment = Comment is { Length: > 0 } c ? Encoding.UTF8.GetBytes(c) : [];
        if (comment.Length > 0xFFFF) comment = comment[..0xFFFF];
        Span<byte> end = stackalloc byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(end, 0x06054b50);
        BinaryPrimitives.WriteUInt16LittleEndian(end[8..], zip64 ? (ushort)0xFFFF : (ushort)count);
        BinaryPrimitives.WriteUInt16LittleEndian(end[10..], zip64 ? (ushort)0xFFFF : (ushort)count);
        BinaryPrimitives.WriteUInt32LittleEndian(end[12..], zip64 ? 0xFFFFFFFF : (uint)cdSize);
        BinaryPrimitives.WriteUInt32LittleEndian(end[16..], zip64 ? 0xFFFFFFFF : (uint)cdStart);
        BinaryPrimitives.WriteUInt16LittleEndian(end[20..], (ushort)comment.Length);
        output.Write(end);
        output.Write(comment);
        output.Flush();
    }

    /// <summary>Fecha y hora de MS-DOS (resolución de 2 s, 1980–2107).</summary>
    private static (ushort Time, ushort Date) DosTime(DateTime t)
    {
        if (t.Year < 1980) t = new DateTime(1980, 1, 1);
        if (t.Year > 2107) t = new DateTime(2107, 12, 31, 23, 59, 58);
        return ((ushort)(t.Hour << 11 | t.Minute << 5 | t.Second / 2), (ushort)((t.Year - 1980) << 9 | t.Month << 5 | t.Day));
    }

    public void Dispose() => Finish();
}
