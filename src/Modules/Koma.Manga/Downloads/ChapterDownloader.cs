using Koma.Core.Naming;
using Koma.Core.IO;
using Koma.Core.Imaging;
using Koma.Core.Text;
using Koma.Cbz;
using Koma.Manga.Sources;
using System.Diagnostics;
using Koma.Net;

namespace Koma.Manga.Downloads;

/// <summary>Opciones de descarga (de la configuración).</summary>
/// <summary>Opciones de descarga de un capítulo (de la configuración).</summary>
public sealed record DownloadOptions(
    bool Force = false, bool OverwriteFiles = false, bool VerifyExisting = true, int MinImageBytes = 1024, int MaxRetries = 3,
    int Concurrency = 4, double RequestsPerSecond = 4, int DelayBetweenPagesMs = 100, int PageMinPadding = 3);

/// <summary>Avisos del progreso de un capítulo (los usa la cola para su estado).</summary>
public class DownloadProgress
{
    public virtual void ChapterStarted(int total, int toDownload, int skipped) { }
    public virtual void PageSkipped(int index) { }
    public virtual void PageStarted(int index) { }
    public virtual void PageDone(int index, string filename, long bytes) { }
    public virtual void PageRetry(int index, int attempt, int max, string error, int waitMs) { }
    public virtual void PageFailed(int index, string error) { }
    public virtual void Bytes(long bytes, long speed) { }
    public virtual void Message(string level, string text) { }
    public virtual void ChapterDone(DownloadResult result) { }
}

public enum PageState { Pending, Downloaded, Skipped, Failed }

/// <summary>Resultado de un capítulo: COMPLETED, PARTIAL, FAILED o CANCELLED (como DownloadResult de PHP).</summary>
public sealed record DownloadResult(
    string Status, int Total, int Downloaded, int Skipped, int Failed, long Bytes, double Seconds, IReadOnlyList<(int Index, string Error)> FailedPages)
{
    /// <summary>Descargadas + ya presentes (incluidas las quitadas por el usuario), como okCount() de PHP.</summary>
    public int Ok => Downloaded + Skipped;
}

/// <summary>
/// Descarga las páginas de un capítulo en el orden del visor (port de ChapterDownloader de PHP):
///  - reanuda: las páginas ya presentes y válidas no se vuelven a descargar;
///  - cada página se valida (firma de imagen, tamaño mínimo, no truncada) antes de guardarla;
///  - reintentos con espera por página; después FAILED y sigue con el resto;
///  - concurrencia (1–8) y ritmo limitados; cancelable en cualquier momento;
///  - con capítulos en CBZ, las páginas van a una carpeta de trabajo y al final se empaquetan.
/// </summary>
public sealed class ChapterDownloader(IHttpFetcher client)
{
    private const string LockFile = ".download.lock";

    /// <summary>Solo se descargan imágenes de los servidores que declara la fuente (null = cualquiera; solo pruebas).</summary>
    public Func<string, bool>? AllowImage { get; init; }

    /// <summary>El informe si el capítulo ya está completo en disco (misma subida), o null.</summary>
    public VerificationReport? AlreadyDownloaded(ChapterInfo c, ChapterLocation loc, int minBytes)
    {
        if (loc.Archive is not null && File.Exists(loc.Archive) && ChapterArchive.ReadManifest(loc.Archive) is { } m
            && (c.UploadId is null || m.UploadId == c.UploadId))
        {
            var report = ChapterVerifier.Verify(LoadedChapter.Load(loc.Archive), minBytes);
            if (report.Complete) return report;
        }
        if (loc.FilePrefix.Length == 0 && ChapterManifest.Load(loc.ManifestPath) is { } fm && (c.UploadId is null || fm.UploadId == c.UploadId))
        {
            var report = ChapterVerifier.Verify(LoadedChapter.Load(loc.Dir), minBytes);
            if (report.Complete) return report;
        }
        return null;
    }

    public async Task<DownloadResult> DownloadAsync(ChapterInfo c, ChapterLocation loc, IReadOnlyDictionary<string, string> headers,
        DownloadOptions o, DownloadProgress progress, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        if (c.Pages.Count == 0)
        {
            throw new InvalidOperationException("El capítulo no tiene páginas que descargar.");
        }
        Directory.CreateDirectory(loc.Dir);
        var overwrite = o.Force || o.OverwriteFiles;
        var packed = false;
        var lockHandle = AcquireLock(loc);
        try
        {
            var padding = PathSanitizer.PagePadding(c.PageCount, o.PageMinPadding);
            var previous = ChapterManifest.Load(loc.ManifestPath);
            var archived = loc.Archive is not null && File.Exists(loc.Archive) ? ChapterArchive.ReadManifest(loc.Archive) : null;
            if (archived is not null && (c.UploadId is null || archived.UploadId == c.UploadId))
            {
                previous = archived;
            }
            else
            {
                archived = null;
            }
            // Páginas insertadas o movidas a mano: bajar encima mezclaría las del sitio con las del usuario.
            if (!overwrite && previous is { PagesEdited: true } && (c.UploadId is null || previous.UploadId == c.UploadId))
            {
                throw new InvalidOperationException(
                    "Este capítulo tiene páginas insertadas o reordenadas a mano: no se vuelve a bajar del sitio para no desordenarlo. " +
                    "Complétalo desde «Editar capítulos» (agregar imagen) o descárgalo forzando, que lo reemplaza entero.");
            }
            // Capítulo en CBZ: para completarlo se extraen sus páginas a la carpeta de trabajo (salvo al forzar).
            if (archived is not null && !overwrite)
            {
                ChapterArchive.Extract(loc.Archive!, loc.Dir);
            }
            var manifest = ChapterManifest.Create(c.ToSeed(), padding);
            // Las páginas quitadas por el usuario (publicidad, créditos) siguen quitadas: no se descargan.
            if (previous is not null && (c.UploadId is null || previous.UploadId == c.UploadId))
            {
                manifest.SetExcludedPages(previous.ExcludedPages());
            }
            var excluded = manifest.ExcludedPages().ToHashSet();
            manifest.Save(loc.ManifestPath);

            // ---------------------------------------------------- reanudación
            var states = new Dictionary<int, PageState>();
            var pending = new List<PageInfo>();
            foreach (var page in c.Pages)
            {
                var b = Base(page.Index, padding);
                RemovePartials(loc, b);
                if (excluded.Contains(page.Index))
                {
                    states[page.Index] = PageState.Skipped;
                    continue;
                }
                if (!overwrite && FindExisting(loc, b, o.VerifyExisting, o.MinImageBytes) is { } existing)
                {
                    states[page.Index] = PageState.Skipped;
                    manifest.UpdatePage(page.Index, existing, new FileInfo(loc.PagePath(existing)).Length, page.ImageUrl);
                    continue;
                }
                states[page.Index] = PageState.Pending;
                pending.Add(page);
            }
            progress.ChapterStarted(c.PageCount, pending.Count, c.PageCount - pending.Count);
            foreach (var (index, state) in states)
            {
                if (state == PageState.Skipped) progress.PageSkipped(index);
            }

            var failed = new List<(int, string)>();
            long bytes = 0;
            var cancelled = false;
            if (pending.Count > 0)
            {
                (bytes, cancelled) = await TransferAsync(loc, pending, headers, padding, o, progress, manifest, states, failed, ct);
            }

            // ---------------------------------------------------- resultado
            var downloaded = states.Count(s => s.Value == PageState.Downloaded);
            var skipped = states.Count(s => s.Value == PageState.Skipped);
            var failedCount = states.Count(s => s.Value == PageState.Failed);
            // Completo: cada página no quitada está en disco (descargada o ya presente y válida).
            var present = states.Count(s => s.Value is PageState.Downloaded or PageState.Skipped && !excluded.Contains(s.Key));
            var complete = failedCount == 0 && present + excluded.Count == c.PageCount;
            var status = cancelled ? "CANCELLED" : complete ? "COMPLETED" : downloaded + skipped > 0 ? "PARTIAL" : "FAILED";
            manifest.Status = status;
            manifest.Data["downloadedAt"] = ChapterManifest.Now();
            manifest.Save(loc.ManifestPath);

            // Empaquetar en el CBZ (también lo incompleto: no quedan carpetas sueltas). Al cancelar un
            // «forzar» se conserva el CBZ anterior, que puede estar más completo.
            if (loc.Archive is not null && present > 0 && !(cancelled && File.Exists(loc.Archive)))
            {
                var n = ChapterArchive.Pack(loc.Dir, loc.Archive, manifest);
                packed = true;
                progress.Message("info", $"Guardado como {Path.GetFileName(loc.Archive)} ({n} páginas).");
            }
            failed.Sort((a, b) => a.Item1.CompareTo(b.Item1));
            var result = new DownloadResult(status, c.PageCount, downloaded, skipped, failedCount, bytes, sw.Elapsed.TotalSeconds, failed);
            progress.ChapterDone(result);
            return result;
        }
        finally
        {
            lockHandle.Dispose(); // borra el .download.lock
            if (packed) RemoveWorkDir(loc.Dir);
        }
    }

    private async Task<(long Bytes, bool Cancelled)> TransferAsync(ChapterLocation loc, List<PageInfo> pending, IReadOnlyDictionary<string, string> headers,
        int padding, DownloadOptions o, DownloadProgress progress, ChapterManifest manifest, Dictionary<int, PageState> states,
        List<(int, string)> failed, CancellationToken ct)
    {
        // El ritmo lo pone el acceso a la red de la fuente (compartido por todas sus colas).
        using var parallel = new SemaphoreSlim(Math.Clamp(o.Concurrency, 1, 8));
        var gate = new object();
        long bytes = 0;
        var samples = new Queue<(double T, long B)>();
        var clock = Stopwatch.StartNew();
        var maxRetries = Math.Max(1, o.MaxRetries);

        void Report(long delta)
        {
            long total, speed;
            lock (gate)
            {
                bytes += delta;
                var now = clock.Elapsed.TotalSeconds;
                samples.Enqueue((now, bytes));
                while (samples.Count > 2 && now - samples.Peek().T > 3) samples.Dequeue();
                var first = samples.Peek();
                speed = (long)((bytes - first.B) / Math.Max(0.25, now - first.T));
                total = bytes;
            }
            progress.Bytes(total, speed);
        }

        async Task Page(PageInfo page)
        {
            var b = Base(page.Index, padding);
            for (var attempt = 1; ; attempt++)
            {
                await parallel.WaitAsync(ct);
                WebResponse r;
                try
                {
                    if (AllowImage is not null && !AllowImage(page.ImageUrl))
                    {
                        r = new WebResponse(0, new Dictionary<string, string>(), [], page.ImageUrl, NetError.Unsafe,
                            $"Servidor de imágenes no permitido para la fuente ({UrlResolver.Host(page.ImageUrl)}).", 0, 0);
                    }
                    else
                    {
                        r = await client.GetAsync(page.ImageUrl, headers, "image/avif,image/webp,image/apng,image/*,*/*;q=0.8", ct: ct, retries: 1);
                    }
                }
                finally
                {
                    parallel.Release();
                }
                var (valid, ext, reason) = Validate(r, o.MinImageBytes);
                if (valid)
                {
                    var filename = b + "." + ext;
                    var final = loc.PagePath(filename);
                    try
                    {
                        // Otras versiones de la misma página con distinta extensión (sobrescritura/forzado).
                        foreach (var e in ImageFormat.WebFormats)
                        {
                            if (e != ext) File.Delete(loc.PagePath(b + "." + e));
                        }
                        var tmp = final + ".part";
                        await File.WriteAllBytesAsync(tmp, r.Body, CancellationToken.None);
                        File.Move(tmp, final, overwrite: true);
                        lock (gate)
                        {
                            states[page.Index] = PageState.Downloaded;
                            manifest.UpdatePage(page.Index, filename, r.Body.Length, page.ImageUrl);
                        }
                        Report(r.Body.Length);
                        progress.PageDone(page.Index, filename, r.Body.Length);
                        return;
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        reason = $"No se pudo guardar {filename}: {e.Message}";
                    }
                }
                var permanent = r.Status is 404 or 410 || r.Error == NetError.Unsafe;
                if (!permanent && attempt < maxRetries)
                {
                    var wait = client.BackoffMs(attempt, r);
                    progress.PageRetry(page.Index, attempt + 1, maxRetries, reason!, wait);
                    await Task.Delay(wait, ct);
                    continue;
                }
                lock (gate)
                {
                    states[page.Index] = PageState.Failed;
                    failed.Add((page.Index, reason!));
                    manifest.MarkFailed(page.Index, reason!);
                }
                progress.PageFailed(page.Index, reason!);
                return;
            }
        }

        foreach (var page in pending)
        {
            progress.PageStarted(page.Index);
        }
        var cancelled = false;
        try
        {
            await Task.WhenAll(pending.Select(Page));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            cancelled = true;
        }
        progress.Bytes(bytes, 0);
        return (bytes, cancelled);
    }

    /// <summary>Valida una imagen recién descargada (como ImageInspector::validateDownload de PHP).</summary>
    public static (bool Ok, string? Extension, string? Reason) Validate(WebResponse r, int minBytes)
    {
        if (r.Error != NetError.None)
        {
            return (false, null, r.Describe());
        }
        if (r.Status is < 200 or >= 300)
        {
            return (false, null, r.Describe());
        }
        var ct = r.ContentType;
        if (r.Body.Length == 0)
        {
            return (false, null, "El servidor entregó la imagen vacía (0 bytes): la página está rota en el sitio. Prueba otra versión del capítulo si existe.");
        }
        if (ct.Contains("html") || ct.Contains("json") || ct.StartsWith("text/", StringComparison.Ordinal))
        {
            return (false, null, $"El servidor devolvió {ct} en lugar de una imagen");
        }
        if (r.Body.Length < minBytes)
        {
            return (false, null, $"Archivo demasiado pequeño ({r.Body.Length} bytes)");
        }
        var real = ImageFormat.Detect(r.Body);
        if (real is null)
        {
            var head = System.Text.Encoding.ASCII.GetString(r.Body, 0, Math.Min(256, r.Body.Length));
            var why = System.Text.RegularExpressions.Regex.IsMatch(head, "<(!doctype|html|head|body)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                ? "el contenido es HTML" : "firma de imagen no reconocida";
            return (false, null, $"No es una imagen válida ({why})");
        }
        if (!ImageFormat.LooksComplete(r.Body, real))
        {
            return (false, real, "Imagen incompleta o truncada");
        }
        return (true, real, null);
    }

    /// <summary>Archivo existente y válido para esa página, o null.</summary>
    private static string? FindExisting(ChapterLocation loc, string b, bool verify, int minBytes)
    {
        foreach (var ext in ImageFormat.WebFormats)
        {
            var file = b + "." + ext;
            var path = loc.PagePath(file);
            if (!File.Exists(path)) continue;
            if (!verify) return file;
            var data = File.ReadAllBytes(path);
            if (ImageFormat.Detect(data) == ext && data.Length >= minBytes && ImageFormat.LooksComplete(data, ext)) return file;
        }
        return null;
    }

    private static void RemovePartials(ChapterLocation loc, string b)
    {
        var prefix = loc.FilePrefix + b + ".";
        foreach (var f in Directory.EnumerateFiles(loc.Dir, "*.part"))
        {
            if (Path.GetFileName(f).StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) File.Delete(f);
        }
    }

    /// <summary>Borra la carpeta de trabajo tras empaquetar (solo páginas, chapter.json y temporales).</summary>
    public static void RemoveWorkDir(string dir)
    {
        var re = new System.Text.RegularExpressions.Regex(@"^(\d+\.(jpg|png|webp|gif|avif|bmp|jpeg)(\.part)?|\d+\.part|chapter\.json(\.tmp)?|\.download\.lock)$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                if (re.IsMatch(Path.GetFileName(f))) File.Delete(f);
            }
            if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
        }
        catch (IOException)
        {
            // queda algún archivo en uso: la carpeta se conserva
        }
    }

    private static string Base(int index, int padding) => index.ToString().PadLeft(padding, '0');

    /// <summary>
    /// Bloqueo exclusivo del capítulo: otro proceso (otra cola o la app PHP) no puede descargarlo a la vez.
    /// </summary>
    private static FileStream AcquireLock(ChapterLocation loc)
    {
        var file = Path.Combine(loc.Dir, loc.FilePrefix + LockFile);
        try
        {
            return new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException)
        {
            throw new InvalidOperationException("Este capítulo ya se está descargando en otro proceso.");
        }
    }
}
