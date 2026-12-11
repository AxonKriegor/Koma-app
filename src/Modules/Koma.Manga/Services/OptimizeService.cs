using Microsoft.EntityFrameworkCore;
using Koma.Manga.Domain;
using Koma.Core.Naming;
using Koma.Core.IO;
using Koma.Core.Imaging;
using Koma.Core.Text;
using Koma.Manga.Downloads;
using Koma.Cbz;
using Koma.Cbz.Optimize;
using Koma.Manga.Engine;
using Koma.Manga.Persistence;

namespace Koma.Manga.Services;

/// <summary>Ahorro estimado antes de optimizar.</summary>
/// <param name="Chapters">Capítulos completos que se revisarían.</param>
/// <param name="TotalBytes">Lo que ocupan ahora.</param>
/// <param name="EstimatedSaved">Bytes que se ahorrarían (estimado con unas páginas de muestra).</param>
/// <param name="Sampled">Capítulos de muestra.</param>
public sealed record OptimizeEstimateResult(int Chapters, long TotalBytes, long EstimatedSaved, int Sampled, int AlreadyOptimized)
{
    public double Percent => TotalBytes <= 0 ? 0 : EstimatedSaved * 100.0 / TotalBytes;
}

/// <summary>
/// Optimizar imágenes (serie o biblioteca): estima el ahorro antes recomprimiendo unas páginas de muestra y pone en cola
/// el trabajo (carril de disco, <see cref="DiskJobsService.OptimizeAsync"/>). El ahorro real se ve al terminar la cola.
/// </summary>
public sealed class OptimizeService(IDbContextFactory<MangaDbContext> contextFactory, DownloadSettingsService settings, DiskJobsService diskJobs)
{
    public int Quality => settings.Current.OptimizeQuality;

    /// <summary>Cambia la calidad (50–100) y la guarda con los ajustes de descargas.</summary>
    public async Task<IReadOnlyList<string>> SetQualityAsync(int quality, CancellationToken ct = default) =>
        quality == settings.Current.OptimizeQuality ? [] : await settings.SaveAsync(settings.Current with { OptimizeQuality = quality }, ct);

    /// <summary>Estima el ahorro con como mucho <paramref name="sampleChapters"/> capítulos repartidos (4 páginas de cada uno).</summary>
    public async Task<OptimizeEstimateResult> EstimateAsync(int? seriesId, int quality, int sampleChapters = 6, CancellationToken ct = default)
    {
        List<(LibraryRoot Root, string RelativePath, long Bytes)> chapters;
        await using (var db = await contextFactory.CreateDbContextAsync(ct))
        {
            chapters = (await db.LocalChapters.AsNoTracking()
                    .Where(c => c.State == LocalChapterState.Complete && c.SeriesId != null && (seriesId == null || c.SeriesId == seriesId))
                    .OrderBy(c => c.SeriesId).ThenBy(c => c.RelativePath)
                    .Select(c => new { c.Root, c.RelativePath, c.Bytes }).ToListAsync(ct))
                .Select(c => (c.Root, c.RelativePath, c.Bytes)).ToList();
        }
        var total = chapters.Sum(c => c.Bytes);
        if (chapters.Count == 0) return new OptimizeEstimateResult(0, 0, 0, 0, 0);
        var s = settings.Current;
        var step = Math.Max(1, chapters.Count / Math.Max(1, sampleChapters));
        long before = 0, after = 0;
        int sampled = 0, optimized = 0;
        for (var i = 0; i < chapters.Count && sampled < sampleChapters; i += step)
        {
            ct.ThrowIfCancellationRequested();
            var c = chapters[i];
            var root = settings.Library.SeriesRoot(c.Root, c.RelativePath.Split('/')[0]);
            var path = Path.GetFullPath(Path.Combine(root, c.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!Library.LibraryPaths.IsInside(path, root) || !File.Exists(path) && !Directory.Exists(path)) continue;
            try
            {
                var e = await Task.Run(() => ChapterOptimizer.Estimate(path, new OptimizeSettings(quality)), ct);
                before += e.Total;
                after += e.EstimatedAfter;
                sampled++;
                if (e.AlreadyOptimized) optimized++;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                // un capítulo ilegible no cuenta para la muestra
            }
        }
        var saved = before <= 0 ? 0 : (long)(total * ((before - after) / (double)before));
        return new OptimizeEstimateResult(chapters.Count, total, Math.Max(0, saved), sampled, optimized);
    }

    /// <summary>Pone en cola la optimización (una cola por serie). Devuelve los capítulos añadidos y las series.</summary>
    public async Task<(int Chapters, int Series)> EnqueueAsync(int? seriesId, CancellationToken ct = default)
    {
        var r = await diskJobs.OptimizeAsync(seriesId, ct);
        return (r.Sum(x => x.Added), r.Count(x => x.Added > 0));
    }
}
