using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace Koma.Server.Progress;

/// <summary>
/// Lector de la copia de seguridad .tachibk (protobuf comprimido con gzip), sin dependencias: solo
/// lo necesario para el progreso. Campos (esquema del formato): Backup.backupManga = 1; BackupManga: source = 1, url = 2,
/// title = 3, chapters = 16, history = 104 (y el antiguo brokenHistory = 102); BackupChapter: url = 1, name = 2,
/// read = 4, lastPageRead = 6 (desde 0), chapterNumber = 9 (float); BackupHistory: url = 1, lastRead = 2 (ms).
/// Lo demás (categorías, seguimiento, preferencias…) se salta.
/// </summary>
public static partial class TachibkBackup
{
    private const long MaxSize = 512L * 1024 * 1024;

    [GeneratedRegex(@"(?:cap[ií]tulo|cap\.?|chapter|ch\.?|episodio|ep\.?)\s*(\d+(?:[.,]\d+)?)", RegexOptions.IgnoreCase)]
    private static partial Regex NamedNumber();

    [GeneratedRegex(@"(\d+(?:[.,]\d+)?)")]
    private static partial Regex AnyNumber();

    public static IReadOnlyList<ProgressEntry> Parse(byte[] data)
    {
        if (data.Length > 2 && data[0] == 0x1F && data[1] == 0x8B) data = Gunzip(data);
        var result = new List<ProgressEntry>();
        try
        {
            var r = new ProtoReader(data, 0, data.Length);
            while (r.Next(out var field, out var wire))
            {
                if (field == 1 && wire == 2) result.AddRange(Manga(r.Message()));
                else r.Skip(wire);
            }
        }
        catch (Exception e) when (e is IndexOutOfRangeException or ArgumentOutOfRangeException or OverflowException)
        {
            throw new InvalidDataException("La copia .tachibk está dañada o no tiene ese formato.", e);
        }
        return result;
    }

    private static byte[] Gunzip(byte[] data)
    {
        using var gz = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        while (true)
        {
            int n;
            try { n = gz.Read(buffer); }
            catch (InvalidDataException e) { throw new InvalidDataException("La copia .tachibk no se puede descomprimir.", e); }
            if (n == 0) break;
            ms.Write(buffer, 0, n);
            if (ms.Length > MaxSize) throw new InvalidDataException("La copia .tachibk es demasiado grande.");
        }
        return ms.ToArray();
    }

    private sealed record Chapter(string? Url, string? Name, bool Read, long LastPage, float? Number);

    private static IEnumerable<ProgressEntry> Manga(ProtoReader r)
    {
        string? title = null;
        long source = 0;
        var chapters = new List<Chapter>();
        var history = new Dictionary<string, long>(StringComparer.Ordinal);
        while (r.Next(out var field, out var wire))
        {
            switch (field, wire)
            {
                case (1, 0): source = (long)r.Varint(); break;
                case (3, 2): title = r.String(); break;
                case (16, 2): chapters.Add(ChapterOf(r.Message())); break;
                case (104, 2) or (102, 2):
                {
                    var (url, at) = History(r.Message());
                    if (url is not null && at > 0 && (!history.TryGetValue(url, out var prev) || prev < at)) history[url] = at;
                    break;
                }
                default: r.Skip(wire); break;
            }
        }
        if (string.IsNullOrWhiteSpace(title)) yield break;
        foreach (var c in chapters)
        {
            var viewed = c.Url is not null && history.TryGetValue(c.Url, out var ms) && ms > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime : (DateTime?)null;
            if (!c.Read && c.LastPage <= 0 && viewed is null) continue; // sin leer
            if (NumberOf(c) is not { } number) continue;
            yield return new ProgressEntry(title, $"tachibk:{source}", null, number, c.Read ? null : (int)Math.Min(int.MaxValue, c.LastPage + 1), null, c.Read, viewed, viewed);
        }
    }

    private static Chapter ChapterOf(ProtoReader r)
    {
        string? url = null, name = null;
        var read = false;
        long last = 0;
        float? number = null;
        while (r.Next(out var field, out var wire))
        {
            switch (field, wire)
            {
                case (1, 2): url = r.String(); break;
                case (2, 2): name = r.String(); break;
                case (4, 0): read = r.Varint() != 0; break;
                case (6, 0): last = (long)r.Varint(); break;
                case (9, 5): number = BitConverter.Int32BitsToSingle((int)r.Fixed32()); break;
                default: r.Skip(wire); break;
            }
        }
        return new Chapter(url, name, read, last, number);
    }

    private static (string? Url, long At) History(ProtoReader r)
    {
        string? url = null;
        long at = 0;
        while (r.Next(out var field, out var wire))
        {
            if (field == 1 && wire == 2) url = r.String();
            else if (field == 2 && wire == 0) at = (long)r.Varint();
            else r.Skip(wire);
        }
        return (url, at);
    }

    /// <summary>Número del capítulo: el de la copia (si es válido) o el que aparece en su nombre («Capítulo 12.5»).</summary>
    private static string? NumberOf(Chapter c)
    {
        if (c.Number is { } f && f >= 0 && !float.IsNaN(f) && !float.IsInfinity(f))
            return Math.Round((decimal)f, 2).ToString("0.##", CultureInfo.InvariantCulture);
        var m = NamedNumber().Match(c.Name ?? "");
        if (!m.Success) m = AnyNumber().Match(c.Name ?? "");
        return m.Success ? m.Groups[1].Value.Replace(',', '.') : null;
    }

    /// <summary>Lector de protobuf (formato de cable): varint, 64 bits, longitud y 32 bits.</summary>
    internal sealed class ProtoReader(byte[] data, int start, int end)
    {
        private int _pos = start;

        public bool Next(out int field, out int wire)
        {
            field = wire = 0;
            if (_pos >= end) return false;
            var key = Varint();
            field = (int)(key >> 3);
            wire = (int)(key & 7);
            return true;
        }

        public ulong Varint()
        {
            ulong result = 0;
            for (var shift = 0; shift < 64; shift += 7)
            {
                if (_pos >= end) throw new InvalidDataException("Copia truncada.");
                var b = data[_pos++];
                result |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return result;
            }
            throw new InvalidDataException("Número mal formado en la copia.");
        }

        public uint Fixed32()
        {
            if (_pos + 4 > end) throw new InvalidDataException("Copia truncada.");
            var v = BitConverter.ToUInt32(data, _pos);
            _pos += 4;
            return v;
        }

        private (int Start, int Length) Span()
        {
            var len = Varint();
            if (len > (ulong)(end - _pos)) throw new InvalidDataException("Copia truncada.");
            var s = _pos;
            _pos += (int)len;
            return (s, (int)len);
        }

        public ProtoReader Message()
        {
            var (s, len) = Span();
            return new ProtoReader(data, s, s + len);
        }

        public string String()
        {
            var (s, len) = Span();
            return Encoding.UTF8.GetString(data, s, len);
        }

        public void Skip(int wire)
        {
            switch (wire)
            {
                case 0: Varint(); break;
                case 1: _pos += 8; break;
                case 2: Span(); break;
                case 5: _pos += 4; break;
                default: throw new InvalidDataException("La copia .tachibk no tiene el formato esperado.");
            }
            if (_pos > end) throw new InvalidDataException("Copia truncada.");
        }
    }
}
