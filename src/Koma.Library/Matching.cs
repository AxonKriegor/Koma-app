using Koma.Core.Naming;

namespace Koma.Library;

/// <summary>
/// Propone a qué pertenece un archivo de la biblioteca. <see cref="MatchResult.SeriesId"/> es la serie y
/// <see cref="MatchResult.EpisodeId"/> el elemento concreto (episodio o capítulo); sin elemento no se asocia solo.
/// </summary>
public interface IMatcher
{
    MatchResult? Match(string rootId, string relativePath);
}

/// <summary>El emparejamiento de vídeos: <see cref="MediaNameParser"/> sobre la ruta y <see cref="SeriesMatcher"/> contra el catálogo.</summary>
public sealed class VideoMatcher(IReadOnlyList<MatchCandidate> candidates) : IMatcher
{
    public MatchResult? Match(string rootId, string relativePath) => SeriesMatcher.Match(MediaNameParser.Parse(relativePath), candidates);
}

public enum MatchKind
{
    /// <summary>Confianza suficiente y elemento concreto: se asocia sin revisión.</summary>
    Auto,
    /// <summary>Hay propuesta, pero la decide el usuario.</summary>
    NeedsReview,
    Unmatched,
}

/// <summary>Qué hacer con un archivo nuevo (o pendiente) según el emparejador.</summary>
/// <param name="Known">La fila registrada si el archivo ya existía (pendiente de emparejar); null si es nuevo.</param>
/// <param name="LooksLikeCopy">El nombre parece una copia («(1)», «copia»): no debería quedar como principal.</param>
/// <param name="SharesTarget">
/// Otro archivo de este mismo escaneo, anterior en la lista, se asoció solo al mismo elemento: este es un duplicado. Si
/// el elemento ya tenía principal en la base, también lo será el primero: eso lo decide el módulo al asociar.
/// </param>
public sealed record MatchDecision<T>(string RootId, string RelativePath, T? Known, MatchKind Kind, MatchResult? Result, bool LooksLikeCopy, bool SharesTarget)
    where T : class;
