using Koma.Contracts.Series;

namespace Koma.Series.Views;

/// <summary>
/// Miniaturas de los episodios (un fotograma de su vídeo), para las tarjetas del modo cine. Las da el shell, que tiene LibVLC;
/// quedan en caché y solo se generan la primera vez (o si el archivo de vídeo cambió).
/// </summary>
public interface IEpisodeThumbnails
{
    /// <summary>Ruta del JPEG de la miniatura, generándola si hace falta; null si el vídeo no está o no se pudo.</summary>
    Task<string?> GetAsync(EpisodeFileInfo file, CancellationToken cancellationToken = default);
}
