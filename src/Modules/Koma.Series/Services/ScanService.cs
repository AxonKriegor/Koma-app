using System.Diagnostics;
using System.Globalization;
using Koma.Contracts.Series;
using Koma.Core;
using Koma.Library;
using Koma.Series.Domain;
using Koma.Series.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using LibraryProgress = Koma.Library.ScanProgress;

namespace Koma.Series.Services;

/// <summary>
/// Escáner de la biblioteca de video, sobre Koma.Library.
/// <list type="number">
/// <item><see cref="FolderEnumerator"/> recorre las carpetas autorizadas (solo lectura; no sigue enlaces simbólicos ni
/// uniones; una carpeta no accesible queda «sin conexión» y no marca sus archivos como desaparecidos).</item>
/// <item><see cref="ScanPlanner"/> compara con lo registrado (<see cref="MediaFile"/> es su <see cref="IKnownFile"/>) y
/// empareja con el catálogo (<see cref="VideoMatcher"/>).</item>
/// <item>El plan se aplica aquí en una sola transacción, asociando en el orden del plan con
/// <c>LinkAsync(makePrimary: false)</c>: si se cancela antes de guardar, no cambia nada.</item>
/// </list>
/// Nunca modifica los vídeos.
/// </summary>
public sealed class ScanService(IDbContextFactory<SeriesDbContext> contextFactory, SeriesSettings settings, IClock clock, ILogger<ScanService> logger,
    Func<FoundEntry, CancellationToken, Task<string?>>? fingerprint = null)
{
    public async Task<ScanSummary> ScanAsync(IReadOnlyCollection<int>? folderIds, IProgress<LibraryProgress>? progress, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var options = await settings.GetScanSettingsAsync(ct);
        var rules = new ScanRules(LibraryKind.Video, options.Extensions, options.IgnorePatterns, options.Recursive);
        var now = clock.UtcNow;

        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var folders = await db.MediaFolders.Where(f => f.IsEnabled).ToListAsync(ct);
        if (folderIds is not null) folders = folders.Where(f => folderIds.Contains(f.Id)).ToList();

        var run = new ScanRun { StartedAt = now, Outcome = ScanOutcome.Running };
        db.ScanRuns.Add(run);
        await db.SaveChangesAsync(ct);

        var examined = 0;
        var ignored = 0;
        var found = 0;
        var folderResults = new List<ScanFolderResult>();
        // Lleva la cuenta de lo examinado para el resumen de un escaneo cancelado.
        var tracker = new Progress(progress, p => { examined = p.Examined; found = p.Found; });

        try
        {
            // ===================== Fase 1: enumeración (solo lectura) =====================
            var enumeration = await new FolderEnumerator(rules).EnumerateAsync(folders.Select(f => f.ToRoot()).ToList(), progress: tracker, ct: ct);
            examined = enumeration.Examined;
            ignored = enumeration.Ignored;
            found = enumeration.Entries.Count;
            folderResults = enumeration.Roots
                .Select(r => new ScanFolderResult(int.Parse(r.Root.Id, CultureInfo.InvariantCulture), r.Root.Path, r.Accessible)).ToList();
            var accessible = folderResults.Where(f => f.Accessible).Select(f => f.FolderId).ToHashSet();

            // ===================== Fase 2: comparación y emparejamiento (sin tocar la base) =====================
            // Lo registrado en las carpetas recorridas y lo que ya faltaba en cualquiera (puede reaparecer movido aquí).
            var existing = await db.MediaFiles.Include(f => f.Association)
                .Where(f => accessible.Contains(f.FolderId) || f.Status == FileStatus.Missing)
                .ToListAsync(ct);
            var candidates = await LibraryService.LoadCandidatesAsync(db, ct);
            var planner = new ScanPlanner(new ScanPlanOptions(options.DetectMoved), new VideoMatcher(candidates), fingerprint);
            var plan = await planner.PlanAsync(existing, enumeration, tracker, ct);
            ct.ThrowIfCancellationRequested();

            // ===================== Fase 3: aplicar en una transacción =====================
            await using var tx = await db.Database.BeginTransactionAsync(ct);

            // Lo que sigue en su ruta se da por visto en este escaneo.
            var seenKeys = enumeration.Entries.Select(e => (e.RootId, Key(e.RelativePath))).ToHashSet();
            foreach (var rec in existing)
            {
                if (seenKeys.Contains((((IKnownFile)rec).RootId, Key(rec.RelativePath)))) rec.LastSeenAt = now;
            }

            foreach (var u in plan.Updated) ApplyContent(u.Known, u.Entry, u.Fingerprint);
            foreach (var r in plan.Restored)
            {
                r.Known.Status = FileStatus.Present;
                if (r.ContentChanged) ApplyContent(r.Known, r.Entry, r.Fingerprint);
            }

            foreach (var m in plan.Moved)
            {
                // Mismo contenido en otra ruta: es un archivo movido o renombrado; se conserva su asociación.
                var origin = m.Known;
                origin.FolderId = int.Parse(m.Entry.RootId, CultureInfo.InvariantCulture);
                origin.RelativePath = m.Entry.RelativePath;
                origin.ModifiedAt = m.Entry.ModifiedUtc;
                origin.LastSeenAt = now;
                if (origin.Status == FileStatus.Missing) origin.Status = FileStatus.Present;
            }

            var fresh = new Dictionary<(string, string), MediaFile>();
            foreach (var a in plan.Added)
            {
                var file = new MediaFile
                {
                    FolderId = int.Parse(a.Entry.RootId, CultureInfo.InvariantCulture),
                    RelativePath = a.Entry.RelativePath,
                    Extension = Path.GetExtension(a.Entry.RelativePath).TrimStart('.').ToUpperInvariant(),
                    SizeBytes = a.Entry.Size,
                    ModifiedAt = a.Entry.ModifiedUtc,
                    PartialHash = a.Fingerprint,
                    Status = FileStatus.Present,
                    ReviewState = ReviewState.Unmatched,
                    FirstSeenAt = now,
                    LastSeenAt = now,
                };
                db.MediaFiles.Add(file);
                fresh[(a.Entry.RootId, Key(a.Entry.RelativePath))] = file;
            }

            foreach (var g in plan.Missing) g.Status = FileStatus.Missing; // la asociación y el historial se conservan

            int auto = 0, review = 0, unmatched = 0, duplicates = 0;
            // El plan ya viene ordenado: primero lo que no parece copia y, entre ello, lo más grande (será el principal).
            foreach (var decision in plan.Matches)
            {
                ct.ThrowIfCancellationRequested();
                var file = decision.Known ?? fresh.GetValueOrDefault((decision.RootId, Key(decision.RelativePath)));
                if (file is null) continue;
                switch (decision.Kind)
                {
                    case MatchKind.Auto:
                        var primary = await LibraryService.LinkAsync(db, file, decision.Result!.EpisodeId!.Value, makePrimary: false, MatchMethod.Auto,
                            decision.Result.Confidence, ct);
                        auto++;
                        if (!primary) duplicates++;
                        break;
                    case MatchKind.NeedsReview:
                        file.ReviewState = ReviewState.NeedsReview;
                        file.SuggestedEpisodeId = decision.Result?.EpisodeId;
                        review++;
                        break;
                    default:
                        file.ReviewState = ReviewState.Unmatched;
                        file.SuggestedEpisodeId = null;
                        unmatched++;
                        break;
                }
            }

            ct.ThrowIfCancellationRequested();
            foreach (var folder in folders.Where(f => accessible.Contains(f.Id))) folder.LastScanAt = now;
            run.FinishedAt = clock.UtcNow;
            run.Outcome = ScanOutcome.Completed;
            run.FilesExamined = plan.Examined;
            run.FilesAdded = plan.Added.Count;
            run.FilesMoved = plan.Moved.Count;
            run.FilesMissing = plan.Missing.Count;
            run.FilesNeedingReview = review + unmatched;
            await db.SaveChangesAsync(CancellationToken.None);
            await tx.CommitAsync(CancellationToken.None);

            progress?.Report(new LibraryProgress(ScanStage.Completed, plan.Examined, plan.Found, null, "Escaneo completado"));
            return new ScanSummary(ScanOutcome.Completed, plan.Examined, plan.Found, plan.Added.Count, auto, review, unmatched, plan.Moved.Count,
                plan.Updated.Count + plan.Restored.Count(r => r.ContentChanged), plan.Missing.Count, plan.Restored.Count, plan.Ignored, duplicates,
                folderResults, watch.Elapsed);
        }
        catch (OperationCanceledException)
        {
            await MarkRunAsync(run.Id, ScanOutcome.Canceled, examined);
            return new ScanSummary(ScanOutcome.Canceled, examined, found, 0, 0, 0, 0, 0, 0, 0, 0, ignored, 0, folderResults, watch.Elapsed);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error durante el escaneo");
            await MarkRunAsync(run.Id, ScanOutcome.Failed, examined);
            throw;
        }
    }

    /// <summary>El último escaneo registrado (para «Último escaneo»).</summary>
    public async Task<ScanRunInfo?> GetLastRunAsync(CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        return await db.ScanRuns.AsNoTracking().OrderByDescending(r => r.StartedAt).ThenByDescending(r => r.Id)
            .Select(r => new ScanRunInfo(r.Id, r.StartedAt, r.FinishedAt, r.Outcome, r.FilesExamined, r.FilesAdded, r.FilesMoved, r.FilesMissing, r.FilesNeedingReview))
            .FirstOrDefaultAsync(ct);
    }

    private static void ApplyContent(MediaFile file, FoundEntry entry, string? fingerprint)
    {
        file.SizeBytes = entry.Size;
        file.ModifiedAt = entry.ModifiedUtc;
        file.PartialHash = fingerprint;
    }

    private static string Key(string relativePath) => relativePath.Replace('/', '\\').Trim('\\').ToUpperInvariant();

    /// <summary>Registra el resultado en un contexto nuevo: el del escaneo se descarta sin aplicar nada.</summary>
    private async Task MarkRunAsync(int runId, ScanOutcome outcome, int examined)
    {
        try
        {
            await using var db = await contextFactory.CreateDbContextAsync();
            var run = await db.ScanRuns.FindAsync(runId);
            if (run is null) return;
            run.Outcome = outcome;
            run.FinishedAt = clock.UtcNow;
            run.FilesExamined = examined;
            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "No se pudo registrar el resultado del escaneo");
        }
    }

    /// <summary>Reenvía el progreso de Koma.Library y anota lo examinado (en el mismo hilo, sin contexto de sincronización).</summary>
    private sealed class Progress(IProgress<LibraryProgress>? inner, Action<LibraryProgress> note) : IProgress<LibraryProgress>
    {
        public void Report(LibraryProgress value)
        {
            note(value);
            inner?.Report(value);
        }
    }
}
