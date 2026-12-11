using Koma.Contracts.Manga;
using Koma.Core.Naming;
using Koma.Core.Text;
using Koma.Hosting.Modules;
using Koma.Manga.Catalog;
using Koma.Manga.Domain;
using Koma.Manga.Engine;
using Koma.Manga.Library;
using Koma.Manga.Persistence;
using Koma.Manga.Reading;
using Koma.Manga.Services;
using Koma.Manga.Sources;
using Koma.Metadata;
using Koma.Net;
using Microsoft.EntityFrameworkCore;

namespace Koma.Manga.Rpc;

/// <summary>
/// Atiende <see cref="IMangaService"/> por el pipe del módulo: traduce cada llamada a los servicios
/// del módulo y sus resultados a los DTO del contrato.
/// </summary>
internal sealed class MangaServiceTarget(
    IDbContextFactory<MangaDbContext> contextFactory,
    LibraryPaths library,
    LibraryPathsService pathsService,
    LibraryQueries queries,
    LibraryIndexer indexer,
    DownloadEngine engine,
    SourceRegistry sources,
    SeriesService seriesService,
    PersonalDataService personal,
    SeriesRulesService rules,
    TagService tags,
    BookcaseService bookcases,
    LibrarySearchService search,
    LibraryStatsService stats,
    OverviewService overview,
    AlertService alerts,
    NewsService news,
    ChapterCatalogService catalog,
    VolumeService volumes,
    ReaderService reader,
    BookmarkService bookmarks,
    CoverPaths covers,
    ModuleWorkTracker work,
    Koma.Metadata.Translation.Translator? translator = null,
    LibraryOptionsService? libraryOptions = null,
    LibrarySidecarService? sidecar = null) : IMangaService
{
    // ===================== Rutas =====================

    public Task<MangaPathsDto> GetPathsAsync(CancellationToken cancellationToken = default) => Task.FromResult(library.Current.ToDto());

    public async Task<MangaSaveResult> SetPathsAsync(MangaPathsDto paths, CancellationToken cancellationToken = default) =>
        Mapping.Saved(await pathsService.SetAsync(paths.ToModel(), cancellationToken));

    public async Task<IReadOnlyList<MangaFolderStatus>> GetFoldersAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var folders = await db.LibraryFolders.AsNoTracking().Select(f => new { f.Root, f.Name, f.Location }).ToListAsync(cancellationToken);
        var chapters = (await db.LocalChapters.AsNoTracking().Select(c => new { c.Root, c.RelativePath }).ToListAsync(cancellationToken))
            .GroupBy(c => (c.Root, Folder: c.RelativePath.Split('/', 2)[0].ToUpperInvariant())).ToDictionary(g => g.Key, g => g.Count());
        var result = new List<MangaFolderStatus>();
        foreach (var root in new[] { LibraryRoot.Downloads, LibraryRoot.Ready })
        {
            var physical = library.PhysicalRoots(root);
            for (var i = 0; i < physical.Count; i++)
            {
                var location = i == 0 ? null : physical[i];
                var mine = folders.Where(f => f.Root == root && string.Equals(f.Location, location, StringComparison.OrdinalIgnoreCase)).ToList();
                var count = mine.Sum(f => chapters.GetValueOrDefault((root, f.Name.ToUpperInvariant())));
                result.Add(new MangaFolderStatus(physical[i], root.Root(), i == 0, LibraryPaths.IsOnline(physical[i]), mine.Count, count));
            }
        }
        return result;
    }

    // ===================== Mis series y Listas =====================

    public async Task<MangaPage<MangaSeriesCard>> GetSeriesPageAsync(MangaSeriesQuery query, CancellationToken cancellationToken = default)
    {
        var cards = await queries.SeriesCardsAsync(query.Root.Root(), cancellationToken);
        IEnumerable<SeriesCard> list = cards;
        if (!query.ShowAdult) list = list.Where(c => !c.IsAdult);
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var key = TitleNormalizer.Normalize(query.Search);
            list = list.Where(c => TitleNormalizer.Normalize(c.Title).Contains(key, StringComparison.Ordinal)
                || c.Facets.AltTitles is { } alt && TitleNormalizer.Normalize(alt).Contains(key, StringComparison.Ordinal));
        }
        if (query.TagId is { } tag) list = list.Where(c => c.Facets.Tags.Contains(tag));
        if (query.GenreId is { } genre) list = list.Where(c => c.Facets.Genres.Contains(genre));
        if (query.ReadStatus is { } status) list = list.Where(c => c.Facets.ReadStatus == status.To<ReadStatus>());
        if (query.Kind is { } kind) list = list.Where(c => c.Type == kind.To<MangaType>());
        if (query.OnlyPending) list = list.Where(c => c.Pending > 0 || c.NewInDownloads > 0);
        list = query.Sort switch
        {
            MangaSeriesSort.Added => list.OrderBy(c => c.AddedAt),
            MangaSeriesSort.LastDownload => list.OrderBy(c => c.LastDownloadAt ?? DateTime.MinValue),
            MangaSeriesSort.LastRead => list.OrderBy(c => c.LastReadAt ?? DateTime.MinValue),
            MangaSeriesSort.Pending => list.OrderBy(c => c.Pending),
            MangaSeriesSort.Size => list.OrderBy(c => c.Bytes),
            MangaSeriesSort.Rating => list.OrderBy(c => c.Facets.Rating ?? -1),
            MangaSeriesSort.Score => list.OrderBy(c => c.Facets.MetaScore ?? -1),
            _ => list.OrderBy(c => c.Title, StringComparer.CurrentCultureIgnoreCase),
        };
        var all = list.ToList();
        if (query.Descending) all.Reverse();
        var page = Mapping.Page(all, query.Offset, query.Count);
        // Lomos del estante: los tomos de la serie con algo en disco (si los tiene).
        var shelf = await volumes.DiskVolumesAsync(page.Items.Select(c => c.Id).ToList(), cancellationToken);
        return new MangaPage<MangaSeriesCard>(page.Items.Select(c => ToCard(c) with { Volumes = shelf.TryGetValue(c.Id, out var v) ? v : null }).ToList(),
            page.Total, page.Offset);
    }

    private MangaSeriesCard ToCard(SeriesCard c) => new(
        c.Id, c.Title, c.SourceId, c.Type.To<MangaKind>(), c.Status.To<MangaPublication>(), covers.Of(c.CoverUrl, c.FolderName, c.Root), c.CoverUrl,
        c.Chapters, c.Downloaded, c.Incomplete, c.Facets.Unread, c.Bytes, c.AddedAt, c.LastDownloadAt, c.QueueId, c.QueueState.ToNullable<MangaQueueState>(),
        c.QueueDone, c.QueueTotal, c.Root.Root(), c.NewInDownloads, c.Moving, c.IsAdult, c.LastRead, c.LastReadAt, c.Feeders, c.Facets.Rating,
        c.Facets.ReadStatus.To<MangaReadStatus>(), c.Facets.MetaScore, [.. c.Facets.Tags]);

    public async Task<MangaOverview> GetOverviewAsync(CancellationToken cancellationToken = default)
    {
        var o = await overview.GetAsync(cancellationToken);
        return new MangaOverview(o.MySeries, o.ReadySeries, o.LocalChapters, o.Bytes, o.ActiveQueues, o.HistoryRecords,
            await alerts.UnreadAsync(cancellationToken), await news.CountAsync(cancellationToken));
    }

    public Task<IReadOnlyDictionary<int, string>> GetGenresAsync(CancellationToken cancellationToken = default) => queries.GenreNamesAsync(cancellationToken);

    public async Task<MangaSeriesDetail?> GetSeriesDetailAsync(int seriesId, CancellationToken cancellationToken = default)
    {
        var d = await queries.SeriesDetailAsync(seriesId, cancellationToken);
        if (d is null) return null;
        var s = d.Series;
        var r = SeriesRules.Parse(s.Rules);
        var cont = ReadingProgress.Continue(d.Chapters);
        return new MangaSeriesDetail(
            s.Id, s.Title, s.AltTitles, s.SourceId, LocalSeries.IsLocal(s.SourceId) ? LocalSeries.SourceName : SourceCatalog.NameOf(s.SourceId), s.Url,
            s.Type.To<MangaKind>(), s.Demography,
            s.PublicationStatus.To<MangaPublication>(), s.Authors, s.Artists, s.Synopsis, covers.Of(s.CustomCover ?? s.CoverUrl, s.FolderName, s.Root, s.CoverFile),
            s.CoverUrl, s.IsAdult, s.FolderName, s.Root.Root(), s.PreferredGroup, s.ReaderMode, s.ReaderDirection, s.AddedAt, s.CheckedAt, d.Genres,
            await tags.OfSeriesAsync(seriesId, cancellationToken), s.Rating, s.UserNote, s.ReadStatus.To<MangaReadStatus>(), s.AniListId, s.MetaScore,
            s.MetaYearStart, s.MetaYearEnd, s.MetaSynopsis, d.Chapters.Count, d.Chapters.Count(c => c.Status == ChapterStatus.Downloaded),
            d.InDownloads, d.InReady, d.QueueId, d.QueueState.ToNullable<MangaQueueState>(), d.MoveQueueId, d.Feeders, d.UnifiedIntoTitle,
            new MangaRulesDto(s.PreferredGroup, r.FromChapter, r.AutoDownload, r.MoveToReadyWhenDone, r.MaxPages, r.SkipEmpty,
                r.OptimizeAfterDownload, r.OptimizeQuality),
            cont is null ? null : new MangaContinueDto(cont.Kind.To<MangaContinueKind>(), cont.Chapter.LocalChapterId, cont.Chapter.Number,
                cont.Kind == ContinueKind.Resume ? cont.Chapter.ReadPage : null));
    }

    public async Task<MangaPage<MangaChapterDto>> GetChaptersAsync(int seriesId, int offset = 0, int count = 200, CancellationToken cancellationToken = default)
    {
        var d = await queries.SeriesDetailAsync(seriesId, cancellationToken);
        if (d is null) return new MangaPage<MangaChapterDto>([], 0, 0);
        var page = Mapping.Page(d.Chapters, offset, count);
        return new MangaPage<MangaChapterDto>(page.Items.Select(c => new MangaChapterDto(
            c.ChapterId, c.Number, c.SortKey, c.Title, c.Versions.Select(v => new MangaVersionDto(v.Id, v.SourceChapterId, v.Url, v.Group, v.PublishedAt)).ToList(),
            c.Status.To<MangaChapterStatus>(), c.DownloadedVersionId, c.LocalChapterId, c.LocalRoot?.Root(), c.Pages, c.Bytes, c.Error,
            c.ReadPage, c.ReadPages, c.ReadFinished, c.ViewedAt, c.MissingPages)).ToList(), page.Total, page.Offset);
    }

    public async Task<IReadOnlyList<MangaLocalChapterDto>> GetLocalChaptersAsync(int seriesId, CancellationToken cancellationToken = default)
    {
        var rows = await queries.ReviewChaptersAsync(seriesId, cancellationToken);
        var online = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool Online(ReviewChapterRow r)
        {
            var root = library.SeriesRoot(r.Root, r.RelativePath.Split('/')[0]);
            if (!online.TryGetValue(root, out var ok)) online[root] = ok = LibraryPaths.IsOnline(root);
            return ok;
        }
        return rows.Select(r => new MangaLocalChapterDto(r.Id, r.Number, r.RelativePath, r.Root.Root(), r.PageCount, r.ValidPages, r.Excluded, r.Bytes,
            r.State.To<MangaLocalState>(), Online(r))).ToList();
    }

    public Task RemoveSeriesAsync(int seriesId, CancellationToken cancellationToken = default) => queries.RemoveSeriesAsync(seriesId, engine, cancellationToken);

    public async Task<MangaAddResult> RefreshSeriesAsync(int seriesId, CancellationToken cancellationToken = default)
    {
        Series s;
        await using (var db = await contextFactory.CreateDbContextAsync(cancellationToken))
            s = await db.Series.AsNoTracking().FirstOrDefaultAsync(x => x.Id == seriesId, cancellationToken)
                ?? throw new ArgumentException("La serie ya no está en la biblioteca.");
        if (LocalSeries.IsLocal(s.SourceId))
            throw new InvalidOperationException($"«{s.Title}» es de tu biblioteca: no tiene una fuente de donde actualizarse. Asóciala a una con «Asociar…».");
        var source = sources.Find(s.SourceId) ?? throw new InvalidOperationException($"La fuente de «{s.Title}» no está activa.");
        using var _ = work.BeginWork($"actualizando la ficha de {s.Title}");
        try
        {
            var manga = await source.GetSeriesAsync(s.Url, NetPriority.Interactive, fresh: true, cancellationToken);
            var r = await seriesService.SaveFromSourceAsync(s.SourceId, manga, cancellationToken);
            return new MangaAddResult(r.SeriesId, r.IsNew, r.NewChapters, r.NewVersions);
        }
        catch (SourceException e)
        {
            throw new InvalidOperationException(e.Message, e);
        }
    }

    // ===================== Datos propios, reglas y organización =====================

    public async Task SetPersonalAsync(int seriesId, MangaPersonalDto data, CancellationToken cancellationToken = default)
    {
        await personal.SetRatingAsync(seriesId, data.Rating, cancellationToken);
        await personal.SetNoteAsync(seriesId, data.Note, cancellationToken);
        await personal.SetReadStatusAsync(seriesId, data.ReadStatus.To<ReadStatus>(), cancellationToken);
        sidecar?.Touch(seriesId);
    }

    public Task SetRulesAsync(int seriesId, MangaRulesDto r, CancellationToken cancellationToken = default)
    {
        if (r.OptimizeQuality is { } quality && !SeriesRules.IsValidQuality(quality))
            throw new ArgumentException("La calidad WebP de la serie tiene que estar entre 50 y 100.");
        return rules.SaveAsync(seriesId, new SeriesRules
        {
            FromChapter = string.IsNullOrWhiteSpace(r.FromChapter) ? null : r.FromChapter.Trim(),
            AutoDownload = r.AutoDownload,
            MoveToReadyWhenDone = r.MoveToReadyWhenDone,
            MaxPages = r.MaxPages,
            SkipEmpty = r.SkipEmpty,
            OptimizeAfterDownload = r.OptimizeAfterDownload,
            OptimizeQuality = r.OptimizeQuality,
        }, string.IsNullOrWhiteSpace(r.PreferredGroup) ? null : r.PreferredGroup.Trim(), cancellationToken);
    }

    public async Task SetAdultAsync(int seriesId, bool adult, CancellationToken cancellationToken = default)
    {
        await seriesService.SetAdultAsync(seriesId, adult, cancellationToken);
        sidecar?.Touch(seriesId);
    }

    public async Task<string?> SetCustomCoverAsync(int seriesId, string? imageFile, CancellationToken cancellationToken = default)
    {
        sidecar?.Touch(seriesId);
        if (imageFile is null)
        {
            await bookcases.ClearCustomCoverAsync(seriesId, cancellationToken);
            return null;
        }
        var value = await bookcases.SetCustomCoverAsync(seriesId, imageFile, cancellationToken);
        return BookcaseService.CustomFile(value) ?? value;
    }

    public async Task<string> TranslateSynopsisAsync(int seriesId, CancellationToken cancellationToken = default)
    {
        if (translator is null) throw new InvalidOperationException("El traductor no está disponible.");
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var series = await db.Series.FirstOrDefaultAsync(s => s.Id == seriesId, cancellationToken)
                     ?? throw new InvalidOperationException("La serie ya no está en la biblioteca.");
        // La que muestra la ficha: la de la fuente o, si no hay, la de AniList.
        var fromSource = !string.IsNullOrWhiteSpace(series.Synopsis);
        var text = fromSource ? series.Synopsis : series.MetaSynopsis;
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException("Esta serie no tiene sinopsis.");
        string spanish;
        try { spanish = await translator.ToSpanishAsync(text, cancellationToken); }
        catch (Koma.Metadata.MetadataException e) { throw new InvalidOperationException(e.Message); }
        if (fromSource) series.Synopsis = spanish;
        else series.MetaSynopsis = spanish;
        await db.SaveChangesAsync(cancellationToken);
        return spanish;
    }

    public async Task<IReadOnlyList<MangaTagDto>> GetTagsAsync(CancellationToken cancellationToken = default) =>
        (await tags.ListAsync(cancellationToken)).Select(t => new MangaTagDto(t.Id, t.Name, t.Color, t.Order, t.Count)).ToList();

    public async Task<MangaTagDto> CreateTagAsync(string name, string? color, CancellationToken cancellationToken = default)
    {
        var t = await tags.CreateAsync(name, color, cancellationToken);
        return new MangaTagDto(t.Id, t.Name, t.Color, t.Order, t.Count);
    }

    public async Task UpdateTagAsync(int tagId, string name, string? color, CancellationToken cancellationToken = default)
    {
        await tags.RenameAsync(tagId, name, cancellationToken);
        await tags.SetColorAsync(tagId, color, cancellationToken);
    }

    public Task DeleteTagAsync(int tagId, CancellationToken cancellationToken = default) => tags.DeleteAsync(tagId, cancellationToken);

    public async Task SetSeriesTagAsync(int seriesId, int tagId, bool on, CancellationToken cancellationToken = default)
    {
        await tags.SetAsync(seriesId, tagId, on, cancellationToken);
        sidecar?.Touch(seriesId);
    }

    public async Task<IReadOnlyList<MangaBookcaseDto>> GetBookcasesAsync(CancellationToken cancellationToken = default) =>
        (await bookcases.ListAsync(cancellationToken)).Select(ToDto).ToList();

    private static MangaBookcaseDto ToDto(BookcaseInfo b) => new(b.Id, b.Name, b.Material, b.Led, b.LedColor, b.ChaptersPerVolume, b.Order, b.SeriesIds);

    public async Task<MangaBookcaseDto> SaveBookcaseAsync(MangaBookcaseDto b, CancellationToken cancellationToken = default)
    {
        var style = new BookcaseStyle(b.Material, b.Led, b.LedColor, b.ChaptersPerVolume);
        if (b.Id <= 0) return ToDto(await bookcases.CreateAsync(b.Name, style, b.SeriesIds, cancellationToken));
        await bookcases.UpdateAsync(b.Id, b.Name, style, cancellationToken);
        await bookcases.SetSeriesAsync(b.Id, b.SeriesIds, cancellationToken);
        return ToDto(await bookcases.GetAsync(b.Id, cancellationToken) ?? throw new ArgumentException("El estante ya no existe."));
    }

    public Task DeleteBookcaseAsync(int bookcaseId, CancellationToken cancellationToken = default) => bookcases.DeleteAsync(bookcaseId, cancellationToken);

    public async Task<MangaSearchResults> SearchAsync(string text, int take = 8, CancellationToken cancellationToken = default)
    {
        var r = await search.SearchAsync(text, take, cancellationToken);
        return new MangaSearchResults(r.Query,
            r.Series.Select(s => new MangaSearchSeriesHit(s.Id, s.Title, s.Matched, s.SourceId, s.Root.Root(), covers.Of(s.CoverUrl, s.FolderName, s.Root), s.IsAdult, s.Score)).ToList(),
            r.Chapters.Select(c => new MangaSearchChapterHit(c.SeriesId, c.SeriesTitle, c.Number, c.ChapterTitle, c.LocalChapterId, c.Root.Root(), c.IsRead)).ToList());
    }

    public async Task<MangaLibraryStats> GetStatsAsync(CancellationToken cancellationToken = default)
    {
        var s = await stats.ComputeAsync(SourceCatalog.NameOf, cancellationToken);
        static IReadOnlyList<MangaStatBar> Bars(IReadOnlyList<StatBar> bars) => bars.Select(b => new MangaStatBar(b.Key, b.Label, b.Value, b.Series, b.Chapters)).ToList();
        return new MangaLibraryStats(s.Series, s.ChaptersOnDisk, s.Bytes, s.Rated, s.AverageRating, s.WithAniList, Bars(s.BySource), Bars(s.ByType),
            Bars(s.Largest), Bars(s.ByMonth), Bars(s.ByReadStatus), Bars(s.ByTag));
    }

    // ===================== Catálogo de capítulos =====================

    public async Task<MangaCatalogDto?> GetCatalogAsync(int seriesId, int offset = 0, int count = 500, CancellationToken cancellationToken = default) =>
        CatalogDto(await catalog.GetAsync(seriesId, cancellationToken), offset, count);

    public async Task<MangaCatalogDto?> SyncCatalogAsync(int seriesId, CancellationToken cancellationToken = default)
    {
        using var _ = work.BeginWork("catálogo de capítulos");
        return CatalogDto(await catalog.SyncAsync(seriesId, NetPriority.Interactive, cancellationToken), 0, 500);
    }

    // ===================== Tomos propios =====================

    public async Task<MangaVolumePlanDto?> GetVolumePlanAsync(int seriesId, CancellationToken cancellationToken = default)
    {
        if (await volumes.GetAsync(seriesId, cancellationToken) is not { } v) return null;
        return new MangaVolumePlanDto(v.Plan.Volumes.Select(ToDto).ToList(), v.Plan.ChaptersPerVolume, v.Work.Select(ToDto).ToList(),
            v.Chapters.Select(c => c.Text).ToList());
    }

    public async Task<MangaVolumeCheck> SaveVolumePlanAsync(int seriesId, IReadOnlyList<MangaVolumeDto> volumeList, int? chaptersPerVolume, bool save = true,
        CancellationToken cancellationToken = default)
    {
        // Los números que no se entienden se avisan aquí; el resto de la validación es la de VolumePlan.
        var problems = new List<string>();
        var parsed = new List<UserVolume>();
        foreach (var v in volumeList)
        {
            ChapterNumber? Parse(string? text, string what)
            {
                if (string.IsNullOrWhiteSpace(text)) return null;
                if (ChapterNumber.TryParse(text, out var n)) return n;
                problems.Add($"En el tomo {v.Number}, «{text.Trim()}» no es un número de capítulo ({what}).");
                return null;
            }
            var list = v.Chapters?.Select(c => Parse(c, "lista")).Where(c => c is not null).Select(c => c!.Value).ToList();
            parsed.Add(new UserVolume(v.Number, v.Label, Parse(v.From, "desde"), Parse(v.To, "hasta"), list is { Count: > 0 } ? list : null));
        }
        if (problems.Count > 0) return new MangaVolumeCheck(false, problems, []);
        var check = await volumes.SaveAsync(seriesId, parsed, chaptersPerVolume, save, cancellationToken)
                    ?? throw new ArgumentException("La serie ya no está en la biblioteca.");
        return new MangaVolumeCheck(check.Saved, check.Problems, check.Uncovered.Select(c => c.Text).ToList());
    }

    public async Task<MangaVolumeBuildInfo?> GetVolumeFilesAsync(int seriesId, int? volume = null, CancellationToken cancellationToken = default)
    {
        if (await volumes.FilesAsync(seriesId, volume, cancellationToken) is not { } b) return null;
        return new MangaVolumeBuildInfo(b.SeriesId, b.SeriesTitle, b.DefaultFolder,
            b.Volumes.Select(v => new MangaVolumeFiles(v.Number, v.Title, v.Label, v.OnDisk.Select(f => new MangaVolumeChapterFile(f.Number.Text, f.Path)).ToList(),
                v.Missing.Select(m => m.Text).ToList())).ToList(), b.Writer, b.Genre, b.RightToLeft);
    }

    private static MangaVolumeDto ToDto(UserVolume v) =>
        new(v.Number, v.Label, v.IsList ? null : v.From?.Text, v.IsList ? null : v.To?.Text, v.IsList ? v.Chapters!.Select(c => c.Text).ToList() : null);

    internal static MangaCatalogDto? CatalogDto(SeriesCatalog? c, int offset, int count)
    {
        if (c is null) return null;
        var r = c.Result;
        var chapters = r.Chapters.Select(x => new CatalogChapterDto(x.Number.Text, x.State.To<CatalogChapterState>(), x.Volume, x.IsOnDisk, x.IsRead, x.InSource,
            x.Providers, x.PublishedAt)).ToList();
        var groups = r.Groups.Select(g => new CatalogGroupDto(g.Label, g.Volume, g.From.Text, g.To.Text,
            g.Count(Koma.Metadata.ChapterState.Read), g.Count(Koma.Metadata.ChapterState.OnDisk), g.Count(Koma.Metadata.ChapterState.Available),
            g.Count(Koma.Metadata.ChapterState.PublishedNotAvailable), g.Count(Koma.Metadata.ChapterState.Gap))).ToList();
        static IReadOnlyList<string> Texts(IReadOnlyList<ChapterNumber> list) => list.Select(n => n.Text).ToList();
        return new MangaCatalogDto(c.SeriesId, Mapping.Page(chapters, offset, count), groups, r.GroupedByVolume, Texts(r.Gaps), Texts(r.Missing),
            Texts(r.PublishedNotAvailable), r.LatestInSource?.Text, r.LatestPublished?.Text, r.SourceBehindBy, r.Count(Koma.Metadata.ChapterState.Read),
            r.Count(Koma.Metadata.ChapterState.OnDisk), r.Count(Koma.Metadata.ChapterState.Available),
            c.Providers.Select(p => new CatalogProviderDto(p.Provider, p.Status.To<CatalogProviderStatus>(), p.LatestNumber,
                p.LastSyncAt.Year < 2000 ? null : p.LastSyncAt, p.ExternalId, p.Detail)).ToList());
    }

    // ===================== Lectura =====================

    public async Task<MangaReadTarget> ResolveChapterAsync(int localChapterId, CancellationToken cancellationToken = default) =>
        ToTarget(await reader.OpenAsync(localChapterId, cancellationToken));

    private static MangaReadTarget ToTarget(ReaderChapter c) => new(
        c.LocalChapterId, c.SeriesId, c.Manga, c.Type.To<MangaKind>(), c.Number, c.Title, c.Scan, c.Path, c.PageCount,
        c.Prev is { } p ? new MangaReaderLink(p.LocalChapterId, p.Label) : null, c.Next is { } n ? new MangaReaderLink(n.LocalChapterId, n.Label) : null,
        c.Chapters.Select(l => new MangaReaderLink(l.LocalChapterId, l.Label)).ToList(), c.Saved?.Page, c.Saved?.Pages, c.Saved?.Finished ?? false,
        ReaderService.StartIndex(c.Saved, Math.Max(c.PageCount, c.Saved?.Pages ?? 0)) + 1, c.SeriesMode, c.SeriesDirection, c.NextPath);

    public async Task<MangaReadTarget?> ResolveSeriesChapterAsync(int seriesId, string number, CancellationToken cancellationToken = default)
    {
        var text = ChapterNumber.TryParse(number, out var n) ? n.Text : number.Trim();
        int? id;
        await using (var db = await contextFactory.CreateDbContextAsync(cancellationToken))
        {
            id = await db.LocalChapters.AsNoTracking().Where(c => c.SeriesId == seriesId && c.ChapterNumber == text)
                .OrderByDescending(c => c.State == LocalChapterState.Complete).ThenBy(c => c.Root).Select(c => (int?)c.Id).FirstOrDefaultAsync(cancellationToken);
        }
        return id is null ? null : ToTarget(await reader.OpenAsync(id.Value, cancellationToken));
    }

    public async Task<MangaReadTarget?> ResolvePathAsync(string path, CancellationToken cancellationToken = default)
    {
        string full;
        try { full = Path.GetFullPath(path).TrimEnd('\\', '/'); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        if (library.Locate(full) is not { } where) return null;
        var relative = Path.GetRelativePath(where.Physical, full).Replace('\\', '/').ToLowerInvariant();
        int? id;
        await using (var db = await contextFactory.CreateDbContextAsync(cancellationToken))
        {
            id = await db.LocalChapters.AsNoTracking().Where(c => c.Root == where.Root && c.RelativePath.ToLower() == relative)
                .Select(c => (int?)c.Id).FirstOrDefaultAsync(cancellationToken);
        }
        return id is null ? null : ToTarget(await reader.OpenAsync(id.Value, cancellationToken));
    }

    public async Task<MangaLibraryOptions> GetLibraryOptionsAsync(CancellationToken cancellationToken = default) =>
        new((libraryOptions is null ? new LibraryOptions() : await libraryOptions.GetAsync(cancellationToken)).AutoLocalSeries);

    public async Task<int> SetLibraryOptionsAsync(MangaLibraryOptions options, CancellationToken cancellationToken = default)
    {
        if (libraryOptions is null) throw new InvalidOperationException("Las opciones de la biblioteca no están disponibles.");
        await libraryOptions.SetAsync(new LibraryOptions(options.AutoLocalSeries), cancellationToken);
        if (!options.AutoLocalSeries) return 0; // las fichas que ya existen se quedan
        using var _ = work.BeginWork("creando las fichas de la biblioteca");
        return await indexer.CreateLocalSeriesAsync(cancellationToken);
    }

    public async Task<int?> GetSeriesIdForFolderAsync(string path, CancellationToken cancellationToken = default)
    {
        string full;
        try { full = Path.GetFullPath(path).TrimEnd('\\', '/'); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        if (library.Locate(full) is not { } where) return null;
        var relative = Path.GetRelativePath(where.Physical, full).Replace('\\', '/');
        if (relative is "." or "") return null;
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // La serie de esa carpeta o de una de las que la contienen (la más interna); si alimenta a otra, la base.
        var parts = relative.Split('/');
        for (var n = parts.Length; n >= 1; n--)
        {
            var folder = string.Join('/', parts, 0, n).ToLowerInvariant();
            var hit = await db.Series.AsNoTracking().Where(s => s.FolderName != null && s.FolderName.ToLower() == folder)
                .OrderBy(s => s.UnifiedIntoId != null).Select(s => new { s.Id, s.UnifiedIntoId }).FirstOrDefaultAsync(cancellationToken);
            if (hit is not null) return hit.UnifiedIntoId ?? hit.Id;
        }
        // Sin ficha por carpeta: la de los capítulos que tiene dentro.
        var prefix = relative + "/";
        return await db.LocalChapters.AsNoTracking().Where(c => c.Root == where.Root && c.SeriesId != null && c.RelativePath.StartsWith(prefix))
            .Select(c => c.SeriesId).FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<MangaReadTarget?> ResolveContinueAsync(int seriesId, CancellationToken cancellationToken = default)
    {
        var d = await queries.SeriesDetailAsync(seriesId, cancellationToken);
        if (d is null || ReadingProgress.Continue(d.Chapters) is not { Chapter.LocalChapterId: { } id }) return null;
        return ToTarget(await reader.OpenAsync(id, cancellationToken));
    }

    public Task SaveReadingPositionAsync(int localChapterId, int page, int pages, bool finished, CancellationToken cancellationToken = default) =>
        reader.SavePositionAsync(localChapterId, page, pages, finished, cancellationToken);

    public async Task<int> MarkReadAsync(IReadOnlyList<int> localChapterIds, bool read, CancellationToken cancellationToken = default)
    {
        var changed = await reader.MarkAsync([.. localChapterIds], read, cancellationToken);
        if (sidecar is not null) await sidecar.TouchChaptersAsync(localChapterIds, cancellationToken);
        return changed;
    }

    public async Task SaveSeriesReaderPrefsAsync(int seriesId, string? mode, string? direction, CancellationToken cancellationToken = default)
    {
        await reader.SaveSeriesPrefsAsync(seriesId, mode, direction, cancellationToken);
        sidecar?.Touch(seriesId);
    }

    public async Task<MangaReadingOverview> GetReadingOverviewAsync(int take = 60, int weeks = 12, CancellationToken cancellationToken = default)
    {
        var o = await reader.ReadingOverviewAsync(take, weeks, cancellationToken);
        return new MangaReadingOverview(
            o.Recent.Select(e => new MangaReadingEntry(e.LocalChapterId, e.SeriesId, e.Series, e.Label, e.Page, e.Pages, e.Finished, e.ViewedAt)).ToList(),
            o.Summary.Weeks.Select(w => new MangaWeekCount(w.Start, w.Chapters)).ToList(), o.Summary.SeriesInProgress, o.Summary.CurrentStreak,
            o.Summary.BestStreak, o.Summary.ReadToday);
    }

    public async Task<IReadOnlyList<MangaBookmarkDto>> GetBookmarksAsync(int localChapterId, CancellationToken cancellationToken = default) =>
        (await bookmarks.ChapterAsync(localChapterId, cancellationToken)).Select(ToDto).ToList();

    private static MangaBookmarkDto ToDto(BookmarkRow b) => new(b.Id, b.LocalChapterId, b.ChapterLabel, b.Page, b.Note, b.CreatedAt);

    public async Task<MangaBookmarkDto?> ToggleBookmarkAsync(int localChapterId, int page, CancellationToken cancellationToken = default) =>
        await bookmarks.ToggleAsync(localChapterId, page, cancellationToken) is { } b ? ToDto(b) : null;

    /// <summary>El indexador (para la prueba que comprueba que el índice se conserva sin conexión).</summary>
    internal LibraryIndexer Indexer => indexer;
}
