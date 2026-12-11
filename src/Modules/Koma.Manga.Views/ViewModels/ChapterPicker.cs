using Koma.Contracts.Manga;

namespace Koma.Manga.Views.ViewModels;

/// <summary>
/// Qué versiones poner en cola para un rango de capítulos: los que no están en disco ni en cola, con el scan preferido
/// si lo tiene (si no, la versión más reciente). Lo usan la ficha, Inicio («Descargar 213–240») y Añadir.
/// </summary>
public static class ChapterPicker
{
    /// <summary>Tamaño de página al pedir los capítulos de la ficha (el contrato los da paginados).</summary>
    public const int PageSize = 200;

    /// <summary>Lee todos los capítulos de la ficha, página a página.</summary>
    public static async Task<List<MangaChapterDto>> LoadAllAsync(IMangaService library, int seriesId, CancellationToken cancellationToken = default)
    {
        var all = new List<MangaChapterDto>();
        var offset = 0;
        while (true)
        {
            var page = await library.GetChaptersAsync(seriesId, offset, PageSize, cancellationToken);
            all.AddRange(page.Items);
            if (!page.HasMore || page.Items.Count == 0) break;
            offset = page.Offset + page.Items.Count;
        }
        return all;
    }

    /// <summary>¿Se puede poner en cola? (pendiente, incompleto o fallido).</summary>
    public static bool IsDownloadable(MangaChapterDto chapter) =>
        chapter.Versions.Count > 0 && chapter.Status is MangaChapterStatus.Pending or MangaChapterStatus.Incomplete or MangaChapterStatus.Failed;

    /// <summary>La versión a descargar de un capítulo: la del scan preferido o la publicada más tarde.</summary>
    public static MangaVersionDto? PickVersion(MangaChapterDto chapter, string? preferredGroup)
    {
        if (chapter.Versions.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(preferredGroup)
            && chapter.Versions.FirstOrDefault(v => string.Equals(v.Group, preferredGroup, StringComparison.OrdinalIgnoreCase)) is { } preferred)
            return preferred;
        return chapter.Versions.OrderByDescending(v => v.PublishedAt ?? DateOnly.MinValue).First();
    }

    /// <summary>Versiones de los capítulos descargables entre <paramref name="from"/> y <paramref name="to"/> (incluidos).</summary>
    public static IReadOnlyList<int> PickRange(IEnumerable<MangaChapterDto> chapters, decimal from, decimal to, string? preferredGroup)
    {
        if (from > to) (from, to) = (to, from);
        return chapters
            .Where(IsDownloadable)
            .Where(c => MangaFormat.ChapterValue(c.Number) is { } n ? n >= from && n <= to : (decimal)c.SortKey >= from && (decimal)c.SortKey <= to)
            .OrderBy(c => c.SortKey)
            .Select(c => PickVersion(c, preferredGroup)?.Id)
            .OfType<int>()
            .ToList();
    }

    /// <summary>Los scans que aparecen en los capítulos, el que más aporta primero.</summary>
    public static IReadOnlyList<string> Groups(IEnumerable<MangaChapterDto> chapters) => chapters
        .SelectMany(c => c.Versions)
        .Where(v => !string.IsNullOrWhiteSpace(v.Group))
        .GroupBy(v => v.Group!, StringComparer.OrdinalIgnoreCase)
        .OrderByDescending(g => g.Count())
        .Select(g => g.Key)
        .ToList();
}
