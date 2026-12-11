using System.Text;
using Koma.Library;
using SharpCompress.Archives;

namespace Koma.Manga.Library;

/// <summary>
/// Los cómics que no son CBZ (RAR/CBR, 7z/CB7, TAR/CBT, ZIP y PDF), copiados a mano o de otro programa: cuentan como
/// capítulos de su serie y se abren en el lector, pero Koma no reescribe sus páginas.
/// </summary>
public static class ComicFile
{
    private static readonly HashSet<string> Others = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cbr", ".rar", ".cb7", ".7z", ".cbt", ".tar", ".zip", ".pdf",
    };

    /// <summary>¿Es un cómic en otro formato que CBZ?</summary>
    public static bool IsOther(string path) => Others.Contains(Path.GetExtension(path));

    /// <summary>
    /// Páginas del archivo sin descomprimir nada: las imágenes de su índice (en un RAR sólido también se lee solo la
    /// cabecera) o, en un PDF, sus páginas según su estructura. 0 si no tiene ninguna.
    /// </summary>
    public static int CountPages(string path)
    {
        if (Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase)) return PdfPages(path);
        using var archive = ArchiveFactory.OpenArchive(path);
        return archive.Entries.Count(e => !e.IsDirectory && e.Key is { } key && ScanRules.IsPage(Path.GetFileName(key)));
    }

    /// <summary>
    /// Páginas de un PDF contando sus objetos «/Type /Page» (sin abrirlo con PDFium, que en un PDF raro podría tumbar el
    /// proceso). Si las guarda comprimidas y no se ven, cuenta como una: el número exacto lo da el lector al abrirlo.
    /// </summary>
    private static int PdfPages(string path)
    {
        var text = Encoding.Latin1.GetString(File.ReadAllBytes(path));
        var count = 0;
        for (var i = text.IndexOf("/Type", StringComparison.Ordinal); i >= 0; i = text.IndexOf("/Type", i + 5, StringComparison.Ordinal))
        {
            var j = i + 5;
            while (j < text.Length && text[j] is ' ' or '\r' or '\n' or '\t') j++;
            if (string.CompareOrdinal(text, j, "/Page", 0, 5) == 0 && (j + 5 >= text.Length || !char.IsLetter(text[j + 5]))) count++;
        }
        return Math.Max(count, 1);
    }
}
