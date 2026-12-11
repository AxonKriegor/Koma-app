using Koma.Contracts.Series;
using Koma.Core;
using Koma.Core.IO;
using Koma.Core.Naming;
using Koma.Core.Text;
using Koma.Series.Catalog;
using Koma.Series.Domain;
using Koma.Series.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Koma.Series.Services;

/// <summary>
/// Las carpetas de video que eligió el usuario en Ajustes › Rutas (D-11: <c>paths.video</c> más sus carpetas
/// adicionales). Las lee el propio módulo de la configuración del host; nunca las escribe.
/// </summary>
public interface IVideoRootsProvider
{
    Task<IReadOnlyList<string>> GetVideoRootsAsync(CancellationToken ct = default);
}

/// <summary>Sin carpetas configuradas (pruebas, o una instalación que solo usa las guardadas en series.db).</summary>
public sealed class NoVideoRoots : IVideoRootsProvider
{
    public static readonly NoVideoRoots Instance = new();
    public Task<IReadOnlyList<string>> GetVideoRootsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>([]);
}

/// <summary>Una lista fija (pruebas).</summary>
public sealed class FixedVideoRoots(params string[] roots) : IVideoRootsProvider
{
    public Task<IReadOnlyList<string>> GetVideoRootsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>(roots);
}

/// <summary>
/// Carpetas autorizadas, archivos registrados y su asociación con episodios. Solo modifica la base de
/// datos: nunca mueve, renombra ni borra vídeos.
/// </summary>
public sealed class LibraryService(IDbContextFactory<SeriesDbContext> contextFactory, IClock clock, IVideoRootsProvider? roots = null,
    ILogger<LibraryService>? logger = null)
{
    private readonly IVideoRootsProvider _roots = roots ?? NoVideoRoots.Instance;
    private readonly ILogger _log = logger ?? NullLogger<LibraryService>.Instance;

    // ===================== Carpetas =====================

    public async Task<IReadOnlyList<FolderInfo>> GetFoldersAsync(CancellationToken ct = default)
    {
        var configured = await ConfiguredAsync(ct);
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var folders = await db.MediaFolders.AsNoTracking()
            .Select(f => new
            {
                f.Id, f.CanonicalPath, f.Label, f.IsEnabled, f.LastScanAt,
                Count = f.Files.Count(x => x.Status == FileStatus.Present),
                Bytes = f.Files.Where(x => x.Status == FileStatus.Present).Sum(x => (long?)x.SizeBytes) ?? 0,
            })
            .OrderBy(f => f.CanonicalPath)
            .ToListAsync(ct);
        return folders.Select(f => new FolderInfo(f.Id, f.CanonicalPath, f.Label, f.IsEnabled, Directory.Exists(f.CanonicalPath),
            f.LastScanAt, f.Count, f.Bytes, configured.Contains(f.CanonicalPath))).ToList();
    }

    /// <summary>Autoriza una carpeta. Rechaza unidades completas, rutas de red, carpetas inexistentes y solapadas.</summary>
    public async Task<FolderInfo> AddFolderAsync(string path, string? label, CancellationToken ct = default)
    {
        var canonical = PathAuthorizer.Canonicalize(path);
        if (!Directory.Exists(canonical))
            throw new CatalogValidationException($"No se encuentra la carpeta {canonical} o no está accesible.");

        int id;
        await using (var db = await contextFactory.CreateDbContextAsync(ct))
        {
            var all = await db.MediaFolders.ToListAsync(ct);
            var same = all.FirstOrDefault(f => string.Equals(f.CanonicalPath, canonical, StringComparison.OrdinalIgnoreCase));
            if (same is { IsEnabled: false })
            {
                same.IsEnabled = true;
                if (!string.IsNullOrWhiteSpace(label)) same.Label = label.Trim();
                await db.SaveChangesAsync(ct);
                id = same.Id;
            }
            else
            {
                var overlap = PathAuthorizer.FindOverlap(canonical, all.Where(f => f.IsEnabled).Select(f => f.CanonicalPath));
                if (overlap is not null) throw new CatalogValidationException(overlap);

                var folder = new MediaFolder
                {
                    CanonicalPath = canonical,
                    Label = string.IsNullOrWhiteSpace(label) ? Path.GetFileName(canonical) : label.Trim(),
                };
                db.MediaFolders.Add(folder);
                await db.SaveChangesAsync(ct);
                id = folder.Id;
            }
        }
        return (await GetFoldersAsync(ct)).First(f => f.Id == id);
    }

    /// <summary>
    /// Deja de escanear una carpeta. Si tiene archivos registrados, se deshabilita y se conservan sus
    /// archivos y asociaciones; si no tiene ninguno, se elimina de la lista. Las de Ajustes › Rutas se cambian allí.
    /// </summary>
    public async Task RemoveFolderAsync(int folderId, CancellationToken ct = default)
    {
        var configured = await ConfiguredAsync(ct);
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var folder = await db.MediaFolders.FindAsync([folderId], ct) ?? throw new CatalogValidationException("La carpeta ya no existe.");
        if (configured.Contains(folder.CanonicalPath))
            throw new CatalogValidationException("Esta carpeta sale de Ajustes › Rutas (Series / video). Cámbiala o quítala allí.");
        if (await db.MediaFiles.AnyAsync(f => f.FolderId == folderId, ct)) folder.IsEnabled = false;
        else db.MediaFolders.Remove(folder);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Registra las carpetas de Ajustes › Rutas que aún no están (o vuelve a habilitarlas). Una que todavía no existe
    /// se registra igual: el escaneo la marca «no disponible» hasta que aparezca. Una que se solapa con otra ya
    /// autorizada se omite (sus vídeos ya se escanean con la otra). Devuelve cuántas cambió.
    /// </summary>
    public async Task<int> SyncConfiguredFoldersAsync(CancellationToken ct = default)
    {
        var wanted = new List<string>();
        foreach (var raw in await _roots.GetVideoRootsAsync(ct))
        {
            try { wanted.Add(PathAuthorizer.Canonicalize(raw)); }
            catch (ValidationException e) { _log.LogWarning("Ruta de video de Ajustes no válida ({Path}): {Message}", raw, e.Message); }
        }
        if (wanted.Count == 0) return 0;

        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var all = await db.MediaFolders.ToListAsync(ct);
        var changed = 0;
        foreach (var path in wanted.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var same = all.FirstOrDefault(f => string.Equals(f.CanonicalPath, path, StringComparison.OrdinalIgnoreCase));
            if (same is not null)
            {
                if (!same.IsEnabled) { same.IsEnabled = true; changed++; }
                continue;
            }
            if (PathAuthorizer.FindOverlap(path, all.Where(f => f.IsEnabled).Select(f => f.CanonicalPath)) is { } overlap)
            {
                _log.LogInformation("Ruta de video de Ajustes {Path} omitida: {Reason}", path, overlap);
                continue;
            }
            var folder = new MediaFolder { CanonicalPath = path, Label = Path.GetFileName(path) };
            db.MediaFolders.Add(folder);
            all.Add(folder);
            changed++;
        }
        if (changed > 0) await db.SaveChangesAsync(ct);
        return changed;
    }

    private async Task<HashSet<string>> ConfiguredAsync(CancellationToken ct)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in await _roots.GetVideoRootsAsync(ct))
        {
            try { set.Add(PathAuthorizer.Canonicalize(raw)); }
            catch (ValidationException) { /* ya se avisó al sincronizar */ }
        }
        return set;
    }

    // ===================== Archivos =====================

    /// <summary>Archivos presentes pendientes de revisar o sin asociar (para el contador del menú).</summary>
    public async Task<int> CountPendingAsync(CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        return await db.MediaFiles.CountAsync(f => f.Status == FileStatus.Present && f.Association == null && f.ReviewState != ReviewState.None, ct);
    }

    public async Task<IReadOnlyList<MediaFileRow>> GetFilesAsync(int? seriesId = null, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var query = db.MediaFiles.AsNoTracking();
        if (seriesId is int sid)
            query = query.Where(f => (f.Association != null && f.Association.Episode.Season.SeriesId == sid)
                                     || (f.SuggestedEpisode != null && f.SuggestedEpisode.Season.SeriesId == sid));

        var rows = await query.Select(f => new
        {
            f.Id, f.FolderId, Folder = f.Folder.CanonicalPath, f.RelativePath, f.Extension, f.SizeBytes, f.ModifiedAt, f.Status, f.ReviewState,
            Primary = f.Association != null && f.Association.IsPrimary,
            Ep = f.Association == null ? null : new EpisodeRef(f.Association.EpisodeId, f.Association.Episode.Season.SeriesId,
                f.Association.Episode.Season.Series.Title, f.Association.Episode.Season.Number, f.Association.Episode.Number, f.Association.Episode.Title),
            Sug = f.SuggestedEpisode == null ? null : new EpisodeRef(f.SuggestedEpisode.Id, f.SuggestedEpisode.Season.SeriesId,
                f.SuggestedEpisode.Season.Series.Title, f.SuggestedEpisode.Season.Number, f.SuggestedEpisode.Number, f.SuggestedEpisode.Title),
        }).ToListAsync(ct);

        return rows.Select(r => new MediaFileRow(r.Id, r.FolderId, r.Folder, r.RelativePath, Path.Combine(r.Folder, r.RelativePath), r.Extension,
                r.SizeBytes, r.ModifiedAt, r.Status, r.ReviewState, r.Ep, r.Primary, r.Sug, MediaNameParser.Parse(r.RelativePath).Quality))
            .OrderBy(r => r.FolderPath).ThenBy(r => r.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Episodios disponibles sin un archivo presente, de series no abandonadas.</summary>
    public async Task<IReadOnlyList<MissingEpisodeRow>> GetEpisodesWithoutFileAsync(CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var today = clock.Today;
        var rows = await db.Episodes.AsNoTracking()
            .Where(e => e.Season.Number > 0
                        && (e.Season.Series.Tracking == null || e.Season.Series.Tracking.Status != PersonalStatus.Dropped)
                        && (e.AirDate == null || e.AirDate <= today)
                        && !e.Files.Any(f => f.IsPrimary && f.MediaFile.Status == FileStatus.Present))
            .Select(e => new MissingEpisodeRow(e.Season.SeriesId, e.Season.Series.Title,
                e.Season.Series.Tracking != null ? e.Season.Series.Tracking.Status : PersonalStatus.Pending,
                e.Id, e.Season.Number, e.Number, e.Title, e.AirDate, e.Tracking != null && e.Tracking.WatchedAt != null,
                e.Files.Any(f => f.MediaFile.Status == FileStatus.Missing)))
            .ToListAsync(ct);
        return rows.OrderBy(r => r.SeriesTitle).ThenBy(r => r.Season).ThenBy(r => r.Number).ToList();
    }

    public async Task<IReadOnlyList<FileSuggestion>> SuggestAsync(int fileId, int top = 3, CancellationToken ct = default)
    {
        top = Math.Clamp(top, 1, 20);
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var file = await db.MediaFiles.AsNoTracking().FirstOrDefaultAsync(f => f.Id == fileId, ct)
                   ?? throw new CatalogValidationException("El archivo ya no existe.");
        var candidates = await LoadCandidatesAsync(db, ct);
        var ranked = SeriesMatcher.Rank(MediaNameParser.Parse(file.RelativePath), candidates, top + 2).Where(r => r.EpisodeId is not null).Take(top).ToList();
        var ids = ranked.Select(r => r.EpisodeId!.Value).ToList();
        var refs = await EpisodeRefsAsync(db, ids, ct);
        return ranked.Where(r => refs.ContainsKey(r.EpisodeId!.Value)).Select(r => new FileSuggestion(refs[r.EpisodeId!.Value], r.Confidence, r.Reason)).ToList();
    }

    /// <summary>
    /// Asocia un archivo a un episodio. Con <paramref name="makePrimary"/>, pasa a ser el archivo que se
    /// reproduce y el anterior queda como duplicado.
    /// </summary>
    public async Task AssociateAsync(int fileId, int episodeId, bool makePrimary = true, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var file = await db.MediaFiles.Include(f => f.Association).FirstOrDefaultAsync(f => f.Id == fileId, ct)
                   ?? throw new CatalogValidationException("El archivo ya no existe.");
        if (!await db.Episodes.AnyAsync(e => e.Id == episodeId, ct)) throw new CatalogValidationException("El episodio ya no existe.");

        await LinkAsync(db, file, episodeId, makePrimary, MatchMethod.Manual, 1.0, ct);
        if (file.Status == FileStatus.Ignored) file.Status = FileStatus.Present;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>Quita la asociación; si era el principal, otro archivo presente del episodio pasa a serlo.</summary>
    public async Task UnassociateAsync(int fileId, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var file = await db.MediaFiles.Include(f => f.Association).FirstOrDefaultAsync(f => f.Id == fileId, ct)
                   ?? throw new CatalogValidationException("El archivo ya no existe.");
        await UnlinkAsync(db, file, ct);
        file.ReviewState = ReviewState.Unmatched;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>Marca el archivo como no relacionado: no se asocia ni se vuelve a sugerir en próximos escaneos.</summary>
    public async Task IgnoreAsync(int fileId, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var file = await db.MediaFiles.Include(f => f.Association).FirstOrDefaultAsync(f => f.Id == fileId, ct)
                   ?? throw new CatalogValidationException("El archivo ya no existe.");
        await UnlinkAsync(db, file, ct);
        file.Status = FileStatus.Ignored;
        file.ReviewState = ReviewState.None;
        file.SuggestedEpisodeId = null;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task RestoreIgnoredAsync(int fileId, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var file = await db.MediaFiles.FindAsync([fileId], ct) ?? throw new CatalogValidationException("El archivo ya no existe.");
        if (file.Status != FileStatus.Ignored) return;
        file.Status = FileStatus.Present;
        file.ReviewState = ReviewState.Unmatched;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Ruta completa verificada: el archivo debe estar dentro de su carpeta autorizada.</summary>
    public async Task<string> ResolvePathAsync(int fileId, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var file = await db.MediaFiles.AsNoTracking().Include(f => f.Folder).FirstOrDefaultAsync(f => f.Id == fileId, ct)
                   ?? throw new CatalogValidationException("El archivo ya no existe.");
        var full = Path.GetFullPath(Path.Combine(file.Folder.CanonicalPath, file.RelativePath));
        if (!PathAuthorizer.IsInside(file.Folder.CanonicalPath, full))
            throw new CatalogValidationException("La ruta del archivo no está dentro de una carpeta autorizada.");
        return full;
    }

    // ===================== Series a partir de carpetas =====================

    /// <summary>
    /// Agrupa los archivos sin asociar con número de episodio por carpeta o nombre de serie y propone
    /// crear la serie (o añadir los episodios que falten a una existente).
    /// </summary>
    public async Task<IReadOnlyList<FolderProposal>> GetProposalsAsync(CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        return await BuildProposalsAsync(db, ct);
    }

    public async Task<ProposalResult> ApplyProposalAsync(string key, string title, int? year, CancellationToken ct = default)
    {
        title = (title ?? "").Trim();
        if (title.Length == 0) throw new CatalogValidationException("El título es obligatorio.");
        if (title.Length > CatalogService.MaxTitleLength) throw new CatalogValidationException($"El título no puede superar {CatalogService.MaxTitleLength} caracteres.");
        if (year is { } y && (y < 1900 || y > clock.Today.Year + 10)) throw new CatalogValidationException("El año no es válido.");

        await using var db = await contextFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var proposal = (await BuildProposalsAsync(db, ct)).FirstOrDefault(p => p.Key == key)
                       ?? throw new CatalogValidationException("La propuesta ya no está disponible. Vuelve a abrir la lista.");

        Show series;
        var created = proposal.ExistingSeriesId is null;
        if (created)
        {
            var normalized = TitleNormalizer.Normalize(title);
            await CatalogService.EnsureNotDuplicateAsync(db, normalized, year, null, ct);
            series = new Show
            {
                Title = title, TitleNormalized = normalized, FirstAirYear = year, Source = SeriesSource.Folder, AddedAt = clock.UtcNow,
                Tracking = new SeriesTracking { Status = PersonalStatus.Pending },
            };
            db.Series.Add(series);
        }
        else
        {
            series = await db.Series.Include(s => s.Seasons).ThenInclude(s => s.Episodes).FirstAsync(s => s.Id == proposal.ExistingSeriesId, ct);
        }

        var added = 0;
        foreach (var ps in proposal.Seasons)
        {
            var season = series.Seasons.FirstOrDefault(s => s.Number == ps.Season);
            if (season is null) { season = new Season { Number = ps.Season }; series.Seasons.Add(season); }
            for (var n = 1; n <= ps.EpisodeCount; n++)
            {
                if (season.Episodes.Any(e => e.Number == n)) continue;
                season.Episodes.Add(new Episode { Number = n, Title = CatalogService.DefaultEpisodeTitle(n) });
                added++;
            }
        }
        await db.SaveChangesAsync(ct);

        var lookup = series.Seasons.SelectMany(s => s.Episodes.Select(e => (s.Number, e.Number, e.Id))).ToDictionary(x => (x.Item1, x.Item2), x => x.Id);
        var files = await db.MediaFiles.Include(f => f.Association).Where(f => proposal.FileIds.Contains(f.Id)).ToListAsync(ct);
        var associated = 0;
        foreach (var f in files)
        {
            var (season, number) = ProposalPosition(MediaNameParser.Parse(f.RelativePath));
            if (number is null || !lookup.TryGetValue((season, number.Value), out var episodeId)) continue;
            await LinkAsync(db, f, episodeId, makePrimary: false, MatchMethod.Manual, 1.0, ct);
            associated++;
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new ProposalResult(series.Id, created, added, associated);
    }

    private static async Task<IReadOnlyList<FolderProposal>> BuildProposalsAsync(SeriesDbContext db, CancellationToken ct)
    {
        var files = await db.MediaFiles.AsNoTracking()
            .Where(f => f.Status == FileStatus.Present && f.Association == null && f.ReviewState != ReviewState.None)
            .Select(f => new { f.Id, f.RelativePath, Folder = f.Folder.CanonicalPath })
            .ToListAsync(ct);
        var series = await db.Series.AsNoTracking().Select(s => new { s.Id, s.Title, s.TitleNormalized, s.OriginalTitle, s.FirstAirYear }).ToListAsync(ct);

        var proposals = new List<FolderProposal>();
        foreach (var group in files
                     .Select(f => (f.Id, f.RelativePath, Parsed: MediaNameParser.Parse(f.RelativePath)))
                     .Where(x => x.Parsed.Episode is not null)
                     .GroupBy(x => (Title: TitleNormalizer.Normalize(x.Parsed.FolderTitle ?? x.Parsed.Title), x.Parsed.Year))
                     .Where(g => g.Key.Title.Length > 0))
        {
            var first = group.First().Parsed;
            var displayTitle = first.FolderTitle ?? first.Title ?? group.Key.Title;
            var existing = series.FirstOrDefault(s => (s.TitleNormalized == group.Key.Title || TitleNormalizer.Normalize(s.OriginalTitle) == group.Key.Title)
                                                     && (group.Key.Year is null || s.FirstAirYear is null || s.FirstAirYear == group.Key.Year));
            var seasons = group
                .Select(x => (Pos: ProposalPosition(x.Parsed), x.Parsed.EpisodeEnd))
                .GroupBy(x => x.Pos.Season)
                .Select(g => new ProposalSeason(g.Key, g.Max(x => Math.Max(x.Pos.Number ?? 0, x.EpisodeEnd ?? 0)), g.Count()))
                .Where(s => s.EpisodeCount is > 0 and <= SeasonSpecParser.MaxEpisodesPerSeason)
                .OrderBy(s => s.Season)
                .ToList();
            if (seasons.Count == 0) continue;

            proposals.Add(new FolderProposal(
                $"{group.Key.Title}|{group.Key.Year}",
                displayTitle,
                group.Key.Year,
                existing?.Id,
                existing?.Title,
                seasons,
                group.Select(x => x.Id).ToList(),
                group.First().RelativePath));
        }
        return proposals.OrderBy(p => p.SuggestedTitle, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>Temporada y número que se usan al crear episodios desde archivos (sin temporada → 1).</summary>
    private static (int Season, int? Number) ProposalPosition(ParsedMediaName p) => (p.Season ?? 1, p.Episode);

    // ===================== Auxiliares compartidos con el escáner =====================

    internal static async Task<List<MatchCandidate>> LoadCandidatesAsync(SeriesDbContext db, CancellationToken ct)
    {
        var series = await db.Series.AsNoTracking().Select(s => new { s.Id, s.Title, s.OriginalTitle, s.FirstAirYear }).ToListAsync(ct);
        var episodes = await db.Episodes.AsNoTracking().Select(e => new { e.Season.SeriesId, Season = e.Season.Number, e.Number, e.Id }).ToListAsync(ct);
        var bySeries = episodes.ToLookup(e => e.SeriesId);
        return series.Select(s => new MatchCandidate(s.Id, s.Title, s.OriginalTitle, s.FirstAirYear,
            bySeries[s.Id].Select(e => (e.Season, e.Number, e.Id)))).ToList();
    }

    /// <summary>Asocia sin guardar. Si el episodio no tiene principal (o se pide), este archivo lo es.</summary>
    internal static async Task<bool> LinkAsync(SeriesDbContext db, MediaFile file, int episodeId, bool makePrimary, MatchMethod method, double confidence, CancellationToken ct)
    {
        if (file.Association is { } current)
        {
            if (current.EpisodeId == episodeId && (!makePrimary || current.IsPrimary)) { file.ReviewState = ReviewState.None; return current.IsPrimary; }
            await UnlinkAsync(db, file, ct);
        }

        var primary = await db.EpisodeFiles.Where(x => x.EpisodeId == episodeId && x.IsPrimary).FirstOrDefaultAsync(ct)
                      ?? db.EpisodeFiles.Local.FirstOrDefault(x => x.EpisodeId == episodeId && x.IsPrimary && db.Entry(x).State != EntityState.Deleted);
        var isPrimary = primary is null || makePrimary;
        if (isPrimary && primary is not null)
        {
            primary.IsPrimary = false;
            await db.SaveChangesAsync(ct); // libera el índice único antes de marcar el nuevo principal
        }

        file.Association = new EpisodeFile
        {
            EpisodeId = episodeId, IsPrimary = isPrimary, Method = method, // MediaFileId se fija por la navegación
            Confidence = Math.Clamp(confidence, 0, 1), CreatedAt = DateTime.UtcNow,
        };
        file.ReviewState = ReviewState.None;
        file.SuggestedEpisodeId = null;
        return isPrimary;
    }

    internal static async Task UnlinkAsync(SeriesDbContext db, MediaFile file, CancellationToken ct)
    {
        if (file.Association is not { } link) return;
        var wasPrimary = link.IsPrimary;
        var episodeId = link.EpisodeId;
        db.EpisodeFiles.Remove(link);
        file.Association = null;
        await db.SaveChangesAsync(ct);
        if (!wasPrimary) return;

        // Otro archivo presente del mismo episodio pasa a ser el principal.
        var next = await db.EpisodeFiles.Include(x => x.MediaFile)
            .Where(x => x.EpisodeId == episodeId && x.MediaFile.Status == FileStatus.Present)
            .OrderBy(x => x.CreatedAt).FirstOrDefaultAsync(ct);
        if (next is not null) next.IsPrimary = true;
    }

    private static async Task<Dictionary<int, EpisodeRef>> EpisodeRefsAsync(SeriesDbContext db, IReadOnlyCollection<int> ids, CancellationToken ct) =>
        await db.Episodes.AsNoTracking().Where(e => ids.Contains(e.Id))
            .Select(e => new EpisodeRef(e.Id, e.Season.SeriesId, e.Season.Series.Title, e.Season.Number, e.Number, e.Title))
            .ToDictionaryAsync(e => e.EpisodeId, ct);
}
