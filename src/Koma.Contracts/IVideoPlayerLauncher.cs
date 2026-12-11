namespace Koma.Contracts;

/// <summary>Abre un episodio de Series en el reproductor de Koma, en su propio proceso (<c>Koma.exe --player &lt;episodio&gt;</c>).</summary>
public interface IVideoPlayerLauncher
{
    Task OpenAsync(int episodeId, CancellationToken cancellationToken = default);
}
