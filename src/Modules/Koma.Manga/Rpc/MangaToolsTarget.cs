using Koma.Contracts;
using Koma.Contracts.Manga;
using Koma.Data;
using Koma.Hosting.Modules;
using Koma.Manga.Library;
using Koma.Manga.Services;

namespace Koma.Manga.Rpc;

/// <summary>
/// Lo que el módulo tiene que detener antes de sustituir manga.db (restaurar una copia): el host
/// pone aquí cómo parar el motor, el vigilante y las tareas de fondo. Después el módulo queda «a reiniciar».
/// </summary>
public sealed class MangaRuntime
{
    public Func<Task>? StopForDatabaseSwap { get; set; }

    /// <summary>La base se sustituyó: el shell tiene que reiniciar el módulo (Supervisor.RestartAsync).</summary>
    public bool RestartRequired { get; private set; }

    internal async Task SwapAsync(Func<Task> swap)
    {
        if (StopForDatabaseSwap is { } stop) await stop();
        RestartRequired = true;
        await swap();
    }
}

/// <summary>Atiende <see cref="IMangaToolsService"/>: Salud, fusionar fuentes, páginas, metadatos, copias y mantenimiento.</summary>
internal sealed class MangaToolsTarget(
    LibraryHealthService health,
    UnificationService merge,
    ChapterPagesService pages,
    ChapterEditService edit,
    ChapterImportService import,
    SeriesOriginService origins,
    MetadataService metadata,
    MangaBackupService backups,
    MaintenanceService maintenance,
    LibraryPaths library,
    CoverPaths covers,
    MangaRuntime runtime,
    ModuleWorkTracker work,
    IModuleNotifier notifier,
    LibrarySidecarService? sidecar = null) : IMangaToolsService
{
    // ===================== De dónde vienen los archivos =====================

    public async Task<MangaSeriesOrigin?> GetSeriesOriginAsync(int seriesId, CancellationToken cancellationToken = default) =>
        await origins.FindAsync(seriesId, cancellationToken) is { } o ? new MangaSeriesOrigin(o.SourceId, o.SourceName, o.Url, o.Title, o.Chapters) : null;

    // ===================== Salud =====================

    public async Task<MangaHealthReport> AnalyzeHealthAsync(CancellationToken cancellationToken = default)
    {
        using var _ = work.BeginWork("analizando la salud de la biblioteca");
        var r = await health.AnalyzeAsync(cancellationToken);
        MangaHealthSeries S(HealthSeries s) => new(s.Id, s.Title, s.SourceId, s.Root.Root(), s.Chapters, s.OnDisk, s.Bytes, covers.Of(s.CoverUrl, s.FolderName, s.Root), s.IsAdult);
        IReadOnlyList<MangaHealthNote> Notes(IReadOnlyList<HealthSeriesNote> list) => list.Select(n => new MangaHealthNote(S(n.Series), n.Detail, n.At, n.Count)).ToList();
        var folders = new List<MangaFolderStatus>();
        foreach (var root in new[] { Domain.LibraryRoot.Downloads, Domain.LibraryRoot.Ready })
        {
            var physical = library.PhysicalRoots(root);
            for (var i = 0; i < physical.Count; i++) folders.Add(new MangaFolderStatus(physical[i], root.Root(), i == 0, LibraryPaths.IsOnline(physical[i]), 0, 0));
        }
        return new MangaHealthReport(
            r.Incomplete.Select(i => new MangaHealthIncomplete(S(i.Series), i.Incomplete)).ToList(),
            r.Duplicates.Select(d => new MangaHealthDuplicate(S(d.Keep), S(d.Other), d.Reason, d.MatchedTitle, d.SharedOnDisk)).ToList(),
            r.Repeated.Select(x => new MangaHealthRepeated(x.SeriesId, x.SeriesTitle, x.Number, x.Copies.Select(c => new MangaHealthCopy(c.LocalChapterId,
                c.RelativePath, c.Root.Root(), c.State.To<MangaLocalState>(), c.Bytes, c.ModifiedAt, c.Group, c.Pages, c.Keep)).ToList())).ToList(),
            Notes(r.NoCover), Notes(r.ReadyCandidates), Notes(r.Stale), Notes(r.Odd), folders, r.Elapsed);
    }

    public async Task<MangaDiskJobResult> RetryIncompleteAsync(IReadOnlyList<int> seriesIds, CancellationToken cancellationToken = default)
    {
        var (added, series) = await health.RetryIncompleteAsync([.. seriesIds], cancellationToken);
        return new MangaDiskJobResult(null, added, series);
    }

    public async Task<MangaRecycleResult> RecycleCopiesAsync(IReadOnlyList<int> localChapterIds, CancellationToken cancellationToken = default) =>
        (await health.RecycleCopiesAsync([.. localChapterIds], cancellationToken)).ToDto();

    // ===================== Fusionar fuentes de una serie =====================

    public async Task<MangaMergeDetail?> GetMergeAsync(int seriesId, CancellationToken cancellationToken = default)
    {
        var d = await merge.DetailAsync(seriesId, cancellationToken);
        if (d is null) return null;
        return new MangaMergeDetail(d.BaseId, d.Title, d.FolderName, d.AutoReady,
            d.Members.Select(m => new MangaMergeMember(m.SeriesId, m.Title, m.SourceId, m.Order, m.IsBase, m.Chapters,
                covers.Of(m.CoverUrl, m.FolderName, Domain.LibraryRoot.Downloads), m.Provides)).ToList(),
            d.Chapters.Select(c => new MangaMergeChapter(c.Number, c.Title, c.State.To<MangaMergeChapterState>(), c.ProviderId, c.ProviderSource, c.Copies,
                c.Sources, c.LocalChapterId)).ToList());
    }

    public async Task<IReadOnlyList<MangaMergeCandidate>> GetMergeCandidatesAsync(int baseId, string? search = null, CancellationToken cancellationToken = default) =>
        (await merge.CandidatesAsync(baseId, search, 60, cancellationToken)).Select(c => new MangaMergeCandidate(c.SeriesId, c.Title, c.SourceId, c.Chapters,
            c.Score, c.MatchedTitle, c.Root.Root(), covers.Of(c.CoverUrl, c.FolderName, c.Root), c.IsAdult, c.HasFeeders)).ToList();

    public async Task AddToMergeAsync(int baseId, int memberId, CancellationToken cancellationToken = default)
    {
        await merge.AddAsync(baseId, memberId, cancellationToken);
        sidecar?.Touch(baseId);
    }

    public Task RemoveFromMergeAsync(int memberId, CancellationToken cancellationToken = default) => merge.RemoveAsync(memberId, cancellationToken);

    public Task MoveInMergeAsync(int memberId, int delta, CancellationToken cancellationToken = default) => merge.MoveAsync(memberId, delta, cancellationToken);

    public Task SetMergeAutoReadyAsync(int baseId, bool value, CancellationToken cancellationToken = default) => merge.SetAutoReadyAsync(baseId, value, cancellationToken);

    public async Task<MangaDiskJobResult> DownloadMergeMissingAsync(int seriesId, CancellationToken cancellationToken = default)
    {
        var r = await merge.DownloadMissingAsync(seriesId, cancellationToken);
        return new MangaDiskJobResult(null, r.Added, r.Series);
    }

    // ===================== Revisar y editar páginas =====================

    public async Task<MangaChapterPages> GetChapterPagesAsync(int localChapterId, CancellationToken cancellationToken = default)
    {
        var p = await pages.PagesAsync(localChapterId, cancellationToken);
        return new MangaChapterPages(p.LocalChapterId, p.Path, p.Root.Root(), p.Number, p.Status,
            p.Pages.Select(x => new MangaPageDto(x.Index, x.File, x.Bytes, x.Excluded, x.Deleted, x.Missing, x.Reason)).ToList(), p.Title, p.PagesEdited);
    }

    public async Task<MangaVerifyResult> VerifyChapterAsync(int localChapterId, CancellationToken cancellationToken = default)
    {
        var (ok, lines) = await pages.VerifyAsync(localChapterId, cancellationToken);
        return new MangaVerifyResult(ok, lines);
    }

    public async Task<MangaPagesUpdate> UpdatePagesAsync(int localChapterId, IReadOnlyList<int> list, MangaPageAction action, CancellationToken cancellationToken = default)
    {
        var u = await pages.UpdateAsync(localChapterId, [.. list], action.To<PageAction>(), cancellationToken);
        return new MangaPagesUpdate(u.Changed, u.DeletedFiles, u.ExcludedPages, u.Status);
    }

    public async Task<MangaPagesBulkResult> BulkPagesAsync(int seriesId, bool first, int count, MangaPageAction action, CancellationToken cancellationToken = default)
    {
        using var _ = work.BeginWork("revisando páginas");
        var r = await pages.BulkAsync(seriesId, first, count, action.To<PageAction>(), cancellationToken);
        return new MangaPagesBulkResult(r.Chapters, r.Pages, r.DeletedFiles);
    }

    public async Task<MangaDuplicatesResult> FindDuplicatePagesAsync(int seriesId, CancellationToken cancellationToken = default)
    {
        using var _ = work.BeginWork("buscando páginas repetidas");
        var r = await pages.DuplicatesAsync(seriesId, cancellationToken);
        static MangaDuplicatePage P(DuplicatePage p) => new(p.LocalChapterId, p.Number, p.Index, p.File);
        return new MangaDuplicatesResult(r.Groups.Select(g => new MangaDuplicateGroup(g.Id, g.Chapters, g.Bytes, P(g.Sample), g.Pages.Select(P).ToList())).ToList(),
            r.Chapters, r.MinChapters);
    }

    public async Task<MangaPagesBulkResult> ApplyDuplicatePagesAsync(IReadOnlyList<MangaDuplicatePage> list, MangaPageAction action, CancellationToken cancellationToken = default)
    {
        var r = await pages.ApplyAsync(list.Select(p => new DuplicatePage(p.LocalChapterId, p.Number, p.Index, p.File)).ToList(), action.To<PageAction>(), cancellationToken);
        return new MangaPagesBulkResult(r.Chapters, r.Pages, r.DeletedFiles);
    }

    public async Task<MangaChapterEditResult> SetChapterInfoAsync(int localChapterId, string number, string? title, CancellationToken cancellationToken = default) =>
        (await edit.SetInfoAsync(localChapterId, number, title, cancellationToken)).ToDto();

    public async Task<MangaChapterEditResult> MarkChapterCompleteAsync(int localChapterId, CancellationToken cancellationToken = default) =>
        (await edit.MarkCompleteAsync(localChapterId, cancellationToken)).ToDto();

    public async Task<MangaChapterEditResult> ReorderPagesAsync(int localChapterId, IReadOnlyList<int> order, CancellationToken cancellationToken = default) =>
        (await edit.ReorderAsync(localChapterId, order, cancellationToken)).ToDto();

    public async Task<MangaChapterEditResult> PutPagesAsync(int localChapterId, IReadOnlyList<MangaPageFile> pages, CancellationToken cancellationToken = default)
    {
        var images = new List<(int, PageImage)>();
        foreach (var p in pages) images.Add((p.Index, edit.Prepare(await ReadImageAsync(p.File, cancellationToken), p.File)));
        return (await edit.SetPagesAsync(localChapterId, images, cancellationToken)).ToDto();
    }

    public async Task<MangaChapterEditResult> InsertPagesAsync(int localChapterId, int before, IReadOnlyList<string> files, CancellationToken cancellationToken = default)
    {
        var images = new List<PageImage>();
        foreach (var f in files) images.Add(edit.Prepare(await ReadImageAsync(f, cancellationToken), f));
        return (await edit.InsertAsync(localChapterId, before, images, cancellationToken)).ToDto();
    }

    /// <summary>Una imagen elegida en el equipo (el shell pasa la ruta; el módulo la lee y la comprueba).</summary>
    private static async Task<byte[]> ReadImageAsync(string file, CancellationToken ct)
    {
        var info = new FileInfo(file);
        if (!info.Exists) throw new ArgumentException($"«{Path.GetFileName(file)}» ya no está.");
        if (info.Length > ChapterEditService.MaxImageBytes) throw new ArgumentException($"«{info.Name}» es demasiado grande (más de 64 MB).");
        return await File.ReadAllBytesAsync(file, ct);
    }

    public async Task<MangaChapterImport> ImportChapterAsync(int seriesId, string number, string sourcePath, CancellationToken cancellationToken = default)
    {
        var r = await import.ImportAsync(seriesId, number, sourcePath, cancellationToken);
        return new MangaChapterImport(r.LocalChapterId, r.RelativePath, r.Pages);
    }

    public async Task<MangaRecycleResult> RecycleChaptersAsync(IReadOnlyList<int> localChapterIds, CancellationToken cancellationToken = default) =>
        (await edit.RecycleAsync([.. localChapterIds], cancellationToken)).ToDto();

    // ===================== Metadatos =====================

    private static MangaMetadataOutcome ToDto(MetadataOutcome o) => new(o.Found, o.Message, o.Media?.Id, o.Volumes, o.SynopsisLanguage);

    public async Task<MangaMetadataOutcome> LookupMetadataAsync(int seriesId, CancellationToken cancellationToken = default)
    {
        using var _ = work.BeginWork("metadatos");
        var outcome = ToDto(await metadata.LookupAsync(seriesId, Net.NetPriority.Interactive, cancellationToken));
        sidecar?.Touch(seriesId);
        return outcome;
    }

    public async Task<IReadOnlyList<MangaAniListCandidate>> GetAniListCandidatesAsync(int seriesId, string? text = null, CancellationToken cancellationToken = default) =>
        (await metadata.CandidatesAsync(seriesId, text, cancellationToken)).Select(c => new MangaAniListCandidate(c.Media.Id, c.Media.DisplayTitle, c.Media.Format,
            c.Media.Status, c.Media.Country, c.Media.YearStart, c.Media.Score, c.Media.CoverUrl, c.Similarity)).ToList();

    public async Task<MangaMetadataOutcome> ApplyAniListAsync(int seriesId, int aniListId, CancellationToken cancellationToken = default)
    {
        var outcome = ToDto(await metadata.ApplyAsync(seriesId, aniListId, cancellationToken));
        sidecar?.Touch(seriesId);
        return outcome;
    }

    public async Task ClearMetadataAsync(int seriesId, CancellationToken cancellationToken = default)
    {
        await metadata.ClearAsync(seriesId, cancellationToken);
        sidecar?.Touch(seriesId);
    }

    public async Task<MangaMetadataBatch> FillMetadataAsync(CancellationToken cancellationToken = default)
    {
        using var busy = work.BeginWork("completando metadatos");
        var progress = new Progress<(int Done, int Total, string Title)>(p =>
            _ = notifier.ProgressAsync(new ProgressNotification(MangaModule.Id, MangaOperations.Metadata, null, p.Done, p.Total, p.Title)));
        var r = await metadata.FillLibraryAsync(progress, cancellationToken);
        return new MangaMetadataBatch(r.Done, r.Found, r.NotFound, r.Problems, r.Stopped);
    }

    // ===================== Copias de seguridad y mantenimiento =====================

    private static MangaBackupDto ToDto(BackupInfo b) => new(b.Path, b.FileName, b.CreatedAt, b.SizeBytes, b.Kind.ToString(), b.SchemaVersion);

    public Task<IReadOnlyList<MangaBackupDto>> GetBackupsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<MangaBackupDto>>(backups.Manager.List().Select(ToDto).ToList());

    public async Task<MangaBackupDto> CreateBackupAsync(CancellationToken cancellationToken = default)
    {
        using var _ = work.BeginWork("copia de seguridad");
        return ToDto(await backups.Manager.CreateAsync(BackupKind.Manual, cancellationToken));
    }

    public async Task<MangaBackupDto?> RestoreBackupAsync(string path, CancellationToken cancellationToken = default)
    {
        if (await backups.Manager.ValidateAsync(path, cancellationToken) is { } problem) throw new InvalidOperationException(problem);
        BackupInfo? previous = null;
        await runtime.SwapAsync(async () => previous = await backups.Manager.RestoreAsync(path, cancellationToken));
        return previous is null ? null : ToDto(previous);
    }

    public Task DeleteBackupAsync(string path, CancellationToken cancellationToken = default) => backups.Manager.DeleteAsync(path, cancellationToken);

    public async Task<MangaBackupPolicy> GetBackupPolicyAsync(CancellationToken cancellationToken = default)
    {
        var p = await backups.PolicyAsync(cancellationToken);
        return new MangaBackupPolicy(p.Frequency.ToString(), p.Keep, p.KeepSafetyCopies, p.MirrorFolder, p.MirrorKeep);
    }

    public async Task<MangaSaveResult> SaveBackupPolicyAsync(MangaBackupPolicy policy, CancellationToken cancellationToken = default)
    {
        if (!Enum.TryParse<BackupFrequency>(policy.Frequency, ignoreCase: true, out var frequency)) return new MangaSaveResult(["Frecuencia desconocida."]);
        var problem = await backups.SavePolicyAsync(new BackupPolicy(frequency, policy.Keep, policy.KeepSafetyCopies, policy.MirrorFolder, policy.MirrorKeep), cancellationToken);
        return problem is null ? MangaSaveResult.Success : new MangaSaveResult([problem]);
    }

    public async Task<int> ReindexLibraryAsync(CancellationToken cancellationToken = default)
    {
        using var _ = work.BeginWork("releyendo la biblioteca");
        var (_, chapters) = await maintenance.ReindexAsync(cancellationToken);
        await notifier.ProgressAsync(new ProgressNotification(MangaModule.Id, MangaOperations.Scan, null, chapters, chapters, $"{chapters} capítulos releídos"));
        return chapters;
    }

    public async Task<MangaCacheInfo> GetCacheInfoAsync(CancellationToken cancellationToken = default)
    {
        var i = await maintenance.InfoAsync(cancellationToken);
        return new MangaCacheInfo(i.CoversBytes, i.CoverFiles, i.CatalogBytes, i.LibraryChapters);
    }

    public async Task ClearCacheAsync(CancellationToken cancellationToken = default)
    {
        await maintenance.ClearCoversAsync();
        await maintenance.ClearCatalogAsync();
    }
}
