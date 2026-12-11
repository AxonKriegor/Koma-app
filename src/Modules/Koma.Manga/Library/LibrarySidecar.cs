using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Koma.Core;
using Koma.Core.Naming;
using Koma.Core.Text;
using Koma.Manga.Domain;
using Koma.Manga.Persistence;
using Koma.Manga.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Koma.Manga.Library;

/// <summary>Lo que se guarda de una serie junto a sus archivos (<c>.koma/series/&lt;carpeta&gt;.json</c>).</summary>
/// <param name="Cover">La carátula guardada al lado (<c>portadas/&lt;carpeta&gt;.jpg</c>), si hay.</param>
/// <param name="CoverUrl">De dónde salió la carátula (de la fuente o de AniList), para seguir usándola.</param>
public sealed record SidecarSeries(
    int Version, string Folder, string Title, string? Source, string? Url, int? AniListId,
    ReadStatus ReadStatus, int? Rating, string? Note, IReadOnlyList<string> Tags, IReadOnlyList<string> Genres,
    string? Synopsis, string? MetaSynopsis, string? Authors, string? Artists, int? Year, int? Score, bool Adult,
    string? ReaderMode, string? ReaderDirection, string? Cover, bool CustomCover, string? CoverUrl,
    IReadOnlyList<SidecarReading> Reading, DateTime UpdatedAt);

/// <summary>Por dónde va la lectura de un capítulo (<see cref="File"/>: su nombre dentro de la carpeta de la serie).</summary>
public sealed record SidecarReading(string File, string? Chapter, int Page, int Pages, bool Finished, DateTime? ViewedAt);

/// <summary>
/// Los datos de la biblioteca junto a los mangas: en cada carpeta de biblioteca, una carpeta oculta
/// <c>.koma</c> con un JSON por serie (título, fuente, AniList, estado, nota, etiquetas, lo leído) y su carátula. Si Koma
/// se reinstala, o la carpeta se usa en otro equipo, al leerla por primera vez recupera todo eso.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Escribe: lo pide quien cambia algo de una serie (<see cref="Touch"/>) y se guarda a los pocos segundos; al
/// arrancar, <see cref="ExportAllAsync"/> pone al día toda la biblioteca (solo reescribe lo que cambió).</item>
/// <item>Lee: al indexar una carpeta de serie que la base no conocía (<see cref="ImportAsync"/>). Lo que la base ya tiene
/// manda: solo se completa lo que falta.</item>
/// <item>No guarda nada si la carpeta de la serie no está (disco sin conexión).</item>
/// </list>
/// </remarks>
public sealed class LibrarySidecarService : IDisposable
{
    /// <summary>La carpeta oculta en cada carpeta de biblioteca.</summary>
    public const string FolderName = ".koma";

    public const int Version = 1;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly IDbContextFactory<MangaDbContext> _contextFactory;
    private readonly LibraryPaths _library;
    private readonly MangaPaths _paths;
    private readonly CoverService _covers;
    private readonly IClock _clock;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<int, byte> _dirty = new();
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly Timer _timer;

    public LibrarySidecarService(IDbContextFactory<MangaDbContext> contextFactory, LibraryPaths library, MangaPaths paths, CoverService covers, IClock clock,
        ILogger<LibrarySidecarService> logger)
    {
        _contextFactory = contextFactory;
        _library = library;
        _paths = paths;
        _covers = covers;
        _clock = clock;
        _logger = logger;
        _timer = new Timer(_ => _ = FlushAsync(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>Cuánto se espera desde el último cambio para escribir (varios cambios seguidos, una sola escritura).</summary>
    public TimeSpan Delay { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>Cambió algo de la serie: su archivo se reescribe en unos segundos.</summary>
    public void Touch(int seriesId)
    {
        _dirty[seriesId] = 0;
        _timer.Change(Delay, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Cambió la lectura de estos capítulos (marcar leídos): sus series.</summary>
    public async Task TouchChaptersAsync(IReadOnlyCollection<int> localChapterIds, CancellationToken ct = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(ct);
        foreach (var id in await db.LocalChapters.Where(c => localChapterIds.Contains(c.Id) && c.SeriesId != null).Select(c => c.SeriesId!.Value).Distinct().ToListAsync(ct))
            Touch(id);
    }

    /// <summary>Escribe ya lo pendiente.</summary>
    public async Task FlushAsync(CancellationToken ct = default)
    {
        foreach (var id in _dirty.Keys.ToList())
        {
            _dirty.TryRemove(id, out _);
            try { await WriteAsync(id, ct); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                _logger.LogWarning(e, "No se pudieron guardar los datos de la serie {Id} junto a sus archivos", id);
            }
        }
    }

    /// <summary>Pone al día los archivos de toda la biblioteca (al arrancar). Devuelve cuántos reescribió.</summary>
    public async Task<int> ExportAllAsync(CancellationToken ct = default)
    {
        List<int> ids;
        await using (var db = await _contextFactory.CreateDbContextAsync(ct))
            ids = await db.LocalChapters.Where(c => c.SeriesId != null).Select(c => c.SeriesId!.Value).Distinct().ToListAsync(ct);
        var written = 0;
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            try { written += await WriteAsync(id, ct); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                _logger.LogWarning(e, "No se pudieron guardar los datos de la serie {Id} junto a sus archivos", id);
            }
        }
        if (written > 0) _logger.LogInformation("Biblioteca: datos de {Count} series guardados junto a sus archivos (.koma)", written);
        return written;
    }

    // ===================================================================== escribir

    /// <summary>Escribe el archivo de la serie en cada carpeta donde tiene capítulos. Devuelve cuántos cambiaron.</summary>
    public async Task<int> WriteAsync(int seriesId, CancellationToken ct = default)
    {
        await _writing.WaitAsync(ct);
        try
        {
            await using var db = await _contextFactory.CreateDbContextAsync(ct);
            var s = await db.Series.AsNoTracking().Include(x => x.Tags).ThenInclude(t => t.Tag).Include(x => x.Genres).ThenInclude(g => g.Genre)
                .AsSplitQuery().FirstOrDefaultAsync(x => x.Id == seriesId, ct);
            if (s is null) return 0;
            var chapters = await db.LocalChapters.AsNoTracking().Where(c => c.SeriesId == seriesId)
                .Select(c => new { c.Id, c.Root, c.RelativePath, c.ChapterNumber }).ToListAsync(ct);
            if (chapters.Count == 0) return 0;
            var ids = chapters.Select(c => c.Id).ToList();
            var positions = await db.ReadingPositions.AsNoTracking().Where(p => ids.Contains(p.LocalChapterId)).ToDictionaryAsync(p => p.LocalChapterId, ct);
            var local = LocalSeries.IsLocal(s.SourceId);
            var changed = 0;
            foreach (var folder in chapters.GroupBy(c => (c.Root, Top: c.RelativePath.Split('/')[0])))
            {
                var physical = _library.SeriesRoot(folder.Key.Root, folder.Key.Top);
                if (!Directory.Exists(Path.Combine(physical, folder.Key.Top))) continue; // sin conexión
                var reading = folder.Where(c => positions.ContainsKey(c.Id))
                    .Select(c => (Chapter: c, Position: positions[c.Id]))
                    .OrderBy(x => ChapterNumber.TryParse(x.Chapter.ChapterNumber, out var n) ? n.SortKey : double.MaxValue).ThenBy(x => x.Chapter.RelativePath, StringComparer.Ordinal)
                    .Select(x => new SidecarReading(x.Chapter.RelativePath[(folder.Key.Top.Length + 1)..], x.Chapter.ChapterNumber, x.Position.Page, x.Position.Pages,
                        x.Position.Finished, x.Position.ViewedAt ?? x.Position.UpdatedAt))
                    .ToList();
                var cover = SaveCover(s, physical, folder.Key.Top);
                // La fecha es la del último cambio (no la de hoy): así reescribir lo mismo no cambia el archivo.
                var updated = new[] { s.UpdatedAt, s.MetaUpdatedAt ?? DateTime.MinValue }
                    .Concat(folder.Where(c => positions.ContainsKey(c.Id)).Select(c => positions[c.Id].UpdatedAt)).Max();
                var data = new SidecarSeries(Version, folder.Key.Top, s.Title, local ? null : s.SourceId, local ? null : s.Url, s.AniListId,
                    s.ReadStatus, s.Rating, s.UserNote, [.. s.Tags.Select(t => t.Tag!.Name).Order(StringComparer.CurrentCulture)],
                    [.. s.Genres.Select(g => g.Genre!.Name).Order(StringComparer.CurrentCulture)],
                    s.Synopsis, s.MetaSynopsis, s.Authors, s.Artists, s.MetaYearStart, s.MetaScore, s.IsAdult, s.ReaderMode, s.ReaderDirection,
                    cover, s.CustomCover is not null, Uri.TryCreate(s.CoverUrl, UriKind.Absolute, out _) ? s.CoverUrl : null, reading, updated);
                if (WriteIfChanged(Path.Combine(Dir(physical, create: true), "series", folder.Key.Top + ".json"), JsonSerializer.SerializeToUtf8Bytes(data, Json))) changed++;
            }
            return changed;
        }
        finally
        {
            _writing.Release();
        }
    }

    /// <summary>Copia la carátula que se ve (la propia o la de la fuente o AniList, ya bajada) a <c>.koma/portadas</c>.</summary>
    private string? SaveCover(Series s, string physical, string folder)
    {
        var source = BookcaseService.CustomFile(s.CustomCover) is { } custom && File.Exists(custom) ? custom
            : Uri.TryCreate(s.CoverUrl, UriKind.Absolute, out _) && _covers.CachedFile(s.CoverUrl!) is { } cached && File.Exists(cached) ? cached
            : null;
        if (source is null) return null;
        var name = Path.Combine("portadas", folder + ".jpg");
        var target = Path.Combine(Dir(physical, create: true), name);
        var info = new FileInfo(target);
        if (!info.Exists || info.Length != new FileInfo(source).Length)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source, target, overwrite: true);
        }
        return name.Replace('\\', '/');
    }

    private static bool WriteIfChanged(string file, byte[] bytes)
    {
        if (File.Exists(file) && File.ReadAllBytes(file).AsSpan().SequenceEqual(bytes)) return false;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp = file + ".tmp";
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, file, overwrite: true);
        return true;
    }

    /// <summary>La carpeta <c>.koma</c> de una carpeta de biblioteca (oculta).</summary>
    private static string Dir(string physicalRoot, bool create)
    {
        var dir = Path.Combine(physicalRoot, FolderName);
        if (create && !Directory.Exists(dir))
        {
            var info = Directory.CreateDirectory(dir);
            info.Attributes |= FileAttributes.Hidden;
        }
        return dir;
    }

    // ===================================================================== leer

    /// <summary>
    /// Una carpeta de serie que la base no conocía: si su carpeta de biblioteca guarda sus datos, la serie que quedó con sus
    /// capítulos recupera lo que no tenga (título, AniList, estado, nota, etiquetas, carátula y lo leído).
    /// </summary>
    public async Task<bool> ImportAsync(LibraryRoot root, string physicalRoot, string folder, CancellationToken ct = default)
    {
        var file = Path.Combine(physicalRoot, FolderName, "series", folder + ".json");
        if (!File.Exists(file)) return false;
        SidecarSeries? data;
        try { data = JsonSerializer.Deserialize<SidecarSeries>(await File.ReadAllBytesAsync(file, ct), Json); }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(e, "No se pudieron leer los datos guardados de «{Folder}»", folder);
            return false;
        }
        if (data is null || data.Version > Version) return false;

        await using var db = await _contextFactory.CreateDbContextAsync(ct);
        var prefix = folder + "/";
        var chapters = await db.LocalChapters.Where(c => c.Root == root && c.RelativePath.StartsWith(prefix)).ToListAsync(ct);
        var seriesId = chapters.Where(c => c.SeriesId != null).GroupBy(c => c.SeriesId!.Value).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();
        if (seriesId == 0) return false;
        var s = await db.Series.Include(x => x.Tags).Include(x => x.Genres).FirstAsync(x => x.Id == seriesId, ct);

        // Lo que la base ya tiene manda: solo se completa lo que falta.
        if (LocalSeries.IsLocal(s.SourceId) && data.Title.Length > 0 && LocalSeries.Create(root, folder, s.AddedAt).Title == s.Title)
        {
            s.Title = data.Title;
            s.TitleNormalized = TitleNormalizer.Normalize(data.Title);
        }
        if (s.ReadStatus == ReadStatus.None) s.ReadStatus = data.ReadStatus;
        s.Rating ??= data.Rating;
        s.UserNote ??= data.Note;
        s.AniListId ??= data.AniListId;
        s.Synopsis ??= data.Synopsis;
        s.MetaSynopsis ??= data.MetaSynopsis;
        s.Authors ??= data.Authors;
        s.Artists ??= data.Artists;
        s.MetaYearStart ??= data.Year;
        s.MetaScore ??= data.Score;
        s.ReaderMode ??= data.ReaderMode;
        s.ReaderDirection ??= data.ReaderDirection;
        s.IsAdult |= data.Adult;
        // Con sus datos de AniList ya puestos, no hace falta volver a buscarla.
        if (data.AniListId is not null) s.MetaUpdatedAt ??= data.UpdatedAt;
        await AddNamesAsync(db, s, data, ct);
        RestoreCover(s, data, physicalRoot);

        // Lo leído: por el nombre del archivo y, si se renombró, por el número del capítulo.
        var known = (await db.ReadingPositions.Where(p => chapters.Select(c => c.Id).Contains(p.LocalChapterId)).Select(p => p.LocalChapterId).ToListAsync(ct)).ToHashSet();
        var restored = 0;
        foreach (var r in data.Reading)
        {
            var chapter = chapters.FirstOrDefault(c => string.Equals(c.RelativePath, prefix + r.File, StringComparison.OrdinalIgnoreCase))
                          ?? (r.Chapter is { } n ? chapters.FirstOrDefault(c => c.ChapterNumber == n) : null);
            if (chapter is null || !known.Add(chapter.Id) || r.Pages < 1) continue;
            db.ReadingPositions.Add(new ReadingPosition
            {
                LocalChapterId = chapter.Id, Page = Math.Clamp(r.Page, 1, r.Pages), Pages = r.Pages, Finished = r.Finished,
                UpdatedAt = r.ViewedAt ?? data.UpdatedAt, ViewedAt = r.ViewedAt,
            });
            restored++;
        }
        await db.SaveChangesAsync(ct);
        _logger.LogInformation("Biblioteca: «{Title}» recuperó sus datos de {Folder} ({Count} capítulos con lectura)", s.Title, FolderName, restored);
        return true;
    }

    /// <summary>Etiquetas y géneros por su nombre (se crean si esta base no los tiene).</summary>
    private static async Task AddNamesAsync(MangaDbContext db, Series s, SidecarSeries data, CancellationToken ct)
    {
        if (data.Tags.Count > 0)
        {
            var tags = await db.Tags.ToListAsync(ct);
            foreach (var name in data.Tags)
            {
                var tag = tags.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.CurrentCultureIgnoreCase));
                if (tag is null) db.Tags.Add(tag = new Tag { Name = name });
                if (tag.Id == 0 || s.Tags.All(t => t.TagId != tag.Id)) s.Tags.Add(new SeriesTag { Series = s, Tag = tag });
            }
        }
        if (s.Genres.Count == 0 && data.Genres.Count > 0)
        {
            var genres = await db.Genres.ToListAsync(ct);
            foreach (var name in data.Genres)
            {
                var genre = genres.FirstOrDefault(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase));
                if (genre is null)
                {
                    db.Genres.Add(genre = new Genre { Name = name });
                    genres.Add(genre);
                }
                s.Genres.Add(new SeriesGenre { Series = s, Genre = genre });
            }
        }
    }

    /// <summary>La carátula guardada: como propia si lo era, o en la caché como la de su URL (se ve sin conexión).</summary>
    private void RestoreCover(Series s, SidecarSeries data, string physicalRoot)
    {
        if (data.Cover is null) return;
        var file = Path.Combine(physicalRoot, FolderName, data.Cover.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(file)) return;
        if (data.CustomCover && s.CustomCover is null)
        {
            Directory.CreateDirectory(_paths.CustomCoversDirectory);
            var target = Path.Combine(_paths.CustomCoversDirectory, $"{s.Id}-{_clock.UtcNow.Ticks}.jpg");
            File.Copy(file, target, overwrite: true);
            s.CustomCover = BookcaseService.CustomPrefix + target;
        }
        else if (!data.CustomCover && data.CoverUrl is { } url && (s.CoverUrl is null || s.CoverUrl == url))
        {
            s.CoverUrl = url;
            var cached = _covers.CachedFile(url);
            if (!File.Exists(cached))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(cached)!);
                File.Copy(file, cached);
            }
        }
    }

    private Timer? _exportTimer;
    private readonly CancellationTokenSource _stop = new();

    /// <summary>Al arrancar el módulo: pone al día toda la biblioteca un rato después (no compite con la primera lectura).</summary>
    public void Start(TimeSpan delay) => _exportTimer ??= new Timer(_ => _ = ExportInBackgroundAsync(), null, delay, Timeout.InfiniteTimeSpan);

    /// <summary>Encontró datos nuevos (AniList): se pone al día la biblioteca (solo se reescribe lo que cambió).</summary>
    public void RequestExport() => _ = ExportInBackgroundAsync();

    private async Task ExportInBackgroundAsync()
    {
        try { await ExportAllAsync(_stop.Token); }
        catch (OperationCanceledException) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ObjectDisposedException)
        {
            _logger.LogWarning(e, "No se pudieron guardar los datos de la biblioteca junto a los mangas");
        }
    }

    /// <summary>Al cerrar el módulo: se deja de exportar y se escribe lo pendiente.</summary>
    public async Task StopAsync()
    {
        _stop.Cancel();
        _exportTimer?.Dispose();
        _timer.Change(Timeout.Infinite, Timeout.Infinite);
        await FlushAsync();
    }

    public void Dispose()
    {
        _stop.Cancel();
        _exportTimer?.Dispose();
        _timer.Dispose();
        _writing.Dispose();
        _stop.Dispose();
    }
}
