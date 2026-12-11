using Koma.Contracts.Manga;
using Koma.Manga.Domain;
using Koma.Manga.Library;
using Koma.Manga.Services;

namespace Koma.Manga.Rpc;

/// <summary>Conversiones entre los tipos del módulo y los DTO del contrato (los enumerados tienen los mismos nombres).</summary>
internal static class Mapping
{
    /// <summary>Un enumerado del módulo al del contrato (o al revés) por el nombre del valor.</summary>
    public static TTo To<TTo>(this Enum value) where TTo : struct, Enum => Enum.Parse<TTo>(value.ToString());

    public static TTo? ToNullable<TTo>(this Enum? value) where TTo : struct, Enum => value is null ? null : Enum.Parse<TTo>(value.ToString());

    public static MangaRoot Root(this LibraryRoot root) => root == LibraryRoot.Ready ? MangaRoot.Ready : MangaRoot.Downloads;

    public static LibraryRoot Root(this MangaRoot root) => root == MangaRoot.Ready ? LibraryRoot.Ready : LibraryRoot.Downloads;

    public static MangaPathsDto ToDto(this MangaLibraryPaths p) => new(p.Manga, [.. p.Extra], p.Ready, p.Work, p.Exports);

    public static MangaLibraryPaths ToModel(this MangaPathsDto p) => new(p.Manga, [.. p.Extra ?? []], p.Ready, p.Work, p.Exports);

    public static MangaPage<T> Page<T>(IReadOnlyList<T> all, int offset, int count)
    {
        offset = Math.Max(0, offset);
        count = Math.Clamp(count, 0, 5000);
        return new MangaPage<T>(all.Skip(offset).Take(count).ToList(), all.Count, offset);
    }

    public static MangaSaveResult Saved(IReadOnlyList<string> errors) => errors.Count == 0 ? MangaSaveResult.Success : new MangaSaveResult(errors);

    public static MangaEnqueueResult ToDto(this Engine.EnqueueResult r) =>
        new(r.QueueId, r.Added, r.AlreadyQueued, r.AlreadyDownloaded, r.NewQueue, r.SkippedByRules);

    public static MangaDiskJobResult ToDto(this Engine.DiskJobResult r) => new(r.QueueId, r.Added, r.AlreadyQueued);

    public static MangaDiskJobResult ToDto(this Engine.ReadyEnqueueResult r) => new(r.QueueId, r.Chapters, 0);

    public static MangaRecycleResult ToDto(this RecycleResult r) => new(r.Recycled, r.Problems);

    public static MangaChapterEditResult ToDto(this ChapterEditResult r) =>
        new(r.LocalChapterId, r.RelativePath, r.Status, r.Pages, r.Missing, r.BecameComplete, r.Warning);
}

/// <summary>
/// Portadas como ruta de archivo (R-16: no viajan por la tubería): la elegida por el usuario, la de la carpeta de la serie
/// (cover.webp, cover.jpg o la registrada) o la copia en caché de la de la fuente. null si no hay ninguna en disco.
/// </summary>
internal sealed class CoverPaths(LibraryPaths library, CoverService covers)
{
    private static readonly string[] Names = ["cover.webp", "cover.jpg", "cover.png", "cover.jpeg"];

    public string? Of(string? coverUrl, string? folderName, LibraryRoot root, string? coverFile = null)
    {
        if (BookcaseService.CustomFile(coverUrl) is { } custom) return File.Exists(custom) ? custom : null;
        if (!string.IsNullOrEmpty(folderName))
        {
            var dir = Path.Combine(library.SeriesRoot(root, folderName), folderName);
            foreach (var name in coverFile is { Length: > 0 } cf ? Names.Prepend(Path.GetFileName(cf)) : Names)
            {
                var file = Path.Combine(dir, name);
                if (File.Exists(file)) return file;
            }
        }
        if (coverUrl is { Length: > 0 } url && Uri.TryCreate(url, UriKind.Absolute, out _))
        {
            var cached = covers.CachedFile(url);
            if (File.Exists(cached)) return cached;
        }
        // Sin portada de la fuente (las series de la biblioteca), o la de AniList todavía sin bajar: la primera página de su
        // primer capítulo.
        if ((string.IsNullOrEmpty(coverUrl) || Koma.Metadata.AniList.AniListClient.IsCoverUrl(coverUrl)) && !string.IsNullOrEmpty(folderName))
            return covers.FolderCover(Path.Combine(library.SeriesRoot(root, folderName), folderName));
        return null;
    }
}
