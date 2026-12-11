using Koma.Contracts.Manga;

namespace Koma.Manga.Views.ViewModels;

/// <summary>Qué se puede hacer con el capítulo en que sigue el anime.</summary>
public enum WhereNextAction { None, Read, Download }

/// <summary>
/// «¿Dónde sigue el anime?» (D-10) para una serie: el anime adapta hasta <see cref="AdaptedTo"/>, la historia sigue en
/// <see cref="Next"/> y ese capítulo está en disco, disponible en la fuente o todavía no.
/// </summary>
public sealed record WhereNextInfo(MangaAnimeLink Link, decimal AdaptedTo, decimal Next, WhereNextAction Action, string? LatestInSource, string SourceName)
{
    public string NextText => MangaFormat.ChapterText(Next);
    public string AdaptedText => MangaFormat.ChapterText(AdaptedTo);

    public string StatusText => Action switch
    {
        WhereNextAction.Read => "Está en disco.",
        WhereNextAction.Download => $"Disponible en {SourceName}, no descargado.",
        _ => Link.Airing ? "El anime sigue en emisión: los tramos pueden crecer." : "Todavía no está disponible en la fuente.",
    };

    public string ActionLabel => Action switch
    {
        WhereNextAction.Read => $"Leer desde el {NextText}",
        WhereNextAction.Download => LatestInSource is { } last && last != NextText ? $"Descargar {NextText}–{last}" : $"Descargar el {NextText}",
        _ => "",
    };

    /// <summary>Último visto del anime llevado al manga (≈ capítulo), si el shell lo sabe.</summary>
    public string? WatchedText => Link.WatchedToChapter is { } w ? MangaFormat.ChapterText(w) : null;
}

/// <summary>Calcula <see cref="WhereNextInfo"/> con el catálogo guardado de la serie (sin consultar a nadie).</summary>
public static class WhereNext
{
    /// <summary>Capítulos del catálogo que se piden de una vez (los catálogos largos llegan a unos 1.200).</summary>
    public const int CatalogPage = 2000;

    public static async Task<WhereNextInfo?> ResolveAsync(IMangaService library, MangaAnimeLink link, string sourceName, CancellationToken cancellationToken = default)
    {
        if (link.AdaptedTo is not { } adapted || link.NextChapter is not { } next) return null;
        var catalog = await library.GetCatalogAsync(link.MangaSeriesId, 0, CatalogPage, cancellationToken);
        return FromCatalog(link, adapted, next, catalog, sourceName);
    }

    public static WhereNextInfo FromCatalog(MangaAnimeLink link, decimal adapted, decimal next, MangaCatalogDto? catalog, string sourceName)
    {
        var action = WhereNextAction.None;
        if (catalog is not null)
        {
            var chapter = catalog.Chapters.Items.FirstOrDefault(c => MangaFormat.ChapterValue(c.Number) == next);
            action = chapter?.State switch
            {
                CatalogChapterState.Read or CatalogChapterState.OnDisk => WhereNextAction.Read,
                CatalogChapterState.Available => WhereNextAction.Download,
                _ when chapter is null && MangaFormat.ChapterValue(catalog.LatestInSource) >= next => WhereNextAction.Download,
                _ => WhereNextAction.None,
            };
        }
        var latest = MangaFormat.ChapterValue(catalog?.LatestInSource) is { } l ? MangaFormat.ChapterText(l) : null;
        return new WhereNextInfo(link, adapted, next, action, latest, sourceName);
    }

    /// <summary>
    /// El enlace que se destaca en Inicio: uno con tramos y que ya no se emite; primero los vistos enteros (es cuando la
    /// pregunta tiene sentido), luego cualquiera.
    /// </summary>
    public static MangaAnimeLink? PickHero(IEnumerable<MangaAnimeLink> links)
    {
        var candidates = links.Where(l => l.NextChapter is not null && !l.Airing).ToList();
        return candidates.FirstOrDefault(l => l.WatchedAll) ?? candidates.FirstOrDefault();
    }
}
