using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Koma.Core;
using Koma.Manga.Domain;
using Koma.Manga.Persistence;

namespace Koma.Manga.Services;

/// <summary>Un estante personalizado con sus series en orden.</summary>
public sealed record BookcaseInfo(int Id, string Name, string Material, bool Led, string LedColor, int ChaptersPerVolume, int Order, IReadOnlyList<int> SeriesIds);

/// <summary>Aspecto de un estante (también el del estante «Todas», que se guarda como preferencia).</summary>
public sealed record BookcaseStyle(string Material = "ebano", bool Led = true, string LedColor = "calida", int ChaptersPerVolume = 10)
{
    public const string DefaultKey = "bookcase.default";
    public static readonly IReadOnlyList<string> Materials = ["ebano", "nogal", "roble", "blanco"];
    public static readonly IReadOnlyList<string> LedColors = ["calida", "fria", "acento"];

    /// <summary>Valores fuera de rango (de otra versión o editados a mano) vuelven a los de por defecto.</summary>
    public BookcaseStyle Normalized() => new(
        Materials.Contains(Material) ? Material : "ebano", Led, LedColors.Contains(LedColor) ? LedColor : "calida", Math.Clamp(ChaptersPerVolume, 1, 200));

    /// <summary>Lomos (tomos) de una serie con estos capítulos: al menos uno.</summary>
    public static int Volumes(int chapters, int perVolume) => Math.Max(1, (int)Math.Ceiling(chapters / (double)Math.Max(1, perVolume)));
}

/// <summary>
/// Estantes personalizados (Mis series y Listas › Estante): el usuario crea los que quiera, les pone nombre, material e
/// iluminación, y coloca en ellos sus series en el orden que prefiera. Una serie puede estar en varios estantes. Y la
/// portada personalizada de cada serie.
/// </summary>
public sealed class BookcaseService(IDbContextFactory<MangaDbContext> contextFactory, SettingsService settings, MangaPaths paths, IClock clock,
    ILogger<BookcaseService> logger)
{
    public async Task<IReadOnlyList<BookcaseInfo>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var cases = await db.Bookcases.AsNoTracking().Include(b => b.Items).OrderBy(b => b.Order).ThenBy(b => b.Id).ToListAsync(ct);
        return cases.Select(Info).ToList();
    }

    public async Task<BookcaseInfo?> GetAsync(int id, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var b = await db.Bookcases.AsNoTracking().Include(x => x.Items).FirstOrDefaultAsync(x => x.Id == id, ct);
        return b is null ? null : Info(b);
    }

    private static BookcaseInfo Info(Bookcase b) => new(b.Id, b.Name, b.Material, b.Led, b.LedColor, b.ChaptersPerVolume, b.Order,
        b.Items.OrderBy(i => i.Order).Select(i => i.SeriesId).ToList());

    public async Task<BookcaseInfo> CreateAsync(string name, BookcaseStyle? style = null, IReadOnlyList<int>? seriesIds = null, CancellationToken ct = default)
    {
        var s = (style ?? new BookcaseStyle()).Normalized();
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var b = new Bookcase
        {
            Name = CleanName(name), Material = s.Material, Led = s.Led, LedColor = s.LedColor, ChaptersPerVolume = s.ChaptersPerVolume, CreatedAt = clock.UtcNow,
            Order = (await db.Bookcases.MaxAsync(x => (int?)x.Order, ct) ?? 0) + 1,
        };
        var order = 0;
        foreach (var id in (seriesIds ?? []).Distinct()) b.Items.Add(new BookcaseSeries { SeriesId = id, Order = order++ });
        db.Bookcases.Add(b);
        await db.SaveChangesAsync(ct);
        return Info(b);
    }

    /// <summary>Cambia nombre y aspecto (no las series).</summary>
    public async Task UpdateAsync(int id, string name, BookcaseStyle style, CancellationToken ct = default)
    {
        var s = style.Normalized();
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var b = await db.Bookcases.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw new InvalidOperationException("El estante ya no existe.");
        b.Name = CleanName(name);
        b.Material = s.Material;
        b.Led = s.Led;
        b.LedColor = s.LedColor;
        b.ChaptersPerVolume = s.ChaptersPerVolume;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Borra el estante (las series siguen en la biblioteca).</summary>
    public async Task DeleteAsync(int id, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        await db.Bookcases.Where(b => b.Id == id).ExecuteDeleteAsync(ct);
    }

    /// <summary>Cambia el orden de los estantes (las pestañas).</summary>
    public async Task ReorderAsync(IReadOnlyList<int> ids, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var cases = await db.Bookcases.ToListAsync(ct);
        foreach (var b in cases) b.Order = ids.ToList().IndexOf(b.Id) is var i and >= 0 ? i + 1 : ids.Count + b.Id;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Pone la serie al final del estante (si ya estaba, no hace nada). Devuelve si se añadió.</summary>
    public async Task<bool> AddSeriesAsync(int bookcaseId, int seriesId, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        if (await db.BookcaseSeries.AnyAsync(x => x.BookcaseId == bookcaseId && x.SeriesId == seriesId, ct)) return false;
        if (!await db.Bookcases.AnyAsync(b => b.Id == bookcaseId, ct)) throw new InvalidOperationException("El estante ya no existe.");
        var order = (await db.BookcaseSeries.Where(x => x.BookcaseId == bookcaseId).MaxAsync(x => (int?)x.Order, ct) ?? -1) + 1;
        db.BookcaseSeries.Add(new BookcaseSeries { BookcaseId = bookcaseId, SeriesId = seriesId, Order = order });
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task RemoveSeriesAsync(int bookcaseId, int seriesId, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        await db.BookcaseSeries.Where(x => x.BookcaseId == bookcaseId && x.SeriesId == seriesId).ExecuteDeleteAsync(ct);
    }

    /// <summary>Deja las series del estante en este orden (las que no aparecen se quitan).</summary>
    public async Task SetSeriesAsync(int bookcaseId, IReadOnlyList<int> seriesIds, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.BookcaseSeries.Where(x => x.BookcaseId == bookcaseId).ExecuteDeleteAsync(ct);
        var existing = await db.Series.Where(s => seriesIds.Contains(s.Id)).Select(s => s.Id).ToListAsync(ct);
        var order = 0;
        foreach (var id in seriesIds.Distinct().Where(existing.Contains))
            db.BookcaseSeries.Add(new BookcaseSeries { BookcaseId = bookcaseId, SeriesId = id, Order = order++ });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>Mueve una serie a otra posición dentro del estante (0 = la primera).</summary>
    public async Task MoveSeriesAsync(int bookcaseId, int seriesId, int index, CancellationToken ct = default)
    {
        var info = await GetAsync(bookcaseId, ct) ?? throw new InvalidOperationException("El estante ya no existe.");
        var list = info.SeriesIds.ToList();
        if (!list.Remove(seriesId)) return;
        list.Insert(Math.Clamp(index, 0, list.Count), seriesId);
        await SetSeriesAsync(bookcaseId, list, ct);
    }

    /// <summary>Estantes en los que está la serie (para el menú «Añadir a estante»).</summary>
    public async Task<IReadOnlyList<int>> BookcasesOfAsync(int seriesId, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        return await db.BookcaseSeries.Where(x => x.SeriesId == seriesId).Select(x => x.BookcaseId).ToListAsync(ct);
    }

    public async Task<BookcaseStyle> DefaultStyleAsync(CancellationToken ct = default) =>
        ((await settings.GetAsync<BookcaseStyle>(BookcaseStyle.DefaultKey, ct)) ?? new BookcaseStyle()).Normalized();

    public Task SetDefaultStyleAsync(BookcaseStyle style, CancellationToken ct = default) => settings.SetAsync(BookcaseStyle.DefaultKey, style.Normalized(), ct);

    private static string CleanName(string name)
    {
        var n = (name ?? "").Trim();
        if (n.Length == 0) n = "Mi estante";
        return n.Length > 100 ? n[..100] : n;
    }

    // ===================================================================== portada personalizada

    /// <summary>
    /// Usa esta imagen como portada de la serie en toda la app (JPEG reducido en la carpeta de datos; el original no se
    /// toca). Devuelve la ruta guardada.
    /// </summary>
    public async Task<string> SetCustomCoverAsync(int seriesId, string imageFile, CancellationToken ct = default)
    {
        var data = await File.ReadAllBytesAsync(imageFile, ct);
        var jpeg = CoverService.Thumbnail(data, 600, 900) ?? throw new InvalidOperationException("El archivo no es una imagen que se pueda leer (JPG, PNG, WebP, AVIF o GIF).");
        Directory.CreateDirectory(paths.CustomCoversDirectory);
        var file = Path.Combine(paths.CustomCoversDirectory, $"{seriesId}-{clock.UtcNow.Ticks}.jpg");
        await File.WriteAllBytesAsync(file, jpeg, ct);
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var old = await db.Series.Where(s => s.Id == seriesId).Select(s => s.CustomCover).FirstOrDefaultAsync(ct);
        if (await db.Series.Where(s => s.Id == seriesId).ExecuteUpdateAsync(s => s.SetProperty(x => x.CustomCover, CustomPrefix + file), ct) == 0)
        {
            File.Delete(file);
            throw new InvalidOperationException("La serie ya no está en la biblioteca.");
        }
        DeleteCustom(old);
        return file;
    }

    /// <summary>Vuelve a la portada de la fuente (o la de la carpeta).</summary>
    public async Task ClearCustomCoverAsync(int seriesId, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var old = await db.Series.Where(s => s.Id == seriesId).Select(s => s.CustomCover).FirstOrDefaultAsync(ct);
        await db.Series.Where(s => s.Id == seriesId).ExecuteUpdateAsync(s => s.SetProperty(x => x.CustomCover, (string?)null), ct);
        DeleteCustom(old);
    }

    /// <summary>
    /// Pone la portada personalizada como <c>cover.jpg</c> de la carpeta de la serie (la ven los lectores
    /// de CBZ). La portada que hubiera se guarda una vez como <c>cover.original.*</c> para poder volver a ella.
    /// </summary>
    public static void WriteFolderCover(string folder, string jpeg)
    {
        if (!Directory.Exists(folder) || !File.Exists(jpeg)) return;
        foreach (var existing in Directory.EnumerateFiles(folder, "cover.*").Where(f => !Path.GetFileName(f).StartsWith("cover.original.", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            var original = Path.Combine(folder, "cover.original" + Path.GetExtension(existing));
            if (!Directory.EnumerateFiles(folder, "cover.original.*").Any()) File.Move(existing, original);
            else File.Delete(existing); // ya estaba guardada la original: esta es una personalizada anterior
        }
        File.Copy(jpeg, Path.Combine(folder, "cover.jpg"), overwrite: true);
    }

    /// <summary>Vuelve a dejar en la carpeta la portada original guardada por <see cref="WriteFolderCover"/>.</summary>
    public static void RestoreFolderCover(string folder)
    {
        if (!Directory.Exists(folder)) return;
        var original = Directory.EnumerateFiles(folder, "cover.original.*").FirstOrDefault();
        if (original is null) return;
        foreach (var current in Directory.EnumerateFiles(folder, "cover.*").Where(f => !Path.GetFileName(f).StartsWith("cover.original.", StringComparison.OrdinalIgnoreCase)).ToList())
            File.Delete(current);
        File.Move(original, Path.Combine(folder, "cover" + Path.GetExtension(original)));
    }

    /// <summary>Prefijo de <see cref="Series.CustomCover"/>: se pasa como «CoverUrl» y el cargador de portadas lo reconoce.</summary>
    public const string CustomPrefix = "custom:";

    /// <summary>Ruta del archivo de una portada personalizada («custom:…»), o null si no lo es.</summary>
    public static string? CustomFile(string? coverUrl) =>
        coverUrl is not null && coverUrl.StartsWith(CustomPrefix, StringComparison.Ordinal) ? coverUrl[CustomPrefix.Length..] : null;

    private void DeleteCustom(string? value)
    {
        if (CustomFile(value) is not { } file) return;
        try
        {
            // Solo se borra lo que está en la carpeta de portadas de la app.
            if (Path.GetFullPath(file).StartsWith(Path.GetFullPath(paths.CustomCoversDirectory), StringComparison.OrdinalIgnoreCase) && File.Exists(file)) File.Delete(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogInformation("No se pudo borrar la portada anterior {File}: {Message}", file, e.Message);
        }
    }
}
