namespace Koma.Manga.Services;

/// <summary>Qué hace «Continuar leyendo»: empezar la serie, volver a la página donde se dejó o pasar al siguiente.</summary>
public enum ContinueKind { Start, Resume, Next }

/// <summary>Capítulo que abre «Continuar leyendo» (con <see cref="ContinueKind.Resume"/>, en la página guardada).</summary>
public sealed record ContinueTarget(ChapterRow Chapter, ContinueKind Kind);

/// <summary>Seguimiento de lectura de una serie: el último capítulo leído y por dónde seguir.</summary>
public static class ReadingProgress
{
    /// <summary>
    /// El último abierto en el lector: el de fecha de lectura más reciente y, a igualdad, el de número mayor. Los que solo
    /// se marcaron a mano (sin fecha) no cuentan.
    /// </summary>
    public static T? Last<T>(IEnumerable<T> items, Func<T, DateTime?> viewedAt, Func<T, double> sortKey) =>
        items.Where(i => viewedAt(i) is not null).OrderByDescending(viewedAt).ThenByDescending(sortKey).FirstOrDefault();

    /// <summary>Último capítulo leído de la ficha (solo los que están en el disco).</summary>
    public static ChapterRow? LastRead(IEnumerable<ChapterRow> rows) =>
        Last(rows.Where(r => r.LocalChapterId is not null), r => r.ViewedAt, r => r.SortKey);

    /// <summary>Se dejó a medias (también si ya se había terminado y se está releyendo).</summary>
    public static bool InProgress(ChapterRow row) => row.ReadPage is { } p && row.ReadPages is { } n && p < n;

    /// <summary>
    /// Por dónde seguir: el último leído si se dejó a medias; si se terminó, el siguiente sin leer; si no se ha leído
    /// ninguno, el primero sin leer. Null si no queda nada por leer en el disco.
    /// </summary>
    public static ContinueTarget? Continue(IEnumerable<ChapterRow> rows)
    {
        var onDisk = rows.Where(r => r.LocalChapterId is not null).OrderBy(r => r.SortKey).ToList();
        var last = LastRead(onDisk);
        if (last is null)
            return onDisk.FirstOrDefault(r => !r.ReadFinished) is { } first ? new ContinueTarget(first, ContinueKind.Start) : null;
        if (!last.ReadFinished || InProgress(last)) return new ContinueTarget(last, ContinueKind.Resume);
        return onDisk.FirstOrDefault(r => r.SortKey > last.SortKey && !r.ReadFinished) is { } next ? new ContinueTarget(next, ContinueKind.Next) : null;
    }
}
