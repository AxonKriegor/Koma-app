using Koma.Contracts.Manga;
using Koma.Hosting.Modules;
using Koma.Manga.Domain;
using Koma.Manga.Engine;
using Koma.Manga.Services;
using Koma.Manga.Sources;
using Koma.Net;

namespace Koma.Manga.Rpc;

/// <summary>Atiende <see cref="IMangaDiscoverService"/>: Añadir, Explorar, Novedades, Fuentes y avisos.</summary>
internal sealed class MangaDiscoverTarget(
    AnalysisService analysis,
    ExploreService explore,
    NewsService news,
    SourcesService sourcesService,
    SourceNetwork network,
    SourceRegistry registry,
    AlertService alerts,
    CoverPaths covers,
    CoverService coverCache,
    ModuleWorkTracker work) : IMangaDiscoverService
{
    // ===================== Añadir =====================

    public async Task<MangaAnalysis> AnalyzeUrlAsync(string url, CancellationToken cancellationToken = default)
    {
        var r = await analysis.AnalyzeAsync(url, cancellationToken);
        switch (r)
        {
            case SeriesAnalysis s:
                var m = s.Manga;
                return new MangaAnalysis(s.Url, s.Source.Descriptor.Id, s.Source.Descriptor.Name,
                    new MangaRemoteSeries(m.Url, m.Id, m.Title, m.Type, m.CoverUrl, m.Description, m.Status, m.Demography, m.Genres, m.Authors, m.IsAdult,
                        m.Chapters.Select(c => new MangaRemoteChapter(c.Number, c.Label,
                            c.Versions.Select(v => new MangaRemoteVersion(v.UploadId, v.Url, v.ScanName, v.Date)).ToList())).ToList()),
                    null, s.ExistingSeriesId, null, false, []);
            case ChapterAnalysis c:
                var ch = c.Chapter;
                return new MangaAnalysis(c.Url, c.Source.Descriptor.Id, c.Source.Descriptor.Name, null,
                    new MangaRemoteChapterInfo(ch.SourceUrl, ch.UploadId, ch.MangaTitle, ch.MangaUrl, ch.ChapterNumber, ch.ChapterTitle, ch.ScanName,
                        ch.PageCount, ch.Hosts.Select(h => $"{h.Key} ({h.Value})").ToList(), ch.Warnings),
                    c.ExistingSeriesId, null, false, []);
            case AnalysisError e:
                var lines = e.Report is { } rep ? rep.Errors.Concat(rep.Warnings).ToList() : [];
                return new MangaAnalysis(e.Url, null, null, null, null, null, e.Message, e.Blocked, lines);
            default:
                return new MangaAnalysis(url, null, null, null, null, null, "No se pudo analizar la URL.", false, []);
        }
    }

    public async Task<MangaAddResult> AddSeriesAsync(string url, CancellationToken cancellationToken = default)
    {
        var detected = registry.Detect(url) ?? throw new InvalidOperationException("Ninguna fuente activa reconoce esa URL.");
        using var _ = work.BeginWork("añadiendo una serie");
        try
        {
            var r = await explore.AddAsync(detected.Source.Descriptor.Id, url, cancellationToken);
            return new MangaAddResult(r.SeriesId, r.IsNew, r.NewChapters, r.NewVersions);
        }
        catch (SourceException e)
        {
            throw new InvalidOperationException(e.Message, e);
        }
    }

    // ===================== Explorar =====================

    public Task<IReadOnlyList<MangaExploreSource>> GetExploreSourcesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<MangaExploreSource>>(explore.Sources().Select(s => new MangaExploreSource(s.Id, s.Name, s.Domain,
            s.Features?.Search ?? false, s.Features?.ExcludeGenres ?? false, s.Features?.Latest ?? false, s.Features?.PageSize ?? 0, s.Features?.Note,
            s.HasIndex, s.Unavailable)).ToList());

    public async Task<MangaExploreFilters> GetExploreFiltersAsync(string sourceId, bool refresh = false, CancellationToken cancellationToken = default)
    {
        var f = await explore.FiltersAsync(sourceId, refresh, cancellationToken);
        return new MangaExploreFilters(
            f.Selects.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<MangaFilterChoice>)kv.Value.Select(c => new MangaFilterChoice(c.Value, c.Label)).ToList()),
            f.Genres.Select(c => new MangaFilterChoice(c.Value, c.Label)).ToList());
    }

    public async Task<MangaExplorePage> BrowseAsync(string sourceId, MangaExploreQuery q, CancellationToken cancellationToken = default)
    {
        try
        {
            var page = await explore.BrowseAsync(sourceId, new CatalogQuery(q.Title, q.FilterBy, q.Type, q.Demography, q.Status, q.OrderItem, q.OrderDir,
                q.Genres, q.ExcludeGenres, Math.Max(1, q.Page), q.Adult), cancellationToken);
            return new MangaExplorePage(page.Page, page.Items.Select(i => new MangaExploreItem(i.Item.Id, i.Item.Url, i.Item.Title, i.Item.Cover, i.Item.Type,
                i.Item.Score, i.Item.Status, i.Item.Chapters, i.Item.Demography, !string.IsNullOrEmpty(i.Item.Mature), i.SeriesId)).ToList(), page.HasNext);
        }
        catch (SourceException e)
        {
            throw new InvalidOperationException(e.Message, e);
        }
    }

    public Task<MangaIndexInfo> GetIndexInfoAsync(string sourceId, CancellationToken cancellationToken = default)
    {
        var (count, at) = explore.IndexInfo(sourceId);
        return Task.FromResult(new MangaIndexInfo(count, at));
    }

    public async Task<MangaIndexInfo> RefreshIndexAsync(string sourceId, CancellationToken cancellationToken = default)
    {
        using var _ = work.BeginWork("índice de " + SourceCatalog.NameOf(sourceId));
        var (count, at) = await explore.RefreshIndexAsync(sourceId, cancellationToken);
        return new MangaIndexInfo(count, at);
    }

    public async Task<IReadOnlyList<MangaIndexHit>> SearchIndexAsync(string sourceId, string query, CancellationToken cancellationToken = default) =>
        (await explore.SearchIndexAsync(sourceId, query, cancellationToken)).Select(h => new MangaIndexHit(h.Hit.Id, h.Hit.Type, h.Hit.Title, h.Hit.Url, h.SeriesId)).ToList();

    public Task<string?> GetCoverAsync(string sourceId, string coverUrl, string? referer = null, CancellationToken cancellationToken = default) =>
        // Solo URL absolutas http(s); el servidor de la imagen lo valida la fuente (IsAllowedImageUrl) dentro de CoverService.
        Uri.TryCreate(coverUrl, UriKind.Absolute, out var u) && u.Scheme is "https" or "http"
            ? coverCache.GetAsync(sourceId, coverUrl, referer, cancellationToken)
            : Task.FromResult<string?>(null);

    // ===================== Novedades =====================

    public async Task<IReadOnlyList<MangaNewsSeries>> GetNewsAsync(CancellationToken cancellationToken = default) =>
        (await news.ListAsync(cancellationToken)).Select(n => new MangaNewsSeries(n.SeriesId, n.Title, n.SourceId, n.Type.To<MangaKind>(),
            covers.Of(n.CoverUrl, n.FolderName, n.Root, n.CoverFile), n.Root.Root(), n.LastLocal,
            n.Items.Select(i => new MangaNewsItem(i.Id, i.Number, i.Group, i.PublishedAt, i.DetectedAt)).ToList(), n.IsAdult)).ToList();

    public Task<int> CountNewsAsync(CancellationToken cancellationToken = default) => news.CountAsync(cancellationToken);

    public async Task<MangaNewsCheck> CheckNewsAsync(CancellationToken cancellationToken = default)
    {
        using var _ = work.BeginWork("buscando novedades");
        var r = await news.CheckAsync(automatic: false, cancellationToken);
        var state = await news.StateAsync(cancellationToken);
        return new MangaNewsCheck(r.NewChapters, r.Series, r.Uploads, r.Problems, r.Queued, state.LastCheck);
    }

    public async Task<MangaEnqueueResult?> DownloadNewsAsync(int seriesId, CancellationToken cancellationToken = default)
    {
        var r = await news.DownloadAsync(seriesId, cancellationToken);
        if (r.Error is not null) throw new InvalidOperationException(r.Error);
        return new MangaEnqueueResult(0, r.Added, 0, r.AlreadyDone, false, 0);
    }

    public Task DismissNewsAsync(int? seriesId, CancellationToken cancellationToken = default) => news.DismissAsync(seriesId, cancellationToken);

    public async Task<MangaNewsSettings> GetNewsSettingsAsync(CancellationToken cancellationToken = default)
    {
        var s = await news.SettingsAsync(cancellationToken);
        return new MangaNewsSettings(s.Mode, s.Hours);
    }

    public Task SaveNewsSettingsAsync(MangaNewsSettings settings, CancellationToken cancellationToken = default) =>
        news.SaveSettingsAsync(new NewsSettings(settings.Mode, settings.Hours), cancellationToken);

    // ===================== Fuentes =====================

    public async Task<IReadOnlyList<MangaSourceDto>> GetSourcesAsync(CancellationToken cancellationToken = default) =>
        (await sourcesService.RowsAsync(cancellationToken)).Select(s => new MangaSourceDto(s.Id, s.Name, s.Domain, s.DefaultDomain, s.DomainEditable, s.Enabled,
            s.Health.To<MangaSourceHealth>(), s.HealthDetail, s.LastCheckAt, s.Family.ToString(), s.Rate, s.Images, s.IsMadara, s.BaseUrl,
            network.IsBlocked(s.Id))).ToList();

    public Task SetSourceEnabledAsync(string sourceId, bool enabled, CancellationToken cancellationToken = default) =>
        sourcesService.SetEnabledAsync(sourceId, enabled, cancellationToken);

    public Task<string?> SetSourceDomainAsync(string sourceId, string? domain, CancellationToken cancellationToken = default) =>
        sourcesService.SetDomainAsync(sourceId, domain, cancellationToken);

    public async Task<MangaSourceTest> TestSourceAsync(string sourceId, CancellationToken cancellationToken = default)
    {
        var r = await sourcesService.TestAsync(sourceId, cancellationToken);
        if (r.Health == SourceHealth.Ok) network.ClearBlock(sourceId);
        return new MangaSourceTest(r.Health.To<MangaSourceHealth>(), r.Message);
    }

    public async Task ClearSourceBlockAsync(string sourceId, CancellationToken cancellationToken = default)
    {
        network.ClearBlock(sourceId);
        await sourcesService.SaveHealthAsync(sourceId, SourceHealth.Ok, null, cancellationToken);
    }

    public Task<string?> AddMadaraSiteAsync(string name, string url, CancellationToken cancellationToken = default) =>
        sourcesService.AddMadaraAsync(name, url, cancellationToken);

    public Task RemoveMadaraSiteAsync(string sourceId, CancellationToken cancellationToken = default) => sourcesService.RemoveMadaraAsync(sourceId, cancellationToken);

    // ===================== Avisos =====================

    public async Task<IReadOnlyList<MangaAlertDto>> GetAlertsAsync(int take = 40, CancellationToken cancellationToken = default) =>
        (await alerts.ListAsync(take, cancellationToken)).Select(a => new MangaAlertDto(a.Id, a.At, a.Kind.To<MangaAlertKind>(), a.Title, a.Detail, a.Target, a.IsRead)).ToList();

    public Task MarkAlertsReadAsync(CancellationToken cancellationToken = default) => alerts.MarkAllReadAsync(cancellationToken);

    public Task ClearAlertsAsync(CancellationToken cancellationToken = default) => alerts.ClearAsync(cancellationToken);
}
