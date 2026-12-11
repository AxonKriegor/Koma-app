using System.Text.RegularExpressions;

namespace Koma.Core.Naming;

public enum EpisodePattern
{
    None = 0,
    /// <summary>S01E02, s1e2, S01.E02, S01E01E02.</summary>
    SeasonEpisode,
    /// <summary>1x02.</summary>
    Cross,
    /// <summary>Solo episodio con temporada deducida de la carpeta («Season 2/E05»).</summary>
    EpisodeInSeasonFolder,
    /// <summary>Solo número de episodio, sin temporada («E05», «Ep 5»).</summary>
    EpisodeOnly,
    /// <summary>Numeración absoluta típica del anime («Título - 22»).</summary>
    Absolute,
    /// <summary>Tres dígitos («105» = ¿T1 E05?). Ambiguo.</summary>
    Compact,
    /// <summary>Especial u OVA (temporada 0).</summary>
    Special,
}

public sealed record ParsedMediaName(
    string? Title,
    string? FolderTitle,
    int? Year,
    int? Season,
    int? Episode,
    int? EpisodeEnd,
    EpisodePattern Pattern,
    string? Quality)
{
    public bool HasEpisode => Episode is not null;
}

/// <summary>
/// Interpreta la ruta relativa de un vídeo («Serie/Season 01/Serie.S01E02.1080p.mkv») para deducir
/// serie, temporada y episodio. No accede al disco.
/// </summary>
public static partial class MediaNameParser
{
    [GeneratedRegex(@"[Ss](?<s>\d{1,2})[ ._-]?[Ee](?<e>\d{1,4})(?:[ ._-]?[Ee-](?<e2>\d{1,4}))?(?!\d)")]
    private static partial Regex SxxExx();

    [GeneratedRegex(@"(?<![\dA-Za-z])(?<s>\d{1,2})[xX](?<e>\d{2,3})(?!\d)")]
    private static partial Regex Cross();

    [GeneratedRegex(@"(?<![A-Za-z])(?:SP|OVA|OAD|Special|Especial)(?:[ ._]*-?[ ._]*(?<e>\d{1,2}))?(?![A-Za-z\d])", RegexOptions.IgnoreCase)]
    private static partial Regex Special();

    [GeneratedRegex(@"(?<![A-Za-z])(?:E|Ep|Episodio|Episode|Cap|Capitulo|Capítulo)[ ._-]?(?<e>\d{1,4})(?!\d)", RegexOptions.IgnoreCase)]
    private static partial Regex EpisodeOnly();

    [GeneratedRegex(@"\s-\s(?<e>\d{1,4})(?:-(?<e2>\d{1,4}))?(?:v\d)?(?:\s|$)")]
    private static partial Regex AbsoluteDash();

    // «01 - La jefa oculta…», «01_[Grupo]»: el episodio al principio del nombre.
    [GeneratedRegex(@"^(?<e>\d{1,3})(?:v\d|[ªº])?(?:\s*-|\s|$)")]
    private static partial Regex Leading();

    // «[Grupo] Serie 1 [Akira]», «Hunter x Hunter 001»: el episodio al final, separado por un espacio (con punto es Compact).
    [GeneratedRegex(@"(?<=\S\s)(?<e>\d{1,4})(?:v\d)?$")]
    private static partial Regex Trailing();

    [GeneratedRegex(@"(?<!\d)(?<s>[1-9])(?<e>\d{2})(?![\dp])", RegexOptions.IgnoreCase)]
    private static partial Regex Compact();

    [GeneratedRegex(@"(?<!\d)(?<q>2160|1080|720|576|480)[pi](?![A-Za-z])", RegexOptions.IgnoreCase)]
    private static partial Regex Quality();

    [GeneratedRegex(@"(?:^|[\s(\[._-])(?<y>(?:19|20)\d{2})(?:[\s)\]._-]|$)")]
    private static partial Regex Year();

    [GeneratedRegex(@"^(?:Season|Temporada|Temp|Series|Serie|S)[ ._-]*(?<s>\d{1,2})$", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonFolder();

    [GeneratedRegex(@"^(?:Specials|Especiales|Extras?)$", RegexOptions.IgnoreCase)]
    private static partial Regex SpecialsFolder();

    [GeneratedRegex(@"\[[^\]]*\]|\{[^}]*\}")]
    private static partial Regex Brackets();

    [GeneratedRegex(@"\b(?:x26[45]|h\.?26[45]|hevc|avc|web-?dl|webrip|bluray|bdrip|hdtv|dvdrip|remux|aac|ac3|dts|10bit|hdr|proper|repack)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ReleaseTags();

    public static ParsedMediaName Parse(string relativePath)
    {
        var parts = relativePath.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
        var fileName = Path.GetFileNameWithoutExtension(parts[^1]);
        var folders = parts[..^1];

        // Carpetas: temporada («Season 02») y título de la serie (la carpeta más cercana que no sea de temporada).
        int? folderSeason = null;
        int? folderYear = null;
        string? folderTitle = null;
        for (var i = folders.Length - 1; i >= 0; i--)
        {
            var f = folders[i].Trim();
            var sm = SeasonFolder().Match(f);
            if (sm.Success) { folderSeason ??= int.Parse(sm.Groups["s"].Value); continue; }
            if (SpecialsFolder().IsMatch(f)) { folderSeason ??= 0; continue; }
            folderTitle = CleanTitle(f, out folderYear);
            break;
        }

        var quality = Quality().Match(fileName) is { Success: true } qm ? qm.Groups["q"].Value + "p" : null;
        // Se quitan etiquetas entre corchetes ([Grupo], [1080p]) y marcas técnicas para no confundirlas con números.
        var name = Brackets().Replace(fileName, " ");
        name = Quality().Replace(name, " ");
        name = ReleaseTags().Replace(name, " ");
        var spaced = Regex.Replace(name.Replace('_', ' ').Replace('.', ' '), @"\s+", " ").Trim();

        Match m;
        if ((m = SxxExx().Match(spaced)).Success)
            return Build(spaced, m, int.Parse(m.Groups["s"].Value), int.Parse(m.Groups["e"].Value),
                m.Groups["e2"].Success ? int.Parse(m.Groups["e2"].Value) : null, EpisodePattern.SeasonEpisode);
        if ((m = Cross().Match(spaced)).Success)
            return Build(spaced, m, int.Parse(m.Groups["s"].Value), int.Parse(m.Groups["e"].Value), null, EpisodePattern.Cross);
        if ((m = Special().Match(spaced)).Success)
            return Build(spaced, m, 0, m.Groups["e"].Success ? int.Parse(m.Groups["e"].Value) : null, null, EpisodePattern.Special);
        if ((m = EpisodeOnly().Match(spaced)).Success)
            return Build(spaced, m, folderSeason, int.Parse(m.Groups["e"].Value), null,
                folderSeason is null ? EpisodePattern.EpisodeOnly : EpisodePattern.EpisodeInSeasonFolder);
        // Sin puntos (con espacios): así se distingue «Serie 105» (episodio 105) de «Serie.105» (T1 E05).
        // El número del principio va antes que « - 22»: en «05 - 800 millones» el episodio es el 5.
        var plain = Regex.Replace(name.Replace('_', ' '), @"\s+", " ").Trim();
        if ((m = Leading().Match(plain)).Success)
            return Build(plain, m, folderSeason, int.Parse(m.Groups["e"].Value), null,
                folderSeason is null ? EpisodePattern.Absolute : EpisodePattern.EpisodeInSeasonFolder);
        if ((m = AbsoluteDash().Match(spaced)).Success)
            return Build(spaced, m, folderSeason, int.Parse(m.Groups["e"].Value), m.Groups["e2"].Success ? int.Parse(m.Groups["e2"].Value) : null,
                folderSeason is null ? EpisodePattern.Absolute : EpisodePattern.EpisodeInSeasonFolder);
        if ((m = Trailing().Match(plain)).Success && !IsYear(m.Groups["e"].Value))
            return Build(plain, m, folderSeason, int.Parse(m.Groups["e"].Value), null,
                folderSeason is null ? EpisodePattern.Absolute : EpisodePattern.EpisodeInSeasonFolder);

        // Los números de tres cifras solo se interpretan después de quitar el año.
        var withoutYear = Year().Replace(spaced, " ");
        if ((m = Compact().Match(withoutYear)).Success)
            return Build(withoutYear, m, int.Parse(m.Groups["s"].Value), int.Parse(m.Groups["e"].Value), null, EpisodePattern.Compact);

        var title = CleanTitle(spaced, out var y);
        return new ParsedMediaName(NullIfEmpty(title), folderTitle, y ?? folderYear, null, null, null, EpisodePattern.None, quality);

        ParsedMediaName Build(string text, Match match, int? season, int? episode, int? episodeEnd, EpisodePattern pattern)
        {
            var t = CleanTitle(text[..match.Index], out var year);
            if (year is null) CleanTitle(spaced, out year);
            return new ParsedMediaName(NullIfEmpty(t), folderTitle, year ?? folderYear, season, episode, episodeEnd, pattern, quality);
        }
    }

    /// <summary>Título legible a partir de un nombre de archivo o carpeta: sin año, sin separadores sobrantes.</summary>
    public static string CleanTitle(string text, out int? year)
    {
        year = null;
        var cleaned = Brackets().Replace(text, " ");
        var ym = Year().Match(cleaned);
        if (ym.Success)
        {
            year = int.Parse(ym.Groups["y"].Value);
            cleaned = cleaned.Remove(ym.Index, ym.Length).Insert(ym.Index, " ");
        }
        // El punto entre cifras se conserva («2.5 Jigen»); el resto separa palabras («Low.Orbit»).
        cleaned = Regex.Replace(cleaned, @"(?<!\d)\.|\.(?!\d)", " ").Replace('_', ' ').Replace("()", " ");
        cleaned = Regex.Replace(cleaned, @"\s+", " ").Trim(' ', '-', '–', '—', '(', ')');
        return cleaned;
    }

    private static string? NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : s;

    private static bool IsYear(string digits) => digits.Length == 4 && (digits.StartsWith("19", StringComparison.Ordinal) || digits.StartsWith("20", StringComparison.Ordinal));
}
