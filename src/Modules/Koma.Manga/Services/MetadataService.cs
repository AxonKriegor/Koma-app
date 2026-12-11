using System.Security.Cryptography;
using System.Text;
using Koma.Core;
using Koma.Core.Text;
using Koma.Manga.Catalog;
using Koma.Manga.Domain;
using Koma.Manga.Persistence;
using Koma.Manga.Sources;
using Koma.Metadata.AniList;
using Koma.Metadata.MangaDex;
using Koma.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using KomaMetadataException = Koma.Metadata.MetadataException;

namespace Koma.Manga.Services;

/// <summary>Resultado de buscar los datos de una serie.</summary>
public sealed record MetadataOutcome(bool Found, string Message, AniListMedia? Media = null, bool Volumes = false, string? SynopsisLanguage = null);

/// <summary>Resultado de completar los datos de la biblioteca en lote.</summary>
public sealed record MetadataBatchResult(int Done, int Found, int NotFound, IReadOnlyList<string> Problems, bool Stopped = false);

/// <summary>Fallo al pedir los metadatos (red, límite del servicio o respuesta inesperada), con el mensaje en español.</summary>
public sealed class MetadataException(string message, bool network = false) : Exception(message)
{
    /// <summary>Problema de red o del servicio (no de la serie): en lote, varios seguidos detienen la tarea.</summary>
    public bool IsNetwork { get; } = network;
}

/// <summary>
/// Metadatos externos, solo informativos: puntuación, años, portada en alta calidad y sinopsis de AniList y tomos
/// oficiales y sinopsis en español de MangaDex. Usa los clientes comunes de
/// Koma.Metadata (<see cref="AniListClient"/>, que respeta el cupo de 30 por minuto y sus cabeceras de límite, y
/// <see cref="MangaDexClient"/>), que van por la red de la app (anti-SSRF, User-Agent propio). La regla para elegir la
/// obra tiene en cuenta el país según el tipo, las novelas y el año.
/// </summary>
public sealed class MetadataService(IDbContextFactory<MangaDbContext> contextFactory, AniListClient aniList, MangaDexClient mangaDex,
    IFetcherProvider network, MangaPaths paths, IClock clock, ILogger<MetadataService> logger)
{
    /// <summary>Portadas del CDN de AniList: aparte de la API, para que no gasten su cupo ni esperen su turno.</summary>
    public const string AniListImagesNet = Koma.Metadata.MetadataNetworks.AniListImages;

    /// <summary>Parecido mínimo de títulos para aceptar una obra de AniList sin preguntar.</summary>
    public const double MinSimilarity = AniListClient.MinSimilarity;

    // ===================================================================== AniList

    /// <summary>Busca en AniList (tipo MANGA, por parecido). Una petición.</summary>
    public async Task<IReadOnlyList<AniListMedia>> SearchAniListAsync(string text, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default)
    {
        try
        {
            return await aniList.SearchAsync(text, AniListMediaType.Manga, priority, ct);
        }
        catch (KomaMetadataException e)
        {
            throw new MetadataException(e.Message, e.IsNetwork);
        }
    }

    /// <summary>
    /// La obra que mejor encaja con la serie: el mayor parecido de títulos (<see cref="UnificationService.Similarity"/> entre
    /// cualquiera de los suyos y cualquiera de los de la serie), con pequeños ajustes: el año entre paréntesis del título,
    /// el país según el tipo (manhwa → Corea, manhua → China), las novelas penalizadas si la serie no lo es y, a igualdad,
    /// el orden de AniList. null si ninguna llega a <see cref="MinSimilarity"/>.
    /// </summary>
    public static AniListMatch? PickBest(IReadOnlyList<AniListMedia> candidates, IReadOnlyList<string> seriesTitles, MangaType type = MangaType.Unknown, int? year = null)
    {
        var mine = seriesTitles.Select(TitleNormalizer.Normalize).Where(t => t.Length > 0).Distinct().ToList();
        AniListMatch? best = null;
        for (var i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            var similarity = 0.0;
            foreach (var t in c.Titles.Select(TitleNormalizer.Normalize).Where(t => t.Length > 0))
                foreach (var m in mine)
                    similarity = Math.Max(similarity, UnificationService.Similarity(m, t));
            if (similarity < MinSimilarity) continue;
            var score = similarity - i * 0.005;
            if (year is { } y && c.YearStart is { } start) score += Math.Abs(start - y) <= 1 ? 0.1 : -0.05;
            var country = type switch { MangaType.Manhwa => "KR", MangaType.Manhua => "CN", MangaType.Manga => "JP", _ => null };
            if (country is not null && c.Country is not null) score += c.Country == country ? 0.05 : -0.05;
            if (type == MangaType.Novel) score += c.Format == "NOVEL" ? 0.1 : -0.1;
            else if (c.Format == "NOVEL") score -= 0.3;
            if (c.Format == "ONE_SHOT" && type != MangaType.OneShot) score -= 0.05;
            if (best is null || score > best.Score) best = new AniListMatch(c, score, similarity);
        }
        return best;
    }

    // ===================================================================== MangaDex

    /// <summary>Lo que aporta MangaDex: su id, la descripción en español (si la hay) o en inglés y los tomos.</summary>
    public sealed record MangaDexInfo(string Id, string? Spanish, string? English, string? VolumeMap);

    /// <summary>Tomos del agregado en el formato de <see cref="VolumeMapJson"/> (null si no hay ningún tomo numerado).</summary>
    public static string? VolumeMapOf(MangaDexAggregate? aggregate) => aggregate is null ? null
        : VolumeMapJson.Serialize(aggregate.Volumes.Select(v => new VolumeMapJson.Entry(v.Volume ?? VolumeMapJson.NoVolume, [.. v.Chapters.Select(c => c.Text)])));

    /// <summary>
    /// La obra en MangaDex: la propia si la serie es de MangaDex; si no, la búsqueda por título, quedándose con la que
    /// enlaza a la misma obra de AniList o, sin enlace, con un título igual. Después, sus tomos. Hasta tres peticiones.
    /// </summary>
    public async Task<MangaDexInfo?> MangaDexAsync(string sourceId, string sourceKey, IReadOnlyList<string> titles, int? aniListId, NetPriority priority, CancellationToken ct)
    {
        try
        {
            var manga = sourceId == SourceCatalog.MangaDex && Guid.TryParse(sourceKey, out _)
                ? await mangaDex.GetMangaAsync(sourceKey, priority, ct)
                : await mangaDex.FindAsync(titles, aniListId, priority, ct);
            if (manga is null) return null;
            var aggregate = await mangaDex.GetAggregateAsync(manga.Id, null, priority, ct);
            return new MangaDexInfo(manga.Id, manga.Spanish, manga.English, VolumeMapOf(aggregate));
        }
        catch (KomaMetadataException e)
        {
            throw new MetadataException(e.Message, e.IsNetwork);
        }
    }

    // ===================================================================== una serie

    private sealed record SeriesKey(int Id, string Title, string? AltTitles, MangaType Type, string SourceId, string SourceKey);

    private async Task<SeriesKey> SeriesAsync(int seriesId, CancellationToken ct)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        return await db.Series.AsNoTracking().Where(s => s.Id == seriesId)
                   .Select(s => new SeriesKey(s.Id, s.Title, s.AltTitles, s.Type, s.SourceId, s.SourceKey)).FirstOrDefaultAsync(ct)
               ?? throw new MetadataException("La serie ya no está en la biblioteca.");
    }

    /// <summary>Busca en AniList con el título y, si no encaja, con los alternativos (como mucho tres búsquedas).</summary>
    public async Task<AniListMatch?> FindAniListAsync(string title, string? altTitles, MangaType type, NetPriority priority, CancellationToken ct)
    {
        var titles = MetadataText.SeriesTitles(title, altTitles);
        var year = MetadataText.SplitYear(title).Year;
        var all = new List<AniListMedia>();
        AniListMatch? best = null;
        foreach (var t in titles.Take(3))
        {
            var found = await SearchAniListAsync(t, priority, ct);
            all.AddRange(found.Where(f => all.All(a => a.Id != f.Id)));
            best = PickBest(all, titles, type, year);
            if (best is { Similarity: >= 0.95 }) break;
        }
        return best;
    }

    /// <summary>«Buscar datos en AniList»: AniList y MangaDex para una serie, y se guarda lo encontrado.</summary>
    public async Task<MetadataOutcome> LookupAsync(int seriesId, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default)
    {
        var s = await SeriesAsync(seriesId, ct);
        var match = await FindAniListAsync(s.Title, s.AltTitles, s.Type, priority, ct);
        return await SaveAsync(s, match?.Media, keepAniList: match is null, priority, ct);
    }

    /// <summary>Candidatos para «Elegir otra coincidencia…» (una búsqueda), ordenados por parecido con la serie.</summary>
    public async Task<IReadOnlyList<(AniListMedia Media, double Similarity)>> CandidatesAsync(int seriesId, string? text = null, CancellationToken ct = default)
    {
        var s = await SeriesAsync(seriesId, ct);
        var titles = MetadataText.SeriesTitles(s.Title, s.AltTitles);
        var found = await SearchAniListAsync(string.IsNullOrWhiteSpace(text) ? titles[0] : text, NetPriority.Interactive, ct);
        var mine = titles.Select(TitleNormalizer.Normalize).ToList();
        return found.Select((m, i) => (m, Sim: m.Titles.Select(TitleNormalizer.Normalize).SelectMany(t => mine.Select(x => UnificationService.Similarity(x, t))).DefaultIfEmpty(0).Max(), i))
            .OrderByDescending(x => x.Sim).ThenBy(x => x.i).Select(x => (x.m, x.Sim)).ToList();
    }

    /// <summary>Guarda la obra elegida a mano por su id de AniList (y vuelve a buscar en MangaDex con ella).</summary>
    public async Task<MetadataOutcome> ApplyAsync(int seriesId, int aniListId, CancellationToken ct = default)
    {
        AniListMedia? media;
        try { media = await aniList.GetAsync(aniListId, NetPriority.Interactive, ct); }
        catch (KomaMetadataException e) { throw new MetadataException(e.Message, e.IsNetwork); }
        if (media is null) throw new MetadataException("AniList ya no tiene esa obra.");
        return await ApplyAsync(seriesId, media, ct);
    }

    /// <summary>Guarda la obra elegida a mano (y vuelve a buscar en MangaDex con ella).</summary>
    public async Task<MetadataOutcome> ApplyAsync(int seriesId, AniListMedia media, CancellationToken ct = default) =>
        await SaveAsync(await SeriesAsync(seriesId, ct), media, keepAniList: false, NetPriority.Interactive, ct);

    /// <summary>«Quitar los datos»: se borran los metadatos de la serie y el lote no los vuelve a buscar.</summary>
    public async Task ClearAsync(int seriesId, CancellationToken ct = default)
    {
        var now = clock.UtcNow;
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        await db.Series.Where(s => s.Id == seriesId).ExecuteUpdateAsync(u => u
            .SetProperty(x => x.AniListId, (int?)null).SetProperty(x => x.MetaScore, (int?)null)
            .SetProperty(x => x.MetaYearStart, (int?)null).SetProperty(x => x.MetaYearEnd, (int?)null)
            .SetProperty(x => x.MetaCoverUrl, (string?)null).SetProperty(x => x.MetaSynopsis, (string?)null)
            .SetProperty(x => x.CoverUrl, x => x.CoverUrl != null && x.CoverUrl.Contains("anilist.co") ? null : x.CoverUrl)
            .SetProperty(x => x.VolumeMap, (string?)null).SetProperty(x => x.MetaUpdatedAt, now), ct);
    }

    /// <param name="keepAniList">Sin obra de AniList: se conservan los datos de AniList que hubiera (solo se renuevan los de MangaDex).</param>
    private async Task<MetadataOutcome> SaveAsync(SeriesKey s, AniListMedia? media, bool keepAniList, NetPriority priority, CancellationToken ct)
    {
        var titles = MetadataText.SeriesTitles(s.Title, s.AltTitles);
        if (media is not null) titles = titles.Concat(media.Titles).DistinctBy(TitleNormalizer.Normalize).ToList();
        MangaDexInfo? md = null;
        try { md = await MangaDexAsync(s.SourceId, s.SourceKey, titles, media?.Id, priority, ct); }
        catch (MetadataException e) { logger.LogInformation("MangaDex para «{Title}»: {Message}", s.Title, e.Message); }

        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var series = await db.Series.FirstOrDefaultAsync(x => x.Id == s.Id, ct) ?? throw new MetadataException("La serie ya no está en la biblioteca.");
        if (media is not null || !keepAniList)
        {
            series.AniListId = media?.Id;
            series.MetaScore = media?.Score;
            series.MetaYearStart = media?.YearStart;
            series.MetaYearEnd = media?.YearEnd;
            series.MetaCoverUrl = media?.CoverUrl;
            // Sin portada de una fuente (los mangas de tu biblioteca): la de AniList pasa a ser la suya.
            if (series.CoverUrl is null || AniListClient.IsCoverUrl(series.CoverUrl)) series.CoverUrl = media?.CoverUrl;
        }
        // Sinopsis: la de MangaDex en español; si no, la de AniList (en inglés) o la inglesa de MangaDex.
        // Una en español que ya estaba (p. ej. traducida con «Traducir») no se cambia por una en inglés.
        var synopsis = md?.Spanish ?? media?.Description ?? md?.English;
        if (synopsis is not null && SynopsisLanguage.IsSpanish(series.MetaSynopsis) && !SynopsisLanguage.IsSpanish(synopsis)) synopsis = series.MetaSynopsis;
        if (synopsis is not null) series.MetaSynopsis = synopsis;
        else if (!keepAniList) series.MetaSynopsis = null;
        // Tomos solo si cubren bastante de la ficha (en series con licencia MangaDex se queda en uno o dos).
        if (md?.VolumeMap is { } volumeMap)
        {
            var numbers = await db.Chapters.Where(c => c.SeriesId == s.Id).Select(c => c.Number).ToListAsync(ct);
            if (numbers.Count > 0 && !VolumeMapJson.Covers(VolumeMapJson.CountInVolumes(VolumeMapJson.Parse(volumeMap), numbers), numbers.Count))
                md = md with { VolumeMap = null };
        }
        if (md?.VolumeMap is not null) series.VolumeMap = md.VolumeMap;
        else if (md is not null) series.VolumeMap = null;
        series.MetaUpdatedAt = clock.UtcNow;
        // El catálogo de capítulos (D-10) aprovecha la obra de MangaDex encontrada: no se vuelve a buscar.
        if (md is not null) await CatalogLinks.RememberAsync(db, s.Id, Koma.Metadata.CatalogProvider.MangaDex, md.Id, clock.UtcNow, ct);
        await db.SaveChangesAsync(ct);
        if (AniListClient.IsCoverUrl(series.CoverUrl))
        {
            // Si no baja ahora, la ficha usa la primera página hasta que se vuelva a buscar.
            try { await SeriesCoverAsync(series.CoverUrl!, priority, ct); }
            catch (Exception e) when (e is not OperationCanceledException) { logger.LogInformation("Portada de AniList de «{Title}»: {Message}", s.Title, e.Message); }
        }

        var language = SynopsisLanguage.Detect(series.MetaSynopsis);
        var parts = new List<string>();
        if (media is not null) parts.Add($"AniList: {media.DisplayTitle}" + (media.Score is { } sc ? $" · {sc} %" : ""));
        if (md?.VolumeMap is not null) parts.Add("tomos de MangaDex");
        if (md?.Spanish is not null) parts.Add("sinopsis en español");
        var found = media is not null || md is not null;
        var message = found ? string.Join(" · ", parts.DefaultIfEmpty("MangaDex sin tomos ni sinopsis")) : "No se encontró en AniList ni en MangaDex.";
        return new MetadataOutcome(found, message, media, md?.VolumeMap is not null, language);
    }

    // ===================================================================== toda la biblioteca

    /// <summary>Series que todavía no se han buscado (las que alimentan una fusión de fuentes se saltan).</summary>
    public async Task<int> PendingCountAsync(CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        return await db.Series.CountAsync(s => s.UnifiedIntoId == null && s.MetaUpdatedAt == null, ct);
    }

    /// <summary>
    /// «Completar datos de toda la biblioteca»: las series sin buscar, de una en una al ritmo de AniList (en segundo
    /// plano, cancelable). Lo hecho se guarda serie a serie: al volver a lanzarlo sigue por donde iba. Cinco fallos de
    /// red seguidos detienen la tarea.
    /// </summary>
    public async Task<MetadataBatchResult> FillLibraryAsync(IProgress<(int Done, int Total, string Title)>? progress = null, CancellationToken ct = default)
    {
        List<(int Id, string Title)> todo;
        await using (var db = await contextFactory.CreateDbContextAsync(ct))
            todo = (await db.Series.AsNoTracking().Where(s => s.UnifiedIntoId == null && s.MetaUpdatedAt == null).OrderBy(s => s.Title)
                .Select(s => new { s.Id, s.Title }).ToListAsync(ct)).Select(s => (s.Id, s.Title)).ToList();
        int done = 0, found = 0, notFound = 0, failures = 0;
        var problems = new List<string>();
        foreach (var (id, title) in todo)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report((done, todo.Count, title));
            try
            {
                var outcome = await LookupAsync(id, NetPriority.Background, ct);
                if (outcome.Media is not null) found++; else notFound++;
                failures = 0;
            }
            catch (MetadataException e) when (e.IsNetwork)
            {
                problems.Add($"«{title}»: {e.Message}");
                if (++failures >= 5) return new MetadataBatchResult(done, found, notFound, problems, Stopped: true);
            }
            catch (MetadataException e) { problems.Add($"«{title}»: {e.Message}"); }
            done++;
        }
        progress?.Report((done, todo.Count, ""));
        return new MetadataBatchResult(done, found, notFound, problems);
    }

    // ===================================================================== portada

    /// <summary>Portada de AniList en la caché (más grande que las de las fuentes), o null si no se pudo.</summary>
    public Task<string?> CoverAsync(string? url, CancellationToken ct = default)
    {
        if (!AniListClient.IsCoverUrl(url) || !Uri.TryCreate(url, UriKind.Absolute, out var u)) return Task.FromResult<string?>(null);
        return DownloadCoverAsync(u, "meta_" + Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(u.AbsoluteUri)))[..20].ToLowerInvariant() + ".jpg",
            NetPriority.Interactive, ct);
    }

    /// <summary>
    /// La portada de AniList de una serie sin portada de una fuente, en la caché de portadas con el nombre de su URL (como
    /// las de las fuentes): así la encuentran todas las pantallas.
    /// </summary>
    private Task<string?> SeriesCoverAsync(string url, NetPriority priority, CancellationToken ct) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) ? DownloadCoverAsync(u, CoverService.FileName(url), priority, ct) : Task.FromResult<string?>(null);

    private async Task<string?> DownloadCoverAsync(Uri u, string name, NetPriority priority, CancellationToken ct)
    {
        var dir = Path.Combine(paths.CacheDirectory, "covers");
        var file = Path.Combine(dir, name);
        if (File.Exists(file)) return file;
        try
        {
            var r = await network.For(AniListImagesNet).GetAsync(u.AbsoluteUri, accept: "image/avif,image/webp,image/*,*/*;q=0.8", priority: priority, ct: ct);
            if (!r.Ok || r.Body.Length < 100) return null;
            var jpeg = CoverService.Thumbnail(r.Body, 600, 900);
            if (jpeg is null) return null;
            Directory.CreateDirectory(dir);
            await File.WriteAllBytesAsync(file + ".part", jpeg, ct);
            File.Move(file + ".part", file, overwrite: true);
            return file;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(e, "No se pudo guardar la portada de AniList {Url}", u);
            return null;
        }
    }
}
