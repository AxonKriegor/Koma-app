using Koma.Compressor.Editor;
using Koma.Compressor.Engine;
using Koma.Compressor.Review;
using Koma.Contracts.Compressor;
using Koma.Hosting.Modules;

namespace Koma.Compressor;

/// <summary>
/// Lo que atiende <see cref="ICompressorService"/> en el proceso del módulo: la cola (<see cref="CompressorEngine"/>),
/// Revisar (<see cref="ReviewService"/>) y el editor (<see cref="EditorService"/>). Cada operación de archivos cuenta como
/// trabajo (<see cref="ModuleWorkTracker"/>): el módulo no se cierra por inactividad a mitad de un «Listo».
/// </summary>
public sealed class CompressorService(CompressorEngine engine, ModuleWorkTracker? work = null) : ICompressorService
{
    private readonly ReviewService _review = new(engine.Settings.Recycle);

    public CompressorEngine Engine => engine;

    public Task<IReadOnlyList<PlannedJobDto>> PlanAsync(CompressRequest request, CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<PlannedJobDto>>(() => engine.Plan(request).Select(CompressorEngine.ToPlanned).ToList(), cancellationToken);

    public Task<EnqueueResult> EnqueueAsync(CompressRequest request, CancellationToken cancellationToken = default) =>
        Task.Run(() => engine.Enqueue(request), cancellationToken);

    public Task<EnqueueResult> EnqueueVolumeAsync(VolumeBuildRequest request, CancellationToken cancellationToken = default) =>
        Task.Run(() => engine.EnqueueVolume(request), cancellationToken);

    public Task<int> CancelAsync(string? jobId = null, CancellationToken cancellationToken = default) => Task.FromResult(engine.Cancel(jobId));

    public Task<CompressorQueueDto> GetQueueAsync(CancellationToken cancellationToken = default) => Task.FromResult(engine.Queue());

    public Task<int> ClearFinishedAsync(CancellationToken cancellationToken = default) => Task.FromResult(engine.ClearFinished());

    public Task<LiveSnapshot> GetLiveAsync(long afterSequence, CancellationToken cancellationToken = default)
    {
        var (stats, log, last) = engine.Live.Snapshot(afterSequence);
        return Task.FromResult(new LiveSnapshot(stats, log, last, engine.Jobs()));
    }

    public Task<CompressorFolders> GetFoldersAsync(CancellationToken cancellationToken = default) => Task.FromResult(engine.Settings.Folders);

    public Task<ReviewListing> ListAsync(ReviewArea area, CompressorFolders? folders = null, string? search = null, CancellationToken cancellationToken = default) =>
        Busy("revisar", () => _review.List(area, engine.Resolve(folders), search, cancellationToken), cancellationToken);

    public Task<string> RenameAsync(string path, string newName, CancellationToken cancellationToken = default) =>
        Busy("renombrar", () => _review.Rename(path, newName), cancellationToken);

    public Task<MarkReadyResult> MarkReadyAsync(MarkReadyRequest request, CancellationToken cancellationToken = default) =>
        Busy("mover a Listos", () => _review.MarkReady(request, engine.Resolve(request.Folders)), cancellationToken);

    public Task<CbzSummaryDto> GetSummaryAsync(string path, CancellationToken cancellationToken = default) =>
        Task.Run(() => ReviewService.Summary(path), cancellationToken);

    public async Task<PropagateResult> PropagateSeriesInfoAsync(PropagateRequest request, CancellationToken cancellationToken = default)
    {
        using var _ = work?.BeginWork("pasar los datos de la serie");
        return await EditorService.PropagateAsync(request, cancellationToken);
    }

    public Task<CbzDocumentDto> OpenAsync(string path, CancellationToken cancellationToken = default) =>
        Task.Run(() => EditorService.Open(path), cancellationToken);

    public Task<PageImageDto?> GetPageImageAsync(string path, string entryName, int maxWidth, int maxHeight, CancellationToken cancellationToken = default) =>
        Task.Run(() => EditorService.PageImage(path, entryName, maxWidth, maxHeight), cancellationToken);

    public async Task<SaveCbzResult> SaveAsync(SaveCbzRequest request, CancellationToken cancellationToken = default)
    {
        using var _ = work?.BeginWork("guardar un CBZ");
        return await EditorService.SaveAsync(request, cancellationToken);
    }

    public Task<ComicInfoDto> GuessInfoAsync(string fileName, CancellationToken cancellationToken = default) =>
        Task.FromResult(EditorService.Guess(fileName));

    private Task<T> Busy<T>(string what, Func<T> action, CancellationToken ct) => Task.Run(() =>
    {
        using var _ = work?.BeginWork(what);
        return action();
    }, ct);
}
