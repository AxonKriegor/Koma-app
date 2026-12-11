using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using Koma.Formats;
using Koma.Manga.Views;
using Microsoft.Extensions.Logging;

namespace Koma.App.Library;

/// <summary>
/// <see cref="ILibraryFiles"/> sobre las carpetas reales: copia a la biblioteca principal con <see cref="LibraryFolders"/>
/// (sin pisar nada). Las carpetas van tal cual; los cómics sueltos, a la carpeta de su serie («Goblin Slayer - Cap 3.cbr»
/// → «Goblin Slayer»), que se crea si no está. El módulo Manga vigila la carpeta: lo indexa, le hace la ficha y busca su
/// carátula en AniList.
/// </summary>
internal sealed partial class MangaLibraryFiles(LibraryFolders folders, ILogger log) : ILibraryFiles
{
    // Lo que sigue al título en el nombre de un capítulo: «- Cap 12», «Capítulo 001.00 [Scan]», «Vol. 3», «#4», « 012».
    [GeneratedRegex(@"[\s_\-–—.]*(?:\b(?:cap[ií]tulo|cap|ch|chapter|episodio|ep|vol(?:umen|ume)?|tomo|t)\b\.?|#)\s*\d.*$|[\s_\-–—]+\d+(?:[.,]\d+)?(?:\s*[\[(].*)?$",
        RegexOptions.IgnoreCase)]
    private static partial Regex ChapterPart();

    [GeneratedRegex(@"\s*\[[^\]]*\]\s*")]
    private static partial Regex Brackets();

    public async Task<LibraryFilesAdded> AddAsync(IReadOnlyList<string> paths, IProgress<string>? progress = null)
    {
        if (folders.Main is not { } main) return new LibraryFilesAdded([], ["No hay una carpeta de biblioteca configurada (Ajustes › Rutas)."]);
        Directory.CreateDirectory(main.Path);
        var added = new List<string>();
        var skipped = new List<string>();
        var dirs = paths.Where(Directory.Exists).ToList();
        if (dirs.Count > 0) Take(await Task.Run(() => folders.CopyIntoAsync(dirs, main.Path, progress)));
        foreach (var file in paths.Where(p => File.Exists(p) && !IsComic(p)))
            skipped.Add($"{Path.GetFileName(file)}: no es un cómic (CBZ, CBR, CB7, ZIP, RAR, 7z, TAR o PDF).");
        foreach (var group in paths.Where(p => File.Exists(p) && IsComic(p)).GroupBy(SeriesFolderOf, StringComparer.OrdinalIgnoreCase))
        {
            var target = Path.Combine(main.Path, group.Key);
            Directory.CreateDirectory(target);
            Take(await Task.Run(() => folders.CopyIntoAsync(group, target, progress)));
        }
        foreach (var other in paths.Where(p => !Directory.Exists(p) && !File.Exists(p))) skipped.Add($"{Path.GetFileName(other)}: ya no existe.");
        return new LibraryFilesAdded(added, skipped);

        void Take(LibraryCopyResult r)
        {
            added.AddRange(r.Copied);
            skipped.AddRange(r.Skipped);
        }
    }

    /// <summary>
    /// La carpeta de la serie de un cómic suelto: el nombre del archivo sin el capítulo, el tomo ni lo que va entre
    /// corchetes; si no queda nada («Capítulo 001.cbr»), el nombre de la carpeta donde estaba.
    /// </summary>
    internal static string SeriesFolderOf(string file)
    {
        var name = Brackets().Replace(Path.GetFileNameWithoutExtension(file), " ").Trim();
        name = ChapterPart().Replace(name, "").Trim(' ', '-', '_', '.', '–', '—');
        if (name.Length == 0) name = Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(file))) ?? "";
        try { return LibraryFolders.ValidName(name); }
        catch (ArgumentException) { return "Cómics sueltos"; }
    }

    public void ShowInExplorer(string? path = null)
    {
        var target = path ?? folders.Main?.Path;
        if (target is null) return;
        try
        {
            if (path is null) Directory.CreateDirectory(target);
            var args = File.Exists(target) ? $"/select,\"{target}\"" : $"\"{target}\"";
            using var _ = Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = false });
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            log.LogWarning(e, "Mi Biblioteca: no se pudo abrir el Explorador en {Path}", target);
        }
    }

    private static bool IsComic(string path) => PageSource.Extensions.Contains(Path.GetExtension(path));
}
