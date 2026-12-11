using Microsoft.EntityFrameworkCore;
using Koma.Core;
using Koma.Manga.Domain;
using Koma.Core.Naming;
using Koma.Core.IO;
using Koma.Core.Imaging;
using Koma.Core.Text;
using Koma.Manga.Persistence;

namespace Koma.Manga.Engine;

public sealed record ReadyEnqueueResult(int? QueueId, int Chapters);

/// <summary>
/// Listas: series ya limpias y completas en su propia carpeta. Mover (serie entera o los capítulos nuevos: «Juntar en
/// Listas») y devolver a Mis series son colas del carril de disco: no esperan a las descargas y se hacen de una en una.
/// </summary>
public sealed class ReadyService(IDbContextFactory<MangaDbContext> contextFactory, DownloadSettingsService settings, DownloadEngine engine, IClock clock)
{
    private static readonly QueueState[] Active = [QueueState.Waiting, QueueState.Running, QueueState.Paused];

    /// <summary>Por qué no se puede mover ahora (carpeta de Listas sin configurar o no válida), o null.</summary>
    public string? Problem()
    {
        var s = settings.Current;
        if (string.IsNullOrWhiteSpace(s.ReadyRoot)) return "Elige la carpeta de Listas en Ajustes › Rutas.";
        var errors = settings.Library.Current.Validate().Concat(s.Validate()).ToList();
        return errors.Count > 0 ? string.Join(" ", errors) : null;
    }

    /// <summary>Pasa a Listas los capítulos de la serie que están en la carpeta de mangas (la serie entera o solo los nuevos).</summary>
    public Task<ReadyEnqueueResult> MoveToReadyAsync(int seriesId, CancellationToken ct = default) => EnqueueAsync(seriesId, QueueKind.MoveToReady, ct);

    /// <summary>Devuelve a Mis series (a la carpeta de mangas) los capítulos de la serie que están en Listas.</summary>
    public Task<ReadyEnqueueResult> ReturnAsync(int seriesId, CancellationToken ct = default) => EnqueueAsync(seriesId, QueueKind.ReturnFromReady, ct);

    /// <summary>Pasa a Listas solo estos capítulos (ya revisados); la serie sigue en Mis series mientras le queden otros.</summary>
    public Task<ReadyEnqueueResult> MoveChaptersToReadyAsync(int seriesId, IReadOnlyCollection<int> localChapterIds, CancellationToken ct = default) =>
        EnqueueAsync(seriesId, QueueKind.MoveToReady, ct, localChapterIds);

    private async Task<ReadyEnqueueResult> EnqueueAsync(int seriesId, QueueKind kind, CancellationToken ct, IReadOnlyCollection<int>? only = null)
    {
        if (Problem() is { } problem) throw new InvalidOperationException(problem);
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var series = await db.Series.FirstOrDefaultAsync(s => s.Id == seriesId, ct) ?? throw new InvalidOperationException("La serie ya no está en la biblioteca.");
        if (await db.Queues.AnyAsync(q => q.SeriesId == seriesId && q.Lane == QueueLane.Disk && Active.Contains(q.State), ct))
            throw new InvalidOperationException("Ya hay un movimiento de esta serie en marcha o en espera.");

        var from = kind == QueueKind.MoveToReady ? LibraryRoot.Downloads : LibraryRoot.Ready;
        var chapters = await db.LocalChapters.Where(c => c.SeriesId == seriesId && c.Root == from && (only == null || only.Contains(c.Id)))
            .Select(c => new { c.Id, c.RelativePath, c.ChapterNumber, c.State, c.SourceId }).ToListAsync(ct);
        if (kind == QueueKind.MoveToReady && await db.Series.Where(s => s.UnifiedIntoId == seriesId).Select(s => new { s.SourceId, s.UnifyOrder }).ToListAsync(ct) is { Count: > 0 } feeders)
        {
            // Unificación: un capítulo por número (el completo de la fuente con más prioridad) en la carpeta de la base en
            // Listas. Lo que ya está allí no se toca; lo que está en Listas en otra carpeta (una serie que se unió estando
            // en Listas) también se coloca.
            var folder = series.FolderName ?? PathSanitizer.Segment(series.Title);
            var all = await db.LocalChapters.Where(c => c.SeriesId == seriesId && (only == null || only.Contains(c.Id) || c.Root == LibraryRoot.Ready))
                .Select(c => new { c.Id, c.RelativePath, c.ChapterNumber, c.State, c.SourceId, c.Root }).ToListAsync(ct);
            bool InPlace(string path, LibraryRoot root) => root == LibraryRoot.Ready && path.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase);
            var placed = all.Where(c => InPlace(c.RelativePath, c.Root)).Select(c => c.ChapterNumber).OfType<string>().ToHashSet();
            var rank = feeders.GroupBy(f => f.SourceId).ToDictionary(g => g.Key, g => g.Min(f => f.UnifyOrder));
            rank[series.SourceId] = 0;
            chapters = all.Where(c => !InPlace(c.RelativePath, c.Root) && (only == null || only.Contains(c.Id)) && (c.ChapterNumber is null || !placed.Contains(c.ChapterNumber)))
                .GroupBy(c => c.ChapterNumber ?? c.RelativePath)
                .Select(g => g.OrderByDescending(c => c.State == LocalChapterState.Complete).ThenBy(c => rank.GetValueOrDefault(c.SourceId ?? "", int.MaxValue))
                    .ThenByDescending(c => c.Root == LibraryRoot.Ready).First())
                .Select(c => new { c.Id, c.RelativePath, c.ChapterNumber, c.State, c.SourceId })
                .ToList();
        }
        if (chapters.Count == 0 && only is not null) return new ReadyEnqueueResult(null, 0);
        if (chapters.Count == 0)
        {
            // Nada que mover: solo cambia dónde aparece la serie.
            series.Root = kind == QueueKind.MoveToReady ? LibraryRoot.Ready : LibraryRoot.Downloads;
            await db.SaveChangesAsync(ct);
            engine.Wake(structural: true);
            return new ReadyEnqueueResult(null, 0);
        }

        var queue = new DownloadQueue
        {
            SeriesId = seriesId, Kind = kind, Lane = QueueLane.Disk, State = QueueState.Waiting, Title = series.Title, CreatedAt = clock.UtcNow,
            Position = (await db.Queues.MaxAsync(q => (long?)q.Position, ct) ?? 0) + 1,
        };
        var order = 0;
        foreach (var c in chapters.OrderBy(c => ChapterNumber.TryParse(c.ChapterNumber, out var n) ? n.SortKey : double.MaxValue).ThenBy(c => c.RelativePath, StringComparer.OrdinalIgnoreCase))
        {
            var label = ChapterNumber.TryParse(c.ChapterNumber, out var n) ? "Capítulo " + n.Padded() : Path.GetFileNameWithoutExtension(c.RelativePath);
            queue.Items.Add(new QueueItem { LocalChapterId = c.Id, Label = label, Order = order++ });
        }
        db.Queues.Add(queue);
        await db.SaveChangesAsync(ct);
        engine.Wake(structural: true);
        return new ReadyEnqueueResult(queue.Id, chapters.Count);
    }
}
