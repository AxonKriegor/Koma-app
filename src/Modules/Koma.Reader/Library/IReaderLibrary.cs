namespace Koma.Reader.Library;

/// <summary>Un capítulo de la biblioteca ya resuelto a su archivo.</summary>
/// <param name="Path">El .cbz (u otro formato) o la carpeta del capítulo.</param>
/// <param name="Label">Cómo se muestra («Capítulo 012»).</param>
/// <param name="SeriesType">«Manga», «Manhwa», «Manhua»…: el modo manga sale de aquí si el ComicInfo no lo dice.</param>
/// <param name="SavedPage">Página donde se dejó (desde 1), o null.</param>
public sealed record LibraryChapter(string SeriesId, string Chapter, string Path, string SeriesTitle, string Label, string? SeriesType = null,
    int? SavedPage = null);

/// <summary>Posición de lectura de un capítulo de la biblioteca (página desde 1).</summary>
public sealed record LibraryProgress(string SeriesId, string Chapter, int Page, int PageCount, bool Finished);

/// <summary>Qué ofrecer al terminar un capítulo cuando el siguiente no está en el disco.</summary>
/// <param name="Message">«El cap. 13 está en ZonaTMO pero no en disco», «Estás al día»…</param>
/// <param name="Downloadable">Capítulos que se pueden pedir a Descargas (vacío: nada que descargar).</param>
public sealed record ChapterEnd(string Message, IReadOnlyList<string> Downloadable);

/// <summary>
/// La biblioteca vista desde el lector (para <c>--reader &lt;serie&gt;:&lt;cap&gt;[:&lt;pág&gt;]</c>). La implementa el
/// módulo Manga por IPC (manga.db es suya: el lector nunca la abre); mientras tanto, <see cref="NoReaderLibrary"/>.
/// </summary>
public interface IReaderLibrary
{
    /// <summary>¿Hay biblioteca? Sin ella, el lector solo abre archivos.</summary>
    bool IsAvailable { get; }

    /// <summary>El capítulo pedido, o null si no está en el disco.</summary>
    Task<LibraryChapter?> ResolveAsync(string seriesId, string chapter, CancellationToken ct = default);

    /// <summary>El capítulo anterior (<paramref name="step"/> = −1) o siguiente (+1) que esté en el disco, o null.</summary>
    Task<LibraryChapter?> NeighbourAsync(string seriesId, string chapter, int step, CancellationToken ct = default);

    /// <summary>Guarda la posición (el capítulo pasa a ser el último leído de la serie; al terminar, queda leído).</summary>
    Task ReportProgressAsync(LibraryProgress progress, CancellationToken ct = default);

    /// <summary>Qué ofrecer al terminar el capítulo si el siguiente no está en el disco.</summary>
    Task<ChapterEnd> EndOfChapterAsync(string seriesId, string chapter, CancellationToken ct = default);

    /// <summary>Pide a Descargas los capítulos (botón «Descargar» del final del capítulo).</summary>
    Task RequestDownloadAsync(string seriesId, IReadOnlyList<string> chapters, CancellationToken ct = default);
}

/// <summary>Sin biblioteca (el módulo Manga todavía no existe): <c>--reader &lt;serie&gt;:&lt;cap&gt;</c> avisa y no abre nada.</summary>
public sealed class NoReaderLibrary : IReaderLibrary
{
    public static readonly NoReaderLibrary Instance = new();

    public bool IsAvailable => false;

    public Task<LibraryChapter?> ResolveAsync(string seriesId, string chapter, CancellationToken ct = default) => Task.FromResult<LibraryChapter?>(null);

    public Task<LibraryChapter?> NeighbourAsync(string seriesId, string chapter, int step, CancellationToken ct = default) =>
        Task.FromResult<LibraryChapter?>(null);

    public Task ReportProgressAsync(LibraryProgress progress, CancellationToken ct = default) => Task.CompletedTask;

    public Task<ChapterEnd> EndOfChapterAsync(string seriesId, string chapter, CancellationToken ct = default) =>
        Task.FromResult(new ChapterEnd("No hay más capítulos en el disco.", []));

    public Task RequestDownloadAsync(string seriesId, IReadOnlyList<string> chapters, CancellationToken ct = default) => Task.CompletedTask;
}
