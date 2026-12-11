using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace Koma.Core.IO;

/// <summary>Nombres de archivo y carpeta válidos en Windows.</summary>
/// <remarks>
/// Para saber si una ruta está dentro de otra, usa <see cref="PathAuthorizer.IsInside"/> (raíz primero).
/// </remarks>
public static partial class PathSanitizer
{
    [GeneratedRegex(@"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\..*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex Reserved();

    [GeneratedRegex(@"[\x00-\x1F\x7F]")]
    private static partial Regex ControlChars();

    [GeneratedRegex(@"\s*:\s*")]
    private static partial Regex Colon();

    [GeneratedRegex(@"[<>""/\\|?*]")]
    private static partial Regex InvalidChars();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"( - ){2,}")]
    private static partial Regex RepeatedDash();

    [GeneratedRegex(@"^(\d+)([.,]\d+)?$")]
    private static partial Regex PlainNumber();

    /// <summary>
    /// Un segmento (sin separadores): sin &lt; &gt; : " / \ | ? * ni caracteres de control, sin puntos ni espacios
    /// finales (Windows los ignora) y sin nombres reservados. "Cap. 145: Título" → "Cap. 145 - Título".
    /// </summary>
    public static string Segment(string name, int maxLength = 120)
    {
        name = WebUtility.HtmlDecode(name);
        name = ControlChars().Replace(name, "");
        name = Colon().Replace(name, " - ");
        name = InvalidChars().Replace(name, "");
        name = Spaces().Replace(name, " ");
        name = RepeatedDash().Replace(name, " - ");
        name = name.Trim(' ', '.', '\t', '-');
        if (name.Length > maxLength) name = name[..maxLength].TrimEnd(' ', '.');
        if (name is "" or "." or "..") name = "_";
        return Reserved().IsMatch(name) ? "_" + name : name;
    }

    /// <summary>Ceros de las páginas: mínimo <paramref name="min"/> dígitos, más con 1000+ páginas.</summary>
    public static int PagePadding(int total, int min = 3) => Math.Max(min, Math.Max(1, total).ToString(CultureInfo.InvariantCulture).Length);

    /// <summary>"5" → "005", "109.5" → "109.5", "7.5" → "007.5", "Extra" → "Extra".</summary>
    public static string PadChapterNumber(string number, int width = 3)
    {
        number = number.Trim();
        var m = PlainNumber().Match(number);
        return m.Success ? m.Groups[1].Value.PadLeft(width, '0') + m.Groups[2].Value : number;
    }
}
