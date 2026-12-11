using Koma.Manga.Views.ViewModels;

namespace Koma.App.Shell;

/// <summary>
/// Los archivos sueltos de «Recientes» en Inicio: los de <c>Reader\reading.json</c> (los escribe el lector; aquí solo se
/// leen, como en <see cref="RecentScreen"/>), y se abren con el lector igual que desde allí.
/// </summary>
internal sealed class HomeRecentFiles(string readingFile, Func<string, Task<bool>> openFile) : IHomeRecentFiles
{
    public async Task<IReadOnlyList<HomeRecentFile>> LoadAsync(CancellationToken cancellationToken = default)
    {
        var files = await Task.Run(() => RecentScreen.ReadFiles(readingFile), cancellationToken);
        return [.. files.Select(f => new HomeRecentFile(f.Path, f.Name, f.Page, f.PageCount, f.Finished, f.UpdatedAt))];
    }

    public Task OpenAsync(string path) => openFile(path);
}
