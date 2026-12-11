using Koma.Manga.Domain;
using Koma.Manga.Persistence;
using Koma.Manga.Sources;
using Koma.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Koma.Manga.Services;

/// <summary>
/// Bloqueos por verificación anti-bot. Koma.Net los lleva en memoria y los avisa con <see cref="SourceNetwork.BlockChanged"/>
/// y aquí se guardan en manga.db (salud de la fuente) y, al
/// arrancar, se restauran con <see cref="SourceNetwork.MarkBlocked"/>, así una fuente bloqueada no se vuelve a pedir tras
/// reiniciar el módulo. No se evade ninguna verificación: el bloqueo se levanta al probar la fuente o a mano.
/// </summary>
public sealed class SourceBlockTracker(SourceNetwork network, IDbContextFactory<MangaDbContext> contextFactory, ILogger<SourceBlockTracker> logger)
{
    private int _started;

    /// <summary>Cambió el bloqueo de una fuente (para las notificaciones del módulo).</summary>
    public event Action<SourceBlockChange>? Changed;

    public async Task StartAsync(CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        await using (var db = await contextFactory.CreateDbContextAsync(ct))
        {
            foreach (var s in await db.Sources.AsNoTracking().Where(s => s.Health == SourceHealth.Blocked).ToListAsync(ct))
                network.MarkBlocked(s.Id, s.HealthDetail ?? "El sitio pidió una verificación anti-bot.");
            foreach (var m in await db.MadaraSites.AsNoTracking().Where(s => s.Health == SourceHealth.Blocked).ToListAsync(ct))
                network.MarkBlocked(SourceCatalog.MadaraPrefix + m.Id, "El sitio pidió una verificación anti-bot.");
        }
        network.BlockChanged += OnChanged;
    }

    private void OnChanged(object? sender, SourceBlockChange change) => _ = SaveAsync(change);

    private async Task SaveAsync(SourceBlockChange change)
    {
        try
        {
            await using var db = await contextFactory.CreateDbContextAsync();
            var health = change.Blocked ? SourceHealth.Blocked : SourceHealth.Ok;
            if (change.SourceId.StartsWith(SourceCatalog.MadaraPrefix, StringComparison.Ordinal)
                && int.TryParse(change.SourceId[SourceCatalog.MadaraPrefix.Length..], out var siteId))
            {
                await db.MadaraSites.Where(m => m.Id == siteId).ExecuteUpdateAsync(x => x.SetProperty(m => m.Health, health));
            }
            else
            {
                var detail = change.Message.Length > 500 ? change.Message[..500] : change.Message;
                var at = change.At.UtcDateTime;
                await db.Sources.Where(s => s.Id == change.SourceId).ExecuteUpdateAsync(x => x
                    .SetProperty(s => s.Health, health).SetProperty(s => s.HealthDetail, change.Blocked ? detail : null)
                    .SetProperty(s => s.LastCheckAt, at));
            }
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "No se pudo guardar el bloqueo de {Source}", change.SourceId);
        }
        Changed?.Invoke(change);
    }
}
