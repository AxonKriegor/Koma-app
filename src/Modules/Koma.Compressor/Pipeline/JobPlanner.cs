using Koma.Cbz;
using Koma.Core.Imaging;
using Koma.Core.Text;

namespace Koma.Compressor.Pipeline;

public enum SourceKind
{
    /// <summary>Carpeta con imágenes (las de esa carpeta o, si es un tomo, también las de sus subcarpetas).</summary>
    Folder,
    /// <summary>Archivo comprimido (.zip, .cbz, .rar, .cbr, .7z, .cb7…) o PDF: todas sus imágenes o páginas.</summary>
    Archive,
    /// <summary>Imágenes sueltas elegidas a mano.</summary>
    Files,
    /// <summary>Un tomo armado con capítulos sueltos (carpetas o archivos, <see cref="CbzJob.Parts"/>): cada uno en su carpeta.</summary>
    Volume,
}

/// <summary>Un capítulo de un tomo armado: su carpeta o archivo y la carpeta que tendrá dentro del CBZ.</summary>
public sealed record VolumePart(string Path, string Folder);

/// <summary>Qué CBZ salen de una carpeta.</summary>
public enum FolderMode
{
    /// <summary>
    /// Un CBZ por cada carpeta elegida. Sin subcarpetas: sus imágenes, sin carpetas dentro. Con subcarpetas con imágenes es
    /// un tomo: entran todas, cada capítulo en su carpeta dentro del CBZ.
    /// </summary>
    EachFolder,
    /// <summary>Un CBZ por cada carpeta o subcarpeta que tenga imágenes (capítulos sueltos).</summary>
    Chapters,
}

/// <summary>Un CBZ por hacer.</summary>
/// <param name="Files">Imágenes (rutas completas) de la carpeta, del tomo o elegidas; vacío para un archivo comprimido.</param>
/// <param name="InPlace">Es un .cbz que se rehace en su sitio (se reemplaza tras comprobar el nuevo).</param>
/// <param name="Tomo">Las imágenes van con sus subcarpetas (rutas relativas a <see cref="Source"/>).</param>
/// <param name="Parts">Con <see cref="SourceKind.Volume"/>: los capítulos del tomo, en orden.</param>
/// <param name="Info">Datos del ComicInfo.xml que se ponen tal cual (reemplazan a los del origen y a los adivinados).</param>
public sealed record CbzJob(string Name, SourceKind Kind, string Source, IReadOnlyList<string> Files, string Output, bool InPlace = false, bool Tomo = false,
    IReadOnlyList<VolumePart>? Parts = null, ComicMetadata? Info = null);

/// <summary>
/// Qué CBZ salen de lo que suelta el usuario. Carpetas según <see cref="FolderMode"/>; cada archivo comprimido, uno; las
/// imágenes sueltas, uno por carpeta. Dentro de una carpeta también se toman los .zip/.rar/.7z (los .cbz que ya hay se
/// dejan, salvo que se suelten directamente para rehacerlos).
/// </summary>
/// <remarks>
/// El orden de páginas es el único de Koma (<see cref="PageOrder"/>) y los nombres
/// «Serie - Capítulo 001», los de <c>MangaNameParser</c> (a través de <see cref="ComicInfo"/>).
/// </remarks>
public static class JobPlanner
{
    public static readonly HashSet<string> ArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".cbz", ".rar", ".cbr", ".7z", ".cb7", ".tar", ".cbt", ".pdf",
    };

    private static readonly EnumerationOptions Recursive = new() { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System };
    private static readonly EnumerationOptions Flat = new() { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System };

    /// <param name="outputDir">Carpeta de salida (se repite la estructura de lo soltado); null = junto a cada original.</param>
    public static List<CbzJob> Plan(IEnumerable<string> paths, string? outputDir, FolderMode mode = FolderMode.Chapters) =>
        Plan(paths.Select(p => (p, mode)), outputDir);

    /// <summary>Cada ruta con su modo (las del menú contextual y las soltadas pueden ir distintas).</summary>
    /// <param name="redo">Los .cbz soltados directamente se rehacen en su sitio aunque haya carpeta de salida («Rehacer»).</param>
    public static List<CbzJob> Plan(IEnumerable<(string Path, FolderMode Mode)> paths, string? outputDir, bool redo = false)
    {
        var jobs = new List<CbzJob>();
        var loose = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (raw, mode) in paths)
        {
            var path = Path.GetFullPath(raw).TrimEnd('\\', '/');
            if (path.Length == 2 && path[1] == ':') path += "\\"; // «C:» sola es la carpeta actual de esa unidad
            if (Directory.Exists(path))
            {
                if (mode == FolderMode.EachFolder) PlanEach(path, outputDir, jobs);
                else PlanChapters(path, outputDir, jobs);
            }
            else if (File.Exists(path) && ArchiveExtensions.Contains(Path.GetExtension(path)))
            {
                var inPlace = redo && path.EndsWith(".cbz", StringComparison.OrdinalIgnoreCase);
                jobs.Add(ArchiveJob(path, Path.GetDirectoryName(path)!, inPlace ? null : outputDir));
            }
            else if (File.Exists(path) && ImageFormat.IsImageName(path))
            {
                var dir = Path.GetDirectoryName(path)!;
                if (!loose.TryGetValue(dir, out var list)) loose[dir] = list = [];
                list.Add(path);
            }
        }
        foreach (var (dir, files) in loose)
        {
            var name = NameOf(dir);
            jobs.Add(new CbzJob(name, SourceKind.Files, dir, files.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(Path.GetFileName, NaturalComparer.Instance).ToList(),
                Path.Combine(outputDir ?? Path.GetDirectoryName(dir) ?? dir, name + ".cbz")));
        }
        return jobs;
    }

    /// <summary>Un CBZ para la carpeta: plano si solo tiene imágenes; tomo (con sus subcarpetas) si tiene capítulos dentro.</summary>
    private static void PlanEach(string dir, string? outputDir, List<CbzJob> jobs)
    {
        List<string> images;
        try
        {
            images = Directory.EnumerateFiles(dir, "*", Recursive).Where(ImageFormat.IsImageName).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return;
        }
        if (images.Count == 0)
        {
            // Carpeta de una serie con un comprimido por capítulo o tomo: cada uno, su CBZ (en su misma carpeta).
            PlanChapters(dir, outputDir, jobs);
            return;
        }
        var tomo = images.Any(f => !string.Equals(Path.GetDirectoryName(f), dir, StringComparison.OrdinalIgnoreCase));
        var name = NameOf(dir);
        var output = Path.Combine(outputDir ?? Path.GetDirectoryName(dir) ?? dir, name + ".cbz");
        jobs.Add(new CbzJob(name, SourceKind.Folder, dir, PageOrder.OfFiles(dir, images), output, Tomo: tomo));
    }

    private static void PlanChapters(string root, string? outputDir, List<CbzJob> jobs)
    {
        var baseDir = Path.GetDirectoryName(root) ?? root;
        IEnumerable<string> dirs;
        try
        {
            dirs = new[] { root }.Concat(Directory.EnumerateDirectories(root, "*", Recursive)).OrderBy(d => d, NaturalComparer.Instance).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            dirs = [root];
        }
        foreach (var dir in dirs)
        {
            List<string> files;
            try
            {
                files = Directory.EnumerateFiles(dir, "*", Flat).ToList();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            var images = files.Where(ImageFormat.IsImageName).OrderBy(Path.GetFileName, NaturalComparer.Instance).ToList();
            if (images.Count > 0)
            {
                var name = NameOf(dir);
                var output = outputDir is null
                    ? Path.Combine(Path.GetDirectoryName(dir) ?? dir, name + ".cbz")
                    : Path.Combine(outputDir, Path.GetRelativePath(baseDir, dir) + ".cbz");
                jobs.Add(new CbzJob(name, SourceKind.Folder, dir, images, output));
            }
            foreach (var archive in files.Where(f => ArchiveExtensions.Contains(Path.GetExtension(f)) && !f.EndsWith(".cbz", StringComparison.OrdinalIgnoreCase))
                         .OrderBy(Path.GetFileName, NaturalComparer.Instance))
            {
                jobs.Add(ArchiveJob(archive, baseDir, outputDir));
            }
        }
    }

    /// <summary>
    /// Nombres ordenados: «Serie - Capítulo 001» (o «Serie - Tomo 01»), con la serie de la carpeta donde está y el
    /// número de su nombre (los decimales, como vienen: 50.1, 50.50 y 50.70 son distintos). Lo que no tiene número queda
    /// como estaba. Si dos quedarían con el mismo nombre (el mismo capítulo de dos grupos), el segundo lleva « (2)».
    /// </summary>
    public static List<CbzJob> RenameBySeries(IReadOnlyList<CbzJob> jobs)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<CbzJob>(jobs.Count);
        foreach (var job in jobs)
        {
            var renamed = job;
            var container = Path.GetDirectoryName(Path.GetFullPath(job.Source).TrimEnd('\\', '/'));
            if (container is not null
                && ComicInfo.FileNameFor(ComicInfo.SeriesFromFolder(container), ComicInfo.Guess(job.Name, null)) is { } name
                && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0)
            {
                var target = Path.Combine(Path.GetDirectoryName(job.Output)!, name + ".cbz");
                renamed = job with { Name = name, Output = target, InPlace = string.Equals(target, Path.GetFullPath(job.Source), StringComparison.OrdinalIgnoreCase) };
            }
            var output = renamed.Output;
            var dir = Path.GetDirectoryName(output)!;
            var stem = Path.GetFileNameWithoutExtension(output);
            for (var i = 2; used.Contains(output); i++) output = Path.Combine(dir, $"{stem} ({i}).cbz");
            used.Add(output);
            if (output != renamed.Output) renamed = renamed with { Name = Path.GetFileNameWithoutExtension(output), Output = output, InPlace = false };
            result.Add(renamed);
        }
        return result;
    }

    private static CbzJob ArchiveJob(string file, string baseDir, string? outputDir)
    {
        var name = Path.GetFileNameWithoutExtension(file);
        var output = outputDir is null
            ? Path.Combine(Path.GetDirectoryName(file)!, name + ".cbz")
            : Path.Combine(outputDir, Path.ChangeExtension(Path.GetRelativePath(baseDir, file), ".cbz"));
        return new CbzJob(name, SourceKind.Archive, file, [], output,
            InPlace: string.Equals(Path.GetFullPath(output), file, StringComparison.OrdinalIgnoreCase));
    }

    private static string NameOf(string dir) => Path.GetFileName(dir.TrimEnd('\\', '/')) is { Length: > 0 } n ? n : "Imagenes";
}
