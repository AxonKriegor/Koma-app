using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Koma.Manga.Domain;
using Koma.Core.Naming;
using Koma.Core.IO;
using Koma.Core.Imaging;
using Koma.Core.Text;
using Koma.Manga.Downloads;
using Koma.Cbz;
using Koma.Cbz.Optimize;
using Koma.Manga.Library;

namespace Koma.Manga.Engine;

/// <summary>Colas del carril de disco: pasar capítulos a Listas y devolverlos a la carpeta de mangas.</summary>
public sealed partial class DownloadEngine
{
    /// <summary>Solo pruebas: copiar y verificar aunque origen y destino estén en el mismo disco.</summary>
    internal bool AlwaysCopyMoves { get; set; }

    private (LibraryRoot From, LibraryRoot To, string FromPath, string ToPath) MoveRoots(QueueKind kind)
    {
        var s = _settings.Current;
        return kind == QueueKind.MoveToReady
            ? (LibraryRoot.Downloads, LibraryRoot.Ready, s.DownloadsRoot, s.ReadyRoot)
            : (LibraryRoot.Ready, LibraryRoot.Downloads, s.ReadyRoot, s.DownloadsRoot);
    }

    /// <summary>Mueve un capítulo. Un fallo deja el capítulo en el origen, intacto, y la cola sigue con el siguiente.</summary>
    private async Task<string?> RunMoveItemAsync(int queueId, QueueKind kind, int itemId, CancellationToken ct)
    {
        var (from, to, fromPath, toPath) = MoveRoots(kind);
        QueueItem item;
        int total, done;
        string? unifiedFolder = null;
        string? unifiedTitle = null;
        await using (var db = await _db.CreateDbContextAsync(ct))
        {
            item = await db.QueueItems.Include(i => i.LocalChapter).FirstAsync(i => i.Id == itemId, ct);
            item.State = QueueItemState.Running;
            item.Attempts++;
            total = await db.QueueItems.CountAsync(i => i.QueueId == queueId, ct);
            done = await db.QueueItems.CountAsync(i => i.QueueId == queueId && i.State != QueueItemState.Waiting && i.State != QueueItemState.Running, ct);
            await db.SaveChangesAsync(ct);
            // Unificación: los capítulos que trajeron otras series se colocan en la carpeta de la base.
            if (kind == QueueKind.MoveToReady && await db.Queues.Where(q => q.Id == queueId).Select(q => q.SeriesId).FirstAsync(ct) is { } sid
                && await db.Series.AnyAsync(s => s.UnifiedIntoId == sid, ct))
            {
                var baseSeries = await db.Series.FirstAsync(s => s.Id == sid, ct);
                if (string.IsNullOrEmpty(baseSeries.FolderName))
                {
                    baseSeries.FolderName = PathSanitizer.Segment(baseSeries.Title);
                    await db.SaveChangesAsync(ct);
                }
                unifiedFolder = baseSeries.FolderName;
                unifiedTitle = baseSeries.Title;
            }
        }
        _live[queueId] = new LiveProgress(queueId, item.Label, done, total, 0, 0, DateTime.UtcNow, IsMove: true);
        Progress?.Invoke(_live[queueId]);

        var chapter = item.LocalChapter;
        // Unificación: un capítulo que ya está en Listas pero en otra carpeta se coloca en la de la base.
        var withinReady = chapter is not null && unifiedFolder is not null && chapter.Root == to
            && !chapter.RelativePath.StartsWith(unifiedFolder + "/", StringComparison.OrdinalIgnoreCase);
        if (chapter is null || chapter.Root != from && !withinReady)
        {
            await CompleteItemAsync(itemId, QueueItemState.AlreadyDone, null, chapter?.RelativePath, ct: ct);
            return null;
        }
        var targetRelative = unifiedFolder is null ? chapter.RelativePath : UnifiedTarget(chapter, unifiedFolder, toPath);
        var relative = chapter.RelativePath.Replace('/', Path.DirectorySeparatorChar);
        // Koma: la carpeta física de cada lado es la de la serie (la principal o una adicional de la biblioteca, D-11).
        fromPath = _settings.Library.SeriesRoot(withinReady ? to : from, chapter.RelativePath.Split('/')[0]);
        toPath = _settings.Library.SeriesRoot(to, targetRelative.Split('/')[0]);
        var source = Path.GetFullPath(Path.Combine(fromPath, relative));
        var target = Path.GetFullPath(Path.Combine(toPath, targetRelative.Replace('/', Path.DirectorySeparatorChar)));
        if (!Library.LibraryPaths.IsInside(source, fromPath) || !Library.LibraryPaths.IsInside(target, toPath))
        {
            await CompleteItemAsync(itemId, QueueItemState.Failed, "Ruta fuera de las carpetas de la biblioteca.", ct: ct);
            return null;
        }

        try
        {
            await ChapterMover.MoveAsync(source, target, ct, AlwaysCopyMoves);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            await CompleteItemAsync(itemId, QueueItemState.Failed, e.Message, ct: CancellationToken.None);
            await LogAsync(queueId, LogLevelKind.Error, $"{item.Label}: {e.Message} (sigue en el origen)");
            return null;
        }

        // Unificación: el CBZ lleva el nombre de la serie unificada en su ComicInfo.xml (los lectores de
        // cómics la ven como una sola serie). Se reescribe en una copia comprobada; si no se puede, el capítulo queda igual.
        var bytes = chapter.Bytes;
        if (unifiedTitle is not null && SetSeriesName(target, unifiedTitle) is { } newSize) bytes = newSize;

        // El mismo registro del índice cambia de carpeta: las posiciones de lectura y las páginas quitadas viajan con él.
        await using (var db = await _db.CreateDbContextAsync(CancellationToken.None))
        {
            await db.LocalChapters.Where(c => c.Root == to && c.RelativePath == targetRelative && c.Id != chapter.Id).ExecuteDeleteAsync(CancellationToken.None);
            await db.LocalChapters.Where(c => c.Id == chapter.Id).ExecuteUpdateAsync(s => s.SetProperty(c => c.Root, to).SetProperty(c => c.RelativePath, targetRelative)
                .SetProperty(c => c.Bytes, bytes).SetProperty(c => c.IndexedAt, _clock.UtcNow), CancellationToken.None);
        }
        await CompleteItemAsync(itemId, QueueItemState.Done, null, targetRelative, ct: CancellationToken.None);
        await LogAsync(queueId, LogLevelKind.Success, $"{item.Label} → {(to == LibraryRoot.Ready ? "Listas" : "Biblioteca")}");
        _live[queueId] = new LiveProgress(queueId, item.Label, done + 1, total, 0, 0, DateTime.UtcNow, IsMove: true);
        Progress?.Invoke(_live[queueId]);
        return null;
    }

    /// <summary>
    /// Pone «seriesName» en el chapter.json de un CBZ (y con ello «Series» en su ComicInfo.xml). Devuelve el tamaño nuevo,
    /// o null si no hacía falta o no se pudo (el archivo queda como estaba).
    /// </summary>
    internal long? SetSeriesName(string cbz, string series)
    {
        if (!cbz.EndsWith(".cbz", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            var manifest = ChapterArchive.ReadManifest(cbz);
            if (manifest is null || manifest.Text("seriesName") == series) return null;
            manifest.Data["seriesName"] = series;
            ChapterArchive.Rewrite(cbz, manifest, []);
            return new FileInfo(cbz).Length;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            _logger.LogInformation("No se pudo poner el nombre de la serie unificada en {File}: {Message}", Path.GetFileName(cbz), e.Message);
            return null;
        }
    }

    /// <summary>
    /// Destino en Listas de un capítulo de una unificación: la carpeta de la base con el mismo nombre de archivo; si ya
    /// existe uno con ese nombre (otra fuente numera igual), se le añade la fuente («Capitulo 012 [VisorManga].cbz»).
    /// </summary>
    internal static string UnifiedTarget(LocalChapter chapter, string folder, string toPath)
    {
        var slash = chapter.RelativePath.IndexOf('/');
        var name = slash < 0 ? chapter.RelativePath : chapter.RelativePath[(slash + 1)..];
        if (slash >= 0 && chapter.RelativePath[..slash].Equals(folder, StringComparison.OrdinalIgnoreCase)) return chapter.RelativePath;
        var candidate = $"{folder}/{name}";
        if (!Exists(candidate)) return candidate;
        var ext = chapter.Format != ChapterFormat.Folder ? Path.GetExtension(name) : "";
        var stem = ext.Length > 0 ? name[..^ext.Length] : name;
        var tag = PathSanitizer.Segment(Koma.Manga.Sources.SourceCatalog.NameOf(chapter.SourceId), 40);
        candidate = $"{folder}/{stem} [{tag}]{ext}";
        for (var n = 2; Exists(candidate); n++) candidate = $"{folder}/{stem} [{tag} {n}]{ext}";
        return candidate;

        bool Exists(string rel)
        {
            var full = Path.Combine(toPath, rel.Replace('/', Path.DirectorySeparatorChar));
            return File.Exists(full) || Directory.Exists(full);
        }
    }

    /// <summary>Al terminar: la portada viaja con la serie, la carpeta vacía del origen se borra y la serie cambia de lista.</summary>
    private async Task FinishMoveAsync(int queueId, QueueKind kind)
    {
        var (from, to, fromPath, toPath) = MoveRoots(kind);
        int? seriesId;
        List<string> folders;
        await using (var db = await _db.CreateDbContextAsync())
        {
            seriesId = await db.Queues.Where(q => q.Id == queueId).Select(q => q.SeriesId).FirstAsync();
            folders = (await db.QueueItems.Where(i => i.QueueId == queueId && i.State == QueueItemState.Done && i.ResultPath != null).Select(i => i.ResultPath!).ToListAsync())
                .Select(p => p.Split('/')[0]).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        foreach (var name in folders)
        {
            var src = Path.Combine(_settings.Library.SeriesRoot(from, name), name);
            var dst = Path.Combine(_settings.Library.SeriesRoot(to, name), name);
            try
            {
                if (!Directory.Exists(src) || !Directory.Exists(dst)) continue;
                var hasChapters = Directory.EnumerateFiles(src, "*.cbz").Any() || Directory.EnumerateDirectories(src).Any();
                foreach (var cover in Directory.EnumerateFiles(src, "cover.*"))
                {
                    var copy = Path.Combine(dst, Path.GetFileName(cover));
                    if (File.Exists(copy)) continue;
                    // Si quedan capítulos en el origen (nuevos sin juntar), la portada se copia y se queda también allí.
                    if (hasChapters) File.Copy(cover, copy);
                    else await ChapterMover.MoveAsync(cover, copy);
                }
                if (!Directory.EnumerateFileSystemEntries(src).Any())
                {
                    Directory.Delete(src);
                    await using var db = await _db.CreateDbContextAsync();
                    await db.LibraryFolders.Where(f => f.Root == from && f.Name == name).ExecuteDeleteAsync();
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _logger.LogInformation("Al terminar de mover {Folder}: {Message}", name, e.Message);
            }
        }

        if (seriesId is { } id)
        {
            await using var db = await _db.CreateDbContextAsync();
            var feeders = await db.Series.Where(s => s.UnifiedIntoId == id).Select(s => new { s.Id, s.FolderName }).ToListAsync();
            if (kind == QueueKind.MoveToReady)
            {
                // Las carpetas de las series que alimentan a la base quedan vacías (como mucho con su portada): se quitan.
                var own = await db.Series.Where(s => s.Id == id).Select(s => s.FolderName).FirstOrDefaultAsync();
                foreach (var name in feeders.Select(f => f.FolderName).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)
                    .Where(n => !string.Equals(n, own, StringComparison.OrdinalIgnoreCase)))
                foreach (var (root, rootPath) in new[] { (from, fromPath), (to, toPath) })
                {
                    var dir = Path.Combine(_settings.Library.SeriesRoot(root, name), name);
                    try
                    {
                        if (!Directory.Exists(dir) || Directory.EnumerateDirectories(dir).Any()
                            || Directory.EnumerateFiles(dir).Any(f => !Path.GetFileName(f).StartsWith("cover.", StringComparison.OrdinalIgnoreCase))) continue;
                        Directory.Delete(dir, recursive: true);
                        await db.LibraryFolders.Where(f => f.Root == root && f.Name == name).ExecuteDeleteAsync();
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        _logger.LogInformation("Al limpiar {Folder}: {Message}", name, e.Message);
                    }
                }
            }
            var group = feeders.Select(f => f.Id).Append(id).ToList();
            if (kind == QueueKind.ReturnFromReady)
            {
                await db.Series.Where(s => s.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Root, LibraryRoot.Downloads));
            }
            else
            {
                // Pasa entera a Listas si ya no le quedan capítulos en la carpeta de mangas ni descargas pendientes.
                // En una unificación, los repetidos (números que ya están en Listas) no cuentan como pendientes.
                var left = feeders.Count == 0
                    ? await db.LocalChapters.AnyAsync(c => c.SeriesId == id && c.Root == LibraryRoot.Downloads)
                    : await db.LocalChapters.AnyAsync(c => c.SeriesId == id && c.Root == LibraryRoot.Downloads
                        && !db.LocalChapters.Any(r => r.SeriesId == id && r.Root == LibraryRoot.Ready && r.ChapterNumber == c.ChapterNumber));
                var downloading = await db.Queues.AnyAsync(q => q.SeriesId != null && group.Contains(q.SeriesId.Value) && q.Lane == QueueLane.Download
                    && (q.State == QueueState.Waiting || q.State == QueueState.Running || q.State == QueueState.Paused));
                if (!left && !downloading) await db.Series.Where(s => s.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Root, LibraryRoot.Ready));
            }
        }
        ChapterFinished?.Invoke(seriesId);
    }
}
