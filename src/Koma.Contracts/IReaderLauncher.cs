namespace Koma.Contracts;

/// <summary>Abre una ventana del lector en su propio proceso (<c>Koma.exe --reader …</c>), aislada del resto.</summary>
public interface IReaderLauncher
{
    Task OpenAsync(ReadRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// Qué abrir en el lector: un archivo suelto (<see cref="FilePath"/>) o un capítulo de la biblioteca
/// (<see cref="SeriesId"/> + <see cref="Chapter"/>), opcionalmente en una página.
/// </summary>
public sealed record ReadRequest(string? FilePath, string? SeriesId, string? Chapter, int? Page)
{
    public static ReadRequest ForFile(string path, int? page = null) => new(path, null, null, page);

    public static ReadRequest ForChapter(string seriesId, string chapter, int? page = null) => new(null, seriesId, chapter, page);

    public bool IsFile => FilePath is not null;
}
