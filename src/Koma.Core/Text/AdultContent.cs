namespace Koma.Core.Text;

/// <summary>
/// ¿Es contenido para adultos? Por los géneros que ponen las fuentes («+18», «Adulto», «Erótico», «Smut», «Hentai»…).
/// «Ecchi» y «Maduro» no cuentan: son insinuación o temas adultos, no contenido explícito.
/// </summary>
public static class AdultContent
{
    private static readonly HashSet<string> Genres = new(StringComparer.Ordinal)
    {
        "18", "19", "adulto", "adultos", "adult", "erotica", "erotico", "eroticos", "smut", "hentai", "pornografico", "porno",
        "pornographic", "manhwa 19", "manhwa 18", "contenido adulto", "sexual violence",
    };

    /// <summary>Nombres normalizados (sin tildes ni signos) de los géneros adultos, para consultas en la base.</summary>
    public static IReadOnlyCollection<string> NormalizedGenres => Genres;

    public static bool IsAdultGenre(string? genre)
    {
        var n = TitleNormalizer.Normalize(genre);
        return n.Length > 0 && Genres.Contains(n);
    }

    public static bool AnyAdult(IEnumerable<string?> genres) => genres.Any(IsAdultGenre);

    /// <summary>Palabras que por sí solas indican contenido explícito.</summary>
    private static readonly string[] Strong = ["hentai", "porno", "pornografic", "pornographic", "nsfw", "r18", "xxx", "orgia", "orgy"];

    /// <summary>Palabras que solas no bastan (pueden salir en una sinopsis normal): hacen falta dos distintas.</summary>
    private static readonly string[] Weak =
        ["sexo", "sexual", "erotic", "lujuri", "desnud", "follar", "coger", "smut", "lemon", "fetich", "lasciv"];

    /// <summary>
    /// ¿El título o la sinopsis delatan contenido para adultos aunque la fuente no lo etiquete? Una palabra fuerte
    /// («hentai», «porno»…) o dos débiles distintas («sexo» y «erótico»…). Se compara sin tildes y por inicio de palabra.
    /// </summary>
    public static bool LooksAdult(string? title, string? synopsis)
    {
        var words = $"{TitleNormalizer.Normalize(title)} {TitleNormalizer.Normalize(synopsis)}".Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Any(w => Strong.Any(s => w.StartsWith(s, StringComparison.Ordinal)))) return true;
        // Ninguna raíz es prefijo de otra: cada palabra cuenta como mucho para una.
        return Weak.Count(k => words.Any(w => w.StartsWith(k, StringComparison.Ordinal))) >= 2;
    }
}
