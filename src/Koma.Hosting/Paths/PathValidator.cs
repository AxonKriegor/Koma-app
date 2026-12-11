namespace Koma.Hosting.Paths;

public enum PathIssueKind
{
    NotFullyQualified,
    InsideInstallDirectory,
    NotWritable,
    Nested,
    LowSpace,
}

public enum PathIssueSeverity
{
    /// <summary>No se puede guardar así.</summary>
    Error,

    /// <summary>Se puede guardar, pero conviene avisar (poco espacio libre).</summary>
    Warning,
}

/// <param name="Category">Categoría afectada; «root» para la raíz.</param>
public sealed record PathIssue(string Category, string Path, PathIssueKind Kind, PathIssueSeverity Severity, string Message);

public sealed class PathValidationResult(IReadOnlyList<PathIssue> issues)
{
    public IReadOnlyList<PathIssue> Issues { get; } = issues;
    public bool IsValid => Issues.All(i => i.Severity != PathIssueSeverity.Error);
    public IEnumerable<PathIssue> Errors => Issues.Where(i => i.Severity == PathIssueSeverity.Error);
}

/// <summary>
/// Comprobaciones al guardar Ajustes › Rutas (D-11): ruta completa; nunca dentro de la carpeta de instalación (al
/// desinstalar o actualizar se borraría el contenido); se puede crear y escribir; sin anidamientos conflictivos
/// (Work dentro de la biblioteca, una biblioteca dentro de otra, la caché dentro de la biblioteca…); espacio libre.
/// </summary>
public static class PathValidator
{
    public const string RootCategory = "root";

    /// <summary>Por debajo de esto se avisa (no se rechaza).</summary>
    public static long LowSpaceBytes { get; set; } = 2L * 1024 * 1024 * 1024;

    // Bibliotecas: lo que recorre el escáner o el watcher. Ninguna puede contener a otra (se indexaría dos veces)
    // salvo que sean exactamente la misma carpeta y la regla lo permita (Compresor: Listos → Listas).
    private static readonly string[] Libraries = [PathCategory.Manga, PathCategory.MangaReady, PathCategory.Video];

    // Pares que pueden coincidir exactamente: «Listos» del Compresor puede apuntar a «Listas» para unir los dos flujos.
    private static readonly (string, string)[] AllowedSame =
    [
        (PathCategory.CompressorDone, PathCategory.MangaReady),
    ];

    /// <param name="checkAccess">false = no toca el disco (sin crear carpetas ni medir espacio).</param>
    public static PathValidationResult Validate(PathSettings settings, PathEnvironment environment, bool checkAccess = true)
    {
        var resolver = new PathResolver(settings, environment);
        var issues = new List<PathIssue>();
        var install = PathResolver.Normalize(environment.InstallDirectory);

        // Todas las carpetas efectivas, con su categoría (las adicionales cuentan como la categoría a la que pertenecen).
        var entries = new List<(string Category, string Path)> { (RootCategory, resolver.Root) };
        foreach (var c in PathCategory.All)
            foreach (var p in resolver.GetAll(c)) entries.Add((c, p));

        var valid = new List<(string Category, string Path)>();
        foreach (var (category, path) in entries)
        {
            if (!Path.IsPathFullyQualified(path))
            {
                issues.Add(new(category, path, PathIssueKind.NotFullyQualified, PathIssueSeverity.Error,
                    $"{Name(category)}: «{path}» no es una ruta completa (por ejemplo, D:\\Manga)."));
                continue;
            }
            if (IsSameOrInside(path, install))
            {
                issues.Add(new(category, path, PathIssueKind.InsideInstallDirectory, PathIssueSeverity.Error,
                    $"{Name(category)}: «{path}» está dentro de la carpeta de instalación ({install}); al actualizar o desinstalar se borraría."));
                continue;
            }
            valid.Add((category, path));
        }

        CheckNesting(valid, issues);

        if (checkAccess)
        {
            // La raíz no se comprueba sola: basta con que se puedan crear las carpetas que de verdad se usan.
            foreach (var (category, path) in valid.Where(v => v.Category != RootCategory).DistinctBy(v => v.Path, StringComparer.OrdinalIgnoreCase))
            {
                if (!CanWrite(path, out var why))
                {
                    issues.Add(new(category, path, PathIssueKind.NotWritable, PathIssueSeverity.Error,
                        $"{Name(category)}: no se puede crear o escribir en «{path}» ({why})."));
                    continue;
                }
                var free = FreeSpace(path);
                if (free is { } bytes && bytes < LowSpaceBytes)
                    issues.Add(new(category, path, PathIssueKind.LowSpace, PathIssueSeverity.Warning,
                        $"{Name(category)}: quedan {bytes / (1024 * 1024)} MB libres en el disco de «{path}»."));
            }
        }
        return new PathValidationResult(issues);
    }

    private static void CheckNesting(List<(string Category, string Path)> valid, List<PathIssue> issues)
    {
        var items = valid.Where(v => v.Category != RootCategory).ToList();
        for (var i = 0; i < items.Count; i++)
            for (var j = 0; j < items.Count; j++)
            {
                if (i == j) continue;
                var (ca, pa) = items[i];
                var (cb, pb) = items[j];
                var same = string.Equals(pa, pb, StringComparison.OrdinalIgnoreCase);
                // Para cada par se mira «a dentro de b» (o iguales, una sola vez).
                if (!same && !IsInside(pa, pb)) continue;
                if (same && i > j) continue;
                if (!Conflicts(ca, cb, same)) continue;
                var message = same
                    ? $"{Name(ca)} y {Name(cb)} no pueden ser la misma carpeta («{pa}»)."
                    : $"{Name(ca)} («{pa}») no puede estar dentro de {Name(cb)} («{pb}»).";
                issues.Add(new(ca, pa, PathIssueKind.Nested, PathIssueSeverity.Error, message));
            }
    }

    /// <summary>¿Es un problema que <paramref name="a"/> esté dentro de <paramref name="b"/> (o sean la misma)?</summary>
    private static bool Conflicts(string a, string b, bool same)
    {
        if (same && AllowedSame.Any(p => (p.Item1 == a && p.Item2 == b) || (p.Item1 == b && p.Item2 == a))) return false;
        // Dos carpetas de la misma categoría (principal + adicionales) anidadas: se indexarían dos veces.
        if (a == b) return true;
        var aLib = Libraries.Contains(a);
        var bLib = Libraries.Contains(b);
        // Work (.part a medias), caché y copias no pueden mezclarse con una biblioteca ni con el compresor: el watcher
        // vería archivos temporales y vaciar la caché borraría capítulos.
        string[] scratch = [PathCategory.Work, PathCategory.Cache, PathCategory.Backups];
        if (scratch.Contains(a) || scratch.Contains(b))
            return aLib || bLib || a is PathCategory.CompressorReview or PathCategory.CompressorDone or PathCategory.Exports
                || b is PathCategory.CompressorReview or PathCategory.CompressorDone or PathCategory.Exports
                || (scratch.Contains(a) && scratch.Contains(b));
        // Una biblioteca dentro de otra (o la misma carpeta para dos): doble indexado.
        if (aLib && bLib) return true;
        // «Por revisar» dentro de una biblioteca se indexaría antes de revisarlo.
        if (a is PathCategory.CompressorReview && bLib) return true;
        // «Por revisar» y «Listos» en la misma carpeta: no se distinguiría qué falta revisar.
        if (same) return (a, b) is (PathCategory.CompressorReview, PathCategory.CompressorDone) or (PathCategory.CompressorDone, PathCategory.CompressorReview);
        // Lo demás (exportaciones o «Listos» dentro de una biblioteca, etc.) se permite.
        return false;
    }

    public static bool IsSameOrInside(string path, string parent) =>
        string.Equals(path, parent, StringComparison.OrdinalIgnoreCase) || IsInside(path, parent);

    /// <summary>¿<paramref name="path"/> está estrictamente dentro de <paramref name="parent"/>? (Ambas normalizadas.)</summary>
    public static bool IsInside(string path, string parent)
    {
        // Con el separador al final: «D:\Manga2» no está dentro de «D:\Manga», y «D:\x» sí está dentro de «D:\».
        var p = parent.EndsWith(Path.DirectorySeparatorChar) ? parent : parent + Path.DirectorySeparatorChar;
        return path.Length > p.Length && path.StartsWith(p, StringComparison.OrdinalIgnoreCase);
    }

    private static bool CanWrite(string path, out string why)
    {
        try
        {
            Directory.CreateDirectory(path);
            var probe = Path.Combine(path, $".koma-write-{Guid.NewGuid():N}.tmp");
            using (File.Create(probe, 1, FileOptions.DeleteOnClose)) { }
            why = "";
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            why = e.Message;
            return false;
        }
    }

    private static long? FreeSpace(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            return root is null ? null : new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null; // rutas de red sin letra: no se mide
        }
    }

    private static string Name(string category) =>
        category == RootCategory ? "La raíz de Koma" : PathCategory.DisplayName(category);
}
