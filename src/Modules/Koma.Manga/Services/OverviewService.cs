using Microsoft.EntityFrameworkCore;
using Koma.Manga.Domain;
using Koma.Manga.Persistence;

namespace Koma.Manga.Services;

/// <summary>Cifras generales de la biblioteca, leídas de la base de datos.</summary>
public sealed record LibraryOverview(int MySeries, int ReadySeries, int LocalChapters, long Bytes, int ActiveQueues, int HistoryRecords);

public sealed class OverviewService(IDbContextFactory<MangaDbContext> contextFactory)
{
    public async Task<LibraryOverview> GetAsync(CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var mine = await db.Series.CountAsync(s => s.Root == LibraryRoot.Downloads, ct);
        var ready = await db.Series.CountAsync(s => s.Root == LibraryRoot.Ready, ct);
        var chapters = await db.LocalChapters.CountAsync(ct);
        // SQLite no suma long con EF de forma nativa en todas las versiones: se trae la columna y se suma aquí.
        var bytes = (await db.LocalChapters.Select(c => c.Bytes).ToListAsync(ct)).Sum();
        var active = await db.Queues.CountAsync(q => q.State == QueueState.Running || q.State == QueueState.Waiting, ct);
        var history = await db.DownloadHistory.CountAsync(ct);
        return new LibraryOverview(mine, ready, chapters, bytes, active, history);
    }
}