using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Koma.Core.IO;

namespace Koma.Cbz;

/// <summary>Lo que hace falta de un capítulo para darle nombre (antes se tomaba de <c>ChapterInfo</c> de las fuentes).</summary>
public sealed record ChapterIdentity(string? MangaTitle, string? ChapterNumber, string? ChapterTitle = null, string? ScanName = null, string? UploadId = null)
{
    public static ChapterIdentity From(ChapterSeed c) => new(c.MangaTitle, c.ChapterNumber, c.ChapterTitle, c.ScanName, c.UploadId);
}

/// <summary>
/// Dónde se guarda un capítulo. Con capítulos en CBZ, <see cref="Archive"/> es el .cbz final y <see cref="Dir"/> la
/// carpeta de trabajo donde se descargan las páginas antes de empaquetarlas.
/// </summary>
public sealed record ChapterLocation(string Root, string Dir, string FilePrefix, string Name, string MangaDir, string? Archive = null)
{
    public string PagePath(string filename) => Path.Combine(Dir, FilePrefix + filename);

    public string ManifestPath => Path.Combine(Dir, FilePrefix.Length == 0 ? ChapterManifest.FileName : FilePrefix + ChapterManifest.FileName);

    /// <summary>Dónde queda el capítulo terminado: el .cbz o la carpeta.</summary>
    public string FinalPath => Archive ?? Dir;

    /// <summary>Ruta relativa a la carpeta de descargas del capítulo terminado.</summary>
    public string RelativePath => Path.GetRelativePath(Root, FinalPath).Replace('\\', '/');
}

/// <summary>
/// Carpeta o CBZ de un capítulo según el patrón configurado.
/// Tokens: {manga} {chapter} {chapter_padded} {title} {scan} {upload_id}; el texto dentro de las llaves solo se añade si
/// el token tiene valor: <see cref="DefaultPattern"/> = «Capitulo {chapter_padded}{ - title}» (no cambia: es el de toda la
/// biblioteca). Si otra versión (otro scan) del mismo número ya ocupa el nombre, lleva el sufijo « [scan]».
/// </summary>
public sealed partial class ChapterPathBuilder(
    string root, string pattern, bool mangaFolder, bool chapterFolder, int chapterPadding, string? workRoot)
{
    public const string DefaultPattern = "Capitulo {chapter_padded}{ - title}";

    [GeneratedRegex(@"\{([^{}]*?)(manga|chapter_padded|chapter|title|scan|upload_id)([^{}]*?)\}")]
    private static partial Regex Token();

    public string Root => root;

    /// <param name="mangaFolderName">Carpeta de la serie si ya tiene una (p. ej. importada con otro nombre); si no, el título saneado.</param>
    public ChapterLocation Build(ChapterIdentity c, string? mangaFolderName = null)
    {
        var mangaDir = mangaFolder ? Path.Combine(root, string.IsNullOrWhiteSpace(mangaFolderName) ? PathSanitizer.Segment(c.MangaTitle ?? "Manga desconocido") : PathSanitizer.Segment(mangaFolderName)) : root;
        var name = ChapterName(c);
        var location = Locate(mangaDir, name);
        // Otra versión (otro scan) del mismo número ya ocupa ese nombre → sufijo con el scan.
        var owner = Owner(location);
        if (owner is not null && c.UploadId is not null && owner != c.UploadId)
        {
            var suffix = c.ScanName is { Length: > 0 } scan ? PathSanitizer.Segment(scan, 40) : c.UploadId;
            location = Locate(mangaDir, $"{name} [{suffix}]");
            owner = Owner(location);
            if (owner is not null && owner != c.UploadId)
            {
                location = Locate(mangaDir, $"{name} [{c.UploadId}]");
            }
        }
        if (!PathAuthorizer.IsInside(root, location.FinalPath))
        {
            throw new InvalidOperationException("Ruta de destino fuera de la carpeta de descargas.");
        }
        return location;
    }

    public string ChapterName(ChapterIdentity c)
    {
        var number = c.ChapterNumber ?? (c.UploadId is not null ? "id" + c.UploadId : "desconocido");
        var values = new Dictionary<string, string>
        {
            ["manga"] = c.MangaTitle ?? "",
            ["chapter"] = number,
            ["chapter_padded"] = PathSanitizer.PadChapterNumber(number, chapterPadding),
            ["title"] = c.ChapterTitle ?? "",
            ["scan"] = c.ScanName ?? "",
            ["upload_id"] = c.UploadId ?? "",
        };
        var name = Token().Replace(pattern.Length > 0 ? pattern : DefaultPattern,
            m => values[m.Groups[2].Value].Length == 0 ? "" : m.Groups[1].Value + values[m.Groups[2].Value] + m.Groups[3].Value);
        return PathSanitizer.Segment(name, 150);
    }

    private ChapterLocation Locate(string mangaDir, string name)
    {
        if (workRoot is not null)
        {
            var archive = Path.Combine(mangaDir, name + ".cbz");
            // Una carpeta del formato anterior con ese capítulo se usa como carpeta de trabajo: se completa y se
            // empaqueta (queda convertida). Si no, una carpeta temporal propia.
            var legacy = Path.Combine(mangaDir, name);
            var work = Directory.Exists(legacy) && File.Exists(Path.Combine(legacy, ChapterManifest.FileName))
                ? legacy
                : Path.Combine(workRoot, Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(archive.ToLowerInvariant())))[..16].ToLowerInvariant());
            return new ChapterLocation(root, work, "", name, mangaDir, archive);
        }
        return chapterFolder
            ? new ChapterLocation(root, Path.Combine(mangaDir, name), "", name, mangaDir)
            : new ChapterLocation(root, mangaDir, name + " - ", name, mangaDir);
    }

    /// <summary>uploadId del capítulo que ya ocupa esa ubicación (en el CBZ o en la carpeta), o null.</summary>
    private static string? Owner(ChapterLocation loc)
    {
        if (loc.Archive is not null && File.Exists(loc.Archive) && ChapterArchive.ReadManifest(loc.Archive)?.UploadId is { } id)
        {
            return id;
        }
        return ChapterManifest.Load(loc.ManifestPath)?.UploadId;
    }
}
