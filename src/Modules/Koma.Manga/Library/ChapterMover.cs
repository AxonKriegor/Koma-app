using System.IO.Compression;

namespace Koma.Manga.Library;

/// <summary>
/// Mueve un capítulo (CBZ o carpeta) entre la carpeta de mangas y la de Listas sin perder nada: en el mismo disco se
/// renombra; entre discos se copia a «.part», se comprueba en el destino (tamaños y entradas del ZIP) y solo entonces se
/// borra el origen. Nunca se sobrescribe un archivo existente.
/// </summary>
public static class ChapterMover
{
    /// <param name="alwaysCopy">Copiar y verificar aunque estén en el mismo disco (pruebas del caso entre discos).</param>
    public static async Task MoveAsync(string source, string target, CancellationToken ct = default, bool alwaysCopy = false)
    {
        var isFile = File.Exists(source);
        if (!isFile && !Directory.Exists(source)) throw new IOException("El capítulo ya no está en el origen.");
        if (File.Exists(target) || Directory.Exists(target))
            throw new IOException($"Ya existe «{Path.GetFileName(target)}» en el destino; no se sobrescribe.");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);

        if (!alwaysCopy && SameVolume(source, target))
        {
            if (isFile) File.Move(source, target);
            else Directory.Move(source, target);
            return;
        }

        var part = target + ".part";
        try
        {
            if (isFile)
            {
                await CopyFileAsync(source, part, ct);
                VerifyFile(source, part);
                File.Move(part, target);
                File.Delete(source);
            }
            else
            {
                if (Directory.Exists(part)) Directory.Delete(part, recursive: true);
                await CopyDirectoryAsync(source, part, ct);
                VerifyDirectory(source, part);
                Directory.Move(part, target);
                Directory.Delete(source, recursive: true);
            }
        }
        catch
        {
            // El origen sigue intacto: solo se borra la copia a medias.
            try
            {
                if (File.Exists(part)) File.Delete(part);
                if (Directory.Exists(part)) Directory.Delete(part, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    public static bool SameVolume(string a, string b) =>
        string.Equals(Path.GetPathRoot(Path.GetFullPath(a)), Path.GetPathRoot(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);

    private static async Task CopyFileAsync(string source, string target, CancellationToken ct)
    {
        await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true))
        await using (var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true))
        {
            await input.CopyToAsync(output, 1 << 20, ct);
        }
        File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(source));
    }

    private static async Task CopyDirectoryAsync(string source, string target, CancellationToken ct)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source))
            await CopyFileAsync(file, Path.Combine(target, Path.GetFileName(file)), ct);
        foreach (var dir in Directory.EnumerateDirectories(source))
            await CopyDirectoryAsync(dir, Path.Combine(target, Path.GetFileName(dir)), ct);
    }

    private static void VerifyFile(string source, string copy)
    {
        if (new FileInfo(source).Length != new FileInfo(copy).Length) throw new IOException("La copia en el destino no tiene el mismo tamaño.");
        if (!source.EndsWith(".cbz", StringComparison.OrdinalIgnoreCase)) return;
        using var a = ZipFile.OpenRead(source);
        using var b = ZipFile.OpenRead(copy);
        if (a.Entries.Count != b.Entries.Count || a.Entries.Zip(b.Entries).Any(p => p.First.FullName != p.Second.FullName || p.First.Length != p.Second.Length))
            throw new IOException("La copia del CBZ en el destino no coincide con el original.");
    }

    private static void VerifyDirectory(string source, string copy)
    {
        var a = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).Select(f => (Path.GetRelativePath(source, f), new FileInfo(f).Length)).OrderBy(x => x.Item1).ToList();
        var b = Directory.EnumerateFiles(copy, "*", SearchOption.AllDirectories).Select(f => (Path.GetRelativePath(copy, f), new FileInfo(f).Length)).OrderBy(x => x.Item1).ToList();
        if (!a.SequenceEqual(b)) throw new IOException("La copia de la carpeta en el destino no coincide con el original.");
    }
}
