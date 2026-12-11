namespace Koma.Manga.Views;

/// <summary>Lo que se copió a la biblioteca y lo que no (con el motivo).</summary>
public sealed record LibraryFilesAdded(IReadOnlyList<string> Added, IReadOnlyList<string> Skipped);

/// <summary>
/// Los archivos de Mi Biblioteca, que maneja el shell (el módulo Manga solo los indexa): copiar mangas a la carpeta de la
/// biblioteca y mostrarla en el Explorador.
/// </summary>
public interface ILibraryFiles
{
    /// <summary>
    /// Copia carpetas y cómics a la biblioteca principal sin pisar nada. Una carpeta va tal cual (es una serie, o una
    /// carpeta con varias); los cómics sueltos, a la carpeta de su serie (el nombre del archivo sin el capítulo).
    /// </summary>
    Task<LibraryFilesAdded> AddAsync(IReadOnlyList<string> paths, IProgress<string>? progress = null);

    /// <summary>Abre la biblioteca principal (o <paramref name="path"/>, marcado) en el Explorador.</summary>
    void ShowInExplorer(string? path = null);
}

/// <summary>Sin shell (pruebas): no copia ni abre nada.</summary>
public sealed class NoLibraryFiles : ILibraryFiles
{
    public static readonly NoLibraryFiles Instance = new();

    public Task<LibraryFilesAdded> AddAsync(IReadOnlyList<string> paths, IProgress<string>? progress = null) =>
        Task.FromResult(new LibraryFilesAdded([], []));

    public void ShowInExplorer(string? path = null) { }
}
