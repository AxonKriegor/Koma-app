using Koma.Contracts.Series;

namespace Koma.Player;

/// <summary>
/// Series vista desde el reproductor: en Koma, el cliente IPC del módulo Series (único escritor de series.db); en las
/// pruebas, una falsa. Los errores llegan como <see cref="InvalidOperationException"/> con un mensaje para mostrar.
/// </summary>
public interface IPlayerLibrary
{
    Task<EpisodePlayback> GetAsync(int episodeId, CancellationToken cancellationToken = default);

    Task<PlaybackPositionResult> SavePositionAsync(PlaybackPosition position, CancellationToken cancellationToken = default);
}
