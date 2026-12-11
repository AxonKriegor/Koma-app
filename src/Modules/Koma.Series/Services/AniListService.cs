using System.Collections.Concurrent;
using Koma.Contracts.Series;
using Koma.Core;
using Koma.Metadata;
using Koma.Metadata.AniList;
using Koma.Net;
using Koma.Series.Catalog;
using Koma.Series.Domain;
using Koma.Series.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Koma.Series.Services;

/// <summary>
/// AniList para el anime (D-05). El id de AniList de cada serie se guarda en core.db › ExternalIds, que escribe el
/// shell: este servicio lo recibe en cada llamada y devuelve el <see cref="ExternalIdRecord"/> para que el shell lo
/// guarde. series.db no cambia de esquema. Lo que sí se escribe aquí:
/// <list type="bullet">
/// <item>los datos vacíos de la serie (sinopsis, título original, año, duración, país, estado), respetando LockedFields;</item>
/// <item>los episodios que anuncia AniList y aún no existen en la temporada enlazada («Episodio N»);</item>
/// <item>las fechas de emisión de <see cref="AniListMedia.AiringSchedule"/> (así el calendario sale de la base, también
/// sin conexión). Una fecha que vino de TMDB solo se rellena si faltaba.</item>
/// </list>
/// <item>la carátula de AniList, si la serie no tiene ninguna (ni propia ni de TMDB).</item>
/// Nunca toca el seguimiento personal.
/// </summary>
/// <param name="posters">Caché de carátulas (null = no se bajan portadas).</param>
/// <param name="images">La red de las portadas (<see cref="MetadataNetworks.AniListImages"/>), aparte del cupo de la API.</param>
public sealed class AniListService(AniListClient client, IDbContextFactory<SeriesDbContext> contextFactory, IClock clock,
    ILogger<AniListService>? logger = null, PosterStore? posters = null, IHttpFetcher? images = null)
{
    /// <summary>Tiempo durante el que se reutiliza una ficha ya consultada (AniList admite 30 peticiones por minuto).</summary>
    public static readonly TimeSpan CacheFor = TimeSpan.FromHours(6);

    /// <summary>
    /// Parecido mínimo de títulos para enlazar sin preguntar al buscar carátulas. Más exigente que el de
    /// <see cref="AniListClient.PickBest"/>: ante la duda, la serie se queda sin enlazar.
    /// </summary>
    public const double AutoMinSimilarity = 0.9;

    private readonly ILogger _log = logger ?? NullLogger<AniListService>.Instance;
    private readonly ConcurrentDictionary<int, (DateTime At, AniListMedia Media)> _cache = new();

    public async Task<IReadOnlyList<AniListCandidate>> SearchAsync(string query, CancellationToken ct = default)
    {
        query = (query ?? "").Trim();
        if (query.Length == 0) throw new CatalogValidationException("Escribe el título del anime que quieres buscar.");
        if (query.Length > 200) throw new CatalogValidationException("La búsqueda es demasiado larga.");
        var results = await client.SearchAsync(query, AniListMediaType.Anime, NetPriority.Interactive, ct);
        return results.Where(m => m.Type == AniListMediaType.Anime).Select(m => new AniListCandidate(m.Id, m.Romaji, m.English, m.Native, m.Format, m.Status,
            m.YearStart ?? m.SeasonYear, m.Episodes, m.CoverUrl, m.Description)).ToList();
    }

    /// <summary>Enlaza la serie con su anime de AniList y aplica sus datos (ver la clase).</summary>
    public async Task<AniListLinkResult> LinkAsync(int seriesId, int aniListId, int? seasonNumber, CancellationToken ct = default)
    {
        if (aniListId <= 0) throw new CatalogValidationException("El identificador de AniList no es válido.");
        if (seasonNumber is < 0 or > 999) throw new CatalogValidationException("El número de temporada debe estar entre 0 y 999.");
        var media = await GetMediaAsync(aniListId, NetPriority.Interactive, useCache: false, ct);
        var cover = await DownloadCoverAsync(seriesId, media, NetPriority.Interactive, ct);
        var banner = await DownloadBannerAsync(seriesId, media, NetPriority.Interactive, ct);
        return await ApplyAsync(seriesId, media, seasonNumber, completeFields: true, ct, cover, banner);
    }

    /// <summary>Ver <see cref="ISeriesService.FindAniListCoverAsync"/>. Va con prioridad de segundo plano: respeta el cupo de AniList.</summary>
    public async Task<CoverSearchResult> FindCoverAsync(int seriesId, int? aniListId, CancellationToken ct = default)
    {
        Show? series;
        await using (var db = await contextFactory.CreateDbContextAsync(ct))
            series = await db.Series.AsNoTracking().FirstOrDefaultAsync(s => s.Id == seriesId, ct);
        if (series is null) throw new CatalogValidationException("La serie ya no existe.");
        // Con carátula, solo se sigue si a un anime ya enlazado le falta el fondo (su banner).
        if (!NeedsCover(series.PosterPath, series.LockedFields) && (aniListId is null || !NeedsBackdrop(series.BackdropPath, series.LockedFields)))
            return new CoverSearchResult(seriesId, CoverSearchOutcome.HasCover);

        try
        {
            AniListMedia media;
            if (aniListId is { } known) media = await GetMediaAsync(known, NetPriority.Background, useCache: true, ct);
            else
            {
                var titles = new[] { series.Title, series.OriginalTitle }.OfType<string>().ToList();
                var found = await client.SearchAsync(series.Title, AniListMediaType.Anime, NetPriority.Background, ct);
                var best = AniListClient.PickBest(found.Where(m => m.Type == AniListMediaType.Anime).ToList(), titles, series.FirstAirYear);
                if (best is null || best.Similarity < AutoMinSimilarity) return new CoverSearchResult(seriesId, CoverSearchOutcome.NotFound);
                media = best.Media;
            }

            var cover = await DownloadCoverAsync(seriesId, media, NetPriority.Background, ct);
            var banner = await DownloadBannerAsync(seriesId, media, NetPriority.Background, ct);
            if (aniListId is not null)
            {
                if (banner is not null) await SetBackdropAsync(seriesId, banner, ct);
                if (!NeedsCover(series.PosterPath, series.LockedFields)) return new CoverSearchResult(seriesId, CoverSearchOutcome.HasCover, media.DisplayTitle);
                if (cover is null || !await SetCoverAsync(seriesId, cover, ct))
                    return new CoverSearchResult(seriesId, CoverSearchOutcome.NotFound, media.DisplayTitle);
                return new CoverSearchResult(seriesId, CoverSearchOutcome.Found, media.DisplayTitle);
            }
            // Sin enlace todavía: se enlaza como desde «Enlazar con AniList» (datos vacíos, episodios y emisión) con su portada y su banner.
            var link = await ApplyAsync(seriesId, media, null, completeFields: true, ct, cover, banner);
            return new CoverSearchResult(seriesId, cover is null ? CoverSearchOutcome.NotFound : CoverSearchOutcome.Found, media.DisplayTitle, link.ExternalId);
        }
        catch (MetadataException e)
        {
            _log.LogWarning("No se pudo buscar la carátula de la serie {SeriesId} en AniList: {Error}", seriesId, e.Message);
            var stop = e.Kind is MetadataErrorKind.Offline or MetadataErrorKind.RateLimited;
            return new CoverSearchResult(seriesId, stop ? CoverSearchOutcome.Unavailable : CoverSearchOutcome.Failed, Error: e.Message);
        }
        catch (CatalogValidationException e)
        {
            return new CoverSearchResult(seriesId, CoverSearchOutcome.Failed, Error: e.Message);
        }
    }

    /// <summary>Sin carátula y sin una propia: es la única que AniList puede poner.</summary>
    private static bool NeedsCover(string? posterPath, string lockedFields) =>
        posterPath is null && !lockedFields.Split(',').Contains(nameof(Show.PosterPath));

    /// <summary>Baja la portada si la serie la necesita (antes de abrir la transacción). null si no hace falta o falla.</summary>
    private async Task<string?> DownloadCoverAsync(int seriesId, AniListMedia media, NetPriority priority, CancellationToken ct)
    {
        if (posters is null || images is null || media.CoverUrl is not { } url || !AniListClient.IsCoverUrl(url)) return null;
        await using (var db = await contextFactory.CreateDbContextAsync(ct))
        {
            var state = await db.Series.AsNoTracking().Where(s => s.Id == seriesId).Select(s => new { s.PosterPath, s.LockedFields }).FirstOrDefaultAsync(ct);
            if (state is null || !NeedsCover(state.PosterPath, state.LockedFields)) return null;
        }
        try
        {
            var r = await images.GetAsync(url, accept: "image/avif,image/webp,image/*,*/*;q=0.8", priority: priority, ct: ct);
            if (!r.Ok || r.Body.Length < 100) return null;
            return posters.SaveCover($"anilist-{seriesId}-{media.Id}.jpg", r.Body);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // La portada no es imprescindible: el enlace sigue adelante sin ella.
            _log.LogWarning("No se pudo bajar la portada de AniList {AniListId}: {Error}", media.Id, e.Message);
            return null;
        }
    }

    /// <summary>Sin fondo y sin uno propio: el banner de AniList es el que puede poner.</summary>
    private static bool NeedsBackdrop(string? backdropPath, string lockedFields) =>
        backdropPath is null && !lockedFields.Split(',').Contains(nameof(Show.BackdropPath));

    /// <summary>
    /// Baja el banner de AniList (la imagen ancha de arriba de su ficha) si la serie no tiene fondo: es la portada del modo
    /// cine. null si no hace falta, AniList no tiene banner o falla (no es imprescindible).
    /// </summary>
    private async Task<string?> DownloadBannerAsync(int seriesId, AniListMedia media, NetPriority priority, CancellationToken ct)
    {
        if (posters is null || images is null || media.BannerUrl is not { } url || !AniListClient.IsCoverUrl(url)) return null;
        await using (var db = await contextFactory.CreateDbContextAsync(ct))
        {
            var state = await db.Series.AsNoTracking().Where(s => s.Id == seriesId).Select(s => new { s.BackdropPath, s.LockedFields }).FirstOrDefaultAsync(ct);
            if (state is null || !NeedsBackdrop(state.BackdropPath, state.LockedFields)) return null;
        }
        try
        {
            var r = await images.GetAsync(url, accept: "image/avif,image/webp,image/*,*/*;q=0.8", priority: priority, ct: ct);
            if (!r.Ok || r.Body.Length < 100) return null;
            return posters.SaveBackdrop($"anilistfondo-{seriesId}-{media.Id}.jpg", r.Body);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.LogWarning("No se pudo bajar el banner de AniList {AniListId}: {Error}", media.Id, e.Message);
            return null;
        }
    }

    /// <summary>Pone el banner bajado como fondo si la serie sigue sin ninguno; si no, lo descarta.</summary>
    private async Task<bool> SetBackdropAsync(int seriesId, string bannerFile, CancellationToken ct)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var series = await db.Series.FindAsync([seriesId], ct);
        if (series is null || !NeedsBackdrop(series.BackdropPath, series.LockedFields))
        {
            posters?.Delete(bannerFile);
            return false;
        }
        series.BackdropPath = bannerFile;
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>Pone la portada bajada si la serie sigue sin ninguna; si no, la descarta.</summary>
    private async Task<bool> SetCoverAsync(int seriesId, string coverFile, CancellationToken ct)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var series = await db.Series.FindAsync([seriesId], ct);
        if (series is null || !NeedsCover(series.PosterPath, series.LockedFields))
        {
            posters?.Delete(coverFile);
            return false;
        }
        series.PosterPath = coverFile;
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>
    /// Calendario de emisión de los anime enlazados: vuelve a consultar los que siguen en emisión y actualiza sus fechas.
    /// Las series abandonadas o terminadas se saltan. Un fallo en una no detiene las demás.
    /// </summary>
    public async Task<AiringRefreshResult> RefreshAiringAsync(IReadOnlyList<AniListLink> links, CancellationToken ct = default)
    {
        HashSet<int> active;
        await using (var db = await contextFactory.CreateDbContextAsync(ct))
        {
            var ids = links.Select(l => l.SeriesId).ToList();
            active = (await db.Series.AsNoTracking().Where(s => ids.Contains(s.Id)
                    && s.AirStatus != AirStatus.Ended && s.AirStatus != AirStatus.Canceled
                    && (s.Tracking == null || s.Tracking.Status != PersonalStatus.Dropped))
                .Select(s => s.Id).ToListAsync(ct)).ToHashSet();
        }

        var airing = new List<AniListAiringInfo>();
        var errors = new List<string>();
        int dates = 0, added = 0, failed = 0;
        foreach (var link in links.Where(l => active.Contains(l.SeriesId)).DistinctBy(l => l.SeriesId))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var media = await GetMediaAsync(link.AniListId, NetPriority.Background, useCache: true, ct);
                var result = await ApplyAsync(link.SeriesId, media, link.SeasonNumber, completeFields: false, ct);
                airing.AddRange(result.Airing);
                dates += result.DatesUpdated;
                added += result.EpisodesAdded;
            }
            catch (Exception e) when (e is MetadataException or ValidationException)
            {
                failed++;
                errors.Add(e.Message);
                _log.LogWarning("No se pudo actualizar la emisión de la serie {SeriesId} (AniList {AniListId}): {Error}", link.SeriesId, link.AniListId, e.Message);
                // Sin conexión o con el cupo agotado no tiene sentido seguir con las demás.
                if (e is MetadataException { Kind: MetadataErrorKind.Offline or MetadataErrorKind.RateLimited }) break;
            }
        }
        return new AiringRefreshResult(airing.OrderBy(a => a.AiringAt).ToList(), dates, added, failed, errors);
    }

    private async Task<AniListMedia> GetMediaAsync(int aniListId, NetPriority priority, bool useCache, CancellationToken ct)
    {
        if (useCache && _cache.TryGetValue(aniListId, out var hit) && clock.UtcNow - hit.At < CacheFor) return hit.Media;
        var media = await client.GetAsync(aniListId, priority, ct) ?? throw new CatalogValidationException("AniList no tiene esa obra.");
        if (media.Type != AniListMediaType.Anime) throw new CatalogValidationException($"«{media.DisplayTitle}» no es un anime en AniList (es {media.Format ?? "manga"}).");
        _cache[aniListId] = (clock.UtcNow, media);
        return media;
    }

    /// <param name="coverFile">Portada ya bajada a la caché: se pone si la serie sigue sin carátula; si no, se descarta.</param>
    /// <param name="bannerFile">Banner ya bajado: se pone de fondo si la serie sigue sin uno; si no, se descarta.</param>
    private async Task<AniListLinkResult> ApplyAsync(int seriesId, AniListMedia media, int? seasonNumber, bool completeFields, CancellationToken ct,
        string? coverFile = null, string? bannerFile = null)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var series = await db.Series.AsSplitQuery()
            .Include(s => s.Genres).ThenInclude(g => g.Genre)
            .Include(s => s.Seasons).ThenInclude(se => se.Episodes)
            .FirstOrDefaultAsync(s => s.Id == seriesId, ct)
            ?? throw new CatalogValidationException("La serie ya no existe.");

        var fields = completeFields ? CompleteFields(series, media) : 0;
        if (completeFields && series.Genres.Count == 0 && !series.LockedFields.Split(',').Contains(nameof(Show.Genres)))
        {
            // Sin géneros, la serie no se reconocería como anime: se le pone «Animación».
            series.Genres = await CatalogService.ResolveGenresAsync(db, ["Animación"], ct);
            fields++;
        }

        // Temporada local de los episodios de AniList: la indicada o la última regular (una entrada de AniList es una temporada).
        var number = seasonNumber ?? series.Seasons.Where(s => s.Number > 0).Select(s => (int?)s.Number).Max() ?? 1;
        var season = series.Seasons.FirstOrDefault(s => s.Number == number);
        if (season is null)
        {
            season = new Season { Number = number };
            series.Seasons.Add(season);
        }

        // Episodios anunciados que faltan (el total, o hasta el último del calendario).
        var announced = media.AiringSchedule.ToList();
        if (media.NextAiring is { } next) announced.Add(next);
        var schedule = announced.DistinctBy(a => a.Episode).OrderBy(a => a.Episode).ToList();
        var total = Math.Min(SeasonSpecParser.MaxEpisodesPerSeason, Math.Max(media.Episodes ?? 0, schedule.Count == 0 ? 0 : schedule[^1].Episode));
        var added = 0;
        for (var e = 1; e <= total; e++)
        {
            if (season.Episodes.Any(x => x.Number == e)) continue;
            season.Episodes.Add(new Episode { Number = e, Title = CatalogService.DefaultEpisodeTitle(e), RuntimeMinutes = media.Duration is > 0 and <= 1000 ? media.Duration : null });
            added++;
        }

        // Fechas de emisión (día local). Las de TMDB mandan salvo que falten; las provisionales o a mano se corrigen.
        var dates = 0;
        foreach (var a in schedule)
        {
            if (season.Episodes.FirstOrDefault(x => x.Number == a.Episode) is not { } episode) continue;
            var day = DateOnly.FromDateTime(a.AiringAt.ToLocalTime().DateTime);
            var replace = episode.AirDate is null || episode.AirDateProvisional || episode.TmdbId is null;
            if (!replace || (episode.AirDate == day && !episode.AirDateProvisional)) continue;
            episode.AirDate = day;
            episode.AirDateProvisional = false;
            dates++;
        }

        // Nombres de los episodios: solo donde sigue el genérico («Episodio 3»); los de TMDB o puestos a mano se quedan.
        var titles = 0;
        foreach (var (n, name) in media.EpisodeTitles)
        {
            if (season.Episodes.FirstOrDefault(x => x.Number == n) is not { } episode || !CatalogService.IsDefaultTitle(episode)) continue;
            episode.Title = name;
            titles++;
        }

        var coverUsed = false;
        if (coverFile is not null && NeedsCover(series.PosterPath, series.LockedFields))
        {
            series.PosterPath = coverFile;
            coverUsed = true;
            fields++;
        }

        var bannerUsed = false;
        if (bannerFile is not null && NeedsBackdrop(series.BackdropPath, series.LockedFields))
        {
            series.BackdropPath = bannerFile;
            bannerUsed = true;
            fields++;
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        if (coverFile is not null && !coverUsed) posters?.Delete(coverFile);
        if (bannerFile is not null && !bannerUsed) posters?.Delete(bannerFile);

        var byNumber = season.Episodes.ToDictionary(x => x.Number, x => x.Id);
        var airing = schedule.Select(a => new AniListAiringInfo(series.Id, series.Title, media.Id, number, a.Episode, a.AiringAt,
            byNumber.TryGetValue(a.Episode, out var id) ? id : null)).ToList();
        return new AniListLinkResult(series.Id, media.Id, media.DisplayTitle, number, added, dates, fields, ExternalIdRecord.AniList(series.Id, media.Id), airing, titles);
    }

    /// <summary>Completa los datos vacíos con los de AniList (no sobrescribe nada ni lo bloqueado a mano). Devuelve cuántos.</summary>
    private static int CompleteFields(Show series, AniListMedia media)
    {
        var locked = new HashSet<string>(series.LockedFields.Split(',', StringSplitOptions.RemoveEmptyEntries));
        var count = 0;
        void Fill<T>(string field, T? current, T? value, Action<T> assign)
        {
            if (locked.Contains(field) || value is null || current is not null) return;
            assign(value);
            count++;
        }

        Fill(nameof(Show.OriginalTitle), series.OriginalTitle, MetadataText.Clean(media.Native ?? media.Romaji, CatalogService.MaxTitleLength), v => series.OriginalTitle = v);
        Fill(nameof(Show.Overview), series.Overview, MetadataText.Clean(media.Description, 5000), v => series.Overview = v);
        Fill(nameof(Show.FirstAirYear), series.FirstAirYear, media.YearStart ?? media.SeasonYear, v => series.FirstAirYear = v);
        Fill(nameof(Show.DefaultRuntimeMinutes), series.DefaultRuntimeMinutes, media.Duration is > 0 and <= 1000 ? media.Duration : null, v => series.DefaultRuntimeMinutes = v);
        Fill(nameof(Show.OriginCountry), series.OriginCountry, media.Country, v => series.OriginCountry = v);
        if (!locked.Contains(nameof(Show.AirStatus)) && series.AirStatus == AirStatus.Unknown && MapStatus(media.Status) is var status and not AirStatus.Unknown)
        {
            series.AirStatus = status;
            count++;
        }
        if (!locked.Contains(nameof(Show.LastAirYear)) && series.LastAirYear is null && media.IsFinished && media.YearEnd is { } end)
        {
            series.LastAirYear = end;
            count++;
        }
        return count;
    }

    internal static AirStatus MapStatus(string? status) => status switch
    {
        "RELEASING" or "HIATUS" => AirStatus.Airing,
        "FINISHED" => AirStatus.Ended,
        "CANCELLED" => AirStatus.Canceled,
        _ => AirStatus.Unknown,
    };
}
