using Koma.Contracts.Series;
using Koma.Core;
using Koma.Core.Naming;
using Koma.Core.Text;
using Koma.Series.Catalog;
using Koma.Series.Domain;
using Koma.Series.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Koma.Series.Services;

/// <summary>Alta, edición, consulta y borrado de series, temporadas y episodios.</summary>
/// <param name="settings">Donde se recuerda la carátula de TMDB o AniList que tapa una propia (null = no se recuerda).</param>
public sealed class CatalogService(IDbContextFactory<SeriesDbContext> contextFactory, PosterStore posters, IClock clock, SeriesSettings? settings = null)
{
    public const int MaxTitleLength = 300;

    /// <summary>
    /// series.db › Settings: carátula de TMDB o AniList que quedó tapada por una propia, por serie (id → archivo de la
    /// caché). Así «Quitar carátula propia» la recupera sin volver a descargarla. Va en Settings y no en una columna para
    /// no cambiar el esquema; la carátula propia en sí se reconoce por «PosterPath» en LockedFields.
    /// </summary>
    public const string HiddenPostersKey = "posters.ocultas";

    // ===================== Consultas =====================

    public async Task<IReadOnlyList<SeriesCard>> GetCatalogAsync(CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);

        var series = await db.Series.AsNoTracking()
            .Select(s => new
            {
                s.Id, s.Title, s.OriginalTitle, s.FirstAirYear, s.LastAirYear, s.AirStatus, s.PosterPath, s.AddedAt, s.OriginCountry, s.TmdbId,
                Genres = s.Genres.Select(g => g.Genre.Name).ToList(),
                Status = s.Tracking != null ? s.Tracking.Status : PersonalStatus.Pending,
                Rating = s.Tracking != null ? s.Tracking.Rating : null,
                SeasonCount = s.Seasons.Count(se => se.Number > 0),
            })
            .ToListAsync(ct);

        var episodes = await db.Episodes.AsNoTracking()
            .Select(e => new
            {
                e.Season.SeriesId,
                State = new EpisodeState(e.Id, e.Season.Number, e.Number, e.AirDate, e.Tracking != null ? e.Tracking.WatchedAt : null),
                Local = e.Files.Any(f => f.IsPrimary && f.MediaFile.Status == FileStatus.Present),
            })
            .ToListAsync(ct);
        var localBySeries = episodes.Where(e => e.Local).GroupBy(e => e.SeriesId).ToDictionary(g => g.Key, g => g.Count());
        var bySeries = episodes.ToLookup(x => x.SeriesId, x => x.State);
        var today = clock.Today;

        return series.Select(s =>
        {
            var states = bySeries[s.Id].ToList();
            return new SeriesCard(s.Id, s.Title, s.OriginalTitle, s.FirstAirYear, s.LastAirYear, s.AirStatus, s.Genres,
                s.Status, s.Rating, s.SeasonCount, ProgressCalculator.Calculate(states, today), s.PosterPath, s.AddedAt,
                states.Max(e => e.WatchedAt), localBySeries.GetValueOrDefault(s.Id), posters.PathOf(s.PosterPath),
                AnimeRules.IsAnime(s.OriginCountry, s.Genres), s.TmdbId);
        }).ToList();
    }

    public async Task<SeriesDetail?> GetDetailAsync(int seriesId, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var s = await db.Series.AsNoTracking().AsSplitQuery()
            .Include(x => x.Tracking)
            .Include(x => x.Genres).ThenInclude(g => g.Genre)
            .Include(x => x.Seasons).ThenInclude(se => se.Episodes).ThenInclude(e => e.Tracking)
            .Include(x => x.Seasons).ThenInclude(se => se.Episodes).ThenInclude(e => e.Files).ThenInclude(f => f.MediaFile).ThenInclude(m => m.Folder)
            .FirstOrDefaultAsync(x => x.Id == seriesId, ct);
        if (s is null) return null;
        var today = clock.Today;

        static EpisodeFileInfo? FileOf(Episode e)
        {
            // El principal; si no hay (p. ej. desapareció y no había otro), el más reciente.
            var link = e.Files.FirstOrDefault(f => f.IsPrimary) ?? e.Files.OrderByDescending(f => f.CreatedAt).FirstOrDefault();
            if (link is null) return null;
            var m = link.MediaFile;
            return new EpisodeFileInfo(m.Id, Path.Combine(m.Folder.CanonicalPath, m.RelativePath), Path.GetFileName(m.RelativePath),
                m.SizeBytes, m.Extension, MediaNameParser.Parse(m.RelativePath).Quality, m.Status, e.Files.Count);
        }

        var seasons = s.Seasons.OrderBy(se => se.Number).Select(se => new SeasonDetail(se.Id, se.Number, se.Name,
            se.Episodes.OrderBy(e => e.Number).Select(e => new EpisodeDetail(e.Id, se.Number, e.Number, e.Title, e.Overview,
                e.AirDate, e.AirDateProvisional, e.RuntimeMinutes, e.Tracking?.WatchedAt, e.Tracking?.Notes ?? "", FileOf(e),
                ProgressCalculator.IsAvailable(e.AirDate, today), e.IsOrphaned,
                e.Tracking?.WatchedAt is null ? e.Tracking?.PositionSeconds : null, e.Tracking?.DurationSeconds)).ToList())).ToList();
        var genres = s.Genres.Select(g => g.Genre.Name).OrderBy(n => n).ToList();

        return new SeriesDetail(s.Id, s.Title, s.OriginalTitle, s.Overview, s.FirstAirYear, s.LastAirYear, s.OriginCountry,
            s.OriginalLanguage, s.AirStatus, s.DefaultRuntimeMinutes, genres,
            s.Source, s.TmdbId, s.PosterPath, s.AddedAt, s.Tracking?.Status ?? PersonalStatus.Pending, s.Tracking?.Rating,
            s.Tracking?.StartedAt, s.Tracking?.FinishedAt, s.Tracking?.Notes ?? "", seasons, s.MetadataUpdatedAt, s.BackdropPath,
            posters.PathOf(s.PosterPath), posters.PathOf(s.BackdropPath), AnimeRules.IsAnime(s.OriginCountry, genres),
            s.LockedFields.Split(',', StringSplitOptions.RemoveEmptyEntries));
    }

    public async Task<IReadOnlyList<SearchHit>> SearchAsync(string query, int limit = 8, CancellationToken ct = default)
    {
        var normalized = TitleNormalizer.Normalize(query);
        if (normalized.Length == 0) return [];
        limit = Math.Clamp(limit, 1, 100);

        await using var db = await contextFactory.CreateDbContextAsync(ct);
        // Las listas son pequeñas (cientos de series, miles de episodios): se filtra en memoria con la
        // misma normalización que el resto de la aplicación (sin acentos ni mayúsculas).
        var series = await db.Series.AsNoTracking()
            .Select(s => new { s.Id, s.Title, s.OriginalTitle, s.TitleNormalized, s.FirstAirYear })
            .ToListAsync(ct);
        var seriesHits = series
            .Where(s => s.TitleNormalized.Contains(normalized) || TitleNormalizer.Normalize(s.OriginalTitle).Contains(normalized))
            .OrderBy(s => s.TitleNormalized.StartsWith(normalized) ? 0 : 1).ThenBy(s => s.Title)
            .Take(limit)
            .Select(s => new SearchHit(s.Id, null, s.Title, s.OriginalTitle is { } o && o != s.Title ? o : s.FirstAirYear?.ToString(), null, null, null))
            .ToList();

        var episodes = await db.Episodes.AsNoTracking()
            .Select(e => new { e.Id, e.Title, e.Number, Season = e.Season.Number, e.Season.SeriesId, SeriesTitle = e.Season.Series.Title })
            .ToListAsync(ct);
        var episodeHits = episodes
            .Where(e => TitleNormalizer.Normalize(e.Title).Contains(normalized))
            .Take(limit)
            .Select(e => new SearchHit(e.SeriesId, e.Id, e.SeriesTitle, null, e.Season, e.Number, e.Title))
            .ToList();

        return [.. seriesHits, .. episodeHits];
    }

    // ===================== Alta =====================

    public async Task<int> CreateAsync(NewSeriesRequest request, CancellationToken ct = default)
    {
        var input = Validate(request.Series);
        var counts = SeasonSpecParser.Parse(request.SeasonSpec);
        var plan = EpisodePlanner.Plan(
            counts.Select((n, i) => new SeasonPlan(i + 1, n)).ToList(),
            EpisodeListParser.Parse(request.EpisodeTitles));

        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var normalized = TitleNormalizer.Normalize(input.Title);
        await EnsureNotDuplicateAsync(db, normalized, input.FirstAirYear, excludeId: null, ct);

        var now = clock.UtcNow;
        var series = new Show
        {
            Title = input.Title,
            TitleNormalized = normalized,
            Source = SeriesSource.Manual,
            AddedAt = now,
        };
        Apply(series, input);
        series.Tracking = new SeriesTracking
        {
            Status = request.Status,
            StartedAt = request.Status == PersonalStatus.Pending ? null : clock.Today,
            FinishedAt = request.Status == PersonalStatus.Completed ? clock.Today : null,
        };
        series.Genres = await ResolveGenresAsync(db, input.Genres, ct);

        foreach (var group in plan.GroupBy(p => p.Season))
        {
            var season = new Season { Number = group.Key };
            season.Episodes.AddRange(group.Select(p => new Episode
            {
                Number = p.Number,
                Title = p.Title ?? DefaultEpisodeTitle(p.Number),
                AirDate = p.AirDate,
            }));
            series.Seasons.Add(season);
        }

        db.Series.Add(series);
        await db.SaveChangesAsync(ct);
        return series.Id;
    }

    // ===================== Edición =====================

    public async Task UpdateAsync(int seriesId, SeriesInput update, CancellationToken ct = default)
    {
        var input = Validate(update);
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var series = await db.Series.Include(s => s.Genres).ThenInclude(g => g.Genre).FirstOrDefaultAsync(s => s.Id == seriesId, ct)
                     ?? throw new CatalogValidationException("La serie ya no existe.");

        var normalized = TitleNormalizer.Normalize(input.Title);
        if (series.TmdbId is null)
            await EnsureNotDuplicateAsync(db, normalized, input.FirstAirYear, seriesId, ct);

        // Los campos corregidos a mano quedan protegidos frente a futuras actualizaciones externas.
        var locked = new HashSet<string>(series.LockedFields.Split(',', StringSplitOptions.RemoveEmptyEntries));
        void Track(string field, object? oldValue, object? newValue) { if (!Equals(oldValue, newValue)) locked.Add(field); }
        Track(nameof(Show.Title), series.Title, input.Title);
        Track(nameof(Show.OriginalTitle), series.OriginalTitle, input.OriginalTitle);
        Track(nameof(Show.Overview), series.Overview, input.Overview);
        Track(nameof(Show.FirstAirYear), series.FirstAirYear, input.FirstAirYear);
        Track(nameof(Show.LastAirYear), series.LastAirYear, input.LastAirYear);
        Track(nameof(Show.AirStatus), series.AirStatus, input.AirStatus);
        Track(nameof(Show.OriginCountry), series.OriginCountry, input.OriginCountry);
        Track(nameof(Show.OriginalLanguage), series.OriginalLanguage, input.OriginalLanguage);
        Track(nameof(Show.DefaultRuntimeMinutes), series.DefaultRuntimeMinutes, input.DefaultRuntimeMinutes);
        var oldGenres = string.Join('|', series.Genres.Select(g => g.Genre.Name.ToLowerInvariant()).Order());
        var newGenres = string.Join('|', input.Genres.Select(g => g.ToLowerInvariant()).Order());
        if (series.TmdbId is not null) Track(nameof(Show.Genres), oldGenres, newGenres);

        series.Title = input.Title;
        series.TitleNormalized = normalized;
        Apply(series, input);
        series.LockedFields = string.Join(',', locked.Order());

        db.SeriesGenres.RemoveRange(series.Genres);
        series.Genres = await ResolveGenresAsync(db, input.Genres, ct);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Cambia solo la sinopsis (p. ej. traducida) y la deja protegida frente a TMDB y AniList.</summary>
    public async Task SetOverviewAsync(int seriesId, string overview, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var series = await db.Series.FindAsync([seriesId], ct) ?? throw new CatalogValidationException("La serie ya no existe.");
        overview = overview.Trim();
        series.Overview = overview.Length > 5000 ? overview[..5000] : overview;
        var locked = new HashSet<string>(series.LockedFields.Split(',', StringSplitOptions.RemoveEmptyEntries)) { nameof(Show.Overview) };
        series.LockedFields = string.Join(',', locked.Order());
        await db.SaveChangesAsync(ct);
    }

    public async Task<EpisodeBatchResult> LoadEpisodesAsync(EpisodeBatchRequest request, CancellationToken ct = default)
    {
        if (request.SeasonNumber is < 0 or > 999)
            throw new CatalogValidationException("El número de temporada debe estar entre 0 (especiales) y 999.");
        if (request.EpisodeCount is < 1 or > SeasonSpecParser.MaxEpisodesPerSeason)
            throw new CatalogValidationException($"El número de episodios debe estar entre 1 y {SeasonSpecParser.MaxEpisodesPerSeason}.");
        ValidateRuntime(request.RuntimeMinutes);

        var plan = EpisodePlanner.Plan([new SeasonPlan(request.SeasonNumber, request.EpisodeCount)],
            EpisodeListParser.Parse(request.EpisodeTitles));

        await using var db = await contextFactory.CreateDbContextAsync(ct);
        if (!await db.Series.AnyAsync(s => s.Id == request.SeriesId, ct))
            throw new CatalogValidationException("La serie ya no existe.");

        var season = await db.Seasons.Include(s => s.Episodes)
            .FirstOrDefaultAsync(s => s.SeriesId == request.SeriesId && s.Number == request.SeasonNumber, ct);
        if (season is null)
        {
            season = new Season { SeriesId = request.SeriesId, Number = request.SeasonNumber };
            db.Seasons.Add(season);
        }

        int created = 0, updated = 0;
        foreach (var (p, index) in plan.Select((p, i) => (p, i)))
        {
            var date = p.AirDate ?? AirDateSchedule.DateFor(request.FirstAirDate, request.Interval, index);
            var existing = season.Episodes.FirstOrDefault(e => e.Number == p.Number);
            if (existing is null)
            {
                season.Episodes.Add(new Episode
                {
                    Number = p.Number,
                    Title = p.Title ?? DefaultEpisodeTitle(p.Number),
                    AirDate = date,
                    RuntimeMinutes = request.RuntimeMinutes,
                });
                created++;
                continue;
            }

            // Episodio existente: solo se completan datos; el seguimiento personal no se toca.
            var changed = false;
            if (p.Title is not null && (request.OverwriteExisting || IsDefaultTitle(existing)) && existing.Title != p.Title)
            { existing.Title = p.Title; changed = true; }
            if (date is not null && (request.OverwriteExisting || existing.AirDate is null) && existing.AirDate != date)
            { existing.AirDate = date; existing.AirDateProvisional = false; changed = true; }
            if (request.RuntimeMinutes is not null && (request.OverwriteExisting || existing.RuntimeMinutes is null) && existing.RuntimeMinutes != request.RuntimeMinutes)
            { existing.RuntimeMinutes = request.RuntimeMinutes; changed = true; }
            if (changed) updated++;
        }

        // Los episodios por encima del número indicado no se eliminan nunca desde aquí.
        await db.SaveChangesAsync(ct);
        return new EpisodeBatchResult(season.Id, created, updated);
    }

    public async Task UpdateEpisodeAsync(EpisodeUpdate update, CancellationToken ct = default)
    {
        var title = (update.Title ?? "").Trim();
        if (title.Length == 0) throw new CatalogValidationException("El título del episodio no puede estar vacío.");
        if (title.Length > MaxTitleLength) throw new CatalogValidationException($"El título no puede superar {MaxTitleLength} caracteres.");
        ValidateRuntime(update.RuntimeMinutes);

        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var episode = await db.Episodes.FindAsync([update.EpisodeId], ct)
                      ?? throw new CatalogValidationException("El episodio ya no existe.");
        episode.Title = title;
        episode.AirDate = update.AirDate;
        episode.AirDateProvisional = update.AirDate is not null && update.AirDateProvisional;
        episode.RuntimeMinutes = update.RuntimeMinutes;
        episode.Overview = string.IsNullOrWhiteSpace(update.Overview) ? null : update.Overview.Trim();
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Pone una carátula propia (copiada y reducida en la caché; el archivo original no se toca) o, con null, la quita.
    /// La propia queda en LockedFields: TMDB y AniList no la sustituyen. La de TMDB o AniList que tapa se conserva y
    /// vuelve al quitar la propia; si no había, se ve la generada.
    /// </summary>
    public Task SetPosterAsync(int seriesId, string? sourceFile, CancellationToken ct = default) =>
        SetImageAsync(seriesId, sourceFile, backdrop: false, ct);

    /// <summary>
    /// Como <see cref="SetPosterAsync"/>, para el fondo (la imagen ancha del modo cine y de la cabecera de la ficha):
    /// uno propio no lo pisan TMDB ni el banner de AniList, y al quitarlo vuelve el que tapaba.
    /// </summary>
    public Task SetBackdropAsync(int seriesId, string? sourceFile, CancellationToken ct = default) =>
        SetImageAsync(seriesId, sourceFile, backdrop: true, ct);

    private async Task SetImageAsync(int seriesId, string? sourceFile, bool backdrop, CancellationToken ct)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var series = await db.Series.FindAsync([seriesId], ct) ?? throw new CatalogValidationException("La serie ya no existe.");
        var field = backdrop ? nameof(Show.BackdropPath) : nameof(Show.PosterPath);
        var previous = backdrop ? series.BackdropPath : series.PosterPath;
        var locked = new HashSet<string>(series.LockedFields.Split(',', StringSplitOptions.RemoveEmptyEntries));
        var wasCustom = locked.Contains(field);
        var hidden = await HiddenPostersAsync(ct);
        var key = HiddenKey(seriesId, backdrop);
        string? current, discard;

        if (sourceFile is not null)
        {
            current = backdrop ? posters.ImportBackdrop(seriesId, sourceFile) : posters.Import(seriesId, sourceFile);
            locked.Add(field);
            // La de TMDB o AniList se guarda para volver a ella; una propia anterior ya no sirve.
            if (!wasCustom && previous is not null && settings is not null) { hidden[key] = previous; discard = null; }
            else discard = previous;
        }
        else
        {
            if (!wasCustom) return;
            current = hidden.Remove(key, out var restored) && posters.Resolve(restored) is not null ? restored : null;
            locked.Remove(field);
            discard = previous;
        }
        if (backdrop) series.BackdropPath = current;
        else series.PosterPath = current;
        series.LockedFields = string.Join(',', locked.Order());
        await db.SaveChangesAsync(ct);
        if (settings is not null) await settings.Store.SetAsync(HiddenPostersKey, hidden, ct);
        if (discard is not null && discard != current) posters.Delete(discard);
    }

    /// <summary>Clave de la imagen tapada por una propia: el id para la carátula, «fondo-id» para el fondo.</summary>
    private static string HiddenKey(int seriesId, bool backdrop) =>
        (backdrop ? "fondo-" : "") + seriesId.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private async Task<Dictionary<string, string>> HiddenPostersAsync(CancellationToken ct) =>
        settings is null ? [] : await settings.Store.GetAsync<Dictionary<string, string>>(HiddenPostersKey, ct) ?? [];

    /// <summary>Tamaño de la caché de carátulas y cuántas imágenes ya no usa ninguna serie.</summary>
    public async Task<(int Files, long Bytes, int Unused)> GetPosterCacheAsync(CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var used = await UsedImagesAsync(db, ct);
        var files = posters.ListFiles();
        return (files.Count, files.Sum(f => f.Length), files.Count(f => !used.Contains(f.Name)));
    }

    /// <summary>Elimina de la caché las carátulas que no usa ninguna serie. Nunca toca imágenes fuera de la caché.</summary>
    public async Task<int> CleanPosterCacheAsync(CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var used = await UsedImagesAsync(db, ct);
        var removed = 0;
        foreach (var f in posters.ListFiles().Where(f => !used.Contains(f.Name)))
        {
            posters.Delete(f.Name);
            removed++;
        }
        return removed;
    }

    private async Task<HashSet<string>> UsedImagesAsync(SeriesDbContext db, CancellationToken ct)
    {
        var rows = await db.Series.Select(s => new { s.PosterPath, s.BackdropPath }).ToListAsync(ct);
        var used = rows.SelectMany(r => new[] { r.PosterPath, r.BackdropPath }).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        used.UnionWith((await HiddenPostersAsync(ct)).Values); // las tapadas por una propia vuelven al quitarla
        return used;
    }

    // ===================== Borrado =====================

    /// <summary>
    /// Elimina la serie con sus temporadas, episodios, seguimiento e historial. Solo debe llamarse tras
    /// la confirmación explícita del usuario. Los archivos de vídeo del disco no se tocan.
    /// </summary>
    public async Task DeleteAsync(int seriesId, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var episodeIds = db.Episodes.Where(e => e.Season.SeriesId == seriesId).Select(e => e.Id);
        await db.WatchEvents.Where(w => episodeIds.Contains(w.EpisodeId)).ExecuteDeleteAsync(ct);
        await db.PlaybackSessions.Where(p => episodeIds.Contains(p.EpisodeId)).ExecuteDeleteAsync(ct);
        await db.EpisodeTracking.Where(t => episodeIds.Contains(t.EpisodeId)).ExecuteDeleteAsync(ct);
        await db.MediaFiles.Where(f => f.SuggestedEpisodeId != null && episodeIds.Contains(f.SuggestedEpisodeId.Value))
            .ExecuteUpdateAsync(u => u.SetProperty(f => f.SuggestedEpisodeId, (int?)null), ct);
        var images = await db.Series.Where(s => s.Id == seriesId).Select(s => new { s.PosterPath, s.BackdropPath }).FirstOrDefaultAsync(ct);
        await db.Series.Where(s => s.Id == seriesId).ExecuteDeleteAsync(ct);

        await tx.CommitAsync(ct);
        if (images?.PosterPath is { } poster) posters.Delete(poster);
        if (images?.BackdropPath is { } backdrop) posters.Delete(backdrop);
        var hidden = await HiddenPostersAsync(ct);
        var changed = false;
        foreach (var key in new[] { HiddenKey(seriesId, false), HiddenKey(seriesId, true) })
            if (hidden.Remove(key, out var covered)) { posters.Delete(covered); changed = true; }
        if (changed) await settings!.Store.SetAsync(HiddenPostersKey, hidden, ct);
    }

    // ===================== Auxiliares =====================

    public static string DefaultEpisodeTitle(int number) => $"Episodio {number}";

    internal static bool IsDefaultTitle(Episode e) => e.Title == DefaultEpisodeTitle(e.Number) || string.IsNullOrWhiteSpace(e.Title);

    private SeriesInput Validate(SeriesInput input)
    {
        static string? Clean(string? v, int max, string field)
        {
            if (string.IsNullOrWhiteSpace(v)) return null;
            v = v.Trim();
            if (v.Length > max) throw new CatalogValidationException($"{field} no puede superar {max} caracteres.");
            return v;
        }

        var title = Clean(input.Title, MaxTitleLength, "El título")
                    ?? throw new CatalogValidationException("El título es obligatorio.");
        var maxYear = clock.Today.Year + 10;
        if (input.FirstAirYear is { } y0 && (y0 < 1900 || y0 > maxYear))
            throw new CatalogValidationException($"El año de inicio debe estar entre 1900 y {maxYear}.");
        if (input.LastAirYear is { } y1 && (y1 < 1900 || y1 > maxYear))
            throw new CatalogValidationException($"El año de finalización debe estar entre 1900 y {maxYear}.");
        if (input.FirstAirYear is { } a && input.LastAirYear is { } b && b < a)
            throw new CatalogValidationException("El año de finalización no puede ser anterior al de inicio.");
        ValidateRuntime(input.DefaultRuntimeMinutes);

        var genres = (input.Genres ?? []).Select(g => g.Trim()).Where(g => g.Length > 0)
            .Select(g => g.Length > 100 ? throw new CatalogValidationException("Un género no puede superar 100 caracteres.") : g)
            .DistinctBy(g => g.ToLowerInvariant()).ToList();

        return input with
        {
            Title = title,
            OriginalTitle = Clean(input.OriginalTitle, MaxTitleLength, "El título original"),
            OriginCountry = Clean(input.OriginCountry, 100, "El país"),
            OriginalLanguage = Clean(input.OriginalLanguage, 100, "El idioma"),
            Overview = Clean(input.Overview, 5000, "La sinopsis"),
            Genres = genres,
        };
    }

    internal static void ValidateRuntime(int? minutes)
    {
        if (minutes is { } m && (m < 1 || m > 1000))
            throw new CatalogValidationException("La duración debe estar entre 1 y 1000 minutos.");
    }

    private static void Apply(Show series, SeriesInput input)
    {
        series.OriginalTitle = input.OriginalTitle;
        series.Overview = input.Overview;
        series.FirstAirYear = input.FirstAirYear;
        series.LastAirYear = input.LastAirYear;
        series.OriginCountry = input.OriginCountry;
        series.OriginalLanguage = input.OriginalLanguage;
        series.AirStatus = input.AirStatus;
        series.DefaultRuntimeMinutes = input.DefaultRuntimeMinutes;
    }

    internal static async Task EnsureNotDuplicateAsync(SeriesDbContext db, string normalized, int? year, int? excludeId, CancellationToken ct)
    {
        var existing = await db.Series
            .Where(s => s.TitleNormalized == normalized && s.FirstAirYear == year && s.Id != (excludeId ?? 0))
            .Select(s => new { s.Id, s.Title })
            .FirstOrDefaultAsync(ct);
        if (existing is not null)
            throw new DuplicateSeriesException(
                $"Ya tienes «{existing.Title}»{(year is null ? "" : $" ({year})")} en el catálogo. Si es otra serie con el mismo nombre, indica su año de inicio.",
                existing.Id);
    }

    internal static async Task<List<SeriesGenre>> ResolveGenresAsync(SeriesDbContext db, IReadOnlyList<string> names, CancellationToken ct)
    {
        var result = new List<SeriesGenre>();
        foreach (var name in names)
        {
            var genre = await db.Genres.FirstOrDefaultAsync(g => g.Name == name, ct) // NOCASE en la columna
                        ?? db.Genres.Local.FirstOrDefault(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase))
                        ?? db.Genres.Add(new Genre { Name = name }).Entity;
            result.Add(new SeriesGenre { Genre = genre });
        }
        return result;
    }
}

/// <summary>Cuándo una serie se trata como anime (para el filtro del catálogo y el enlace con AniList, D-05).</summary>
public static class AnimeRules
{
    private static readonly string[] AnimationGenres = ["animación", "animacion", "animation", "anime"];

    /// <summary>Producida en Japón y con género de animación (como la clasifica TMDB).</summary>
    public static bool IsAnime(string? originCountry, IEnumerable<string> genres) =>
        string.Equals(originCountry, "JP", StringComparison.OrdinalIgnoreCase)
        && genres.Any(g => AnimationGenres.Contains(g.Trim().ToLowerInvariant()));
}
