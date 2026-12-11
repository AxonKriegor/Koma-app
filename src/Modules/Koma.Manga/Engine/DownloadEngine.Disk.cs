using Microsoft.EntityFrameworkCore;
using Koma.Manga.Domain;
using Koma.Core.Naming;
using Koma.Core.IO;
using Koma.Core.Imaging;
using Koma.Core.Text;
using Koma.Manga.Downloads;
using Koma.Cbz;
using Koma.Cbz.Optimize;

namespace Koma.Manga.Engine;

/// <summary>Colas del carril de disco: exportar a CBZ limpios y convertir carpetas a CBZ.</summary>
public sealed partial class DownloadEngine
{
    /// <summary>Archivos que pueden quedar en la carpeta de un capítulo además de las páginas: se borran con ella.</summary>
    private static readonly HashSet<string> Disposable = new(StringComparer.OrdinalIgnoreCase)
        { ChapterManifest.FileName, "ComicInfo.xml", "Thumbs.db", "desktop.ini", ".DS_Store" };

    /// <summary>Carpeta física del capítulo (la principal de su raíz o una adicional, D-11).</summary>
    private string RootPathOf(LocalChapter chapter) => _settings.Library.SeriesRoot(chapter.Root, chapter.RelativePath.Split('/')[0]);

    /// <summary>Marca el capítulo como en marcha y avisa del progreso (las colas de disco cuentan capítulos).</summary>
    private async Task<(QueueItem Item, int Done, int Total)> StartDiskItemAsync(int queueId, int itemId, CancellationToken ct)
    {
        QueueItem item;
        int total, done;
        await using (var db = await _db.CreateDbContextAsync(ct))
        {
            item = await db.QueueItems.Include(i => i.LocalChapter).FirstAsync(i => i.Id == itemId, ct);
            item.State = QueueItemState.Running;
            item.Attempts++;
            total = await db.QueueItems.CountAsync(i => i.QueueId == queueId, ct);
            done = await db.QueueItems.CountAsync(i => i.QueueId == queueId && i.State != QueueItemState.Waiting && i.State != QueueItemState.Running, ct);
            await db.SaveChangesAsync(ct);
        }
        _live[queueId] = new LiveProgress(queueId, item.Label, done, total, 0, 0, DateTime.UtcNow, IsMove: true);
        Progress?.Invoke(_live[queueId]);
        return (item, done, total);
    }

    private void DiskItemDone(int queueId, string label, int done, int total)
    {
        _live[queueId] = new LiveProgress(queueId, label, done + 1, total, 0, 0, DateTime.UtcNow, IsMove: true);
        Progress?.Invoke(_live[queueId]);
    }

    /// <summary>
    /// Exporta un capítulo a un CBZ limpio (sin páginas quitadas, renumerado, con ComicInfo.xml y sin chapter.json) en
    /// la carpeta de exportación. Si el CBZ exportado ya salió de esta misma versión del capítulo, no se rehace.
    /// </summary>
    private async Task<string?> RunExportItemAsync(int queueId, int itemId, CancellationToken ct)
    {
        var (item, done, total) = await StartDiskItemAsync(queueId, itemId, ct);
        var chapter = item.LocalChapter;
        if (chapter is null)
        {
            await CompleteItemAsync(itemId, QueueItemState.Failed, "El capítulo ya no está en la biblioteca.", ct: ct);
            return null;
        }
        var settings = _settings.Current;
        var rootPath = RootPathOf(chapter);
        var source = Path.GetFullPath(Path.Combine(rootPath, chapter.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
        var exportRoot = Path.GetFullPath(settings.ExportDirectory);
        string folder;
        await using (var db = await _db.CreateDbContextAsync(ct))
        {
            var s = await db.Series.AsNoTracking().Where(x => x.Id == chapter.SeriesId).Select(x => new { x.FolderName, x.Title }).FirstOrDefaultAsync(ct);
            folder = PathSanitizer.Segment(s?.FolderName ?? s?.Title ?? chapter.RelativePath.Split('/')[0], 120);
        }
        if (!Library.LibraryPaths.IsInside(source, rootPath))
        {
            await CompleteItemAsync(itemId, QueueItemState.Failed, "Ruta fuera de las carpetas de la biblioteca.", ct: ct);
            return null;
        }

        try
        {
            var result = await Task.Run(() =>
            {
                var loaded = LoadedChapter.Load(source);
                var manifest = loaded.Manifest is { } m ? new ChapterManifest(m) : null;
                var fallback = Path.GetFileNameWithoutExtension(chapter.RelativePath.Split('/').Last());
                var name = manifest is not null ? ChapterArchive.FileName(manifest, fallback) : PathSanitizer.Segment(fallback, 180) + ".cbz";
                var output = Path.GetFullPath(Path.Combine(exportRoot, folder, name));
                if (!Library.LibraryPaths.IsInside(output, exportRoot)) throw new IOException("Ruta de exportación no válida.");
                var stamp = $"{LoadedChapter.StampOf(source)}|{string.Join(',', loaded.ExcludedPages().Order())}|{(settings.ExportWebpToJpg ? "jpg" : "orig")}";
                var signature = "Koma|" + stamp;
                // Las exportaciones de antes de la 0.16 llevan otro prefijo (sin «|»): si el resto coincide, siguen al día.
                if (File.Exists(output) && ChapterArchive.CommentOf(output) is { } previous && previous.EndsWith("|" + stamp, StringComparison.Ordinal)
                    && previous[..(previous.Length - stamp.Length - 1)] is { Length: > 0 and < 32 } prefix && !prefix.Contains('|'))
                    return (Output: output, Pages: -1);
                var report = ChapterVerifier.Verify(loaded, settings.MinImageBytes);
                var pages = ChapterArchive.BuildClean(loaded, report, allowIncomplete: false, output, settings.ExportWebpToJpg, signature);
                return (Output: output, Pages: pages);
            }, ct);
            var relative = Path.GetRelativePath(exportRoot, result.Output).Replace('\\', '/');
            if (result.Pages < 0)
            {
                await CompleteItemAsync(itemId, QueueItemState.AlreadyDone, null, relative, ct: CancellationToken.None);
                await LogAsync(queueId, LogLevelKind.Info, $"{item.Label}: sin cambios desde la última exportación");
            }
            else
            {
                await CompleteItemAsync(itemId, QueueItemState.Done, null, relative, ct: CancellationToken.None);
                await LogAsync(queueId, LogLevelKind.Success, $"{item.Label} exportado ({result.Pages} páginas) → {relative}");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException)
        {
            await CompleteItemAsync(itemId, QueueItemState.Failed, e.Message, ct: CancellationToken.None);
            await LogAsync(queueId, LogLevelKind.Error, $"{item.Label}: {e.Message}");
            return null;
        }
        DiskItemDone(queueId, item.Label, done, total);
        return null;
    }

    /// <summary>
    /// Convierte un capítulo guardado como carpeta a CBZ junto a ella: se empaqueta, se comprueba que el CBZ tiene las
    /// mismas páginas válidas y solo entonces se borra la carpeta (si tiene archivos que no son del capítulo, se conserva).
    /// El registro del índice pasa al CBZ: las posiciones de lectura y las páginas quitadas se mantienen.
    /// </summary>
    private async Task<string?> RunConvertItemAsync(int queueId, int itemId, CancellationToken ct)
    {
        var (item, done, total) = await StartDiskItemAsync(queueId, itemId, ct);
        var chapter = item.LocalChapter;
        if (chapter is null || chapter.Format != ChapterFormat.Folder)
        {
            await CompleteItemAsync(itemId, QueueItemState.AlreadyDone, null, chapter?.RelativePath, ct: ct);
            DiskItemDone(queueId, item.Label, done, total);
            return null;
        }
        var rootPath = RootPathOf(chapter);
        var dir = Path.GetFullPath(Path.Combine(rootPath, chapter.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
        var cbz = dir.TrimEnd(Path.DirectorySeparatorChar) + ".cbz";
        if (!Library.LibraryPaths.IsInside(dir, rootPath) || !Library.LibraryPaths.IsInside(cbz, rootPath))
        {
            await CompleteItemAsync(itemId, QueueItemState.Failed, "Ruta fuera de las carpetas de la biblioteca.", ct: ct);
            return null;
        }
        if (File.Exists(cbz))
        {
            await CompleteItemAsync(itemId, QueueItemState.Failed, $"Ya existe {Path.GetFileName(cbz)}: no se sobrescribe.", ct: ct);
            await LogAsync(queueId, LogLevelKind.Warning, $"{item.Label}: ya existe {Path.GetFileName(cbz)} junto a la carpeta; no se toca ninguno de los dos");
            return null;
        }

        bool kept;
        try
        {
            kept = await Task.Run(() =>
            {
                if (!Directory.Exists(dir)) throw new IOException("La carpeta del capítulo ya no existe.");
                var minBytes = _settings.Current.MinImageBytes;
                var before = ChapterVerifier.Verify(LoadedChapter.Load(dir), minBytes);
                ChapterArchive.Pack(dir, cbz, null);
                var after = ChapterVerifier.Verify(LoadedChapter.Load(cbz), minBytes);
                if (after.ValidFiles.Count != before.ValidFiles.Count || !after.ValidFiles.Keys.SequenceEqual(before.ValidFiles.Keys))
                {
                    File.Delete(cbz);
                    throw new InvalidDataException($"El CBZ no tiene las mismas páginas que la carpeta ({after.ValidFiles.Count} de {before.ValidFiles.Count}); la carpeta se conserva.");
                }
                // Solo se borra si no hay nada que no sea del capítulo (otros archivos o subcarpetas).
                var others = Directory.EnumerateFileSystemEntries(dir).Select(Path.GetFileName).OfType<string>()
                    .Where(n => !ChapterArchive.PageName().IsMatch(n) && !Disposable.Contains(n)).ToList();
                if (others.Count > 0) return true;
                Directory.Delete(dir, recursive: true);
                return false;
            }, ct);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException)
        {
            await CompleteItemAsync(itemId, QueueItemState.Failed, e.Message, ct: CancellationToken.None);
            await LogAsync(queueId, LogLevelKind.Error, $"{item.Label}: {e.Message}");
            return null;
        }

        var relative = chapter.RelativePath + ".cbz";
        await using (var db = await _db.CreateDbContextAsync(CancellationToken.None))
        {
            await db.LocalChapters.Where(c => c.Root == chapter.Root && c.RelativePath == relative && c.Id != chapter.Id).ExecuteDeleteAsync(CancellationToken.None);
            if (kept)
            {
                // La carpeta sigue (con otros archivos): el CBZ es un capítulo nuevo del índice y la carpeta se queda como estaba.
            }
            else
            {
                await db.LocalChapters.Where(c => c.Id == chapter.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(c => c.RelativePath, relative).SetProperty(c => c.Format, ChapterFormat.Cbz), CancellationToken.None);
            }
        }
        await _indexer.IndexChapterAsync(chapter.Root, rootPath, cbz, CancellationToken.None);
        await CompleteItemAsync(itemId, QueueItemState.Done, null, relative, ct: CancellationToken.None);
        await LogAsync(queueId, kept ? LogLevelKind.Warning : LogLevelKind.Success, kept
            ? $"{item.Label} → {Path.GetFileName(cbz)} (la carpeta se conserva: tiene otros archivos)"
            : $"{item.Label} → {Path.GetFileName(cbz)} comprobado; carpeta borrada");
        DiskItemDone(queueId, item.Label, done, total);
        return null;
    }
}
