using Microsoft.EntityFrameworkCore;
using Koma.Manga.Domain;
using Koma.Core.Naming;
using Koma.Core.IO;
using Koma.Core.Imaging;
using Koma.Core.Text;
using Koma.Manga.Downloads;
using Koma.Cbz;
using Koma.Cbz.Optimize;
using Koma.Manga.Persistence;

namespace Koma.Manga.Engine;

/// <summary>Colas del carril de disco: optimizar las imágenes de los capítulos (recomprimir a WebP).</summary>
public sealed partial class DownloadEngine
{
    /// <summary>
    /// Optimiza un capítulo (<see cref="ChapterOptimizer"/>): copia «.part» comprobada y solo entonces sustituye. Lo que
    /// ahorra queda en <see cref="QueueItem.Bytes"/> para el resumen de la cola. Un fallo deja el original intacto.
    /// </summary>
    private async Task<string?> RunOptimizeItemAsync(int queueId, int itemId, CancellationToken ct)
    {
        var (item, done, total) = await StartDiskItemAsync(queueId, itemId, ct);
        var chapter = item.LocalChapter;
        if (chapter is null || chapter.State != LocalChapterState.Complete)
        {
            await CompleteItemAsync(itemId, QueueItemState.AlreadyDone, chapter is null ? "El capítulo ya no está en la biblioteca." : "Incompleto: no se toca.", ct: ct);
            DiskItemDone(queueId, item.Label, done, total);
            return null;
        }
        var rootPath = RootPathOf(chapter);
        var path = Path.GetFullPath(Path.Combine(rootPath, chapter.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!Library.LibraryPaths.IsInside(path, rootPath))
        {
            await CompleteItemAsync(itemId, QueueItemState.Failed, "Ruta fuera de las carpetas de la biblioteca.", ct: ct);
            return null;
        }
        var settings = _settings.Current;
        var quality = await QualityForAsync(chapter.SeriesId, settings.OptimizeQuality, ct);
        OptimizeOutcome result;
        try
        {
            if (!File.Exists(path) && !Directory.Exists(path)) throw new IOException("El capítulo ya no está en el disco.");
            result = await Task.Run(() => ChapterOptimizer.Optimize(path, new OptimizeSettings(quality), settings.MinImageBytes, ct), ct);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException)
        {
            await CompleteItemAsync(itemId, QueueItemState.Failed, e.Message, ct: CancellationToken.None);
            await LogAsync(queueId, LogLevelKind.Error, $"{item.Label}: {e.Message} (el original no se ha tocado)");
            return null;
        }

        if (result.Replaced)
        {
            await _indexer.IndexChapterAsync(chapter.Root, rootPath, path, CancellationToken.None);
            await CompleteItemAsync(itemId, QueueItemState.Done, null, chapter.RelativePath, ct: CancellationToken.None);
            await using (var db = await _db.CreateDbContextAsync(CancellationToken.None))
                await db.QueueItems.Where(i => i.Id == itemId).ExecuteUpdateAsync(s => s.SetProperty(i => i.Bytes, result.Saved), CancellationToken.None);
            await LogAsync(queueId, LogLevelKind.Success, $"{item.Label}: {result.Message}");
        }
        else
        {
            await CompleteItemAsync(itemId, QueueItemState.AlreadyDone, null, chapter.RelativePath, ct: CancellationToken.None);
            await LogAsync(queueId, LogLevelKind.Info, $"{item.Label}: {result.Message}");
        }
        DiskItemDone(queueId, item.Label, done, total);
        return null;
    }

    /// <summary>
    /// Calidad con la que se optimiza un capítulo: la del Taller de su serie (D-06, <see cref="SeriesRules.OptimizeQuality"/>)
    /// si la tiene, o la general de Descargas.
    /// </summary>
    private async Task<int> QualityForAsync(int? seriesId, int general, CancellationToken ct)
    {
        if (seriesId is not { } id) return general;
        await using var db = await _db.CreateDbContextAsync(ct);
        var json = await db.Series.Where(s => s.Id == id).Select(s => s.Rules).FirstOrDefaultAsync(ct);
        return SeriesRules.Parse(json).OptimizeQuality ?? general;
    }

    /// <summary>«ahorro real: 120 MB (35 % menos en los capítulos optimizados)».</summary>
    private static async Task<string> OptimizeSummaryAsync(MangaDbContext db, DownloadQueue q)
    {
        var optimized = q.Items.Where(i => i.State == QueueItemState.Done && i.LocalChapterId != null).ToList();
        var saved = optimized.Sum(i => i.Bytes);
        if (saved <= 0) return "sin ahorro: ningún capítulo compensaba";
        var ids = optimized.Select(i => i.LocalChapterId!.Value).ToList();
        var after = await db.LocalChapters.Where(c => ids.Contains(c.Id)).Select(c => c.Bytes).ToListAsync();
        var before = after.Sum() + saved;
        return $"ahorro real: {ChapterOptimizer.Size(saved)} ({ChapterOptimizer.Saving(before, before - saved):0} % menos en {optimized.Count} {(optimized.Count == 1 ? "capítulo" : "capítulos")})";
    }
}
