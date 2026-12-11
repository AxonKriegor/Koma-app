using Koma.Cbz;
using Koma.Manga.Sources;

namespace Koma.Manga.Downloads;

/// <summary>
/// Puente entre lo que lee una fuente (<see cref="ChapterInfo"/>) y Koma.Cbz, que no conoce las fuentes: los datos del
/// chapter.json (<see cref="ChapterSeed"/>) y la identidad para el nombre de la carpeta (<see cref="ChapterIdentity"/>).
/// </summary>
public static class ChapterSeeds
{
    public static ChapterSeed ToSeed(this ChapterInfo c) => new()
    {
        Source = c.Source,
        SourceUrl = c.SourceUrl,
        UploadId = c.UploadId,
        MangaTitle = c.MangaTitle,
        MangaUrl = c.MangaUrl,
        ChapterNumber = c.ChapterNumber,
        ChapterTitle = c.ChapterTitle,
        ScanName = c.ScanName,
        ScanUrl = c.ScanUrl,
        PublishedAt = c.PublishedAt,
        Authors = Strings(c.Metadata.GetValueOrDefault("authors")),
        Artists = Strings(c.Metadata.GetValueOrDefault("artists")),
        Genres = Strings(c.Metadata.GetValueOrDefault("genres")),
        MangaType = c.Metadata.GetValueOrDefault("mangaType") as string,
        CoverUrl = c.Metadata.GetValueOrDefault("coverUrl") as string,
        PageCount = c.PageCount,
        Pages = [.. c.Pages.Select(p => (p.Index, (string?)p.ImageUrl))],
    };

    public static ChapterIdentity Identity(this ChapterInfo c) => new(c.MangaTitle, c.ChapterNumber, c.ChapterTitle, c.ScanName, c.UploadId);

    private static IReadOnlyList<string> Strings(object? v) => v as IEnumerable<string> is { } list ? [.. list] : [];
}
