using Koma.Cbz;
using Koma.Manga.Domain;
using Koma.Manga.Persistence;
using Koma.Manga.Sources;
using Microsoft.EntityFrameworkCore;

namespace Koma.Manga.Library;

/// <summary>De qué ficha de qué fuente salieron los archivos de una serie, según sus chapter.json.</summary>
/// <param name="Chapters">Cuántos capítulos en disco dicen venir de esa fuente.</param>
public sealed record SeriesOrigin(string SourceId, string SourceName, string Url, string? Title, int Chapters);

/// <summary>
/// La fuente de una serie de la biblioteca: los capítulos descargados llevan en su chapter.json la
/// fuente, la URL de la ficha y el título. Se toma la fuente que más se repite y se leen unos pocos manifiestos hasta dar
/// con una URL que reconozca una fuente activa.
/// </summary>
public sealed class SeriesOriginService(IDbContextFactory<MangaDbContext> contextFactory, LibraryPaths library, SourceRegistry registry)
{
    private const int ManifestsToTry = 5;

    public async Task<SeriesOrigin?> FindAsync(int seriesId, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var rows = await db.LocalChapters.AsNoTracking()
            .Where(c => c.SeriesId == seriesId && c.SourceId != null && c.SourceId != LocalSeries.SourceId)
            .Select(c => new { c.Root, c.RelativePath, c.SourceId, c.IndexedAt }).ToListAsync(ct);
        if (rows.Count == 0) return await FromSidecarAsync(db, seriesId, ct);
        var main = rows.GroupBy(r => r.SourceId!, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).First();
        foreach (var row in main.OrderByDescending(r => r.IndexedAt).Take(ManifestsToTry))
        {
            var full = Path.Combine(library.SeriesRoot(row.Root, row.RelativePath.Split('/')[0]), row.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (ReadManifest(full) is not { } m || m.Text("mangaUrl") is not { Length: > 0 } url) continue;
            if (registry.Detect(url) is not { } found) continue;
            var d = found.Source.Descriptor;
            return new SeriesOrigin(d.Id, d.Name, url, m.Text("manga"), main.Count());
        }
        return await FromSidecarAsync(db, seriesId, ct);
    }

    /// <summary>
    /// Sin chapter.json que lo digan: la ficha que recuerda la carpeta de la biblioteca (<c>.koma</c>), si en otra instalación
    /// la serie ya se había comparado con una fuente.
    /// </summary>
    private async Task<SeriesOrigin?> FromSidecarAsync(MangaDbContext db, int seriesId, CancellationToken ct)
    {
        var folder = await db.LocalChapters.AsNoTracking().Where(c => c.SeriesId == seriesId).Select(c => new { c.Root, c.RelativePath }).FirstOrDefaultAsync(ct);
        if (folder is null) return null;
        var top = folder.RelativePath.Split('/')[0];
        var file = Path.Combine(library.SeriesRoot(folder.Root, top), LibrarySidecarService.FolderName, "series", top + ".json");
        try
        {
            if (!File.Exists(file)) return null;
            using var doc = System.Text.Json.JsonDocument.Parse(await File.ReadAllBytesAsync(file, ct));
            if (!doc.RootElement.TryGetProperty("url", out var u) || u.GetString() is not { Length: > 0 } url || registry.Detect(url) is not { } found) return null;
            var count = await db.LocalChapters.CountAsync(c => c.SeriesId == seriesId, ct);
            var title = doc.RootElement.TryGetProperty("title", out var t) ? t.GetString() : null;
            return new SeriesOrigin(found.Source.Descriptor.Id, found.Source.Descriptor.Name, url, title, count);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static ChapterManifest? ReadManifest(string path)
    {
        try
        {
            if (path.EndsWith(".cbz", StringComparison.OrdinalIgnoreCase))
            {
                if (!File.Exists(path)) return null;
                using var cbz = CbzReader.Open(path);
                return cbz.ReadManifest();
            }
            return Directory.Exists(path) ? ChapterManifest.Load(Path.Combine(path, ChapterManifest.FileName)) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            return null; // archivo en uso o dañado: se prueba con otro
        }
    }
}
