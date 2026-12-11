using System.Globalization;
using System.Text;

namespace Koma.Core.Text;

/// <summary>
/// Títulos de los tres orígenes en un solo lugar. Hay dos operaciones distintas y no se pueden unir en una:
/// <list type="bullet">
/// <item><see cref="Normalize"/>: clave para buscar y comparar. Pierde mayúsculas, tildes
/// y puntuación, así que no sirve para mostrar ni para nombres de archivo.</item>
/// <item><see cref="Tidy"/>: limpieza para mostrar (la serie que se deduce de un nombre). Conserva
/// mayúsculas, tildes y signos interiores («One Punch-Man», «Asa Made Jugyou Chu!»); solo quita lo que sobra en los bordes.</item>
/// </list>
/// </summary>
public static class TitleNormalizer
{
    /// <summary>
    /// Clave comparable: sin acentos, en minúsculas, sin puntuación y con espacios simples.
    /// "Código Ámbar", "codigo.ambar" y "CÓDIGO-ÁMBAR" producen "codigo ambar".
    /// </summary>
    /// <remarks>
    /// Los apóstrofos se eliminan sin separar ("Grey's" → "greys", antes "grey s") y el resultado se vuelve a
    /// componer (FormC), para que el coreano y otros alfabetos que FormD descompone queden como se escribieron.
    /// </remarks>
    public static string Normalize(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return "";

        var decomposed = title.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        var pendingSpace = false;

        foreach (var c in decomposed)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(c);
            if (category == UnicodeCategory.NonSpacingMark) continue;

            if (char.IsLetterOrDigit(c))
            {
                if (pendingSpace && sb.Length > 0) sb.Append(' ');
                sb.Append(char.ToLowerInvariant(c));
                pendingSpace = false;
            }
            else if (c != '\'' && c != '’')
            {
                // Los apóstrofos se eliminan sin separar ("Grey's" → "greys"); el resto separa palabras.
                pendingSpace = true;
            }
        }

        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    /// <summary>
    /// Para mostrar: sin separadores sueltos ni espacios de más: «One Piece - » → «One Piece», «Serie_Uno» → «Serie Uno».
    /// </summary>
    public static string Tidy(string? s) =>
        string.Join(' ', (s ?? "").Replace('_', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim(' ', '-', '–', '.', ',', ':', ';', '~');
}
