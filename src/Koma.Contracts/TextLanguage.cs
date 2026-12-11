using System.Text.RegularExpressions;

namespace Koma.Contracts;

/// <summary>
/// Idioma de una sinopsis (sin servicios externos): cuenta palabras muy frecuentes del español y del inglés. Lo usan los
/// módulos (¿la sinopsis de la fuente está en español?) y las fichas (mostrar «Traducir» solo si está en inglés).
/// </summary>
public static partial class TextLanguage
{
    private static readonly HashSet<string> Spanish = ["el", "la", "los", "las", "de", "del", "que", "y", "en", "un", "una", "es", "por", "con", "para", "su", "sus",
        "se", "al", "lo", "como", "pero", "más", "mas", "este", "esta", "ella", "él", "cuando", "donde", "sin", "sobre", "entre", "también", "porque", "ser", "ha", "han"];

    private static readonly HashSet<string> English = ["the", "and", "of", "to", "a", "in", "is", "his", "her", "with", "that", "for", "on", "as", "by", "he", "she",
        "they", "their", "from", "but", "an", "who", "has", "have", "this", "be", "are", "was", "will", "into", "when", "after", "what"];

    [GeneratedRegex(@"[\p{L}']+")]
    private static partial Regex Words();

    /// <summary>«es», «en» o null si no está claro (texto corto o de otro idioma).</summary>
    public static string? Detect(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        int es = 0, en = 0;
        foreach (Match m in Words().Matches(text.ToLowerInvariant()))
        {
            if (Spanish.Contains(m.Value)) es++;
            if (English.Contains(m.Value)) en++;
        }
        if (es + en < 3) return null;
        return es >= en * 1.5 ? "es" : en >= es * 1.5 ? "en" : null;
    }

    public static bool IsSpanish(string? text) => Detect(text) == "es";

    public static bool IsEnglish(string? text) => Detect(text) == "en";
}
