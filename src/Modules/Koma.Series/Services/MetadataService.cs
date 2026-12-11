using Koma.Contracts.Series;
using Koma.Core;
using Koma.Core.Text;
using Koma.Data.Secrets;
using Koma.Metadata;
using Koma.Metadata.Tmdb;
using Koma.Net;
using Koma.Series.Catalog;
using Koma.Series.Domain;
using Koma.Series.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Koma.Series.Services;

/// <summary>
/// Metadatos de TMDB (D-05: TMDB para las series que no son anime): buscar, importar series nuevas, completar series
/// creadas a mano y actualizar. El cliente es el de Koma.Metadata (red de la app, ritmo de 20/s y reintentos los pone
/// la red); los textos que falten se completan con los idiomas siguientes (es-ES → es-MX → en-US). Reglas:
/// - Todo se descarga antes de tocar la base de datos y se aplica en una transacción: si falla la red,
///   no cambia nada y los datos guardados siguen disponibles.
/// - Nunca se borran episodios ni seguimiento: si TMDB retira un episodio, queda marcado como huérfano.
/// - Los campos corregidos a mano (LockedFields) no se sobrescriben.
/// - En episodios creados a mano solo se completan los datos que faltan.
/// </summary>
public sealed class MetadataService(
    TmdbClient client,
    ISecretStore secrets,
    SeriesSettings settings,
    IDbContextFactory<SeriesDbContext> contextFactory,
    PosterStore posters,
    IClock clock,
    ILogger<MetadataService> logger)
{
    /// <summary>Nombre de la clave de TMDB en secrets.bin.</summary>
    public const string KeyName = SecretNames.Tmdb;

    public const string Attribution = "Este producto usa la API de TMDB, pero no está respaldado ni certificado por TMDB.";

    private const int MaxSeasons = 100;
    private const int MaxEpisodesPerSeason = 2000;

    // ===================== Configuración =====================

    public bool IsConfigured => !string.IsNullOrEmpty(secrets.Get(KeyName));

    /// <summary>Comprueba la clave con TMDB y, si es válida, la guarda cifrada.</summary>
    public async Task SaveKeyAsync(string key, CancellationToken ct = default)
    {
        key = (key ?? "").Trim();
        if (!TmdbClient.LooksLikeKey(key))
            throw new CatalogValidationException("La clave no tiene un formato válido. Copia la «Clave de la API» o el «Token de acceso de lectura» desde themoviedb.org › Ajustes › API.");
        try
        {
            await client.ValidateKeyAsync(key, ct);
        }
        catch (MetadataException ex) when (ex.Kind == MetadataErrorKind.InvalidKey)
        {
            throw new MetadataException(TmdbClient.Provider, MetadataErrorKind.InvalidKey,
                "TMDB no acepta esta clave. Comprueba que la has copiado completa, sin espacios, desde themoviedb.org › Ajustes › API.", ex);
        }
        secrets.Set(KeyName, key);
    }

    public void ClearKey() => secrets.Set(KeyName, null);

    private string Key => secrets.Get(KeyName) ?? throw new MetadataException(TmdbClient.Provider, MetadataErrorKind.NoKey, "Configura tu clave de TMDB en Ajustes › TMDB.");

    // ===================== Búsqueda =====================

    public async Task<IReadOnlyList<TmdbCandidate>> SearchAsync(string query, int? year, CancellationToken ct = default)
    {
        query = (query ?? "").Trim();
        if (query.Length == 0) throw new CatalogValidationException("Escribe el título de la serie que quieres buscar.");
        if (query.Length > 200) throw new CatalogValidationException("La búsqueda es demasiado larga.");
        var key = Key;
        var language = (await settings.GetTmdbSettingsAsync(ct)).Language;
        var results = await client.SearchAsync(key, query, year, language, ct);

        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var ids = results.Select(r => r.Id).ToList();
        var existing = await db.Series.Where(s => s.TmdbId != null && ids.Contains(s.TmdbId.Value))
            .ToDictionaryAsync(s => s.TmdbId!.Value, s => s.Id, ct);

        return results.Where(r => !string.IsNullOrWhiteSpace(r.Name)).Select(r => new TmdbCandidate(
            r.Id, r.Name!.Trim(), MetadataText.Clean(r.OriginalName, 300), MetadataText.Date(r.FirstAirDate)?.Year,
            MetadataText.Clean(r.Overview, 5000), TmdbClient.IsValidImagePath(r.PosterPath) ? r.PosterPath : null,
            r.OriginCountry?.FirstOrDefault(), existing.TryGetValue(r.Id, out var id) ? id : null)).ToList();
    }

    // ===================== Importar, completar y actualizar =====================

    /// <summary>Crea una serie nueva desde TMDB. Si ya existe (por TMDB o por título y año), lanza DuplicateSeriesException.</summary>
    public async Task<MetadataResult> ImportAsync(int tmdbId, PersonalStatus status, CancellationToken ct = default)
    {
        await using (var check = await contextFactory.CreateDbContextAsync(ct))
        {
            if (await check.Series.Where(s => s.TmdbId == tmdbId).Select(s => new { s.Id, s.Title }).FirstOrDefaultAsync(ct) is { } dup)
                throw new DuplicateSeriesException($"«{dup.Title}» ya está en tu catálogo.", dup.Id);
        }

        var data = await DownloadAsync(tmdbId, NetPriority.Interactive, ct);
        await using var db = await contextFactory.CreateDbContextAsync(ct);

        var title = MetadataText.Clean(data.Series.Name, CatalogService.MaxTitleLength) ?? $"Serie {tmdbId}";
        var year = MetadataText.Date(data.Series.FirstAirDate)?.Year;
        var normalized = TitleNormalizer.Normalize(title);
        var manual = await db.Series.Where(s => s.TmdbId == null && s.TitleNormalized == normalized && (year == null || s.FirstAirYear == null || s.FirstAirYear == year))
            .Select(s => new { s.Id, s.Title }).FirstOrDefaultAsync(ct);
        if (manual is not null)
            throw new DuplicateSeriesException($"Ya tienes «{manual.Title}» creada a mano. Puedes completarla con estos datos de TMDB en lugar de crear otra.", manual.Id);

        var series = new Show
        {
            Title = title,
            TitleNormalized = normalized,
            Source = SeriesSource.Tmdb,
            AddedAt = clock.UtcNow,
            Tracking = new SeriesTracking
            {
                Status = status,
                StartedAt = status == PersonalStatus.Pending ? null : clock.Today,
                FinishedAt = status == PersonalStatus.Completed ? clock.Today : null,
            },
        };
        db.Series.Add(series);
        return await ApplyAsync(db, series, data, created: true, ct);
    }

    /// <summary>Vincula una serie creada a mano con TMDB y completa sus datos. Conserva el seguimiento y los archivos.</summary>
    public async Task<MetadataResult> LinkAsync(int seriesId, int tmdbId, CancellationToken ct = default)
    {
        await using (var check = await contextFactory.CreateDbContextAsync(ct))
        {
            if (await check.Series.Where(s => s.TmdbId == tmdbId && s.Id != seriesId).Select(s => new { s.Id, s.Title }).FirstOrDefaultAsync(ct) is { } dup)
                throw new DuplicateSeriesException($"Esa serie de TMDB ya está vinculada a «{dup.Title}».", dup.Id);
        }
        var data = await DownloadAsync(tmdbId, NetPriority.Interactive, ct);
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var series = await LoadForUpdateAsync(db, seriesId, ct);
        return await ApplyAsync(db, series, data, created: false, ct);
    }

    /// <summary>Vuelve a descargar los datos de una serie vinculada.</summary>
    public async Task<MetadataResult> RefreshAsync(int seriesId, CancellationToken ct = default) => await RefreshAsync(seriesId, NetPriority.Interactive, ct);

    private async Task<MetadataResult> RefreshAsync(int seriesId, NetPriority priority, CancellationToken ct)
    {
        int tmdbId;
        await using (var check = await contextFactory.CreateDbContextAsync(ct))
        {
            tmdbId = await check.Series.Where(s => s.Id == seriesId).Select(s => s.TmdbId).FirstOrDefaultAsync(ct)
                     ?? throw new CatalogValidationException("Esta serie no está vinculada con TMDB.");
        }
        var data = await DownloadAsync(tmdbId, priority, ct);
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var series = await LoadForUpdateAsync(db, seriesId, ct);
        return await ApplyAsync(db, series, data, created: false, ct);
    }

    /// <summary>Actualiza todas las series vinculadas, una a una. Un fallo en una no detiene las demás.</summary>
    public async Task<RefreshAllResult> RefreshAllAsync(IProgress<(int Done, int Total)>? progress = null, CancellationToken ct = default)
    {
        List<int> ids;
        await using (var db = await contextFactory.CreateDbContextAsync(ct))
            ids = await db.Series.Where(s => s.TmdbId != null).OrderBy(s => s.Id).Select(s => s.Id).ToListAsync(ct);

        int ok = 0, failed = 0;
        for (var i = 0; i < ids.Count; i++)
        {
            try
            {
                await RefreshAsync(ids[i], NetPriority.Background, ct);
                ok++;
            }
            catch (MetadataException ex) when (ex.Kind is MetadataErrorKind.Offline or MetadataErrorKind.InvalidKey or MetadataErrorKind.NoKey)
            {
                throw; // no tiene sentido seguir
            }
            catch (Exception ex) when (ex is MetadataException or ValidationException)
            {
                logger.LogWarning("No se pudo actualizar la serie {SeriesId}: {Error}", ids[i], ex.Message);
                failed++;
            }
            progress?.Report((i + 1, ids.Count));
        }
        return new RefreshAllResult(ok, failed);
    }

    // ===================== Descarga =====================

    private sealed record Downloaded(TmdbSeries Series, IReadOnlyList<TmdbSeason> Seasons, byte[]? Poster, byte[]? Backdrop);

    private async Task<Downloaded> DownloadAsync(int tmdbId, NetPriority priority, CancellationToken ct)
    {
        var key = Key;
        var language = (await settings.GetTmdbSettingsAsync(ct)).Language;
        var series = await client.GetSeriesLocalizedAsync(key, tmdbId, language, priority, ct);

        var seasons = new List<TmdbSeason>();
        foreach (var summary in (series.Seasons ?? []).Where(s => s.SeasonNumber is >= 0 and <= 999).OrderBy(s => s.SeasonNumber).Take(MaxSeasons))
        {
            try
            {
                seasons.Add(await client.GetSeasonLocalizedAsync(key, tmdbId, summary.SeasonNumber, language, priority, ct));
            }
            catch (MetadataException ex) when (ex.Kind == MetadataErrorKind.NotFound)
            {
                // Temporada anunciada sin datos todavía: se omite.
            }
        }

        // Las imágenes no son imprescindibles: si fallan, se importan los datos igualmente.
        async Task<byte[]?> Image(string? path, string size)
        {
            if (!TmdbClient.IsValidImagePath(path)) return null;
            try { return await client.GetImageAsync(path!, size, priority, ct); }
            catch (Exception ex) when (ex is MetadataException or InvalidOperationException)
            {
                logger.LogWarning("No se pudo descargar una imagen de TMDB: {Error}", ex.Message);
                return null;
            }
        }

        return new Downloaded(series, seasons, await Image(series.PosterPath, "w500"), await Image(series.BackdropPath, "w1280"));
    }

    // ===================== Aplicar =====================

    private static async Task<Show> LoadForUpdateAsync(SeriesDbContext db, int seriesId, CancellationToken ct) =>
        await db.Series.AsSplitQuery()
            .Include(s => s.Genres).ThenInclude(g => g.Genre)
            .Include(s => s.Seasons).ThenInclude(se => se.Episodes)
            .FirstOrDefaultAsync(s => s.Id == seriesId, ct)
        ?? throw new CatalogValidationException("La serie ya no existe.");

    private async Task<MetadataResult> ApplyAsync(SeriesDbContext db, Show series, Downloaded data, bool created, CancellationToken ct)
    {
        var t = data.Series;
        var locked = new HashSet<string>(series.LockedFields.Split(',', StringSplitOptions.RemoveEmptyEntries));
        bool Free(string field) => !locked.Contains(field);

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // ---- Serie ----
        series.TmdbId = t.Id;
        if (Free(nameof(Show.Title)) && MetadataText.Clean(t.Name, CatalogService.MaxTitleLength) is { } title)
        {
            series.Title = title;
            series.TitleNormalized = TitleNormalizer.Normalize(title);
        }
        if (Free(nameof(Show.OriginalTitle)) && MetadataText.Clean(t.OriginalName, CatalogService.MaxTitleLength) is { } original) series.OriginalTitle = original;
        if (Free(nameof(Show.Overview)) && MetadataText.Clean(t.Overview, 5000) is { } overview) series.Overview = overview;
        if (Free(nameof(Show.FirstAirYear)) && MetadataText.Date(t.FirstAirDate) is { } first) series.FirstAirYear = first.Year;
        var airStatus = MapStatus(t.Status);
        if (Free(nameof(Show.AirStatus)) && airStatus != AirStatus.Unknown) series.AirStatus = airStatus;
        if (Free(nameof(Show.LastAirYear)) && airStatus is AirStatus.Ended or AirStatus.Canceled && MetadataText.Date(t.LastAirDate) is { } last)
            series.LastAirYear = last.Year;
        if (Free(nameof(Show.OriginCountry)) && t.OriginCountry?.FirstOrDefault() is { Length: > 0 } country) series.OriginCountry = country;
        if (Free(nameof(Show.OriginalLanguage)) && MetadataText.Clean(t.OriginalLanguage, 100) is { } lang) series.OriginalLanguage = lang;

        if (Free(nameof(Show.Genres)) && t.Genres is { Count: > 0 })
        {
            db.SeriesGenres.RemoveRange(series.Genres);
            series.Genres = [];
            foreach (var g in t.Genres.Where(g => !string.IsNullOrWhiteSpace(g.Name)).DistinctBy(g => g.Name!.Trim().ToLowerInvariant()))
            {
                var name = g.Name!.Trim();
                var genre = await db.Genres.FirstOrDefaultAsync(x => x.TmdbId == g.Id || x.Name == name, ct)
                            ?? db.Genres.Local.FirstOrDefault(x => x.TmdbId == g.Id || string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
                            ?? db.Genres.Add(new Genre { Name = name }).Entity;
                genre.TmdbId ??= g.Id;
                series.Genres.Add(new SeriesGenre { Genre = genre });
            }
        }

        // ---- Temporadas y episodios ----
        int seasonsAdded = 0, added = 0, updated = 0;
        var seen = new HashSet<int>();
        foreach (var ts in data.Seasons)
        {
            var season = series.Seasons.FirstOrDefault(s => s.Number == ts.SeasonNumber);
            if (season is null)
            {
                season = new Season { Number = ts.SeasonNumber };
                series.Seasons.Add(season);
                seasonsAdded++;
            }
            if (MetadataText.Clean(ts.Name, 200) is { } seasonName) season.Name = seasonName;
            season.AirDate = MetadataText.Date(ts.AirDate) ?? season.AirDate;

            foreach (var te in (ts.Episodes ?? []).Where(e => e.EpisodeNumber is >= 0 and <= 9999).DistinctBy(e => e.EpisodeNumber).Take(MaxEpisodesPerSeason))
            {
                seen.Add(te.Id);
                var episode = series.Seasons.SelectMany(s => s.Episodes).FirstOrDefault(e => e.TmdbId == te.Id)
                              ?? season.Episodes.FirstOrDefault(e => e.Number == te.EpisodeNumber); // mismo número: se reutiliza (no puede haber dos)
                var name = MetadataText.Clean(te.Name, CatalogService.MaxTitleLength);
                var date = MetadataText.Date(te.AirDate);
                var runtime = te.Runtime is > 0 and <= 1000 ? te.Runtime : null;
                var overviewText = MetadataText.Clean(te.Overview, 5000);

                if (episode is null)
                {
                    season.Episodes.Add(new Episode
                    {
                        Number = te.EpisodeNumber,
                        Title = name ?? CatalogService.DefaultEpisodeTitle(te.EpisodeNumber),
                        Overview = overviewText,
                        AirDate = date,
                        RuntimeMinutes = runtime,
                        TmdbId = te.Id,
                    });
                    added++;
                    continue;
                }

                var fromTmdb = episode.TmdbId is not null; // ya venía de TMDB: se actualiza; si era manual, solo se completa
                var before = (episode.Title, episode.Overview, episode.AirDate, episode.RuntimeMinutes, episode.IsOrphaned, episode.TmdbId);
                episode.TmdbId = te.Id;
                episode.IsOrphaned = false;
                if (name is not null && (fromTmdb || CatalogService.IsDefaultTitle(episode))) episode.Title = name;
                if (overviewText is not null && (fromTmdb || episode.Overview is null)) episode.Overview = overviewText;
                if (date is not null && (fromTmdb || episode.AirDate is null)) { episode.AirDate = date; episode.AirDateProvisional = false; }
                if (runtime is not null && (fromTmdb || episode.RuntimeMinutes is null)) episode.RuntimeMinutes = runtime;
                if (before != (episode.Title, episode.Overview, episode.AirDate, episode.RuntimeMinutes, episode.IsOrphaned, episode.TmdbId)) updated++;
            }
        }

        // Episodios que venían de TMDB y ya no figuran: se conservan (con su seguimiento) marcados como huérfanos.
        var orphaned = 0;
        foreach (var e in series.Seasons.SelectMany(s => s.Episodes).Where(e => e.TmdbId is not null && !seen.Contains(e.TmdbId.Value) && !e.IsOrphaned))
        {
            e.IsOrphaned = true;
            orphaned++;
        }

        // Duración habitual: solo si no hay una (la que el usuario puso tiene prioridad).
        if (series.DefaultRuntimeMinutes is null && Free(nameof(Show.DefaultRuntimeMinutes)))
        {
            var runtimes = (t.EpisodeRunTime ?? []).Where(r => r is > 0 and <= 1000).ToList();
            if (runtimes.Count == 0)
                runtimes = series.Seasons.SelectMany(s => s.Episodes).Where(e => e.RuntimeMinutes is not null).Select(e => e.RuntimeMinutes!.Value).ToList();
            if (runtimes.Count > 0) series.DefaultRuntimeMinutes = runtimes.Order().ElementAt(runtimes.Count / 2);
        }

        series.MetadataUpdatedAt = clock.UtcNow;
        series.LockedFields = string.Join(',', locked.Order());
        await db.SaveChangesAsync(ct); // asigna el Id de una serie nueva

        // ---- Imágenes (en la caché, fuera de la base de datos) ----
        var oldFiles = new List<string>();
        var images = false;
        if (Free(nameof(Show.PosterPath)) && data.Poster is not null && TmdbClient.IsValidImagePath(t.PosterPath))
            images |= SaveImage($"tmdb-{series.Id}-{Path.GetFileName(t.PosterPath)}", data.Poster, series.PosterPath, v => series.PosterPath = v, oldFiles);
        // Un fondo propio («Cambiar fondo…») no lo pisa TMDB.
        if (Free(nameof(Show.BackdropPath)) && data.Backdrop is not null && TmdbClient.IsValidImagePath(t.BackdropPath))
            images |= SaveImage($"tmdbfondo-{series.Id}-{Path.GetFileName(t.BackdropPath)}", data.Backdrop, series.BackdropPath, v => series.BackdropPath = v, oldFiles);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        foreach (var f in oldFiles) posters.Delete(f);
        return new MetadataResult(series.Id, created, seasonsAdded, added, updated, orphaned, images, ExternalIdRecord.Tmdb(series.Id, t.Id));
    }

    private bool SaveImage(string name, byte[] data, string? current, Action<string> assign, List<string> oldFiles)
    {
        if (current == name && posters.Resolve(name) is not null) return false; // ya está en la caché
        try
        {
            posters.SaveDownloaded(name, data);
            if (current is not null && current != name) oldFiles.Add(current);
            assign(name);
            return true;
        }
        catch (Exception ex) when (ex is CatalogValidationException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("No se pudo guardar una imagen de TMDB: {Error}", ex.Message);
            return false;
        }
    }

    internal static AirStatus MapStatus(string? status) => status switch
    {
        "Returning Series" or "In Production" or "Pilot" => AirStatus.Airing,
        "Ended" => AirStatus.Ended,
        "Canceled" or "Cancelled" => AirStatus.Canceled,
        _ => AirStatus.Unknown,
    };
}
