using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Koma.Manga.Domain;
using Koma.Net;
using Koma.Manga.Persistence;
using Koma.Manga.Sources;

namespace Koma.Manga.Services;

/// <summary>Una fuente en Explorar: su catálogo (si lo tiene) y si hay índice completo.</summary>
public sealed record ExploreSource(string Id, string Name, string Domain, SourceFamily Family, CatalogFeatures? Features, bool HasIndex, string? Unavailable);

public sealed record ExploreItem(CatalogItem Item, int? SeriesId);

public sealed record ExplorePage(int Page, IReadOnlyList<ExploreItem> Items, bool HasNext);

public sealed record ExploreHit(IndexHit Hit, int? SeriesId);

/// <summary>
/// Explorar: el catálogo de cada fuente activa, marcando las series que ya están en la biblioteca, y el índice completo de
/// ZonaTMO. Si el sitio pide una verificación anti-bot, la fuente queda marcada como bloqueada (no se insiste).
/// </summary>
public sealed class ExploreService(SourceRegistry sources, IDbContextFactory<MangaDbContext> contextFactory, SourcesService sourcesService,
    SeriesService series, ILogger<ExploreService> logger)
{
    public IReadOnlyList<ExploreSource> Sources() => sources.All.Select(s => new ExploreSource(
        s.Descriptor.Id, s.Descriptor.Name, s.Descriptor.Domain, s.Descriptor.Family,
        (s as ICatalogSource)?.CatalogFeatures, s is IFullIndexSource,
        s is ICatalogSource ? null : s.Descriptor.Id == SourceCatalog.Olympus
            ? "Olympus no deja leer su catálogo desde fuera de su web (su API responde «prohibido»). Busca la serie en el sitio y pega la URL en Añadir."
            : "Esta fuente no tiene catálogo en la app. Pega la URL de la ficha en Añadir.")).ToList();

    private ICatalogSource Catalog(string sourceId) =>
        sources.Find(sourceId) as ICatalogSource ?? throw new SourceException("Esa fuente no tiene catálogo o está desactivada.");

    public async Task<CatalogFilters> FiltersAsync(string sourceId, bool refresh = false, CancellationToken ct = default) =>
        await Guard(sourceId, () => Catalog(sourceId).FiltersAsync(refresh, NetPriority.Interactive, ct));

    public async Task<ExplorePage> BrowseAsync(string sourceId, CatalogQuery query, CancellationToken ct = default)
    {
        var page = await Guard(sourceId, () => Catalog(sourceId).BrowseAsync(query, NetPriority.Interactive, ct));
        var lookup = await LibraryLookupAsync(sourceId, ct);
        var source = sources.Find(sourceId)!;
        return new ExplorePage(page.Page, page.Items.Select(i => new ExploreItem(i, lookup.Find(source, i.Id, i.Url))).ToList(), page.HasNext);
    }

    public (int Count, DateTimeOffset? FetchedAt) IndexInfo(string sourceId) =>
        sources.Find(sourceId) is IFullIndexSource index ? index.IndexInfo() : (0, null);

    public async Task<(int Count, DateTimeOffset? FetchedAt)> RefreshIndexAsync(string sourceId, CancellationToken ct = default) =>
        await Guard(sourceId, () => (sources.Find(sourceId) as IFullIndexSource ?? throw new SourceException("Esa fuente no tiene índice completo."))
            .RefreshIndexAsync(NetPriority.Interactive, ct));

    public async Task<IReadOnlyList<ExploreHit>> SearchIndexAsync(string sourceId, string query, CancellationToken ct = default)
    {
        var index = sources.Find(sourceId) as IFullIndexSource ?? throw new SourceException("Esa fuente no tiene índice completo.");
        var hits = await Guard(sourceId, () => index.SearchIndexAsync(query, 80, NetPriority.Interactive, ct));
        var lookup = await LibraryLookupAsync(sourceId, ct);
        var source = sources.Find(sourceId)!;
        // Las novelas de texto no se pueden descargar: no se ofrecen.
        return hits.Where(h => !h.Type.Equals("NOVEL", StringComparison.OrdinalIgnoreCase)).Select(h => new ExploreHit(h, lookup.Find(source, h.Id, h.Url))).ToList();
    }

    /// <summary>Lee la ficha y agrega la serie a Mis series (o actualiza la que ya estaba).</summary>
    public async Task<SeriesSaveResult> AddAsync(string sourceId, string url, CancellationToken ct = default)
    {
        var source = sources.Find(sourceId) ?? throw new SourceException("La fuente está desactivada.");
        var manga = await Guard(sourceId, () => source.GetSeriesAsync(url, NetPriority.Interactive, ct: ct));
        var r = await series.SaveFromSourceAsync(sourceId, manga, ct);
        logger.LogInformation("Agregada desde Explorar: {Source} {Url} ({Chapters} capítulos)", sourceId, manga.Url, manga.Chapters.Count);
        return r;
    }

    private async Task<T> Guard<T>(string sourceId, Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (SourceException e) when (e.IsBlocked)
        {
            await sourcesService.SaveHealthAsync(sourceId, SourceHealth.Blocked, e.Message, CancellationToken.None);
            throw new SourceException($"{SourceCatalog.NameOf(sourceId)} pidió una verificación anti-bot: la fuente queda marcada como bloqueada y no se insiste.", e.Report, e.Status) { IsBlocked = true };
        }
    }

    /// <summary>Series de la biblioteca de una fuente, por su id en la fuente y por su URL.</summary>
    private async Task<Lookup> LibraryLookupAsync(string sourceId, CancellationToken ct)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var rows = await db.Series.AsNoTracking().Where(s => s.SourceId == sourceId).Select(s => new { s.Id, s.SourceKey, s.Url }).ToListAsync(ct);
        var keys = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var urls = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rows)
        {
            keys.TryAdd(r.SourceKey, r.Id);
            urls.TryAdd(UrlKey(r.Url), r.Id);
        }
        return new Lookup(keys, urls);
    }

    private static string UrlKey(string url) => url.Trim().TrimEnd('/').Replace("http://", "https://", StringComparison.OrdinalIgnoreCase);

    private sealed record Lookup(Dictionary<string, int> Keys, Dictionary<string, int> Urls)
    {
        public int? Find(IMangaSource source, string? key, string url)
        {
            if (key is not null && Keys.TryGetValue(key, out var k)) return k;
            if (Urls.TryGetValue(UrlKey(url), out var u)) return u;
            try
            {
                if (source.Recognize(url) is not null && Urls.TryGetValue(UrlKey(source.NormalizeUrl(url)), out var n)) return n;
            }
            catch (Exception e) when (e is SourceException or UriFormatException)
            {
                // URL rara del catálogo: no se marca
            }
            return null;
        }
    }
}
