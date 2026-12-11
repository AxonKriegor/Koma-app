using Koma.Cbz;
using Koma.Contracts.Compressor;
using Koma.Core.Text;

namespace Koma.Compressor.Review;

/// <summary>
/// Revisión manual: los CBZ de la carpeta «Por revisar» (también los de sus subcarpetas, agrupados por carpeta). «Listo»
/// lo mueve a «Listos», a la misma carpeta en la que estaba («Por revisar\Naruto\x.cbz» → «Listos\Naruto\x.cbz», que se
/// crea si hace falta); si ya hay uno con ese nombre, se devuelve la comparación y el usuario elige. La carpeta que queda
/// vacía en «Por revisar» se quita.
/// </summary>
/// <remarks>Es la parte de archivos de Revisar; la de pantalla está en Koma.Compressor.Views.</remarks>
public sealed class ReviewService(Action<string> recycle)
{
    private static readonly EnumerationOptions AllFolders = new() { RecurseSubdirectories = true, IgnoreInaccessible = true };

    public ReviewListing List(ReviewArea area, CompressorFolders folders, string? search, CancellationToken ct = default)
    {
        var review = Existing(folders.Review);
        var done = Existing(folders.Done);
        var q = (search ?? "").Trim();
        var root = area == ReviewArea.Review ? review : done;
        var other = area == ReviewArea.Review ? done : review;
        if (root is null) return new ReviewListing(area, review, done, [], Count(other, root));
        // También en subcarpetas (una por serie, p. ej.): primero los sueltos, después cada carpeta en orden natural.
        var found = Directory.EnumerateFiles(root, "*.cbz", AllFolders)
            .Where(p => other is null || !IsInside(p, other))
            .Select(p => (Path: p, Folder: Path.GetRelativePath(root, Path.GetDirectoryName(p)!) is var rel && rel == "." ? "" : rel))
            .Where(x => q.Length == 0 || Path.GetFileNameWithoutExtension(x.Path).Contains(q, StringComparison.CurrentCultureIgnoreCase)
                || x.Folder.Contains(q, StringComparison.CurrentCultureIgnoreCase))
            .OrderBy(x => x.Folder.Length == 0 ? 0 : 1)
            .ThenBy(x => x.Folder, NaturalComparer.Instance)
            .ThenBy(x => Path.GetFileName(x.Path), NaturalComparer.Instance)
            .ToList();
        var files = new List<ReviewFileDto>(found.Count);
        foreach (var (path, folder) in found)
        {
            ct.ThrowIfCancellationRequested();
            var fi = new FileInfo(path);
            var exists = area == ReviewArea.Review && done is not null && File.Exists(Path.Combine(done, folder, fi.Name));
            try
            {
                var s = CbzArchive.Summary(path);
                files.Add(new ReviewFileDto(path, Path.GetFileNameWithoutExtension(path), folder, s.Size, s.Modified, s.Pages, s.Chapters, exists, null));
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                files.Add(new ReviewFileDto(path, Path.GetFileNameWithoutExtension(path), folder, fi.Exists ? fi.Length : 0, fi.LastWriteTime, 0, 0, exists,
                    "no se puede abrir"));
            }
        }
        return new ReviewListing(area, review, done, files, Count(other, root));
    }

    private static int Count(string? dir, string? exclude) => dir is null ? 0
        : Directory.EnumerateFiles(dir, "*.cbz", AllFolders).Count(p => exclude is null || !IsInside(p, exclude));

    /// <summary>Renombra el CBZ en su carpeta. Devuelve la ruta nueva.</summary>
    public string Rename(string path, string newName)
    {
        var name = CheckName(newName);
        var target = Path.Combine(Path.GetDirectoryName(path)!, name + ".cbz");
        if (string.Equals(target, path, StringComparison.Ordinal)) return path;
        if (File.Exists(target) && !string.Equals(target, path, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Ya hay otro CBZ con ese nombre en la carpeta.");
        }
        MoveWithRetry(path, target);
        return target;
    }

    public MarkReadyResult MarkReady(MarkReadyRequest r, CompressorFolders folders)
    {
        var review = Existing(folders.Review);
        var done = folders.Done is { Length: > 0 } d && Path.IsPathFullyQualified(d) ? Path.GetFullPath(d) : null;
        if (done is null) return new MarkReadyResult(MarkReadyStatus.Failed, null, "Elige primero la carpeta «Listos».");
        if (review is not null && Overlap(review, done))
            return new MarkReadyResult(MarkReadyStatus.Failed, null, "«Por revisar» y «Listos» tienen que ser carpetas distintas (y ninguna dentro de la otra).");
        if (!File.Exists(r.Path)) return new MarkReadyResult(MarkReadyStatus.Failed, null, "Ya no está: " + Path.GetFileName(r.Path));
        string name;
        try
        {
            name = CheckName(r.Name ?? Path.GetFileNameWithoutExtension(r.Path));
        }
        catch (InvalidOperationException e)
        {
            return new MarkReadyResult(MarkReadyStatus.Failed, null, e.Message);
        }
        // Llega a Listos en la misma carpeta que tenía en Por revisar.
        var folder = review is not null && IsInside(r.Path, review) ? Path.GetRelativePath(review, Path.GetDirectoryName(r.Path)!) : ".";
        if (folder == ".") folder = "";
        var readyFolder = folder.Length == 0 ? done : Path.Combine(done, folder);
        var target = Path.Combine(readyFolder, name + ".cbz");
        var replace = false;
        if (File.Exists(target))
        {
            switch (r.OnConflict)
            {
                case null:
                    return new MarkReadyResult(MarkReadyStatus.Conflict, target, $"Ya hay un «{name}» en Listos.", Conflict(r.Path, target));
                case ConflictResolution.Skip:
                    return new MarkReadyResult(MarkReadyStatus.Skipped, target, $"«{Path.GetFileNameWithoutExtension(r.Path)}» se quedó en Por revisar (ya había un «{name}» en Listos).");
                case ConflictResolution.Replace:
                    replace = true;
                    break;
                case ConflictResolution.Rename:
                    var renamed = (r.RenameTo ?? "").Trim();
                    if (!renamed.EndsWith(".cbz", StringComparison.OrdinalIgnoreCase)) renamed += ".cbz";
                    if (renamed.Length <= 4 || renamed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                        return new MarkReadyResult(MarkReadyStatus.Failed, null, "Escribe un nombre válido (sin \\ / : * ? \" < > |).");
                    target = Path.Combine(readyFolder, renamed);
                    if (File.Exists(target)) return new MarkReadyResult(MarkReadyStatus.Failed, target, "En Listos también hay uno con ese nombre: elige otro.");
                    break;
            }
        }
        try
        {
            // El que había en Listos va a la papelera (se puede recuperar).
            if (replace) recycle(target);
            Directory.CreateDirectory(readyFolder);
            MoveWithRetry(r.Path, target);
            if (review is not null) RemoveEmptyFolders(Path.GetDirectoryName(r.Path)!, review);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new MarkReadyResult(MarkReadyStatus.Failed, null, "No se pudo mover: " + e.Message);
        }
        return new MarkReadyResult(MarkReadyStatus.Moved, target, $"«{Path.GetFileNameWithoutExtension(target)}» → Listos" + (folder.Length > 0 ? "\\" + folder : "")
                                                               + (replace ? " (el anterior quedó en la papelera)" : "") + ".");
    }

    /// <summary>Los dos lado a lado: datos y las primeras páginas (portada incluida) de cada uno.</summary>
    private static ConflictInfo Conflict(string incoming, string existing)
    {
        static List<string> First(string path)
        {
            using var reader = CbzReader.Open(path);
            return reader.Pages.Take(5).Select(p => p.Name).ToList();
        }
        return new ConflictInfo(Summary(incoming), Summary(existing), Path.GetFileName(CbzWriter.Unique(existing)), First(incoming), First(existing));
    }

    public static CbzSummaryDto Summary(string path)
    {
        var s = CbzArchive.Summary(path);
        return new CbzSummaryDto(s.Path, s.Size, s.Modified, s.Pages, s.Chapters, s.CoverName);
    }

    /// <summary>El nombre (sin «.cbz») si sirve para un archivo; si no, el motivo.</summary>
    internal static string CheckName(string typed)
    {
        var name = typed.Trim();
        if (name.EndsWith(".cbz", StringComparison.OrdinalIgnoreCase)) name = name[..^4].TrimEnd();
        if (name.Length == 0) throw new InvalidOperationException("Escribe el nombre del CBZ.");
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new InvalidOperationException("El nombre no puede llevar \\ / : * ? \" < > |.");
        return name;
    }

    /// <summary>
    /// La carpeta de «Por revisar» que quedó vacía (y las de más arriba que también, hasta «Por revisar», que no se toca)
    /// se quita. Solo si está vacía del todo: lo que tenga, aunque sea otro archivo, la deja.
    /// </summary>
    private static void RemoveEmptyFolders(string dir, string reviewDir)
    {
        try
        {
            for (var d = dir; IsInside(d, reviewDir) && !SameFolder(d, reviewDir); d = Path.GetDirectoryName(d)!)
            {
                if (Directory.EnumerateFileSystemEntries(d).Any()) return;
                Directory.Delete(d);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // queda la carpeta vacía: no molesta
        }
    }

    /// <summary>Mueve el archivo; si otro programa lo tiene abierto un instante (antivirus, indexador), reintenta.</summary>
    internal static void MoveWithRetry(string from, string to)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(from, to);
                return;
            }
            catch (IOException) when (attempt < 5 && File.Exists(from) && !File.Exists(to))
            {
                Thread.Sleep(200 * attempt);
            }
        }
    }

    private static string? Existing(string? dir) =>
        !string.IsNullOrWhiteSpace(dir) && Path.IsPathFullyQualified(dir) && Directory.Exists(dir) ? Path.GetFullPath(dir).TrimEnd('\\') : null;

    private static bool SameFolder(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    /// <summary><paramref name="inner"/> está dentro de <paramref name="outer"/> (o es la misma).</summary>
    internal static bool IsInside(string inner, string outer) =>
        (Path.GetFullPath(inner).TrimEnd('\\') + "\\").StartsWith(Path.GetFullPath(outer).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    /// <summary>Con subcarpetas, «Listos» dentro de «Por revisar» (o al revés) mezclaría los revisados con los pendientes.</summary>
    internal static bool Overlap(string a, string b) => IsInside(a, b) || IsInside(b, a);
}
