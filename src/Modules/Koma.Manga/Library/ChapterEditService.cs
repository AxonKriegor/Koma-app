using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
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
using Koma.Manga.Reading;
using SkiaSharp;

namespace Koma.Manga.Library;

/// <summary>Una imagen lista para ponerla como página (comprobada y, si hacía falta, convertida). <see cref="Source"/> solo para los avisos.</summary>
public sealed record PageImage(byte[] Bytes, string Extension, string? Source = null);

/// <summary>Cómo quedó el capítulo tras editarlo.</summary>
/// <param name="BecameComplete">Estaba incompleto y ahora tiene todas sus páginas (o se dio por completo).</param>
/// <param name="Warning">Se guardó, pero algo no se pudo hacer (p. ej. renombrar el archivo porque está abierto).</param>
public sealed record ChapterEditResult(int LocalChapterId, string RelativePath, string Status, int Pages, int Missing, bool BecameComplete, string? Warning = null);

/// <summary>Datos del capítulo para el diálogo «Datos».</summary>
public sealed record ChapterDetails(int LocalChapterId, string? Number, string? Title, bool PagesEdited, string FileName);

/// <summary>Capítulos enviados a la papelera y los que no se pudieron enviar (con el motivo).</summary>
public sealed record RecycleResult(int Recycled, IReadOnlyList<string> Problems);

/// <summary>
/// Edición a mano de un capítulo del disco (CBZ o carpeta), como ChapterEditor de la versión nativa: poner una imagen
/// propia en una página (sustituirla o rellenar una que falta), insertar páginas, cambiarlas de orden, darlo por completo,
/// cambiar su número y título (y el nombre del archivo) y mandarlo a la papelera de reciclaje.
///  - Nunca se pierden datos: el CBZ se escribe en «.part» y la carpeta en «.edit»; se comprueban (entradas y tamaños) y
///    solo después sustituyen al original. Lo que no es una página (otras entradas o archivos) se conserva.
///  - Las páginas quedan numeradas sin huecos; las quitadas siguen quitadas (se reindexan) y la posición de lectura se
///    mueve con la página en la que se estaba.
///  - No se toca un capítulo que se está descargando o que está en una cola de disco (pasar a Listas, exportar…).
/// El índice se actualiza al terminar, sin esperar al vigilante de carpetas (como <see cref="ChapterPagesService"/>).
/// </summary>
public sealed class ChapterEditService(IDbContextFactory<MangaDbContext> contextFactory, DownloadSettingsService settings, LibraryIndexer indexer,
    ChapterCache cache, LibraryWatcher? watcher = null)
{
    /// <summary>Tope de una imagen: una página de manga no se acerca ni de lejos.</summary>
    public const int MaxImageBytes = 64 << 20;

    private const string LockFile = ".download.lock";
    private const string ComicInfoName = "ComicInfo.xml";
    private static readonly QueueState[] Active = [QueueState.Waiting, QueueState.Running, QueueState.Paused];

    /// <summary>Manda un archivo o carpeta a la papelera de reciclaje (las pruebas lo sustituyen).</summary>
    internal Action<string> Recycler { get; set; } = SendToRecycleBin;

    // ===================================================================== imágenes

    /// <summary>
    /// Comprueba una imagen elegida por el usuario. JPG, PNG, WebP y GIF enteros y legibles se guardan tal cual (como las
    /// páginas descargadas); BMP pasa a PNG, y AVIF o cualquier otro formato que SkiaSharp sepa leer, a JPEG. Lo que no es
    /// una imagen, está dañado o pesa menos que el mínimo de la configuración se rechaza.
    /// </summary>
    public PageImage Prepare(byte[] bytes, string? source = null)
    {
        var name = string.IsNullOrEmpty(source) ? "La imagen" : $"«{Path.GetFileName(source)}»";
        if (bytes.Length == 0) throw new ArgumentException($"{name} está vacía.");
        if (bytes.Length > MaxImageBytes) throw new ArgumentException($"{name} es demasiado grande (más de 64 MB).");
        var format = ImageFormat.Detect(bytes);
        if (format is not ("jpg" or "png" or "webp" or "gif") || !ImageFormat.LooksComplete(bytes, format) || !CanDecode(bytes))
        {
            (bytes, format) = Convert(bytes, format == "bmp")
                ?? throw new ArgumentException($"{name} no es una imagen que se pueda usar (JPG, PNG, WebP, GIF, BMP o AVIF) o está dañada.");
        }
        var min = settings.Current.MinImageBytes;
        if (bytes.Length < min)
            throw new ArgumentException($"{name} es demasiado pequeña ({bytes.Length} bytes; el mínimo de Configuración › Descargas es {min}).");
        return new PageImage(bytes, format, source);
    }

    private static bool CanDecode(byte[] bytes)
    {
        using var bitmap = Decode(bytes);
        return bitmap is not null;
    }

    /// <summary>
    /// La imagen entera decodificada, o null si no es una imagen o le falta algo (SKBitmap.Decode aceptaría una imagen
    /// cortada y rellenaría el resto de gris).
    /// </summary>
    private static SKBitmap? Decode(byte[] bytes)
    {
        try
        {
            using var stream = new SKMemoryStream(bytes);
            using var codec = SKCodec.Create(stream);
            if (codec is null || codec.Info.Width <= 0 || codec.Info.Height <= 0) return null;
            var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKImageInfo.PlatformColorType,
                codec.Info.AlphaType == SKAlphaType.Opaque ? SKAlphaType.Opaque : SKAlphaType.Premul);
            var bitmap = new SKBitmap(info);
            if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) == SKCodecResult.Success) return bitmap;
            bitmap.Dispose();
            return null;
        }
        catch (ArgumentException)
        {
            return null; // formato que SkiaSharp no reconoce
        }
    }

    /// <summary>Decodifica con SkiaSharp y vuelve a codificar: PNG (sin pérdida) o JPEG de calidad 92 sobre fondo blanco.</summary>
    private static (byte[] Bytes, string Extension)? Convert(byte[] bytes, bool lossless)
    {
        using var bitmap = Decode(bytes);
        if (bitmap is null) return null;
        if (lossless)
        {
            using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            return png is null ? null : (png.ToArray(), "png");
        }
        // JPEG no tiene transparencia: se aplana sobre blanco (como se ve una página).
        using var flat = new SKBitmap(new SKImageInfo(bitmap.Width, bitmap.Height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(flat))
        {
            canvas.Clear(SKColors.White);
            canvas.DrawBitmap(bitmap, 0, 0);
        }
        using var jpg = flat.Encode(SKEncodedImageFormat.Jpeg, 92);
        return jpg is null ? null : (jpg.ToArray(), "jpg");
    }

    // ===================================================================== edición

    /// <summary>Número, título y si tiene páginas insertadas o movidas (para el diálogo «Datos»).</summary>
    public async Task<ChapterDetails> DetailsAsync(int localChapterId, CancellationToken ct = default)
    {
        var (row, path) = await RowAsync(localChapterId, ct);
        var chapter = await cache.GetAsync(path);
        var manifest = ChapterPagesService.ManifestOf(chapter, row);
        return new ChapterDetails(row.Id, row.ChapterNumber ?? manifest.Text("chapter"), manifest.Text("title"), manifest.PagesEdited, Path.GetFileName(path));
    }

    /// <summary>Pone imágenes en páginas concretas (las que faltan, o sustituye las que hay). No cambia la numeración.</summary>
    public async Task<ChapterEditResult> SetPagesAsync(int localChapterId, IReadOnlyList<(int Index, PageImage Image)> pages, CancellationToken ct = default)
    {
        if (pages.Count == 0) throw new ArgumentException("No hay imágenes que poner.");
        using var pause = watcher?.Pause();
        var e = await OpenAsync(localChapterId, ct);
        foreach (var (index, image) in pages)
        {
            if (index < 1 || index > e.Slots.Count) throw new ArgumentException($"La página {index} no existe en este capítulo (tiene {e.Slots.Count}).");
            e.Slots[index - 1].Put(image);
        }
        return await CommitAsync(e, renumber: false, filesChanged: true, ct);
    }

    /// <summary>Inserta páginas nuevas delante de <paramref name="before"/> (1 = al principio; páginas + 1 = al final).</summary>
    public async Task<ChapterEditResult> InsertAsync(int localChapterId, int before, IReadOnlyList<PageImage> images, CancellationToken ct = default)
    {
        if (images.Count == 0) throw new ArgumentException("No hay imágenes que insertar.");
        using var pause = watcher?.Pause();
        var e = await OpenAsync(localChapterId, ct);
        before = Math.Clamp(before, 1, e.Slots.Count + 1);
        e.Slots.InsertRange(before - 1, images.Select(img =>
        {
            var slot = new Slot(new JsonObject { ["index"] = 0, ["filename"] = null, ["url"] = null, ["bytes"] = null }, [], false, false);
            slot.Put(img);
            return slot;
        }));
        e.Manifest.Data[ChapterManifest.EditedKey] = true;
        return await CommitAsync(e, renumber: true, filesChanged: true, ct);
    }

    /// <summary>
    /// Nuevo orden: <paramref name="order"/> lleva los números actuales (1…N) en el orden en que deben quedar. Las páginas
    /// quitadas y las que faltan se mueven con su sitio.
    /// </summary>
    public async Task<ChapterEditResult> ReorderAsync(int localChapterId, IReadOnlyList<int> order, CancellationToken ct = default)
    {
        using var pause = watcher?.Pause();
        var e = await OpenAsync(localChapterId, ct);
        var n = e.Slots.Count;
        if (order.Count != n || order.Distinct().Count() != n || order.Any(i => i < 1 || i > n))
            throw new ArgumentException("El nuevo orden no coincide con las páginas del capítulo (¿cambió mientras tanto?). Vuelve a abrirlo.");
        if (order.Select((old, pos) => old == pos + 1).All(x => x)) return Result(e, e.Manifest.Status, false); // mismo orden
        var slots = order.Select(i => e.Slots[i - 1]).ToList();
        e.Slots.Clear();
        e.Slots.AddRange(slots);
        e.Manifest.Data[ChapterManifest.EditedKey] = true;
        return await CommitAsync(e, renumber: true, filesChanged: true, ct);
    }

    /// <summary>
    /// Da el capítulo por completo: las páginas que faltan (o están dañadas) pasan a «quitadas», así no se exigen ni se
    /// vuelven a descargar. Se pueden restaurar desde la revisión. No se borra ningún archivo.
    /// </summary>
    public async Task<ChapterEditResult> MarkCompleteAsync(int localChapterId, CancellationToken ct = default)
    {
        using var pause = watcher?.Pause();
        var e = await OpenAsync(localChapterId, ct);
        foreach (var slot in e.Slots.Where(s => !s.Valid)) slot.Excluded = true;
        return await CommitAsync(e, renumber: false, filesChanged: false, ct);
    }

    /// <summary>
    /// Cambia el número y el título (chapter.json y ComicInfo.xml). Si cambia el número, el archivo (o la carpeta) se
    /// renombra según el patrón de Configuración › Descargas; el registro del índice es el mismo (no se pierden la
    /// posición de lectura ni las páginas quitadas).
    /// </summary>
    public async Task<ChapterEditResult> SetInfoAsync(int localChapterId, string number, string? title, CancellationToken ct = default)
    {
        if (!ChapterNumber.TryParse(number, out var parsed) || number.Trim().Length > 20)
            throw new ArgumentException("Escribe el número del capítulo (admite decimales, p. ej. 12 o 12.5).");
        title = string.IsNullOrWhiteSpace(title) ? null : title.Trim();
        if (title is { Length: > 200 }) throw new ArgumentException("El título del capítulo puede tener como mucho 200 caracteres.");
        using var pause = watcher?.Pause();
        var e = await OpenAsync(localChapterId, ct);
        var oldNumber = ChapterNumber.TryParse(e.Row.ChapterNumber ?? e.Manifest.Text("chapter"), out var o) ? o.Text : null;
        e.Manifest.Data["chapter"] = parsed.Text;
        e.Manifest.Data["title"] = title;
        var result = await CommitAsync(e, renumber: false, filesChanged: false, ct);
        if (oldNumber == parsed.Text) return result;

        // Nombre nuevo según el patrón (con el scan o un número si ya hay otro archivo con ese nombre).
        var path = e.Path;
        var target = TargetName(e, parsed.Text, title);
        if (target is null) return result;
        try
        {
            if (e.Chapter.IsArchive) File.Move(path, target);
            else Directory.Move(path, target);
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException)
        {
            return result with { Warning = $"Los datos se guardaron, pero no se pudo renombrar «{Path.GetFileName(path)}» (¿está abierto en otro programa?): {x.Message}" };
        }
        cache.Invalidate(path);
        var rootPath = RootPath(e.Row);
        var relative = Path.GetRelativePath(rootPath, target).Replace('\\', '/');
        await using (var db = await contextFactory.CreateDbContextAsync(ct))
        {
            // El mismo registro cambia de nombre: posición de lectura, colas y páginas quitadas siguen con él.
            await db.LocalChapters.Where(c => c.Root == e.Row.Root && c.RelativePath == relative && c.Id != e.Row.Id).ExecuteDeleteAsync(ct);
            await db.LocalChapters.Where(c => c.Id == e.Row.Id).ExecuteUpdateAsync(s => s.SetProperty(c => c.RelativePath, relative), ct);
        }
        await ReindexAsync(e.Row, target, e.Manifest.ExcludedPages(), ct);
        return result with { RelativePath = relative };
    }

    /// <summary>Ruta nueva del capítulo con el patrón de nombres, o null si el nombre no cambia.</summary>
    private string? TargetName(Edit e, string number, string? title)
    {
        var s = settings.Current;
        var dir = Path.GetDirectoryName(e.Path)!;
        var m = e.Manifest;
        var info = new Koma.Manga.Sources.ChapterInfo(m.Text("source") ?? "", m.Text("sourceUrl") ?? "")
        {
            MangaTitle = m.Text("manga") ?? Path.GetFileName(dir), ChapterNumber = number, ChapterTitle = title, ScanName = m.Text("scan"), UploadId = m.UploadId,
        };
        var stem = new ChapterPathBuilder(RootPath(e.Row), s.FolderPattern, mangaFolder: true, chapterFolder: true, s.ChapterPadding, null).ChapterName(info.Identity());
        var ext = e.Chapter.IsArchive ? ".cbz" : "";
        var target = Path.Combine(dir, stem + ext);
        if (string.Equals(target, e.Path, StringComparison.OrdinalIgnoreCase)) return null;
        if (Exists(target) && m.Text("scan") is { Length: > 0 } scan) target = Path.Combine(dir, $"{stem} [{PathSanitizer.Segment(scan, 40)}]{ext}");
        for (var i = 2; Exists(target) && i < 100; i++) target = Path.Combine(dir, $"{stem} ({i}){ext}");
        if (Exists(target)) throw new IOException("Ya hay otro capítulo con ese nombre en la carpeta.");
        return target;

        static bool Exists(string p) => File.Exists(p) || Directory.Exists(p);
    }

    // ===================================================================== papelera

    /// <summary>
    /// Manda capítulos a la papelera de reciclaje de Windows (se recuperan desde ahí) y los quita del índice. Los que se
    /// están descargando o moviendo, o están en una unidad sin papelera, se saltan con el motivo.
    /// </summary>
    public async Task<RecycleResult> RecycleAsync(IReadOnlyCollection<int> localChapterIds, CancellationToken ct = default)
    {
        using var pause = watcher?.Pause();
        var done = 0;
        var problems = new List<string>();
        foreach (var id in localChapterIds.Distinct())
        {
            ct.ThrowIfCancellationRequested();
            LocalChapter? row = null;
            try
            {
                await using (var db = await contextFactory.CreateDbContextAsync(ct))
                    row = await db.LocalChapters.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);
                if (row is null) continue; // ya no está en el índice
                var path = PathOf(row);
                if (File.Exists(path) || Directory.Exists(path))
                {
                    await EnsureFreeAsync(row, path, ct);
                    EnsureRecycleBin(path);
                    cache.Invalidate(path);
                    Recycler(path);
                    if (File.Exists(path) || Directory.Exists(path)) throw new IOException("Sigue en el disco: Windows no lo mandó a la papelera.");
                }
                await using (var db = await contextFactory.CreateDbContextAsync(ct))
                {
                    await db.LocalChapters.Where(c => c.Id == id).ExecuteDeleteAsync(ct);
                    var folder = row.RelativePath.Split('/')[0];
                    var dir = Path.Combine(RootPath(row), folder);
                    if (Directory.Exists(dir))
                    {
                        var modified = Directory.GetLastWriteTimeUtc(dir);
                        await db.LibraryFolders.Where(f => f.Root == row.Root && f.Name == folder).ExecuteUpdateAsync(s => s.SetProperty(f => f.ModifiedAt, modified), ct);
                    }
                }
                done++;
            }
            catch (Exception x) when (x is InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                problems.Add($"{(row is null ? "Capítulo" : Path.GetFileNameWithoutExtension(row.RelativePath))}: {x.Message}");
            }
        }
        return new RecycleResult(done, problems);
    }

    /// <summary>
    /// Solo en discos fijos locales: en una unidad de red o extraíble Windows no tiene papelera y borraría para siempre.
    /// </summary>
    private static void EnsureRecycleBin(string path)
    {
        var full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\", StringComparison.Ordinal))
            throw new IOException("Está en una carpeta de red, que no tiene papelera de reciclaje: no se ha borrado nada.");
        var drive = new DriveInfo(Path.GetPathRoot(full)!);
        if (drive.DriveType != DriveType.Fixed)
            throw new IOException($"La unidad {drive.Name} no tiene papelera de reciclaje: no se ha borrado nada.");
    }

    private static void SendToRecycleBin(string path)
    {
        if (File.Exists(path))
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin, Microsoft.VisualBasic.FileIO.UICancelOption.ThrowException);
        else if (Directory.Exists(path))
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin, Microsoft.VisualBasic.FileIO.UICancelOption.ThrowException);
    }

    // ===================================================================== apertura y escritura

    /// <summary>Una posición del capítulo: su entrada en chapter.json, sus archivos (el válido primero) y su estado.</summary>
    private sealed class Slot(JsonObject entry, List<string> files, bool valid, bool excluded)
    {
        public JsonObject Entry { get; } = entry;
        /// <summary>Archivos actuales de la página (el válido primero; pueden estar dañados). Vacío si falta.</summary>
        public List<string> Files { get; } = files;
        public PageImage? Image { get; private set; }
        public bool Valid { get; private set; } = valid;
        public bool Excluded { get; set; } = excluded;

        /// <summary>La página pasa a ser esta imagen: válida, no quitada y sin el error de la descarga.</summary>
        public void Put(PageImage image)
        {
            Image = image;
            Valid = true;
            Excluded = false;
            Entry.Remove("error");
            Entry.Remove("failedAt");
            Entry["manual"] = true;
            Entry["addedAt"] = ChapterManifest.Now();
        }
    }

    /// <param name="VisibleBefore">Páginas que veía el lector antes de editar (para mover la posición de lectura).</param>
    private sealed record Edit(LocalChapter Row, string Path, LoadedChapter Chapter, ChapterManifest Manifest, List<Slot> Slots, List<Slot> VisibleBefore);

    private async Task<Edit> OpenAsync(int localChapterId, CancellationToken ct)
    {
        var (row, path) = await RowAsync(localChapterId, ct);
        await EnsureFreeAsync(row, path, ct);
        var chapter = await Task.Run(() => LoadedChapter.Load(path), ct); // del disco, no de la caché: se va a reescribir
        var manifest = ChapterPagesService.ManifestOf(chapter, row);
        var report = ChapterVerifier.Verify(chapter, settings.Current.MinImageBytes);
        var excluded = manifest.ExcludedPages().ToHashSet();
        var entries = new Dictionary<int, JsonObject>();
        foreach (var p in (manifest.Data["pages"] as JsonArray ?? []).OfType<JsonObject>())
            if (p["index"] is JsonValue v && ChapterManifest.TryInt(v, out var i)) entries.TryAdd(i, p);
        // También las páginas por encima de pageCount: así ningún archivo se queda fuera al reescribir.
        var n = Math.Max(manifest.PageCount, chapter.Pages.Count > 0 ? chapter.Pages.Keys.Max() : 0);
        var slots = new List<Slot>(n);
        for (var i = 1; i <= n; i++)
        {
            var entry = entries.TryGetValue(i, out var p) ? (JsonObject)p.DeepClone() : new JsonObject { ["index"] = i, ["filename"] = null, ["url"] = null, ["bytes"] = null };
            var all = chapter.Pages.GetValueOrDefault(i) ?? [];
            var valid = report.ValidFiles.GetValueOrDefault(i);
            var files = valid is null ? all.ToList() : all.Where(f => !f.Equals(valid, StringComparison.OrdinalIgnoreCase)).Prepend(valid).ToList();
            slots.Add(new Slot(entry, files, valid is not null, excluded.Contains(i)));
        }
        return new Edit(row, path, chapter, manifest, slots, slots.Where(s => !s.Excluded).ToList());
    }

    /// <summary>No se edita un capítulo que se está descargando ni uno que está en una cola de disco.</summary>
    private async Task EnsureFreeAsync(LocalChapter row, string path, CancellationToken ct)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var downloading = row.ChapterVersionId is { } version
            && await db.QueueItems.AnyAsync(i => i.ChapterVersionId == version && i.State == QueueItemState.Running, ct);
        if (downloading || (!path.EndsWith(".cbz", StringComparison.OrdinalIgnoreCase) && Locked(path)))
            throw new InvalidOperationException("Este capítulo se está descargando ahora mismo; edítalo cuando termine.");
        var moving = await db.QueueItems.AnyAsync(i => i.LocalChapterId == row.Id && (i.State == QueueItemState.Waiting || i.State == QueueItemState.Running)
            && i.Queue!.Lane == QueueLane.Disk && Active.Contains(i.Queue.State), ct);
        if (moving)
            throw new InvalidOperationException("Este capítulo está en una cola de disco (pasar a Listas, devolver, exportar o convertir); edítalo cuando termine.");
    }

    /// <summary>Otro proceso (otra cola o la versión anterior) tiene abierto el bloqueo de descarga de la carpeta.</summary>
    private static bool Locked(string dir)
    {
        var file = Path.Combine(dir, LockFile);
        if (!File.Exists(file)) return false;
        try
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false; // quedó de una descarga interrumpida
        }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Escribe el capítulo con las páginas en el orden de <see cref="Edit.Slots"/>. Con <paramref name="renumber"/> todas
    /// toman el número de su nueva posición; sin él, cada página conserva su nombre y solo cambian las imágenes nuevas.
    /// Sin <paramref name="filesChanged"/> (datos o páginas quitadas) en una carpeta solo se reescribe el chapter.json.
    /// </summary>
    private async Task<ChapterEditResult> CommitAsync(Edit e, bool renumber, bool filesChanged, CancellationToken ct)
    {
        var (row, path, chapter, manifest, slots, visibleBefore) = e;
        var n = slots.Count;
        var padding = Math.Max(chapter.Padding ?? 3, ChapterVerifier.PagePadding(n));
        string Pad(int i) => i.ToString().PadLeft(padding, '0');
        var files = new List<(string Name, byte[] Bytes)>();
        var entries = new JsonArray();
        for (var i = 1; i <= n; i++)
        {
            var slot = slots[i - 1];
            string? primary = null;
            long? size = null;
            if (slot.Image is { } img)
            {
                var stem = !renumber && slot.Files.Count > 0 ? Path.GetFileNameWithoutExtension(slot.Files[0]) : Pad(i);
                primary = stem + "." + img.Extension;
                files.Add((primary, img.Bytes));
                size = img.Bytes.LongLength;
            }
            else
            {
                foreach (var file in slot.Files)
                {
                    var bytes = chapter.Page(file) ?? throw new IOException("No se pudo leer " + file);
                    var name = renumber ? Pad(i) + Path.GetExtension(file).ToLowerInvariant() : file;
                    files.Add((name, bytes));
                    if (primary is null) (primary, size) = (name, bytes.LongLength);
                }
            }
            slot.Entry["index"] = i;
            slot.Entry["filename"] = primary;
            slot.Entry["bytes"] = size;
            entries.Add(slot.Entry);
        }
        if (files.Select(f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Count)
            throw new InvalidOperationException("Dos páginas acabarían con el mismo nombre; no se ha cambiado nada.");

        manifest.Data["pages"] = entries;
        manifest.Data["pageCount"] = n;
        if (renumber || manifest.Data["padding"] is null) manifest.Data["padding"] = padding;
        manifest.SetExcludedPages(slots.Select((s, i) => (s, i)).Where(x => x.s.Excluded).Select(x => x.i + 1));
        var before = manifest.Status;
        var complete = n > 0 && slots.All(s => s.Excluded || s.Valid);
        var status = complete ? "COMPLETED" : slots.Any(s => s.Valid) ? "PARTIAL" : "FAILED";
        manifest.Status = status;
        manifest.Data["editedAt"] = ChapterManifest.Now();
        manifest.Data["updatedAt"] = ChapterManifest.Now();

        cache.Invalidate(path);
        var visible = n - slots.Count(s => s.Excluded);
        await Task.Run(() =>
        {
            if (chapter.IsArchive) WriteArchive(path, manifest, files, visible);
            else if (filesChanged) WriteFolder(path, manifest, files, visible);
            else SaveFolderManifest(path, manifest, visible);
        }, ct);
        cache.Invalidate(path);
        await ReindexAsync(row, path, manifest.ExcludedPages(), ct);
        await MoveReadingPositionAsync(row.Id, visibleBefore, slots, ct);
        return Result(e, status, complete && before != "COMPLETED");
    }

    private ChapterEditResult Result(Edit e, string status, bool becameComplete) =>
        new(e.Row.Id, e.Row.RelativePath, status, e.Slots.Count, e.Slots.Count(s => !s.Valid && !s.Excluded), becameComplete);

    /// <summary>
    /// CBZ: se escribe entero en «.part» (páginas, las demás entradas que tuviera, chapter.json y ComicInfo.xml), se abre y
    /// se comprueba que tiene exactamente esas entradas con esos tamaños, y solo entonces sustituye al original.
    /// </summary>
    private static void WriteArchive(string cbz, ChapterManifest manifest, List<(string Name, byte[] Bytes)> pages, int visiblePages)
    {
        var json = Encoding.UTF8.GetBytes(manifest.ToJson());
        var comicInfo = Encoding.UTF8.GetBytes(ComicInfoFor(manifest, pages.Select(p => (p.Name, p.Bytes.LongLength))));
        var expected = new Dictionary<string, long>(StringComparer.Ordinal);
        var tmp = cbz + ".part";
        File.Delete(tmp);
        try
        {
            using (var src = ZipFile.OpenRead(cbz))
            using (var dst = ZipFile.Open(tmp, ZipArchiveMode.Create))
            {
                foreach (var (name, bytes) in pages)
                {
                    using (var s = dst.CreateEntry(name, CompressionLevel.NoCompression).Open()) s.Write(bytes);
                    expected[name] = bytes.LongLength;
                }
                // Lo que no es una página del capítulo (portadas, carpetas, otros archivos) se conserva tal cual.
                foreach (var entry in src.Entries)
                {
                    if (entry.FullName is ChapterManifest.FileName or ComicInfoName || ChapterArchive.PageName().IsMatch(entry.FullName)) continue;
                    if (expected.ContainsKey(entry.FullName)) continue;
                    var copy = dst.CreateEntry(entry.FullName, CompressionLevel.Optimal);
                    copy.LastWriteTime = entry.LastWriteTime;
                    using (var from = entry.Open())
                    using (var to = copy.Open())
                        from.CopyTo(to);
                    expected[entry.FullName] = entry.Length;
                }
                using (var s = dst.CreateEntry(ChapterManifest.FileName, CompressionLevel.Optimal).Open()) s.Write(json);
                using (var s = dst.CreateEntry(ComicInfoName, CompressionLevel.Optimal).Open()) s.Write(comicInfo);
                expected[ChapterManifest.FileName] = json.LongLength;
                expected[ComicInfoName] = comicInfo.LongLength;
            }
            using (var check = ZipFile.OpenRead(tmp))
            {
                if (check.Entries.Count != expected.Count || check.Entries.Any(x => !expected.TryGetValue(x.FullName, out var len) || x.Length != len))
                    throw new InvalidDataException("El CBZ nuevo no coincide con lo que se escribió.");
            }
            File.Move(tmp, cbz, overwrite: true);
        }
        catch (Exception x) when (x is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            TryDelete(tmp);
            throw new IOException($"No se pudo guardar {Path.GetFileName(cbz)} (el original sigue intacto): {x.Message}", x);
        }
        ChapterArchive.Touch(Path.GetDirectoryName(cbz)!);
    }

    /// <summary>
    /// Carpeta: se crea al lado una copia completa «.edit» (páginas nuevas, los demás archivos tal cual, chapter.json y
    /// ComicInfo.xml si lo tenía), se comprueban nombres y tamaños y solo entonces se intercambia con la original.
    /// </summary>
    private static void WriteFolder(string dir, ChapterManifest manifest, List<(string Name, byte[] Bytes)> pages, int visiblePages)
    {
        var parent = Path.GetDirectoryName(dir)!;
        var name = Path.GetFileName(dir);
        var tmp = Path.Combine(parent, name + ".edit");
        var old = Path.Combine(parent, name + ".old");
        if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        if (Directory.Exists(old)) throw new IOException($"Quedó una copia anterior «{name}.old» junto al capítulo; revísala antes de editarlo.");
        var expected = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        try
        {
            Directory.CreateDirectory(tmp);
            foreach (var (page, bytes) in pages)
            {
                File.WriteAllBytes(Path.Combine(tmp, page), bytes);
                expected[page] = bytes.LongLength;
            }
            var hadComicInfo = false;
            foreach (var file in new DirectoryInfo(dir).EnumerateFiles())
            {
                if (file.Name.Equals(ComicInfoName, StringComparison.OrdinalIgnoreCase)) { hadComicInfo = true; continue; }
                if (file.Name.Equals(ChapterManifest.FileName, StringComparison.OrdinalIgnoreCase) || file.Name.Equals(LockFile, StringComparison.OrdinalIgnoreCase)
                    || ChapterArchive.PageName().IsMatch(file.Name) || expected.ContainsKey(file.Name)) continue;
                file.CopyTo(Path.Combine(tmp, file.Name));
                expected[file.Name] = file.Length;
            }
            foreach (var sub in new DirectoryInfo(dir).EnumerateDirectories()) CopyDirectory(sub.FullName, Path.Combine(tmp, sub.Name));
            var json = Encoding.UTF8.GetBytes(manifest.ToJson());
            File.WriteAllBytes(Path.Combine(tmp, ChapterManifest.FileName), json);
            expected[ChapterManifest.FileName] = json.LongLength;
            if (hadComicInfo)
            {
                var xml = Encoding.UTF8.GetBytes(ComicInfoFor(manifest, pages.Select(p => (p.Name, p.Bytes.LongLength))));
                File.WriteAllBytes(Path.Combine(tmp, ComicInfoName), xml);
                expected[ComicInfoName] = xml.LongLength;
            }
            var written = new DirectoryInfo(tmp).EnumerateFiles().ToDictionary(f => f.Name, f => f.Length, StringComparer.OrdinalIgnoreCase);
            if (written.Count != expected.Count || expected.Any(x => !written.TryGetValue(x.Key, out var len) || len != x.Value))
                throw new InvalidDataException("La copia nueva del capítulo no coincide con lo que se escribió.");

            Directory.Move(dir, old);
            try
            {
                Directory.Move(tmp, dir);
            }
            catch
            {
                Directory.Move(old, dir); // se deja como estaba
                throw;
            }
        }
        catch (Exception x) when (x is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            try { if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true); }
            catch (Exception y) when (y is IOException or UnauthorizedAccessException) { }
            throw new IOException($"No se pudo guardar «{name}» (el original sigue intacto): {x.Message}", x);
        }
        try
        {
            Directory.Delete(old, recursive: true);
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException)
        {
            // Algún archivo en uso: la copia anterior se queda, pero sin chapter.json para que no cuente como otro capítulo.
            TryDelete(Path.Combine(old, ChapterManifest.FileName));
        }
        ChapterArchive.Touch(parent);
    }

    /// <summary>Carpeta sin cambios de páginas (datos o quitadas): chapter.json atómico y ComicInfo.xml si lo tenía.</summary>
    private static void SaveFolderManifest(string dir, ChapterManifest manifest, int visiblePages)
    {
        manifest.Save(Path.Combine(dir, ChapterManifest.FileName));
        var comicInfo = Path.Combine(dir, ComicInfoName);
        if (!File.Exists(comicInfo)) return;
        var tmp = comicInfo + ".tmp";
        File.WriteAllText(tmp, ComicInfoFor(manifest, new DirectoryInfo(dir).EnumerateFiles().Select(f => (f.Name, f.Length))), new UTF8Encoding(false));
        File.Move(tmp, comicInfo, overwrite: true);
    }

    /// <summary>
    /// ComicInfo.xml de las páginas visibles (sin las quitadas), con el ComicInfo común de Koma.Cbz.
    /// </summary>
    private static string ComicInfoFor(ChapterManifest manifest, IEnumerable<(string Name, long Size)> files)
    {
        var excluded = manifest.ExcludedPages().ToHashSet();
        var visible = files.Where(f => ChapterArchive.PageIndex(f.Name) is { } i && !excluded.Contains(i)).OrderBy(f => f.Name, StringComparer.Ordinal).ToList();
        return ComicInfo.FromManifest(manifest, visible);
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source)) File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
        foreach (var dir in Directory.EnumerateDirectories(source)) CopyDirectory(dir, Path.Combine(target, Path.GetFileName(dir)));
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// La posición de lectura sigue a la página en la que se estaba (si se movió o se insertaron otras delante). Si esa
    /// página ya no se ve, queda en la anterior que siga visible; si se había llegado al final, sigue al final.
    /// </summary>
    private async Task MoveReadingPositionAsync(int localChapterId, List<Slot> before, List<Slot> after, CancellationToken ct)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var position = await db.ReadingPositions.FirstOrDefaultAsync(p => p.LocalChapterId == localChapterId, ct);
        if (position is null) return;
        var visible = after.Where(s => !s.Excluded).ToList();
        if (visible.Count == 0) return;
        int page;
        if (position.Page >= position.Pages) page = visible.Count;
        else
        {
            page = 1;
            for (var i = Math.Min(position.Page, before.Count) - 1; i >= 0; i--)
            {
                var at = visible.IndexOf(before[i]);
                if (at >= 0) { page = at + 1; break; }
            }
        }
        if (position.Page == page && position.Pages == visible.Count) return;
        position.Pages = visible.Count;
        position.Page = Math.Clamp(page, 1, visible.Count);
        await db.SaveChangesAsync(ct);
    }

    // ===================================================================== utilidades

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

    /// <summary>Carpeta física donde está el capítulo (la principal de su raíz o una adicional, D-11).</summary>
    private string RootPath(LocalChapter row) => settings.Library.SeriesRoot(row.Root, row.RelativePath.Split('/')[0]);

    private string PathOf(LocalChapter row) => settings.Library.FullPath(row.Root, row.RelativePath);

    /// <summary>El índice se actualiza ya; la carpeta del manga queda con su fecha nueva para que el vigilante no la relea.</summary>
    private async Task ReindexAsync(LocalChapter row, string path, IReadOnlyList<int> excluded, CancellationToken ct)
    {
        var root = RootPath(row);
        await indexer.IndexChapterAsync(row.Root, root, path, ct);
        var folder = Path.GetRelativePath(root, path).Replace('\\', '/').Split('/')[0];
        var dir = Path.Combine(root, folder);
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var excludedText = excluded.Count > 0 ? string.Join(",", excluded) : null;
        await db.LocalChapters.Where(c => c.Id == row.Id).ExecuteUpdateAsync(s => s.SetProperty(c => c.ExcludedPages, excludedText), ct);
        if (Directory.Exists(dir))
        {
            var modified = Directory.GetLastWriteTimeUtc(dir);
            await db.LibraryFolders.Where(f => f.Root == row.Root && f.Name == folder).ExecuteUpdateAsync(s => s.SetProperty(f => f.ModifiedAt, modified), ct);
        }
    }
}
