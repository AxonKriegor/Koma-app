using Koma.Contracts.Manga;

namespace Koma.Manga.Views.ViewModels;

/// <summary>Estado de un capítulo en la línea de la historia en pequeño.</summary>
public enum MiniStoryCell : byte
{
    /// <summary>No está en disco (disponible, publicado sin fuente o hueco): gris.</summary>
    Missing,

    /// <summary>En disco sin leer: el color Leer, tenue.</summary>
    OnDisk,

    /// <summary>Leído: el color Leer.</summary>
    Read,
}

/// <summary>
/// La línea de la historia en pequeño de Inicio › ¿Dónde sigue el anime? (D-14 · Ajustes de interfaz; koma-demo.html ›
/// <c>miniStory</c>): una celda por capítulo del 1 al <see cref="Max"/>, el tramo que adapta el anime (Ver), lo leído y lo
/// que hay en disco (Leer), lo que falta (gris) y el cursor «sigues aquí · N».
/// </summary>
/// <param name="Cells">Capítulo n = <c>Cells[n - 1]</c>.</param>
/// <param name="AnimeFrom">Primer capítulo que adapta el anime, o null sin tramos.</param>
/// <param name="AnimeTo">Último capítulo que adapta el anime, o null sin tramos.</param>
/// <param name="Cursor">Capítulo donde sigue la historia (dentro de 1…<see cref="Max"/>).</param>
/// <param name="CursorText">Número que se muestra en el cursor («101»).</param>
public sealed record MiniStory(IReadOnlyList<MiniStoryCell> Cells, int? AnimeFrom, int? AnimeTo, int Cursor, string CursorText)
{
    /// <summary>Capítulos que dibuja la línea (como mucho; los catálogos largos llegan a unos 1.200).</summary>
    public const int MaxCells = 2000;

    public int Max => Cells.Count;

    /// <summary>Posición (0–1) del principio del capítulo <paramref name="chapter"/>, como el <c>left</c> en % de la demo.</summary>
    public double Position(int chapter) => Max == 0 ? 0 : Math.Clamp((chapter - 1) / (double)Max, 0, 1);

    public string AnimeText => AnimeFrom is { } a && AnimeTo is { } b ? $"Anime · caps. {a}–{b}" : "";
    public string CursorLabel => $"sigues aquí · {CursorText}";

    /// <summary>Resumen para lectores de pantalla.</summary>
    public string Description
    {
        get
        {
            var read = Cells.Count(c => c == MiniStoryCell.Read);
            var disk = Cells.Count(c => c == MiniStoryCell.OnDisk);
            return $"Línea de la historia: {Max} capítulos, {read} leídos, {disk} en disco sin leer"
                   + (AnimeFrom is not null ? $", el anime adapta del {AnimeFrom} al {AnimeTo}" : "") + $"; sigues en el {CursorText}.";
        }
    }

    public static string CellText(MiniStoryCell cell) => cell switch
    {
        MiniStoryCell.Read => "leído",
        MiniStoryCell.OnDisk => "en disco",
        _ => "falta",
    };

    /// <summary>
    /// La línea a partir del catálogo guardado de la serie y los tramos del anime. El total es el mayor de: el último
    /// capítulo del catálogo, el último de la fuente, el final del anime y el siguiente («sigues aquí»). Los capítulos
    /// con decimales (10.5) cuentan para su entero; con varios, gana el más avanzado (leído › en disco › falta).
    /// </summary>
    public static MiniStory Build(MangaCatalogDto? catalog, IReadOnlyList<AdaptationRange> ranges, decimal next)
    {
        var states = new Dictionary<int, MiniStoryCell>();
        decimal max = 0;
        foreach (var c in catalog?.Chapters.Items ?? [])
        {
            if (MangaFormat.ChapterValue(c.Number) is not { } v || v < 1) continue;
            max = Math.Max(max, v);
            var n = (int)Math.Floor(v);
            var cell = c.State switch
            {
                CatalogChapterState.Read => MiniStoryCell.Read,
                CatalogChapterState.OnDisk => MiniStoryCell.OnDisk,
                _ => MiniStoryCell.Missing,
            };
            if (!states.TryGetValue(n, out var old) || cell > old) states[n] = cell;
        }
        if (MangaFormat.ChapterValue(catalog?.LatestInSource) is { } latest) max = Math.Max(max, latest);
        int? from = ranges.Count > 0 ? (int)Math.Max(1, Math.Floor(ranges.Min(r => r.FromChapter))) : null;
        int? to = ranges.Count > 0 ? (int)Math.Max(1, Math.Floor(ranges.Max(r => r.ToChapter))) : null;
        if (to is { } t) max = Math.Max(max, t);
        max = Math.Max(max, next);

        var count = (int)Math.Clamp(Math.Floor(max), 1, MaxCells);
        var cells = new MiniStoryCell[count];
        for (var i = 0; i < count; i++) cells[i] = states.GetValueOrDefault(i + 1, MiniStoryCell.Missing);
        if (from is { } f && to is { } e)
        {
            from = Math.Min(f, count);
            to = Math.Clamp(e, from.Value, count);
        }
        var cursor = (int)Math.Clamp(Math.Floor(next), 1, count);
        return new MiniStory(cells, from, to, cursor, MangaFormat.ChapterText(next));
    }
}
