using System.Text;

namespace Koma.Server;

/// <summary>
/// Codificador QR mínimo (ISO/IEC 18004) para la dirección del servidor: modo byte (UTF-8), corrección de errores M y
/// versiones 1 a 10 (hasta 213 bytes; una URL de la red local ocupa unos 30). Sigue el algoritmo de referencia: datos,
/// Reed-Solomon por bloques intercalados, patrones fijos, colocación en zigzag y la máscara con menos penalización.
/// </summary>
public sealed class QrCode
{
    // Nivel M, versiones 1–10: códigos de corrección por bloque y número de bloques.
    private static readonly int[] EccPerBlock = [0, 10, 16, 26, 18, 24, 16, 18, 22, 22, 26];
    private static readonly int[] Blocks = [0, 1, 1, 1, 2, 2, 4, 4, 4, 5, 5];
    private const int MaxVersion = 10;

    private readonly bool[,] _modules;
    private readonly bool[,] _function;

    public int Version { get; }
    public int Size { get; }
    public int Mask { get; private set; }

    /// <summary>¿Módulo oscuro en la columna <paramref name="x"/>, fila <paramref name="y"/>?</summary>
    public bool this[int x, int y] => _modules[y, x];

    /// <summary>Las filas como texto («1» oscuro, «0» claro), para mandarlas a la pantalla Compartir por IPC.</summary>
    public IReadOnlyList<string> ToRows()
    {
        var rows = new string[Size];
        var line = new char[Size];
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++) line[x] = _modules[y, x] ? '1' : '0';
            rows[y] = new string(line);
        }
        return rows;
    }

    private QrCode(int version)
    {
        Version = version;
        Size = version * 4 + 17;
        _modules = new bool[Size, Size];
        _function = new bool[Size, Size];
    }

    public static QrCode Encode(string text)
    {
        var data = Encoding.UTF8.GetBytes(text);
        var version = 1;
        for (; version <= MaxVersion; version++)
            if (4 + CountBits(version) + data.Length * 8 <= DataCodewords(version) * 8) break;
        if (version > MaxVersion) throw new ArgumentException("El texto es demasiado largo para el código QR.", nameof(text));

        // Modo byte (0100), longitud y datos; terminador, relleno a byte y bytes de relleno 0xEC/0x11.
        var bits = new List<bool>();
        void Append(int value, int count)
        {
            for (var i = count - 1; i >= 0; i--) bits.Add(((value >> i) & 1) != 0);
        }
        Append(0b0100, 4);
        Append(data.Length, CountBits(version));
        foreach (var b in data) Append(b, 8);
        var capacity = DataCodewords(version) * 8;
        Append(0, Math.Min(4, capacity - bits.Count));
        Append(0, (8 - bits.Count % 8) % 8);
        for (var pad = 0xEC; bits.Count < capacity; pad ^= 0xEC ^ 0x11) Append(pad, 8);
        var codewords = new byte[bits.Count / 8];
        for (var i = 0; i < bits.Count; i++)
            if (bits[i]) codewords[i >> 3] |= (byte)(1 << (7 - (i & 7)));

        var qr = new QrCode(version);
        qr.DrawFunctionPatterns();
        qr.DrawCodewords(qr.AddEccAndInterleave(codewords));
        var best = 0;
        var bestPenalty = int.MaxValue;
        for (var mask = 0; mask < 8; mask++)
        {
            qr.ApplyMask(mask);
            qr.DrawFormatBits(mask);
            var penalty = qr.Penalty();
            if (penalty < bestPenalty)
            {
                best = mask;
                bestPenalty = penalty;
            }
            qr.ApplyMask(mask); // deshace (XOR)
        }
        qr.Mask = best;
        qr.ApplyMask(best);
        qr.DrawFormatBits(best);
        return qr;
    }

    private static int CountBits(int version) => version < 10 ? 8 : 16;

    private static int RawDataModules(int version)
    {
        var result = (16 * version + 128) * version + 64;
        if (version >= 2)
        {
            var align = version / 7 + 2;
            result -= (25 * align - 10) * align - 55;
            if (version >= 7) result -= 36;
        }
        return result;
    }

    internal static int DataCodewords(int version) => RawDataModules(version) / 8 - EccPerBlock[version] * Blocks[version];

    // ===================================================================== patrones fijos

    private void SetFunction(int x, int y, bool dark)
    {
        _modules[y, x] = dark;
        _function[y, x] = true;
    }

    private void DrawFunctionPatterns()
    {
        for (var i = 0; i < Size; i++)
        {
            SetFunction(6, i, i % 2 == 0);
            SetFunction(i, 6, i % 2 == 0);
        }
        DrawFinder(3, 3);
        DrawFinder(Size - 4, 3);
        DrawFinder(3, Size - 4);
        var positions = AlignmentPositions();
        var n = positions.Length;
        for (var i = 0; i < n; i++)
            for (var j = 0; j < n; j++)
                if (!((i == 0 && j == 0) || (i == 0 && j == n - 1) || (i == n - 1 && j == 0)))
                    DrawAlignment(positions[i], positions[j]);
        DrawFormatBits(0); // reserva el sitio; se redibuja con la máscara elegida
        DrawVersion();
    }

    private void DrawFinder(int x, int y)
    {
        for (var dy = -4; dy <= 4; dy++)
            for (var dx = -4; dx <= 4; dx++)
            {
                var dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                int xx = x + dx, yy = y + dy;
                if (xx >= 0 && xx < Size && yy >= 0 && yy < Size) SetFunction(xx, yy, dist != 2 && dist != 4);
            }
    }

    private void DrawAlignment(int x, int y)
    {
        for (var dy = -2; dy <= 2; dy++)
            for (var dx = -2; dx <= 2; dx++)
                SetFunction(x + dx, y + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
    }

    internal int[] AlignmentPositions()
    {
        if (Version == 1) return [];
        var n = Version / 7 + 2;
        var step = (Version * 4 + n * 2 + 1) / (n * 2 - 2) * 2;
        var result = new int[n];
        result[0] = 6;
        for (int i = n - 1, pos = Size - 7; i >= 1; i--, pos -= step) result[i] = pos;
        return result;
    }

    /// <summary>Formato (nivel M = 00 y máscara) con su BCH y la máscara 0x5412, en sus dos copias, más el módulo oscuro.</summary>
    private void DrawFormatBits(int mask)
    {
        var bits = FormatBits(mask);
        for (var i = 0; i <= 5; i++) SetFunction(8, i, Bit(bits, i));
        SetFunction(8, 7, Bit(bits, 6));
        SetFunction(8, 8, Bit(bits, 7));
        SetFunction(7, 8, Bit(bits, 8));
        for (var i = 9; i < 15; i++) SetFunction(14 - i, 8, Bit(bits, i));
        for (var i = 0; i < 8; i++) SetFunction(Size - 1 - i, 8, Bit(bits, i));
        for (var i = 8; i < 15; i++) SetFunction(8, Size - 15 + i, Bit(bits, i));
        SetFunction(8, Size - 8, true);
    }

    internal static int FormatBits(int mask)
    {
        var data = (0b00 << 3) | mask; // nivel M
        var rem = data;
        for (var i = 0; i < 10; i++) rem = (rem << 1) ^ ((rem >> 9) * 0x537);
        return ((data << 10) | rem) ^ 0x5412;
    }

    private void DrawVersion()
    {
        if (Version < 7) return;
        var rem = Version;
        for (var i = 0; i < 12; i++) rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
        var bits = (Version << 12) | rem;
        for (var i = 0; i < 18; i++)
        {
            var bit = Bit(bits, i);
            int a = Size - 11 + i % 3, b = i / 3;
            SetFunction(a, b, bit);
            SetFunction(b, a, bit);
        }
    }

    private static bool Bit(int x, int i) => ((x >> i) & 1) != 0;

    // ===================================================================== datos y corrección

    private byte[] AddEccAndInterleave(byte[] data)
    {
        var numBlocks = Blocks[Version];
        var eccLen = EccPerBlock[Version];
        var raw = RawDataModules(Version) / 8;
        var numShort = numBlocks - raw % numBlocks;
        var shortLen = raw / numBlocks;
        var divisor = ReedSolomonDivisor(eccLen);
        var blocks = new List<byte[]>();
        for (int i = 0, k = 0; i < numBlocks; i++)
        {
            var len = shortLen - eccLen + (i < numShort ? 0 : 1);
            var dat = data.AsSpan(k, len).ToArray();
            k += len;
            var ecc = ReedSolomonRemainder(dat, divisor);
            var block = new byte[shortLen + 1];
            dat.CopyTo(block, 0);
            // Los bloques cortos llevan un hueco (que no se usa) para que la corrección quede alineada al final.
            ecc.CopyTo(block, block.Length - eccLen);
            blocks.Add(block);
        }
        var result = new List<byte>(raw);
        for (var i = 0; i < blocks[0].Length; i++)
            for (var j = 0; j < blocks.Count; j++)
                if (i != shortLen - eccLen || j >= numShort) result.Add(blocks[j][i]);
        return result.ToArray();
    }

    internal static byte[] ReedSolomonDivisor(int degree)
    {
        var result = new byte[degree];
        result[degree - 1] = 1;
        byte root = 1;
        for (var i = 0; i < degree; i++)
        {
            for (var j = 0; j < result.Length; j++)
            {
                result[j] = Multiply(result[j], root);
                if (j + 1 < result.Length) result[j] ^= result[j + 1];
            }
            root = Multiply(root, 0x02);
        }
        return result;
    }

    internal static byte[] ReedSolomonRemainder(byte[] data, byte[] divisor)
    {
        var result = new byte[divisor.Length];
        foreach (var b in data)
        {
            var factor = (byte)(b ^ result[0]);
            Array.Copy(result, 1, result, 0, result.Length - 1);
            result[^1] = 0;
            for (var i = 0; i < result.Length; i++) result[i] ^= Multiply(divisor[i], factor);
        }
        return result;
    }

    private static byte Multiply(byte x, byte y)
    {
        var z = 0;
        for (var i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            z ^= ((y >> i) & 1) * x;
        }
        return (byte)z;
    }

    private void DrawCodewords(byte[] data)
    {
        var i = 0;
        for (var right = Size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (var vert = 0; vert < Size; vert++)
            {
                for (var j = 0; j < 2; j++)
                {
                    var x = right - j;
                    var upward = ((right + 1) & 2) == 0;
                    var y = upward ? Size - 1 - vert : vert;
                    if (!_function[y, x] && i < data.Length * 8)
                    {
                        _modules[y, x] = Bit(data[i >> 3], 7 - (i & 7));
                        i++;
                    }
                }
            }
        }
    }

    private void ApplyMask(int mask)
    {
        for (var y = 0; y < Size; y++)
            for (var x = 0; x < Size; x++)
            {
                if (_function[y, x]) continue;
                var invert = mask switch
                {
                    0 => (x + y) % 2 == 0,
                    1 => y % 2 == 0,
                    2 => x % 3 == 0,
                    3 => (x + y) % 3 == 0,
                    4 => (x / 3 + y / 2) % 2 == 0,
                    5 => x * y % 2 + x * y % 3 == 0,
                    6 => (x * y % 2 + x * y % 3) % 2 == 0,
                    _ => ((x + y) % 2 + x * y % 3) % 2 == 0,
                };
                if (invert) _modules[y, x] = !_modules[y, x];
            }
    }

    /// <summary>Penalización de la norma: tramos de 5+, bloques 2×2, patrones parecidos a los de esquina y equilibrio.</summary>
    private int Penalty()
    {
        var result = 0;
        for (var pass = 0; pass < 2; pass++)
        {
            for (var a = 0; a < Size; a++)
            {
                var run = 1;
                for (var b = 1; b < Size; b++)
                {
                    bool cur = pass == 0 ? _modules[a, b] : _modules[b, a], prev = pass == 0 ? _modules[a, b - 1] : _modules[b - 1, a];
                    if (cur == prev) run++;
                    else
                    {
                        if (run >= 5) result += run - 2;
                        run = 1;
                    }
                }
                if (run >= 5) result += run - 2;
                for (var b = 0; b + 10 < Size; b++)
                {
                    bool M(int k) => pass == 0 ? _modules[a, b + k] : _modules[b + k, a];
                    var core = M(0) && !M(1) && M(2) && M(3) && M(4) && !M(5) && M(6);
                    var lightAfter = !M(7) && !M(8) && !M(9) && !M(10);
                    var coreLater = M(4) && !M(5) && M(6) && M(7) && M(8) && !M(9) && M(10);
                    var lightBefore = !M(0) && !M(1) && !M(2) && !M(3);
                    if ((core && lightAfter) || (lightBefore && coreLater)) result += 40;
                }
            }
        }
        var dark = 0;
        for (var y = 0; y < Size; y++)
            for (var x = 0; x < Size; x++)
            {
                if (_modules[y, x]) dark++;
                if (x < Size - 1 && y < Size - 1 && _modules[y, x] == _modules[y, x + 1] && _modules[y, x] == _modules[y + 1, x] && _modules[y, x] == _modules[y + 1, x + 1])
                    result += 3;
            }
        var total = Size * Size;
        var k2 = (Math.Abs(dark * 20 - total * 10) + total - 1) / total - 1;
        return result + Math.Max(0, k2) * 10;
    }
}
