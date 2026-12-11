using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Koma.Cbz;
using Koma.Core;
using Koma.Core.Naming;
using Koma.Library;
using Koma.Manga.Domain;
using Koma.Manga.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using LibraryRoot = Koma.Manga.Domain.LibraryRoot;
using FsRoot = Koma.Library.LibraryRoot;

namespace Koma.Manga.Library;

/// <summary>Lo que se sabe de un capítulo en disco tras leer su chapter.json (sin descomprimir las páginas).</summary>
public sealed record ChapterScan(
    string RelativePath, ChapterFormat Format, int PageCount, int PagesFound, int Excluded, long Bytes, string? SourceId,
    string? SourceChapterId, string? Number, string? MangaUrl, string? MangaTitle, string? Status, DateTime ModifiedAt, string? Title = null)
{
    public LocalChapterState State => PageCount > 0 && PagesFound + Excluded >= PageCount && Status is not ("FAILED" or "CANCELLED")
        ? LocalChapterState.Complete
        : LocalChapterState.Partial;
}

/// <param name="KeptOffline">Carpetas de serie registradas en carpetas sin conexión (o quitadas de Ajustes): se conservan.</param>
/// <param name="Relocated">Carpetas de serie que cambiaron de carpeta física sin cambiar (solo se anotó dónde están).</param>
/// <param name="SeriesCreated">Fichas «de tu biblioteca» creadas para carpetas que no tenían.</param>
public sealed record IndexResult(int FoldersRead, int Chapters, int Removed, int KeptOffline = 0, int Relocated = 0, int SeriesCreated = 0)
{
    public static readonly IndexResult None = new(0, 0, 0);

    /// <summary>¿Cambió algo del índice? (para avisar a la interfaz).</summary>
    public bool Changed => FoldersRead + Removed + Relocated + SeriesCreated > 0;

    public IndexResult Add(IndexResult o) =>
        new(FoldersRead + o.FoldersRead, Chapters + o.Chapters, Removed + o.Removed, KeptOffline + o.KeptOffline, Relocated + o.Relocated,
            SeriesCreated + o.SeriesCreated);
}

/// <summary>
/// Índice de la biblioteca en disco (las dos raíces: «Mis series» y Listas). El disco manda: cada capítulo es un .cbz o una
/// carpeta con sus páginas y su chapter.json. Va sobre Koma.Library (listado de carpetas
/// con <see cref="FolderEnumerator"/> y <see cref="DiskGate"/>, relectura incremental con <see cref="FolderSnapshot"/>) y
/// Koma.Cbz (directorio del ZIP y chapter.json sin descomprimir las páginas).
/// <list type="bullet">
/// <item>Solo se releen las carpetas de serie cuya fecha cambió.</item>
/// <item>«Mis series» puede tener varias carpetas físicas (la principal y las adicionales, D-11): una serie está en una sola
/// (la primera donde aparece) y se recuerda en <c>LibraryFolders.Location</c>.</item>
/// <item>Una carpeta sin conexión (disco desconectado) o quitada de Ajustes no borra nada de su índice.</item>
/// </list>
/// </summary>
public sealed partial class LibraryIndexer(IDbContextFactory<MangaDbContext> contextFactory, IClock clock, ILogger<LibraryIndexer> logger,
    LibraryPaths? library = null, LibraryOptionsService? options = null)
{
    private readonly FolderEnumerator _enumerator = new(ScanRules.Manga);

    // «Dandadan - Capitulo 12.5», «Cap 7», «Chapter 003»: el número del nombre de un CBZ sin chapter.json.
    [GeneratedRegex(@"(?:cap[ií]tulo|cap\.?|ch\.?|chapter|episodio|ep\.?)\s*#?\s*(\d+(?:[.,]\d+)?)", RegexOptions.IgnoreCase)]
    private static partial Regex NumberAfterWord();

    [GeneratedRegex(@"(\d+(?:[.,]\d+)?)(?!.*\d)")]
    private static partial Regex LastNumber();

    /// <summary>Número de capítulo deducido del nombre del archivo o carpeta, o null.</summary>
    public static string? NumberFromName(string name)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        var m = NumberAfterWord().Match(stem);
        if (!m.Success) m = LastNumber().Match(stem);
        return m.Success && ChapterNumber.TryParse(m.Groups[1].Value, out var n) ? n.Text : null;
    }

    /// <summary>
    /// Se indexó por primera vez una carpeta de serie (raíz, carpeta física, nombre): la carpeta de biblioteca puede
    /// guardar sus datos de otra instalación (<see cref="LibrarySidecarService.ImportAsync"/>).
    /// </summary>
    public Func<LibraryRoot, string, string, CancellationToken, Task<bool>>? FolderAdded { get; set; }

    /// <summary>Carpetas sin conexión en la última relectura (para la ficha de Ajustes › Rutas y Salud).</summary>
    public IReadOnlyCollection<string> OfflineFolders => _offline.Keys.ToList();

    private readonly ConcurrentDictionary<string, byte> _offline = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Recuerda dónde está cada serie (al arrancar, antes de la primera relectura).</summary>
    public async Task LoadLocationsAsync(CancellationToken ct = default)
    {
        if (library is null) return;
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        foreach (var f in await db.LibraryFolders.AsNoTracking().Where(f => f.Location != null).ToListAsync(ct))
            library.Remember(f.Root, f.Name, f.Location);
    }

    /// <summary>
    /// Relee una raíz entera (todas sus carpetas físicas): solo las carpetas de serie que cambiaron, o todas con
    /// <paramref name="full"/>.
    /// </summary>
    public async Task<IndexResult> RefreshAsync(LibraryRoot root, bool full = false, CancellationToken ct = default)
    {
        if (library is null) throw new InvalidOperationException("El indexador no tiene las rutas de la biblioteca.");
        var physical = library.PhysicalRoots(root);
        var primary = physical[0];
        var all = new Dictionary<string, List<(string Physical, DateTime Date)>>(StringComparer.OrdinalIgnoreCase);
        var online = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in physical)
        {
            var top = await _enumerator.ListTopFoldersAsync(new FsRoot(p, p), ct);
            if (top is null)
            {
                if (_offline.TryAdd(p, 0)) logger.LogWarning("Carpeta de la biblioteca sin conexión: {Path}. Su índice se conserva", p);
                continue;
            }
            if (_offline.TryRemove(p, out _)) logger.LogInformation("La carpeta {Path} vuelve a estar disponible", p);
            online.Add(p);
            foreach (var (name, date) in top) (all.TryGetValue(name, out var list) ? list : all[name] = []).Add((p, date));
        }
        if (online.Count == 0) return IndexResult.None;
        // Una serie está en una sola carpeta física: la que ya tenía registrada si sigue allí; si no, la primera donde aparece.
        Dictionary<string, string?> recorded;
        await using (var db = await contextFactory.CreateDbContextAsync(ct))
            recorded = (await db.LibraryFolders.AsNoTracking().Where(f => f.Root == root).Select(f => new { f.Name, f.Location }).ToListAsync(ct))
                .GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Location, StringComparer.OrdinalIgnoreCase);
        var onDisk = new Dictionary<string, (string Physical, DateTime Date)>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, list) in all)
        {
            var mine = recorded.TryGetValue(name, out var loc) ? loc ?? primary : null;
            var hit = list.FindIndex(x => mine is not null && string.Equals(x.Physical, mine, StringComparison.OrdinalIgnoreCase));
            onDisk[name] = list[hit >= 0 ? hit : 0];
        }
        var result = await SyncAsync(root, primary, onDisk, online, full, ct);
        return result with { SeriesCreated = result.SeriesCreated + await CreateLocalSeriesAsync(ct) };
    }

    /// <summary>
    /// Fichas para lo ya indexado que no tiene serie (las carpetas que no cambiaron no se releen): por carpeta de serie, la
    /// ficha que ya tenga su carpeta o una nueva de la biblioteca. Solo con la opción encendida. Devuelve cuántas creó.
    /// </summary>
    public async Task<int> CreateLocalSeriesAsync(CancellationToken ct = default)
    {
        if (!await AutoLocalAsync(ct)) return 0;
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var orphans = await db.LocalChapters.Where(c => c.SeriesId == null).ToListAsync(ct);
        if (orphans.Count == 0) return 0;
        var series = await db.Series.Select(s => new SeriesRef(s.Id, s.Url, s.SourceId, s.FolderName, s.UnifiedIntoId)).ToListAsync(ct);
        var byId = series.ToDictionary(s => s.Id);
        var byFolder = series.Where(s => s.FolderName is not null).GroupBy(s => s.FolderName!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g =>
            {
                var s = g.FirstOrDefault(x => x.UnifiedIntoId is null) ?? g.First();
                return s.UnifiedIntoId is { } b && byId.TryGetValue(b, out var bs) ? bs : s;
            }, StringComparer.OrdinalIgnoreCase);
        var created = new Dictionary<(LibraryRoot, string), Series>();
        var now = clock.UtcNow;
        foreach (var row in orphans)
        {
            if (FolderMatch(byFolder, row.RelativePath) is { } existing)
            {
                row.SeriesId = existing.Id;
                continue;
            }
            if (LocalSeries.FolderOf(row.RelativePath) is not { } folder) continue;
            if (!created.TryGetValue((row.Root, folder), out var local))
            {
                local = LocalSeries.Create(row.Root, folder, now);
                db.Series.Add(local);
                created[(row.Root, folder)] = local;
            }
            row.Series = local;
        }
        await db.SaveChangesAsync(ct);
        if (created.Count > 0) logger.LogInformation("Biblioteca: {Count} fichas nuevas para carpetas de manga sin ficha", created.Count);
        return created.Count;
    }

    /// <summary>Relee una sola carpeta física de una raíz (la importación y el vigilante la usan; también las pruebas).</summary>
    public async Task<IndexResult> RefreshAsync(LibraryRoot root, string rootPath, bool full = false, CancellationToken ct = default)
    {
        var physical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        var top = await _enumerator.ListTopFoldersAsync(new FsRoot(physical, physical), ct);
        if (top is null) return IndexResult.None; // disco desconectado o carpeta aún sin crear: no se toca nada
        var onDisk = top.ToDictionary(kv => kv.Key, kv => (physical, kv.Value), StringComparer.OrdinalIgnoreCase);
        var primary = library?.RootPath(root) ?? physical;
        return await SyncAsync(root, primary, onDisk, new HashSet<string>([physical], StringComparer.OrdinalIgnoreCase), full, ct, only: physical);
    }

    /// <param name="only">Solo se relee esta carpeta física: lo registrado en otras no se toca.</param>
    private async Task<IndexResult> SyncAsync(LibraryRoot root, string primary, Dictionary<string, (string Physical, DateTime Date)> onDisk,
        HashSet<string> online, bool full, CancellationToken ct, string? only = null)
    {
        string? LocationOf(string physical) => string.Equals(physical, primary, StringComparison.OrdinalIgnoreCase) ? null : physical;
        string PhysicalOf(LibraryFolder f) => f.Location ?? primary;

        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var known = await db.LibraryFolders.Where(f => f.Root == root).ToListAsync(ct);
        var removed = 0;
        var kept = 0;
        var relocated = 0;
        var moved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in known.ToList())
        {
            if (onDisk.TryGetValue(f.Name, out var here))
            {
                var location = LocationOf(here.Physical);
                if (!string.Equals(f.Location, location, StringComparison.OrdinalIgnoreCase))
                {
                    // Releyendo solo una carpeta física: si la serie sigue en la suya, esta es otra con el mismo nombre y no cuenta.
                    if (only is not null && Directory.Exists(Path.Combine(PhysicalOf(f), f.Name)))
                    {
                        onDisk.Remove(f.Name);
                        continue;
                    }
                    // La serie está ahora en otra carpeta física (se movió o la de antes se quitó): se relee entera allí. Si la
                    // fecha de su carpeta es la misma que la del índice, es la misma carpeta vista desde otra raíz (la
                    // importación: la biblioteca anterior pasa de principal a adicional sin moverse) y basta con anotar
                    // dónde está; los capítulos van relativos a su carpeta física, así que siguen valiendo.
                    f.Location = location;
                    if (f.ModifiedAt != here.Date) moved.Add(f.Name);
                    else relocated++;
                }
                library?.Remember(root, f.Name, location);
                continue;
            }
            var physical = PhysicalOf(f);
            if (only is not null && !string.Equals(physical, only, StringComparison.OrdinalIgnoreCase)) continue; // de otra carpeta física
            if (!online.Contains(physical) || library is not null && !library.IsConfigured(root, f.Location))
            {
                kept++; // sin conexión o quitada de Ajustes: el índice se conserva tal cual
                continue;
            }
            var prefix = f.Name + "/";
            removed += await db.LocalChapters.Where(c => c.Root == root && c.RelativePath.StartsWith(prefix)).ExecuteDeleteAsync(ct);
            db.LibraryFolders.Remove(f);
            library?.Forget(root, f.Name);
        }
        await db.SaveChangesAsync(ct);

        var dates = known.Where(f => onDisk.ContainsKey(f.Name) && !moved.Contains(f.Name)).GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().ModifiedAt, StringComparer.OrdinalIgnoreCase);
        var diff = FolderSnapshot.Compare(dates, onDisk.ToDictionary(kv => kv.Key, kv => kv.Value.Date, StringComparer.OrdinalIgnoreCase), full);
        var changed = diff.Changed;

        // Lectura en paralelo (CPU y disco, con turno de DiskGate); la escritura, por carpeta en una transacción.
        var scans = new ConcurrentDictionary<string, List<ChapterScan>>(StringComparer.OrdinalIgnoreCase);
        await Parallel.ForEachAsync(changed, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount / 2), CancellationToken = ct },
            async (name, token) => scans[name] = await ScanFolderAsync(onDisk[name].Physical, name, token));

        var chapters = 0;
        var before = known.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var name in changed)
        {
            var (physical, date) = onDisk[name];
            chapters += await SaveFolderAsync(root, name, date, LocationOf(physical), scans[name], ct);
            library?.Remember(root, name, LocationOf(physical));
            if (!before.Contains(name) && FolderAdded is { } added)
            {
                try { await added(root, physical, name, ct); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or DbUpdateException)
                {
                    logger.LogWarning(e, "No se pudieron recuperar los datos guardados de «{Folder}»", name);
                }
            }
        }
        if (changed.Count + removed + relocated > 0)
            logger.LogInformation("Índice {Root}: {Folders} carpetas releídas, {Chapters} capítulos, {Removed} quitados, {Kept} conservadas sin conexión, {Relocated} reubicadas sin releer",
                root, changed.Count, chapters, removed, kept, relocated);
        // En cada pasada (es barato): también arregla las que quedaron de antes (como las de una primera configuración que
        // cambió la carpeta de la biblioteca después de leer la de por defecto).
        if (await PruneEmptyLocalSeriesAsync(db, ct) is > 0 and var pruned)
            logger.LogInformation("Índice {Root}: {Pruned} series de la biblioteca sin archivos ni carpeta, quitadas", root, pruned);
        return new IndexResult(changed.Count, chapters, removed, kept, relocated);
    }

    /// <summary>
    /// Quita las series de la biblioteca (las creadas para una carpeta copiada a mano) que se quedaron sin capítulos y sin
    /// carpeta: se borró la carpeta o Koma apunta ahora a otra biblioteca. No toca las unidas a otra serie (sus capítulos
    /// cuentan para aquella) ni las que tienen carpeta (vacía o sin conexión: su índice se conserva).
    /// </summary>
    internal static async Task<int> PruneEmptyLocalSeriesAsync(MangaDbContext db, CancellationToken ct)
    {
        var folders = (await db.LibraryFolders.Select(f => f.Name).ToListAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var empty = await db.Series
            .Where(s => s.SourceId == LocalSeries.SourceId && s.UnifiedIntoId == null
                        && !db.LocalChapters.Any(c => c.SeriesId == s.Id) && !db.Series.Any(m => m.UnifiedIntoId == s.Id))
            .ToListAsync(ct);
        var gone = empty.Where(s => s.FolderName is null || !folders.Contains(s.FolderName.Split('/')[0])).ToList();
        if (gone.Count == 0) return 0;
        db.Series.RemoveRange(gone);
        await db.SaveChangesAsync(ct);
        return gone.Count;
    }

    /// <summary>Indexa un capítulo concreto (al terminar de descargarlo) y devuelve su fila.</summary>
    /// <param name="rootPath">La carpeta física donde está (la principal o una adicional).</param>
    public async Task<LocalChapter?> IndexChapterAsync(LibraryRoot root, string rootPath, string fullPath, CancellationToken ct = default)
    {
        var scan = Scan(rootPath, fullPath);
        if (scan is null) return null;
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var row = await db.LocalChapters.FirstOrDefaultAsync(c => c.Root == root && c.RelativePath == scan.RelativePath, ct);
        if (row is null)
        {
            row = new LocalChapter { Root = root, RelativePath = scan.RelativePath };
            db.LocalChapters.Add(row);
        }
        Apply(row, scan);
        await LinkAsync(db, [row], [scan], ct, await AutoLocalAsync(ct), clock.UtcNow);
        await db.SaveChangesAsync(ct);
        if (library is not null)
        {
            var folder = scan.RelativePath.Split('/')[0];
            var physical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
            library.Remember(root, folder, string.Equals(physical, library.RootPath(root), StringComparison.OrdinalIgnoreCase) ? null : physical);
        }
        return row;
    }

    private async Task<int> SaveFolderAsync(LibraryRoot root, string name, DateTime modified, string? location, List<ChapterScan> scans, CancellationToken ct)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var prefix = name + "/";
        var rows = await db.LocalChapters.Where(c => c.Root == root && c.RelativePath.StartsWith(prefix)).ToListAsync(ct);
        var byPath = rows.ToDictionary(r => r.RelativePath, StringComparer.OrdinalIgnoreCase);
        var touched = new List<LocalChapter>();
        foreach (var s in scans)
        {
            if (!byPath.Remove(s.RelativePath, out var row))
            {
                row = new LocalChapter { Root = root, RelativePath = s.RelativePath };
                db.LocalChapters.Add(row);
            }
            Apply(row, s);
            touched.Add(row);
        }
        db.LocalChapters.RemoveRange(byPath.Values); // ya no están en disco
        await LinkAsync(db, touched, scans, ct, await AutoLocalAsync(ct), clock.UtcNow);
        var folder = await db.LibraryFolders.FirstOrDefaultAsync(f => f.Root == root && f.Name == name, ct);
        if (folder is null) db.LibraryFolders.Add(new LibraryFolder { Root = root, Name = name, ModifiedAt = modified, Location = location });
        else
        {
            folder.ModifiedAt = modified;
            folder.Location = location;
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return scans.Count;
    }

    private void Apply(LocalChapter row, ChapterScan s) => ApplyScan(row, s, clock.UtcNow);

    /// <summary>Copia lo leído del disco en la fila del índice (también lo usa la importación).</summary>
    public static void ApplyScan(LocalChapter row, ChapterScan s, DateTime now)
    {
        row.Format = s.Format;
        row.PageCount = Math.Max(s.PageCount, 0);
        row.ValidPages = Math.Min(s.PagesFound, row.PageCount);
        row.Bytes = s.Bytes;
        row.State = s.State;
        row.SourceId = s.SourceId;
        row.SourceChapterId = s.SourceChapterId;
        row.ChapterNumber = s.Number is { } n && ChapterNumber.TryParse(n, out var cn) ? cn.Text : s.Number;
        row.Title = string.IsNullOrWhiteSpace(s.Title) ? null : s.Title.Trim();
        row.ModifiedAt = s.ModifiedAt;
        row.IndexedAt = now;
    }

    /// <summary>Crea las fichas «de tu biblioteca» (<see cref="LocalSeries"/>) de las carpetas sin serie; sin él, no.</summary>
    private async Task<bool> AutoLocalAsync(CancellationToken ct) => options is not null && (await options.GetAsync(ct)).AutoLocalSeries;

    /// <summary>
    /// Asocia los capítulos a su serie (por la URL de la ficha o, si el capítulo no la trae, por la carpeta de la serie: la
    /// más interna que tenga ficha, p. ej. «Mangas/One Piece») y a su versión (por el id del capítulo en la fuente o, si no lo
    /// hay, por el número). Con <paramref name="autoLocal"/>, la carpeta sin ficha recibe una de la biblioteca.
    /// </summary>
    private static async Task LinkAsync(MangaDbContext db, List<LocalChapter> rows, List<ChapterScan> scans, CancellationToken ct,
        bool autoLocal = false, DateTime now = default)
    {
        if (rows.Count == 0) return;
        var series = await db.Series.Select(s => new SeriesRef(s.Id, s.Url, s.SourceId, s.FolderName, s.UnifiedIntoId)).ToListAsync(ct);
        // Fusión de fuentes: los capítulos de una serie que alimenta a otra pertenecen a la base (también por su carpeta:
        // una serie de la biblioteca asociada a otra le sigue pasando lo que se copie a su carpeta).
        var byId = series.ToDictionary(s => s.Id);
        var owner = series.ToDictionary(s => s.Id, s => s.UnifiedIntoId is { } b && byId.TryGetValue(b, out var bs) ? bs : s);
        var byUrl = series.GroupBy(s => Norm(s.Url)).ToDictionary(g => g.Key, g => owner[g.First().Id]);
        var byFolder = series.Where(s => s.FolderName is not null).GroupBy(s => s.FolderName!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => owner[(g.FirstOrDefault(s => s.UnifiedIntoId is null) ?? g.First()).Id], StringComparer.OrdinalIgnoreCase);
        var byPath = scans.ToDictionary(s => s.RelativePath, StringComparer.OrdinalIgnoreCase);
        var owners = new Dictionary<LocalChapter, int>();
        var created = new Dictionary<(LibraryRoot, string), Series>();
        foreach (var row in rows)
        {
            if (!byPath.TryGetValue(row.RelativePath, out var s)) continue;
            var found = byUrl.TryGetValue(Norm(s.MangaUrl), out var u) ? u : FolderMatch(byFolder, row.RelativePath);
            if (found is null)
            {
                // Sin ficha: una de la biblioteca para su carpeta (se guarda con el resto; el id llega al guardar).
                if (!autoLocal || LocalSeries.FolderOf(row.RelativePath) is not { } folder) continue;
                if (!created.TryGetValue((row.Root, folder), out var local))
                {
                    local = LocalSeries.Create(row.Root, folder, now);
                    db.Series.Add(local);
                    created[(row.Root, folder)] = local;
                }
                row.Series = local;
                continue;
            }
            row.SeriesId = found.Id;
            row.SourceId ??= found.SourceId;
            owners[row] = found.Id;
        }
        if (owners.Count == 0) return;
        var seriesIds = owners.Values.Distinct().ToList();
        var versions = await db.ChapterVersions.Where(v => seriesIds.Contains(v.Chapter!.SeriesId))
            .Select(v => new { v.Id, v.SourceChapterId, v.Chapter!.SeriesId, v.Chapter.Number }).ToListAsync(ct);
        var bySourceId = versions.GroupBy(v => (v.SeriesId, v.SourceChapterId)).ToDictionary(g => g.Key, g => g.First().Id);
        var byNumber = versions.GroupBy(v => (v.SeriesId, v.Number)).ToDictionary(g => g.Key, g => g.First().Id);
        foreach (var (row, seriesId) in owners)
        {
            row.ChapterVersionId = row.SourceChapterId is { } sc && bySourceId.TryGetValue((seriesId, sc), out var id) ? id
                : row.ChapterNumber is { } n && byNumber.TryGetValue((seriesId, n), out var byNum) ? byNum
                : null;
        }
    }

    private sealed record SeriesRef(int Id, string Url, string SourceId, string? FolderName, int? UnifiedIntoId);

    /// <summary>La serie de la carpeta más interna del capítulo que tenga ficha («Mangas/One Piece» antes que «Mangas»).</summary>
    private static SeriesRef? FolderMatch(Dictionary<string, SeriesRef> byFolder, string relativePath)
    {
        var parts = relativePath.Split('/');
        for (var n = parts.Length - 1; n >= 1; n--)
        {
            if (byFolder.TryGetValue(string.Join('/', parts, 0, n), out var hit)) return hit;
        }
        return null;
    }

    public static string Norm(string? url) => (url ?? "").Trim().TrimEnd('/').Replace("http://", "https://", StringComparison.OrdinalIgnoreCase)
        .Replace("://www.", "://", StringComparison.OrdinalIgnoreCase).ToLowerInvariant();

    /// <summary>Los capítulos de una carpeta de serie (CBZ y carpetas de capítulo, con Koma.Library), leídos con <see cref="Scan"/>.</summary>
    private async Task<List<ChapterScan>> ScanFolderAsync(string rootPath, string name, CancellationToken ct)
    {
        var list = new List<ChapterScan>();
        try
        {
            var found = await _enumerator.EnumerateAsync([new FsRoot(rootPath, rootPath)],
                new Dictionary<string, IReadOnlyList<string>> { [rootPath] = [name] }, ct: ct);
            foreach (var e in found.Entries)
            {
                // Solo lo que está dentro de la carpeta de la serie (una carpeta de serie con páginas sueltas no es un capítulo).
                if (!e.RelativePath.Contains('\\') && !e.RelativePath.Contains('/')) continue;
                // Una carpeta de capítulo cuenta si tiene su chapter.json o páginas numeradas.
                if (e.Kind == EntryKind.ChapterFolder && !File.Exists(Path.Combine(e.FullPath, ChapterManifest.FileName)) && e.PageCount == 0) continue;
                if (Scan(rootPath, e.FullPath) is { } s) list.Add(s);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("No se pudo leer la carpeta {Dir}: {Message}", Path.Combine(rootPath, name), e.Message);
        }
        return list;
    }

    /// <summary>Lee un capítulo (CBZ: solo el directorio del ZIP y el chapter.json; carpeta: nombres y chapter.json).</summary>
    public static ChapterScan? Scan(string rootPath, string fullPath)
    {
        try
        {
            var relative = Path.GetRelativePath(rootPath, fullPath).Replace('\\', '/');
            ChapterManifest? m;
            var indexes = new HashSet<int>();
            long bytes = 0;
            DateTime modified;
            ChapterFormat format;
            if (fullPath.EndsWith(".cbz", StringComparison.OrdinalIgnoreCase))
            {
                var fi = new FileInfo(fullPath);
                if (!fi.Exists) return null;
                format = ChapterFormat.Cbz;
                modified = fi.LastWriteTimeUtc;
                bytes = fi.Length;
                using var cbz = CbzReader.Open(fullPath);
                foreach (var e in cbz.Entries)
                {
                    if (ChapterArchive.PageIndex(e.Name) is { } i) indexes.Add(i);
                }
                m = cbz.ReadManifest();
            }
            else if (ComicFile.IsOther(fullPath))
            {
                // RAR, 7z, TAR, ZIP o PDF de otro programa: solo se cuentan sus páginas (sin descomprimir nada).
                var fi = new FileInfo(fullPath);
                if (!fi.Exists) return null;
                format = ChapterFormat.Archive;
                modified = fi.LastWriteTimeUtc;
                bytes = fi.Length;
                var count = ComicFile.CountPages(fullPath);
                for (var i = 1; i <= count; i++) indexes.Add(i);
                m = null;
            }
            else
            {
                if (!Directory.Exists(fullPath)) return null;
                format = ChapterFormat.Folder;
                modified = Directory.GetLastWriteTimeUtc(fullPath);
                foreach (var f in new DirectoryInfo(fullPath).EnumerateFiles())
                {
                    if (ChapterArchive.PageIndex(f.Name) is { } i)
                    {
                        indexes.Add(i);
                        bytes += f.Length;
                    }
                }
                m = ChapterManifest.Load(Path.Combine(fullPath, ChapterManifest.FileName));
            }
            // Las páginas quitadas que siguen en el archivo no cuentan como encontradas (ya cuentan como quitadas).
            var excluded = m?.ExcludedPages().ToHashSet() ?? [];
            var pages = indexes.Count(i => !excluded.Contains(i));
            var pageCount = m?.PageCount ?? indexes.Count;
            // Sin chapter.json (CBZ de otro programa): el número sale del nombre del archivo.
            return new ChapterScan(relative, format, pageCount, pages, excluded.Count, bytes,
                m?.Text("source"), m?.UploadId, m?.Text("chapter") ?? NumberFromName(fullPath), m?.Text("mangaUrl"), m?.Text("manga"), m?.Status, modified, m?.Text("title"));
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException
                                       or SharpCompress.Common.ArchiveException or NotSupportedException)
        {
            return null; // archivo en uso o dañado: se volverá a intentar cuando cambie la carpeta
        }
    }
}
