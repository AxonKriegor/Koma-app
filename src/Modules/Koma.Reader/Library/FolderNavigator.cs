using System.IO;
using Koma.Core.Text;
using Koma.Formats;

namespace Koma.Reader.Library;

/// <summary>
/// Archivo anterior o siguiente de la misma carpeta («cómic siguiente»): los cómics de la carpeta en
/// orden natural («Tomo 2» antes que «Tomo 10»). Si lo abierto es una carpeta de imágenes, sus hermanas son las demás
/// carpetas.
/// </summary>
public static class FolderNavigator
{
    /// <summary>Los cómics junto a <paramref name="path"/> (incluido él), en orden.</summary>
    public static IReadOnlyList<string> Siblings(string path)
    {
        var full = Path.GetFullPath(path).TrimEnd('\\', '/');
        var parent = Path.GetDirectoryName(full);
        if (parent is null || !Directory.Exists(parent)) return [full];
        try
        {
            var isFolder = Directory.Exists(full);
            var items = isFolder
                ? Directory.EnumerateDirectories(parent).Where(d => !IsHidden(d))
                : Directory.EnumerateFiles(parent).Where(f => PageSource.Extensions.Contains(Path.GetExtension(f)) && !IsHidden(f));
            var list = items.Select(p => p.TrimEnd('\\', '/')).ToList();
            if (!list.Contains(full, StringComparer.OrdinalIgnoreCase)) list.Add(full);
            list.Sort((a, b) => NaturalComparer.Instance.Compare(Path.GetFileName(a), Path.GetFileName(b)));
            return list;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [full];
        }
    }

    /// <summary>El anterior (<paramref name="step"/> = −1) o el siguiente (+1), o null si no hay.</summary>
    public static string? Neighbour(string path, int step)
    {
        var list = Siblings(path);
        var full = Path.GetFullPath(path).TrimEnd('\\', '/');
        var i = -1;
        for (var k = 0; k < list.Count; k++)
            if (string.Equals(list[k], full, StringComparison.OrdinalIgnoreCase)) i = k;
        var j = i + Math.Sign(step);
        return i < 0 || j < 0 || j >= list.Count ? null : list[j];
    }

    private static bool IsHidden(string path)
    {
        try { return (File.GetAttributes(path) & (FileAttributes.Hidden | FileAttributes.System)) != 0 || Path.GetFileName(path).StartsWith('.'); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }
}
