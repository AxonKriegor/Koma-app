using System.Globalization;
using Koma.Contracts.Manga;
using Koma.Core.Naming;

namespace Koma.Server.Library;

/// <summary>Textos y cálculos comunes de los capítulos (los mismos que el lector de escritorio).</summary>
public static class ShareText
{
    /// <summary>Orden de los títulos en español (sin distinguir mayúsculas), como en Mis series.</summary>
    public static readonly StringComparer TitleOrder = StringComparer.Create(CultureInfo.GetCultureInfo("es-ES"), ignoreCase: true);

    /// <summary>«Capítulo 012» si tiene número; si no, el nombre del archivo sin extensión.</summary>
    public static string Label(string? number, string? path)
    {
        if (ChapterNumber.TryParse(number, out var n)) return "Capítulo " + n.Padded();
        var file = string.IsNullOrEmpty(path) ? "" : Path.GetFileNameWithoutExtension(path.Replace('\\', '/').Split('/').Last());
        return file.Length > 0 ? file : number ?? "Capítulo";
    }

    /// <summary>Clave de orden del número (los que no tienen número van al final).</summary>
    public static double SortKey(string? number) => ChapterNumber.TryParse(number, out var n) ? n.SortKey : double.MaxValue;

    /// <summary>Número normalizado («012» → «12») o el texto tal cual.</summary>
    public static string? NumberText(string? number) => ChapterNumber.TryParse(number, out var n) ? n.Text : number;

    /// <summary>
    /// Páginas que muestra el lector sin abrir el capítulo: en uno completo, las válidas (el índice ya descuenta las
    /// quitadas); en uno incompleto, todas menos las quitadas (las que faltan se ven como aviso).
    /// </summary>
    public static int ReaderPages(MangaLocalChapterDto c) =>
        c.State == MangaLocalState.Complete && c.ValidPages > 0 ? c.ValidPages : Math.Max(c.ValidPages, c.PageCount - c.Excluded);

    /// <summary>Página (desde 0) en la que abrir una lectura guardada: la siguiente a la última vista, o 0 si se terminó.</summary>
    public static int StartIndex(int? page, int? pages, bool finished, int count)
    {
        if (count <= 0 || page is not { } p) return 0;
        if (finished && (pages is not { } n || p >= n)) return 0;
        return Math.Clamp(p - 1, 0, count - 1);
    }

    /// <summary>Texto del estado de lectura de un capítulo («Leído», «Pág. 4 de 20»…).</summary>
    public static string ReadText(ShareChapter c) =>
        c.Finished && !(c.ReadPage is { } p0 && c.ReadPages is { } n0 && p0 < n0) ? "Leído"
        : c.ReadPage is { } p && c.ReadPages is { } n ? $"Pág. {p} de {n}"
        : "Sin leer";
}
