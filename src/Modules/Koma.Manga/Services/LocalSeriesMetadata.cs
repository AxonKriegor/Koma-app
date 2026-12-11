using Koma.Manga.Library;
using Koma.Manga.Persistence;
using Koma.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Koma.Manga.Services;

/// <summary>
/// Los mangas de tu biblioteca (copiados a mano) buscan solos sus datos y su carátula en AniList: al arrancar y cada vez
/// que cambia la biblioteca, las fichas «de tu biblioteca» que nunca se buscaron, de una en una y al ritmo de AniList.
/// Lo que no se encuentra queda marcado como buscado (no se repite; «Buscar datos» de la ficha vuelve a intentarlo). Tres
/// fallos de red seguidos dejan el resto para la próxima vez.
/// </summary>
public sealed class LocalSeriesMetadata(IDbContextFactory<MangaDbContext> contextFactory, MetadataService metadata, ILogger<LocalSeriesMetadata> logger)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private int _again;

    /// <summary>Se encontró al menos una (las tarjetas tienen portada nueva).</summary>
    public event Action? Found;

    /// <summary>Busca las pendientes en segundo plano (si ya está buscando, vuelve a mirar al terminar).</summary>
    public void Request()
    {
        Interlocked.Exchange(ref _again, 1);
        _ = RunAsync();
    }

    public void Stop() => _stop.Cancel();

    private async Task RunAsync()
    {
        if (!await _gate.WaitAsync(0)) return;
        try
        {
            while (Interlocked.Exchange(ref _again, 0) == 1 && !_stop.IsCancellationRequested)
            {
                if (await PassAsync(_stop.Token) > 0) Found?.Invoke();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            logger.LogWarning(e, "No se pudieron buscar en AniList los mangas de tu biblioteca");
        }
        finally { _gate.Release(); }
    }

    /// <summary>Una vuelta por las pendientes. Devuelve cuántas encontró.</summary>
    public async Task<int> PassAsync(CancellationToken ct = default)
    {
        List<(int Id, string Title)> todo;
        await using (var db = await contextFactory.CreateDbContextAsync(ct))
            todo = (await db.Series.AsNoTracking()
                    .Where(s => s.SourceId == LocalSeries.SourceId && s.UnifiedIntoId == null && s.MetaUpdatedAt == null)
                    .OrderBy(s => s.AddedAt).Select(s => new { s.Id, s.Title }).ToListAsync(ct))
                .Select(s => (s.Id, s.Title)).ToList();
        int found = 0, failures = 0;
        foreach (var (id, title) in todo)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if ((await metadata.LookupAsync(id, NetPriority.Background, ct)).Media is not null) found++;
                failures = 0;
            }
            catch (MetadataException e) when (e.IsNetwork)
            {
                logger.LogInformation("AniList para «{Title}»: {Message}", title, e.Message);
                if (++failures >= 3) break;
            }
            catch (MetadataException e)
            {
                logger.LogInformation("AniList para «{Title}»: {Message}", title, e.Message);
            }
        }
        if (found > 0) logger.LogInformation("Biblioteca: {Count} mangas encontrados en AniList", found);
        return found;
    }
}
