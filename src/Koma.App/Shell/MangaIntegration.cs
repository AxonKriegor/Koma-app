using System.Globalization;
using System.IO;
using Koma.Contracts;
using Koma.Contracts.Manga;
using Koma.Contracts.Series;
using Koma.Core.Naming;
using Koma.Core.Text;
using Koma.Data.Core;
using Koma.Hosting.Supervision;
using Koma.Manga.Views;
using Koma.Series.Views;
using Koma.UI.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ViewRange = Koma.Manga.Views.AdaptationRange;

namespace Koma.App.Shell;

/// <summary>
/// El lado anime de las vistas de Manga (D-10) sobre core.db y el módulo Series: «¿Dónde sigue el anime?», la línea de la
/// historia y la insignia «+anime» de Mis series.
/// <list type="bullet">
/// <item>Enlace manga ↔ anime: una fila explícita <c>("manga", id, "anilist-anime", idDelAnime)</c> en ExternalIds o, si no
/// la hay, el anime de Series (con enlace de AniList o marcado como anime) cuyo título coincide con el de la serie de manga
/// (sin tildes ni mayúsculas). El id de AniList del manga se guarda en ExternalIds al abrir su ficha.</item>
/// <item>Tramos: core.db › AdaptationRanges por el id de AniList del anime (o «series:N» si no lo tiene).</item>
/// <item>Lo visto: episodios vistos por temporada (Series) llevados al manga con <see cref="Koma.Metadata.AdaptationRanges.Compute"/>.</item>
/// </list>
/// El resultado se guarda dos minutos: Mis series lo pide en cada carga.
/// </summary>
/// <param name="hasSeriesData">¿Hay series.db? Sin ella no hay anime que enlazar y no se arranca el módulo Series por esto.</param>
internal sealed class CoreAnimeLinks(IDbContextFactory<CoreDbContext> core, ISeriesService series, IMangaService manga, INavigationService navigation,
    Func<bool> hasSeriesData, ILogger log) : IAnimeLinkProvider
{
    /// <summary>Proveedor de la fila explícita manga → anime en ExternalIds.</summary>
    public const string AnimeProvider = "anilist-anime";

    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(2);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IReadOnlyList<MangaAnimeLink>? _cache;
    private DateTime _cachedAt;

    public async Task<IReadOnlyList<MangaAnimeLink>> GetLinksAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_cache is not null && DateTime.UtcNow - _cachedAt < CacheFor) return _cache;
            _cache = await BuildAsync(cancellationToken);
            _cachedAt = DateTime.UtcNow;
            return _cache;
        }
        finally { _gate.Release(); }
    }

    public async Task<MangaAnimeLink?> GetLinkAsync(int mangaSeriesId, int? aniListMangaId, CancellationToken cancellationToken = default)
    {
        if (aniListMangaId is { } id) await SaveMangaAniListAsync(mangaSeriesId, id, cancellationToken);
        return (await GetLinksAsync(cancellationToken)).FirstOrDefault(l => l.MangaSeriesId == mangaSeriesId);
    }

    public async Task SaveRangesAsync(string animeExternalId, IReadOnlyList<ViewRange> ranges, CancellationToken cancellationToken = default)
    {
        await using (var db = await core.CreateDbContextAsync(cancellationToken))
        {
            var old = await db.AdaptationRanges.Where(r => r.AnimeExternalId == animeExternalId).ToListAsync(cancellationToken);
            db.AdaptationRanges.RemoveRange(old);
            foreach (var r in ranges)
            {
                db.AdaptationRanges.Add(new Koma.Data.Core.AdaptationRange
                {
                    AnimeExternalId = animeExternalId, Entry = r.Entry, FromChapter = (double)r.FromChapter, ToChapter = (double)r.ToChapter,
                    Origin = r.Origin.StartsWith("import", StringComparison.OrdinalIgnoreCase) ? AdaptationOrigin.Imported : AdaptationOrigin.Manual,
                    UpdatedAt = DateTime.UtcNow,
                });
            }
            await db.SaveChangesAsync(cancellationToken);
        }
        _cache = null;
    }

    public void OpenAnime(MangaAnimeLink link)
    {
        if (link.AnimeSeriesId is { } id) navigation.NavigateTo(SeriesViews.DetailKey, id);
        else navigation.NavigateTo(SeriesViews.CatalogKey);
    }

    /// <summary>core.db › ExternalIds <c>("manga", id, "anilist", valor)</c> (el shell es su único escritor).</summary>
    private async Task SaveMangaAniListAsync(int mangaSeriesId, int aniListId, CancellationToken ct)
    {
        try
        {
            await using var db = await core.CreateDbContextAsync(ct);
            var value = aniListId.ToString(CultureInfo.InvariantCulture);
            var row = await db.ExternalIds.FirstOrDefaultAsync(x => x.Module == MangaModule.ExternalIdModule && x.LocalId == mangaSeriesId
                                                                    && x.Provider == MangaModule.AniListProvider, ct);
            if (row is null)
                db.ExternalIds.Add(new ExternalIdLink { Module = MangaModule.ExternalIdModule, LocalId = mangaSeriesId, Provider = MangaModule.AniListProvider, Value = value, UpdatedAt = DateTime.UtcNow });
            else if (row.Value != value)
            {
                row.Value = value;
                row.UpdatedAt = DateTime.UtcNow;
            }
            else return;
            await db.SaveChangesAsync(ct);
        }
        catch (Exception e) when (e is DbUpdateException or InvalidOperationException)
        {
            log.LogWarning(e, "No se pudo guardar el id de AniList de la serie de manga {Series}", mangaSeriesId);
        }
    }

    private async Task<IReadOnlyList<MangaAnimeLink>> BuildAsync(CancellationToken ct)
    {
        List<ExternalIdLink> ids;
        List<Koma.Data.Core.AdaptationRange> ranges;
        await using (var db = await core.CreateDbContextAsync(ct))
        {
            ids = await db.ExternalIds.AsNoTracking().ToListAsync(ct);
            ranges = await db.AdaptationRanges.AsNoTracking().ToListAsync(ct);
        }
        // Anime de Series: su id de AniList (si lo tiene) por serie.
        var aniListOfSeries = ids.Where(x => x.Module == SeriesModule.ExternalIdModule && x.Provider == SeriesModule.AniListProvider)
            .GroupBy(x => x.LocalId).ToDictionary(g => (int)g.Key, g => g.First().Value);
        IReadOnlyList<SeriesCard> catalog = [];
        try { if (hasSeriesData()) catalog = await series.GetCatalogAsync(ct).WaitAsync(TimeSpan.FromSeconds(20), ct); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogInformation(e, "Sin datos de Series para los enlaces manga ↔ anime");
            catalog = [];
        }
        var animes = catalog.Where(c => c.IsAnime || aniListOfSeries.ContainsKey(c.Id)).ToList();

        // Enlaces: primero los explícitos; después por título.
        var pairs = new Dictionary<int, SeriesCard?>(); // serie de manga → anime de Series (null si solo hay id de AniList)
        var explicitIds = new Dictionary<int, string>();
        foreach (var x in ids.Where(x => x.Module == MangaModule.ExternalIdModule && x.Provider == AnimeProvider))
        {
            explicitIds[(int)x.LocalId] = x.Value;
            pairs[(int)x.LocalId] = animes.FirstOrDefault(a => aniListOfSeries.GetValueOrDefault(a.Id) == x.Value);
        }
        foreach (var anime in animes)
        {
            foreach (var mangaId in await MatchByTitleAsync(anime, ct))
                pairs.TryAdd(mangaId, anime);
        }

        var links = new List<MangaAnimeLink>();
        foreach (var (mangaId, anime) in pairs)
        {
            var external = explicitIds.GetValueOrDefault(mangaId)
                           ?? (anime is not null && aniListOfSeries.TryGetValue(anime.Id, out var a) ? a : anime is not null ? $"series:{anime.Id}" : null);
            if (external is null) continue;
            var mine = ranges.Where(r => r.AnimeExternalId == external)
                .Select(r => new ViewRange(r.Entry, (decimal)r.FromChapter, (decimal)(r.ToChapter ?? r.FromChapter), r.Origin == AdaptationOrigin.Imported ? "importado" : "usuario"))
                .ToList();
            links.Add(await ToLinkAsync(mangaId, external, anime, mine, ct));
        }
        return links;
    }

    /// <summary>Series de manga con el mismo título que el anime (o su título original).</summary>
    private async Task<IReadOnlyList<int>> MatchByTitleAsync(SeriesCard anime, CancellationToken ct)
    {
        var keys = new[] { anime.Title, anime.OriginalTitle }.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => TitleNormalizer.Normalize(t!)).Where(k => k.Length > 0).ToHashSet();
        if (keys.Count == 0) return [];
        try
        {
            var hits = await manga.SearchAsync(anime.Title, 5, ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
            return [.. hits.Series.Where(h => keys.Contains(TitleNormalizer.Normalize(h.Title)) || h.Matched is { } m && keys.Contains(TitleNormalizer.Normalize(m)))
                .Select(h => h.Id)];
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogInformation(e, "No se pudo buscar el manga de «{Anime}»", anime.Title);
            return [];
        }
    }

    private async Task<MangaAnimeLink> ToLinkAsync(int mangaId, string external, SeriesCard? anime, IReadOnlyList<ViewRange> ranges, CancellationToken ct)
    {
        var entries = new List<AnimeEntryProgress>();
        var progress = new List<Koma.Metadata.EntryProgress>();
        var airing = anime?.AirStatus == AirStatus.Airing;
        if (anime is not null)
        {
            try
            {
                if (await series.GetSeriesAsync(anime.Id, ct) is { } detail)
                {
                    foreach (var season in detail.Seasons.Where(s => s.Number > 0).OrderBy(s => s.Number))
                    {
                        var entry = $"T{season.Number}";
                        var total = season.Episodes.Count;
                        var aired = season.Episodes.Count(e => e.IsAired);
                        var watched = season.Episodes.Count(e => e.WatchedAt is not null);
                        entries.Add(new AnimeEntryProgress(entry, watched, aired, total));
                        progress.Add(new Koma.Metadata.EntryProgress(entry, watched, total, aired));
                    }
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogInformation(e, "Sin el progreso de «{Anime}»", anime.Title);
            }
        }
        decimal? watchedTo = null;
        string? watchedLabel = null;
        if (ranges.Count > 0)
        {
            var position = Koma.Metadata.AdaptationRanges.Compute(
                [.. ranges.Select(r => new Koma.Metadata.AdaptationRange(r.Entry, Number(r.FromChapter), Number(r.ToChapter)))], progress);
            watchedTo = position.WatchedThrough?.Value;
            watchedLabel = position.WatchedLabel;
            airing |= position.Airing;
        }
        return new MangaAnimeLink(mangaId, external, anime?.Title ?? "Anime", anime?.Id, ranges, watchedTo, watchedLabel, airing, entries);
    }

    private static ChapterNumber Number(decimal value) => ChapterNumber.Parse(value.ToString("0.############", CultureInfo.InvariantCulture));
}

/// <summary>
/// El lector del shell para la biblioteca: antes de abrir <c>--reader serie:capítulo</c> se asegura de que el módulo Manga
/// está en marcha (el lector solo se conecta, no lo arranca). Los archivos sueltos se abren directamente.
/// </summary>
internal sealed class MangaAwareReaderLauncher(IReaderLauncher inner, Supervisor supervisor, ILogger log) : IReaderLauncher
{
    public async Task OpenAsync(ReadRequest request, CancellationToken cancellationToken = default)
    {
        if (!request.IsFile)
        {
            try { await supervisor.StartAsync(ModuleIds.Manga, cancellationToken); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning(e, "El módulo Manga no arrancó antes de abrir el lector");
            }
        }
        await inner.OpenAsync(request, cancellationToken);
    }
}

/// <summary>Lo que el supervisor mira al abrir Koma para arrancar Manga y Compartir sin esperar a que el usuario entre.</summary>
internal static class StartupChecks
{
    /// <summary>
    /// ¿Hay colas de descarga en espera o en marcha en manga.db? Se lee en solo lectura y sin caché de conexiones (el módulo
    /// es su único escritor); si la base no existe o no se puede leer, no.
    /// </summary>
    public static bool HasPendingQueues(string mangaDatabase)
    {
        if (!File.Exists(mangaDatabase)) return false;
        try
        {
            using var c = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = mangaDatabase,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString());
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM Queues WHERE State IN ('Waiting', 'Running')";
            return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
        }
        catch (SqliteException)
        {
            return false; // base nueva o sin la tabla todavía
        }
    }

    /// <summary>¿Dejó el usuario Compartir encendido (con PIN)? Lo dice <c>share.json</c> en la carpeta de datos.</summary>
    public static bool IsShareEnabled(string dataDirectory)
    {
        try { return Koma.Server.JsonShareSettingsStore.IsEnabled(Path.Combine(dataDirectory, Koma.Server.ShareSettings.FileName)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return false;
        }
    }
}
