using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Koma.Core;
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
using Koma.Manga.Reading;

namespace Koma.Manga.Library;

public enum PageAction
{
    /// <summary>Quitar: se oculta en el lector y al exportar, y no se vuelve a descargar (reversible).</summary>
    Exclude,
    Restore,
    /// <summary>Eliminar: además se borra el archivo (o la entrada del CBZ). No se puede deshacer.</summary>
    Delete,
}

/// <summary>Una página de un capítulo en la revisión (también las quitadas o las que faltan).</summary>
public sealed record PageEntry(int Index, string? File, long Bytes, bool Excluded, bool Deleted, bool Missing, string? Reason);

/// <param name="Title">Título del capítulo (chapter.json), si lo tiene.</param>
/// <param name="PagesEdited">Tiene páginas insertadas o movidas a mano (ya no se completa desde el sitio).</param>
public sealed record ChapterPages(int LocalChapterId, string Path, LibraryRoot Root, string? Number, string Status, IReadOnlyList<PageEntry> Pages,
    string? Title = null, bool PagesEdited = false);

public sealed record PagesUpdate(int Changed, int DeletedFiles, IReadOnlyList<int> ExcludedPages, string Status);

public sealed record PagesBulkResult(int Chapters, int Pages, int DeletedFiles);

public sealed record DuplicatePage(int LocalChapterId, string? Number, int Index, string File);

/// <summary>Una imagen idéntica en varios capítulos (créditos del scan, publicidad).</summary>
public sealed record DuplicateGroup(string Id, int Chapters, long Bytes, DuplicatePage Sample, IReadOnlyList<DuplicatePage> Pages);

public sealed record DuplicatesResult(IReadOnlyList<DuplicateGroup> Groups, int Chapters, int MinChapters);

/// <summary>
/// Revisar páginas (port de ChapterPagesService de la versión nativa): quitar (reversible, en <c>excludedPages</c> del
/// chapter.json), restaurar y eliminar (reescribe el CBZ en «.part» y lo comprueba antes de reemplazarlo) páginas de
/// publicidad o créditos; aplicar una regla («las N primeras/últimas») a toda la serie y detectar las imágenes repetidas
/// en varios capítulos. Solo toca páginas del propio capítulo (NNN.ext) y su chapter.json; el índice se actualiza al
/// momento, sin esperar al vigilante de carpetas.
/// </summary>
public sealed class ChapterPagesService(IDbContextFactory<MangaDbContext> contextFactory, DownloadSettingsService settings, LibraryIndexer indexer,
    ChapterCache cache, LibraryWatcher? watcher = null)
{
    public async Task<ChapterPages> PagesAsync(int localChapterId, CancellationToken ct = default)
    {
        var (row, path) = await RowAsync(localChapterId, ct);
        var chapter = await cache.GetAsync(path);
        var manifest = ManifestOf(chapter, row);
        var report = ChapterVerifier.Verify(chapter, settings.Current.MinImageBytes);
        var excluded = manifest.ExcludedPages().ToHashSet();
        var pages = new List<PageEntry>();
        var count = Math.Max(manifest.PageCount, chapter.Pages.Count > 0 ? chapter.Pages.Keys.Max() : 0);
        for (var i = 1; i <= count; i++)
        {
            var file = report.ValidFiles.GetValueOrDefault(i) ?? chapter.Pages.GetValueOrDefault(i)?.FirstOrDefault();
            pages.Add(new PageEntry(i, file, file is null ? 0 : chapter.Page(file)?.LongLength ?? 0, excluded.Contains(i),
                excluded.Contains(i) && file is null, !excluded.Contains(i) && !report.ValidFiles.ContainsKey(i), report.MissingReasons.GetValueOrDefault(i)));
        }
        return new ChapterPages(row.Id, path, row.Root, row.ChapterNumber, manifest.Status, pages, manifest.Text("title"), manifest.PagesEdited);
    }

    /// <summary>
    /// «Verificar» un capítulo del disco: páginas numeradas sin huecos, firmas de imagen válidas, nada truncado ni
    /// repetido. Devuelve si está correcto y el detalle para mostrarlo.
    /// </summary>
    public async Task<(bool Ok, IReadOnlyList<string> Lines)> VerifyAsync(int localChapterId, CancellationToken ct = default)
    {
        var (_, path) = await RowAsync(localChapterId, ct);
        cache.Invalidate(path); // se lee del disco tal como está ahora
        var report = ChapterVerifier.Verify(await cache.GetAsync(path), settings.Current.MinImageBytes);
        var lines = new List<string>
        {
            $"Páginas válidas: {report.ValidFiles.Count}" + (report.Expected is { } e ? $" de {e}" : "") + (report.Excluded.Count > 0 ? $" (más {report.Excluded.Count} quitadas)" : ""),
            "Tamaño: " + (report.TotalBytes / 1024.0 / 1024.0).ToString("0.0") + " MB",
            "Formatos: " + (report.Extensions.Count == 0 ? "—" : string.Join(", ", report.Extensions.Select(x => $"{x.Key} ({x.Value})"))),
        };
        if (!report.HasManifest) lines.Add("Sin chapter.json (capítulo de otro programa): no se sabe cuántas páginas debería tener.");
        lines.AddRange(report.Missing.Take(10).Select(m => "Falta: " + m));
        lines.AddRange(report.Corrupt.Take(10).Select(c => $"Dañada: {c.File} ({c.Reason})"));
        lines.AddRange(report.Duplicates.Take(5).Select(d => "Repetida: " + d));
        lines.AddRange(report.Partials.Take(5).Select(p => "A medio descargar: " + p));
        lines.AddRange(report.ExtensionMismatch.Take(5).Select(x => $"Extensión que no corresponde: {x.File} (es {x.Expected})"));
        return (report.Complete && report.Corrupt.Count == 0, lines);
    }

    /// <summary>Bytes de una página (desde RAM), para las miniaturas.</summary>
    public async Task<byte[]?> PageBytesAsync(string path, string file) => (await cache.GetAsync(path)).Page(file);

    /// <summary>Bytes de una página de un capítulo del índice (la muestra de las repetidas).</summary>
    public async Task<byte[]?> PageBytesAsync(int localChapterId, string file, CancellationToken ct = default)
    {
        var (_, path) = await RowAsync(localChapterId, ct);
        return await PageBytesAsync(path, file);
    }

    /// <summary>Quitar, restaurar o eliminar páginas de un capítulo.</summary>
    public async Task<PagesUpdate> UpdateAsync(int localChapterId, IReadOnlyCollection<int> pages, PageAction action, CancellationToken ct = default)
    {
        var (row, path) = await RowAsync(localChapterId, ct);
        if (await IsDownloadingAsync(row, ct))
            throw new InvalidOperationException("Este capítulo se está descargando ahora mismo; revísalo cuando termine.");
        using var pause = watcher?.Pause();
        var chapter = LoadedChapter.Load(path); // del disco, no de la caché: se va a reescribir
        var manifest = ManifestOf(chapter, row);
        var before = manifest.ExcludedPages();
        var set = before.ToHashSet();
        foreach (var i in pages)
        {
            if (action == PageAction.Restore) set.Remove(i); else set.Add(i);
        }
        manifest.SetExcludedPages(set);
        var after = manifest.ExcludedPages();
        var changed = after.Except(before).Count() + before.Except(after).Count();

        // Archivos a borrar: solo páginas del capítulo (NNN.ext) que quedaron quitadas.
        var drop = action == PageAction.Delete
            ? pages.Where(after.Contains).SelectMany(i => chapter.Pages.GetValueOrDefault(i) ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : [];

        // Quitar las páginas fallidas completa el capítulo; restaurar una borrada lo deja incompleto.
        var status = manifest.Status;
        if (status is "COMPLETED" or "PARTIAL" or "UNKNOWN")
        {
            var report = ChapterVerifier.Verify(chapter, settings.Current.MinImageBytes);
            var dropped = drop.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var valid = report.ValidFiles.Where(kv => !dropped.Contains(kv.Value)).Select(kv => kv.Key).ToHashSet();
            var complete = manifest.PageCount > 0 && Enumerable.Range(1, manifest.PageCount).All(i => valid.Contains(i) || after.Contains(i));
            manifest.Status = complete ? "COMPLETED" : "PARTIAL";
        }
        if (changed == 0 && drop.Count == 0 && manifest.Status == status)
            return new PagesUpdate(0, 0, after, status);

        var deleted = 0;
        manifest.Data["updatedAt"] = ChapterManifest.Now();
        if (chapter.IsArchive)
        {
            deleted = ChapterArchive.Rewrite(path, manifest, drop);
        }
        else
        {
            foreach (var file in drop)
            {
                var target = System.IO.Path.Combine(path, System.IO.Path.GetFileName(file));
                if (ChapterArchive.PageName().IsMatch(System.IO.Path.GetFileName(file)) && File.Exists(target))
                {
                    File.Delete(target);
                    deleted++;
                }
            }
            manifest.Save(System.IO.Path.Combine(path, ChapterManifest.FileName));
        }
        cache.Invalidate(path);
        await ReindexAsync(row, path, after, ct);
        return new PagesUpdate(changed, deleted, after, manifest.Status);
    }

    /// <summary>Las <paramref name="count"/> primeras o últimas páginas de todos los capítulos de una serie.</summary>
    public async Task<PagesBulkResult> BulkAsync(int seriesId, bool first, int count, PageAction action, CancellationToken ct = default)
    {
        if (action == PageAction.Restore) throw new ArgumentException("Regla no válida.");
        // Antes del bucle: dentro, los errores de cada capítulo se saltan y el usuario no vería por qué no cambió nada.
        count = Math.Clamp(count, 1, 5);
        int chapters = 0, changed = 0, deleted = 0;
        foreach (var id in await ChapterIdsAsync(seriesId, ct))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var pages = await PagesAsync(id, ct);
                var total = pages.Pages.Count;
                if (total <= count) continue; // no dejar un capítulo sin páginas
                var target = first ? Enumerable.Range(1, count).ToList() : Enumerable.Range(total - count + 1, count).ToList();
                var r = await UpdateAsync(id, target, action, ct);
                chapters += r.Changed > 0 || r.DeletedFiles > 0 ? 1 : 0;
                changed += r.Changed;
                deleted += r.DeletedFiles;
            }
            catch (InvalidOperationException) { } // se está descargando: se salta
            catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException) { } // dañado o movido
        }
        return new PagesBulkResult(chapters, changed, deleted);
    }

    /// <summary>
    /// Páginas idénticas que se repiten en varios capítulos de la serie. Primero solo tamaños (directorio del ZIP o de la
    /// carpeta, sin leer imágenes); después la huella de las candidatas, un capítulo a la vez.
    /// </summary>
    public async Task<DuplicatesResult> DuplicatesAsync(int seriesId, CancellationToken ct = default)
    {
        List<(int Id, string Path, string? Number)> chapters;
        await using (var db = await contextFactory.CreateDbContextAsync(ct))
        {
            chapters = (await db.LocalChapters.AsNoTracking().Where(c => c.SeriesId == seriesId && c.Format != ChapterFormat.Archive).ToListAsync(ct))
                .Select(c => (c.Id, PathOf(c), c.ChapterNumber)).ToList();
        }
        return await Task.Run(() =>
        {
            var minChapters = chapters.Count >= 6 ? 3 : 2;
            var bySize = new Dictionary<long, List<Candidate>>();
            foreach (var c in chapters)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    foreach (var (i, file, size) in PageSizes(c.Path))
                    {
                        if (size <= 0) continue;
                        if (!bySize.TryGetValue(size, out var list)) bySize[size] = list = [];
                        list.Add(new Candidate(c.Id, c.Path, c.Number, i, file));
                    }
                }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException) { }
            }
            var candidates = bySize.Values.Where(l => l.Select(p => p.Id).Distinct().Count() >= minChapters).SelectMany(l => l).GroupBy(p => p.Path);
            var byHash = new Dictionary<string, List<Candidate>>();
            foreach (var group in candidates)
            {
                ct.ThrowIfCancellationRequested();
                // Solo las páginas candidatas, no el capítulo entero (en un disco mecánico, la diferencia es de minutos).
                try
                {
                    foreach (var (p, bytes) in ReadPages(group.Key, group.ToList()))
                    {
                        var key = Convert.ToHexString(SHA1.HashData(bytes)).ToLowerInvariant() + ":" + bytes.LongLength;
                        if (!byHash.TryGetValue(key, out var g)) byHash[key] = g = [];
                        g.Add(p);
                    }
                }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { }
            }
            var groups = new List<DuplicateGroup>();
            foreach (var (key, list) in byHash)
            {
                var count = list.Select(p => p.Id).Distinct().Count();
                if (count < minChapters) continue;
                var pages = list.Select(p => new DuplicatePage(p.Id, p.Number, p.Index, p.File)).ToList();
                groups.Add(new DuplicateGroup(key[..12], count, long.Parse(key.Split(':')[1]), pages[0], pages));
            }
            return new DuplicatesResult(groups.OrderByDescending(g => g.Chapters).Take(40).ToList(), chapters.Count, minChapters);
        }, ct);
    }

    /// <summary>Quita o elimina las páginas de un grupo de repetidas en todos sus capítulos.</summary>
    public async Task<PagesBulkResult> ApplyAsync(IReadOnlyList<DuplicatePage> pages, PageAction action, CancellationToken ct = default)
    {
        int chapters = 0, changed = 0, deleted = 0;
        foreach (var group in pages.GroupBy(p => p.LocalChapterId))
        {
            try
            {
                var r = await UpdateAsync(group.Key, group.Select(p => p.Index).ToList(), action, ct);
                chapters += r.Changed > 0 || r.DeletedFiles > 0 ? 1 : 0;
                changed += r.Changed;
                deleted += r.DeletedFiles;
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or InvalidDataException or ArgumentException) { }
        }
        return new PagesBulkResult(chapters, changed, deleted);
    }

    // ===================================================================== utilidades

    private async Task<List<int>> ChapterIdsAsync(int seriesId, CancellationToken ct)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        return await db.LocalChapters.Where(c => c.SeriesId == seriesId && c.Format != ChapterFormat.Archive).Select(c => c.Id).ToListAsync(ct);
    }

    private async Task<(LocalChapter Row, string Path)> RowAsync(int id, CancellationToken ct)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var row = await db.LocalChapters.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct)
            ?? throw new ArgumentException("El capítulo ya no está en la biblioteca.");
        var path = PathOf(row);
        if (!File.Exists(path) && !Directory.Exists(path)) throw new ArgumentException("El capítulo ya no está en el disco: " + row.RelativePath);
        if (row.Format == ChapterFormat.Archive)
            throw new ArgumentException($"Las páginas solo se revisan y editan en capítulos CBZ o en carpetas; este es un {Path.GetExtension(path).TrimStart('.').ToUpperInvariant()}. Pásalo a CBZ con el Compresor.");
        return (row, path);
    }

    private async Task<bool> IsDownloadingAsync(LocalChapter row, CancellationToken ct)
    {
        if (row.ChapterVersionId is null) return false;
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        return await db.QueueItems.AnyAsync(i => i.ChapterVersionId == row.ChapterVersionId && i.State == QueueItemState.Running, ct);
    }

    private string PathOf(LocalChapter row) => settings.Library.FullPath(row.Root, row.RelativePath);

    /// <summary>
    /// Copia del chapter.json. Un CBZ de otro programa no lo tiene: se crea uno mínimo con sus páginas, para poder
    /// guardar las quitadas.
    /// </summary>
    internal static ChapterManifest ManifestOf(LoadedChapter chapter, LocalChapter row)
    {
        if (chapter.Manifest is JsonObject m) return new ChapterManifest((JsonObject)m.DeepClone());
        var pages = new JsonArray(chapter.Pages.Select(p => (JsonNode)new JsonObject { ["index"] = p.Key, ["filename"] = p.Value[0] }).ToArray());
        return new ChapterManifest(new JsonObject
        {
            ["manga"] = row.RelativePath.Split('/')[0],
            ["chapter"] = row.ChapterNumber,
            ["pageCount"] = chapter.Pages.Count > 0 ? chapter.Pages.Keys.Max() : 0,
            ["pages"] = pages,
            ["status"] = "COMPLETED",
            ["createdBy"] = "Koma (revisión de páginas)",
        });
    }

    /// <summary>El índice se actualiza ya; la carpeta queda con su fecha nueva para que el vigilante no la relea entera.</summary>
    private async Task ReindexAsync(LocalChapter row, string path, IReadOnlyList<int> excluded, CancellationToken ct)
    {
        var root = settings.Library.SeriesRoot(row.Root, row.RelativePath.Split('/')[0]);
        await indexer.IndexChapterAsync(row.Root, root, path, ct);
        var folder = row.RelativePath.Split('/')[0];
        var dir = System.IO.Path.Combine(root, folder);
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var excludedText = excluded.Count > 0 ? string.Join(",", excluded) : null;
        await db.LocalChapters.Where(c => c.Id == row.Id).ExecuteUpdateAsync(s => s.SetProperty(c => c.ExcludedPages, excludedText), ct);
        if (Directory.Exists(dir))
        {
            var modified = Directory.GetLastWriteTimeUtc(dir);
            await db.LibraryFolders.Where(f => f.Root == row.Root && f.Name == folder).ExecuteUpdateAsync(s => s.SetProperty(f => f.ModifiedAt, modified), ct);
        }
    }

    /// <summary>Una página candidata a repetida.</summary>
    private sealed record Candidate(int Id, string Path, string? Number, int Index, string File);

    /// <summary>Lee solo estas páginas de un capítulo (entradas del ZIP o archivos de la carpeta).</summary>
    private static List<(Candidate Page, byte[] Bytes)> ReadPages(string path, List<Candidate> pages)
    {
        var result = new List<(Candidate, byte[])>();
        if (path.EndsWith(".cbz", StringComparison.OrdinalIgnoreCase))
        {
            using var zip = ZipFile.OpenRead(path);
            foreach (var p in pages)
            {
                if (zip.GetEntry(p.File) is not { } entry) continue;
                using var s = entry.Open();
                using var ms = new MemoryStream((int)entry.Length);
                s.CopyTo(ms);
                result.Add((p, ms.ToArray()));
            }
        }
        else
        {
            foreach (var p in pages)
            {
                var file = System.IO.Path.Combine(path, System.IO.Path.GetFileName(p.File));
                if (File.Exists(file)) result.Add((p, File.ReadAllBytes(file)));
            }
        }
        return result;
    }

    /// <summary>Páginas no quitadas de un capítulo con su tamaño, sin leer las imágenes.</summary>
    private static List<(int Index, string File, long Size)> PageSizes(string path)
    {
        var pages = new SortedDictionary<int, (string File, long Size)>();
        ChapterManifest? manifest;
        if (path.EndsWith(".cbz", StringComparison.OrdinalIgnoreCase))
        {
            using var zip = ZipFile.OpenRead(path);
            manifest = zip.GetEntry(ChapterManifest.FileName) is { } me ? ChapterManifest.Parse(me.Open()) : null;
            foreach (var e in zip.Entries.OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase))
                if (ChapterArchive.PageName().Match(e.FullName) is { Success: true } m) pages.TryAdd(int.Parse(m.Groups[1].ValueSpan), (e.FullName, e.Length));
        }
        else
        {
            manifest = ChapterManifest.Load(System.IO.Path.Combine(path, ChapterManifest.FileName));
            foreach (var f in new DirectoryInfo(path).EnumerateFiles().OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
                if (ChapterArchive.PageName().Match(f.Name) is { Success: true } m) pages.TryAdd(int.Parse(m.Groups[1].ValueSpan), (f.Name, f.Length));
        }
        var excluded = manifest?.ExcludedPages().ToHashSet() ?? [];
        return pages.Where(kv => !excluded.Contains(kv.Key)).Select(kv => (kv.Key, kv.Value.File, kv.Value.Size)).ToList();
    }
}
