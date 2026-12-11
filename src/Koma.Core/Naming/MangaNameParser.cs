using System.Text.RegularExpressions;
using Koma.Core.Text;

namespace Koma.Core.Naming;

/// <summary>
/// Serie, número y tomo deducidos del nombre de un capítulo o tomo de manga. Vacío = sin ese dato.
/// </summary>
/// <param name="Number">
/// El número como viene en el nombre, sin ceros a la izquierda: «45», «42.02», «19.50», «1-B» (otra parte del 1). Los
/// decimales no se recortan porque en bibliotecas reales «50.1», «50.50» y «50.70» son capítulos distintos.
/// </param>
/// <param name="Volume">El tomo, entero sin ceros a la izquierda («3»).</param>
public sealed record MangaName(string Series = "", string Number = "", string Volume = "")
{
    public static readonly MangaName Empty = new();

    public bool IsEmpty => Series.Length == 0 && Number.Length == 0 && Volume.Length == 0;

    /// <summary>
    /// El número como <see cref="ChapterNumber"/> (para comparar y ordenar por valor: «19.50» = 19.5), o null si no hay
    /// número o es una parte con letra («1-B»).
    /// </summary>
    public ChapterNumber? Chapter => ChapterNumber.TryParse(Number, out var n) ? n : null;
}

/// <summary>
/// Parser de nombres de manga: «One Piece - Cap 1050», «Berserk Tomo 3», «Capítulo 12» dentro de la carpeta de la
/// serie… Entrega el
/// número también como <see cref="ChapterNumber"/>. No accede al disco. Para vídeo, ver
/// <see cref="MediaNameParser"/>.
/// </summary>
public static partial class MangaNameParser
{
    // «Tomo 3», «Vol.2», «Volumen 01», «T03», «V01» (la «v» sola, solo pegada al número).
    [GeneratedRegex(@"(?<!\p{L})(?:vol(?:umen|ume)?|tomo|t|v(?=\d))\.?\s*(\d{1,4})(?!\d)", RegexOptions.IgnoreCase)]
    private static partial Regex VolumeRx();

    // El número puede venir pegado al título: «Capítulo 042.02discípulo» → 42.02. Detrás, un guion con una letra o una cifra
    // («01-B»: otra parte del 1; «23-5»: el 23.5).
    [GeneratedRegex(@"(?<!\p{L})(?:cap(?:[ií]tulo)?|ch(?:apter|ap)?|c|ep(?:isodio|isode)?|#)\.?\s*(\d{1,5}(?:[.,]\d{1,2})?)(?!\d)(?:-([a-z]|\d)(?![\p{L}\d]))?", RegexOptions.IgnoreCase)]
    private static partial Regex ChapterRx();

    [GeneratedRegex(@"(?<![\d.,])(\d{1,5}(?:[.,]\d{1,2})?)(?:-([a-z]|\d))?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingNumberRx();

    [GeneratedRegex(@"^\s*(\d{1,5}(?:[.,]\d{1,2})?)(?:-([a-z]|\d))?(?=\s|$|[-_])", RegexOptions.IgnoreCase)]
    private static partial Regex LeadingNumberRx();

    [GeneratedRegex(@"\[[^\]]*\]|\([^)]*\)|\{[^}]*\}")]
    private static partial Regex TagsRx();

    /// <summary>
    /// Serie, número y tomo adivinados del nombre (sin extensión). Si el nombre no trae número ni tomo no se adivina nada
    /// (<see cref="MangaName.Empty"/>).
    /// </summary>
    /// <param name="parent">La carpeta que lo contiene: la serie, si el nombre solo dice «Capítulo 12».</param>
    public static MangaName Guess(string name, string? parent)
    {
        var clean = TagsRx().Replace(name, " ");
        string volume = "", number = "";
        // La serie es lo que va antes del número; lo de después es el título del capítulo («Capítulo 3 El regreso»).
        var cut = clean.Length;
        if (VolumeRx().Match(clean) is { Success: true } v)
        {
            volume = Number(v.Groups[1].Value);
            cut = v.Index;
        }
        if (ChapterRx().Match(clean) is { Success: true } c)
        {
            number = Number(c.Groups[1].Value, c.Groups[2].Value);
            cut = Math.Min(cut, c.Index);
        }
        else if (volume.Length == 0 && TrailingNumberRx().Match(clean) is { Success: true } t)
        {
            number = Number(t.Groups[1].Value, t.Groups[2].Value);
            cut = t.Index;
        }
        else if (volume.Length == 0 && LeadingNumberRx().Match(clean) is { Success: true } l)
        {
            number = Number(l.Groups[1].Value, l.Groups[2].Value); // «259 - Un sábado maravilloso»
            cut = 0;
        }
        if (volume.Length == 0 && number.Length == 0) return MangaName.Empty;
        var series = TitleNormalizer.Tidy(clean[..cut]);
        if (!series.Any(char.IsLetter) && parent is not null)
        {
            series = TitleNormalizer.Tidy(VolumeRx().Replace(TagsRx().Replace(parent, " "), " "));
        }
        return new MangaName(series.Any(char.IsLetter) ? series : "", number, volume);
    }

    /// <summary>
    /// «045» → «45», «12,5» → «12.5», «001.00» → «1». Los decimales quedan como vienen («50.1», «50.50» y «50.70» son
    /// capítulos distintos). Detrás del número: «01-B» → «1-B»; «23-5» → «23.5».
    /// </summary>
    private static string Number(string s, string suffix = "")
    {
        s = s.Replace(',', '.');
        var dot = s.IndexOf('.');
        var whole = (dot < 0 ? s : s[..dot]).TrimStart('0');
        var fraction = dot < 0 || s[(dot + 1)..].All(ch => ch == '0') ? "" : s[dot..];
        var n = (whole.Length == 0 ? "0" : whole) + fraction;
        if (suffix.Length == 0) return n;
        return char.IsDigit(suffix[0]) ? (fraction.Length == 0 ? n + "." + suffix : n) : n + "-" + suffix.ToUpperInvariant();
    }

    /// <summary>
    /// La serie según la carpeta donde está el capítulo o el tomo: su nombre («Naruto»), o si la carpeta es a su vez un
    /// tomo o un capítulo («Prison School Volumen 27 (259-268)», «Volumen 19»), la serie que diga ella o la de más arriba.
    /// </summary>
    public static string SeriesFromFolder(string folder)
    {
        var name = Path.GetFileName(folder.TrimEnd('\\', '/'));
        if (string.IsNullOrEmpty(name)) return "";
        var clean = TagsRx().Replace(name, " ");
        // Solo con «Tomo», «Volumen», «Capítulo»…: un número suelto puede ser parte del nombre de la serie («Imori 201»).
        if (!VolumeRx().IsMatch(clean) && !ChapterRx().IsMatch(clean)) return TitleNormalizer.Tidy(clean);
        return Guess(name, Path.GetFileName(Path.GetDirectoryName(folder.TrimEnd('\\', '/'))) is { Length: > 0 } up ? up : null).Series;
    }

    /// <summary>
    /// Nombre de archivo ordenado: «Serie - Capítulo 001», «Serie - Capítulo 050.50», «Serie - Tomo 01»; null si no hay
    /// serie, número ni tomo.
    /// </summary>
    public static string? FileNameFor(string series, MangaName m)
    {
        if (series.Length == 0) return null;
        if (m.Number.Length > 0)
        {
            var i = m.Number.IndexOfAny(['.', '-']);
            var whole = i < 0 ? m.Number : m.Number[..i];
            return $"{series} - Capítulo {whole.PadLeft(3, '0')}{(i < 0 ? "" : m.Number[i..])}";
        }
        return m.Volume.Length > 0 ? $"{series} - Tomo {m.Volume.PadLeft(2, '0')}" : null;
    }
}
