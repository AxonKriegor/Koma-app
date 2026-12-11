using Koma.Contracts;
using Koma.Hosting.Supervision;
using Microsoft.Extensions.Logging;

namespace Koma.App.Player;

/// <summary>
/// El reproductor del shell: antes de abrir <c>--player &lt;episodio&gt;</c> se asegura de que el módulo Series está en
/// marcha (el reproductor solo se conecta, no lo arranca), como <c>MangaAwareReaderLauncher</c> con el lector.
/// </summary>
internal sealed class SeriesAwarePlayerLauncher(IVideoPlayerLauncher inner, Supervisor supervisor, ILogger log) : IVideoPlayerLauncher
{
    public async Task OpenAsync(int episodeId, CancellationToken cancellationToken = default)
    {
        try { await supervisor.StartAsync(ModuleIds.Series, cancellationToken); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogWarning(e, "El módulo Series no arrancó antes de abrir el reproductor");
        }
        await inner.OpenAsync(episodeId, cancellationToken);
    }
}
