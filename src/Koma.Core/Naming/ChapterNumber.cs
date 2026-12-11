using System.Globalization;

namespace Koma.Core.Naming;

/// <summary>
/// Número de capítulo tal como lo publican las fuentes: entero («7»), con decimales («109.5») o con ceros a la
/// izquierda («007»). Se normaliza para comparar y ordenar, y se rellena para los nombres de carpeta («007.5»).
/// </summary>
/// <remarks>
/// Compara por valor: «50.5» y «50.50» son el mismo capítulo. Para nombres de archivo donde los decimales cuentan tal
/// como vienen (bibliotecas con «50.50» y «50.5» distintos) usa <see cref="MangaName.Number"/>.
/// </remarks>
public readonly record struct ChapterNumber : IComparable<ChapterNumber>
{
    private ChapterNumber(string text, decimal value)
    {
        Text = text;
        Value = value;
    }

    /// <summary>Forma normalizada: sin ceros a la izquierda ni decimales sobrantes («7», «109.5», «0»).</summary>
    public string Text { get; }

    public decimal Value { get; }

    /// <summary>Clave de orden para la base de datos.</summary>
    public double SortKey => (double)Value;

    public static bool TryParse(string? input, out ChapterNumber number)
    {
        number = default;
        if (string.IsNullOrWhiteSpace(input)) return false;
        var s = input.Trim().Replace(',', '.');
        if (!decimal.TryParse(s, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) || value < 0)
            return false;
        number = new ChapterNumber(Normalize(value), value);
        return true;
    }

    public static ChapterNumber Parse(string input) =>
        TryParse(input, out var n) ? n : throw new FormatException($"«{input}» no es un número de capítulo válido.");

    /// <summary>Parte entera rellenada con ceros: 5 → «005», 7.5 → «007.5», 1234 → «1234».</summary>
    public string Padded(int width = 3)
    {
        var dot = Text.IndexOf('.');
        return dot < 0 ? Text.PadLeft(width, '0') : Text[..dot].PadLeft(width, '0') + Text[dot..];
    }

    public int CompareTo(ChapterNumber other) => Value.CompareTo(other.Value);

    public static bool operator <(ChapterNumber a, ChapterNumber b) => a.Value < b.Value;
    public static bool operator >(ChapterNumber a, ChapterNumber b) => a.Value > b.Value;
    public static bool operator <=(ChapterNumber a, ChapterNumber b) => a.Value <= b.Value;
    public static bool operator >=(ChapterNumber a, ChapterNumber b) => a.Value >= b.Value;

    public override string ToString() => Text;

    private static string Normalize(decimal value) => value.ToString("0.############################", CultureInfo.InvariantCulture);
}

/// <summary>Rango de capítulos «desde/hasta» (ambos incluidos), con decimales.</summary>
public readonly record struct ChapterRange(ChapterNumber From, ChapterNumber To)
{
    public static bool TryParse(string? from, string? to, out ChapterRange range, out string? error)
    {
        range = default;
        error = null;
        if (!ChapterNumber.TryParse(from, out var a)) { error = "Escribe el capítulo inicial (admite decimales, p. ej. 105.5)."; return false; }
        if (!ChapterNumber.TryParse(to, out var b)) { error = "Escribe el capítulo final (admite decimales, p. ej. 120)."; return false; }
        if (b < a) { error = "El capítulo final es anterior al inicial."; return false; }
        range = new ChapterRange(a, b);
        return true;
    }

    public bool Contains(ChapterNumber n) => n >= From && n <= To;
}
