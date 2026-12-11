using Microsoft.EntityFrameworkCore;
using Koma.Manga.Domain;
using Koma.Manga.Persistence;

namespace Koma.Manga.Services;

public sealed record AlertRow(int Id, DateTime At, AlertKind Kind, string Title, string? Detail, string? Target, bool IsRead);

/// <summary>
/// Avisos de la campana: colas terminadas o con problemas, fuentes bloqueadas, novedades… Los escriben el motor y las
/// novedades; aquí se leen, se marcan como leídos y se borran. Se guardan como mucho los 200 más recientes.
/// </summary>
public sealed class AlertService(IDbContextFactory<MangaDbContext> contextFactory)
{
    private const int Keep = 200;

    public async Task<IReadOnlyList<AlertRow>> ListAsync(int take = 40, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        return await db.Alerts.AsNoTracking().OrderByDescending(a => a.At).ThenByDescending(a => a.Id).Take(take)
            .Select(a => new AlertRow(a.Id, a.At, a.Kind, a.Title, a.Detail, a.Target, a.IsRead)).ToListAsync(ct);
    }

    public async Task<int> UnreadAsync(CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        return await db.Alerts.CountAsync(a => !a.IsRead, ct);
    }

    /// <summary>Al abrir la campana: todo leído, y fuera los avisos más antiguos que sobran.</summary>
    public async Task MarkAllReadAsync(CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        await db.Alerts.Where(a => !a.IsRead).ExecuteUpdateAsync(s => s.SetProperty(a => a.IsRead, true), ct);
        var cut = await db.Alerts.OrderByDescending(a => a.At).ThenByDescending(a => a.Id).Skip(Keep).Select(a => (int?)a.Id).FirstOrDefaultAsync(ct);
        if (cut is { } id)
        {
            var at = await db.Alerts.Where(a => a.Id == id).Select(a => a.At).FirstAsync(ct);
            await db.Alerts.Where(a => a.At < at || a.At == at && a.Id <= id).ExecuteDeleteAsync(ct);
        }
    }

    public async Task ClearAsync(CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        await db.Alerts.ExecuteDeleteAsync(ct);
    }
}
