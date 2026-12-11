using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Koma.Manga.Domain;
using Koma.Manga.Persistence;

namespace Koma.Manga.Services;

/// <summary>Una etiqueta propia con cuántas series la llevan.</summary>
public sealed record TagInfo(int Id, string Name, string? Color, int Order, int Count);

/// <summary>Una etiqueta en el editor: Id 0 = nueva; <see cref="Deleted"/> = se borra al guardar.</summary>
public sealed record TagEdit(int Id, string Name, string? Color, bool Deleted = false);

/// <summary>
/// Etiquetas o colecciones propias («Favoritas», «Para releer»…): crear, renombrar, colorear, ordenar y borrar, y
/// ponerlas o quitarlas a las series. Borrar una etiqueta no toca las series.
/// </summary>
public sealed class TagService(IDbContextFactory<MangaDbContext> contextFactory)
{
    public const int MaxName = 60;

    /// <summary>Colores que se ofrecen (los de las fuentes y los del tema, legibles en los dos temas).</summary>
    public static readonly IReadOnlyList<string> Palette =
        ["#3FB51E", "#3D9BFF", "#A78BFA", "#F472B6", "#F2B544", "#FB923C", "#F0707F", "#2DD4BF", "#94A3B8", "#E11D48"];

    public async Task<IReadOnlyList<TagInfo>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var counts = await db.SeriesTags.GroupBy(t => t.TagId).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
        var tags = await db.Tags.AsNoTracking().ToListAsync(ct);
        return tags.OrderBy(t => t.Order).ThenBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(t => new TagInfo(t.Id, t.Name, t.Color, t.Order, counts.GetValueOrDefault(t.Id))).ToList();
    }

    /// <summary>Crea una etiqueta al final de la lista (con el siguiente color de la paleta si no se indica).</summary>
    public async Task<TagInfo> CreateAsync(string name, string? color = null, CancellationToken ct = default)
    {
        name = CleanName(name);
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var all = await db.Tags.AsNoTracking().Select(t => new { t.Name, t.Order }).ToListAsync(ct);
        if (all.Any(t => Same(t.Name, name))) throw new InvalidOperationException($"Ya hay una etiqueta «{name}».");
        var tag = new Tag
        {
            Name = name,
            Color = NormalizeColor(color) ?? Palette[all.Count % Palette.Count],
            Order = all.Count == 0 ? 0 : all.Max(t => t.Order) + 1,
        };
        db.Tags.Add(tag);
        await db.SaveChangesAsync(ct);
        return new TagInfo(tag.Id, tag.Name, tag.Color, tag.Order, 0);
    }

    public async Task RenameAsync(int tagId, string name, CancellationToken ct = default)
    {
        name = CleanName(name);
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var tag = await db.Tags.FirstOrDefaultAsync(t => t.Id == tagId, ct) ?? throw new InvalidOperationException("La etiqueta ya no existe.");
        if ((await db.Tags.Where(t => t.Id != tagId).Select(t => t.Name).ToListAsync(ct)).Any(n => Same(n, name)))
            throw new InvalidOperationException($"Ya hay una etiqueta «{name}».");
        tag.Name = name;
        await db.SaveChangesAsync(ct);
    }

    public async Task SetColorAsync(int tagId, string? color, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var normalized = NormalizeColor(color);
        await db.Tags.Where(t => t.Id == tagId).ExecuteUpdateAsync(s => s.SetProperty(t => t.Color, normalized), ct);
    }

    /// <summary>Borra la etiqueta: las series que la llevaban siguen en la biblioteca.</summary>
    public async Task DeleteAsync(int tagId, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        await db.SeriesTags.Where(t => t.TagId == tagId).ExecuteDeleteAsync(ct);
        await db.Tags.Where(t => t.Id == tagId).ExecuteDeleteAsync(ct);
    }

    /// <summary>
    /// Guarda el editor de etiquetas de una vez: nombres, colores, orden (el de la lista), nuevas y borradas. Si algo no
    /// vale (nombre vacío o repetido), no se cambia nada.
    /// </summary>
    public async Task ApplyAsync(IReadOnlyList<TagEdit> edits, CancellationToken ct = default)
    {
        var kept = edits.Where(e => !e.Deleted).Select(e => e with { Name = CleanName(e.Name) }).ToList();
        var repeated = kept.GroupBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (repeated is not null) throw new InvalidOperationException($"Hay dos etiquetas «{repeated.Key}».");
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var existing = await db.Tags.ToDictionaryAsync(t => t.Id, ct);
        foreach (var gone in edits.Where(e => e.Deleted && e.Id > 0))
        {
            await db.SeriesTags.Where(t => t.TagId == gone.Id).ExecuteDeleteAsync(ct);
            if (existing.Remove(gone.Id, out var tag)) db.Tags.Remove(tag);
        }
        // Primero un nombre provisional: dos etiquetas pueden intercambiarse el nombre sin chocar con el índice único.
        foreach (var (e, i) in kept.Select((e, i) => (e, i)))
            if (e.Id > 0 && existing.TryGetValue(e.Id, out var tag) && !string.Equals(tag.Name, e.Name, StringComparison.Ordinal))
                tag.Name = $"\u0001{i}";
        await db.SaveChangesAsync(ct);
        for (var i = 0; i < kept.Count; i++)
        {
            var e = kept[i];
            if (e.Id > 0 && existing.TryGetValue(e.Id, out var tag))
            {
                tag.Name = e.Name;
                tag.Color = NormalizeColor(e.Color);
                tag.Order = i;
            }
            else db.Tags.Add(new Tag { Name = e.Name, Color = NormalizeColor(e.Color) ?? Palette[i % Palette.Count], Order = i });
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>Etiquetas de una serie (sus ids).</summary>
    public async Task<IReadOnlyList<int>> OfSeriesAsync(int seriesId, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        return await db.SeriesTags.Where(t => t.SeriesId == seriesId).Select(t => t.TagId).ToListAsync(ct);
    }

    /// <summary>Pone o quita una etiqueta a una serie (no falla si ya estaba así).</summary>
    public async Task SetAsync(int seriesId, int tagId, bool on, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var has = await db.SeriesTags.AnyAsync(t => t.SeriesId == seriesId && t.TagId == tagId, ct);
        if (on && !has)
        {
            if (!await db.Tags.AnyAsync(t => t.Id == tagId, ct)) throw new InvalidOperationException("La etiqueta ya no existe.");
            if (!await db.Series.AnyAsync(s => s.Id == seriesId, ct)) throw new InvalidOperationException("La serie ya no está en la biblioteca.");
            db.SeriesTags.Add(new SeriesTag { SeriesId = seriesId, TagId = tagId });
            await db.SaveChangesAsync(ct);
        }
        else if (!on && has)
            await db.SeriesTags.Where(t => t.SeriesId == seriesId && t.TagId == tagId).ExecuteDeleteAsync(ct);
    }

    /// <summary>Etiquetas de cada serie (para los filtros de Mis series y Listas).</summary>
    public async Task<Dictionary<int, int[]>> MapAsync(CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        return (await db.SeriesTags.Select(t => new { t.SeriesId, t.TagId }).ToListAsync(ct))
            .GroupBy(t => t.SeriesId).ToDictionary(g => g.Key, g => g.Select(x => x.TagId).ToArray());
    }

    public static string CleanName(string? name)
    {
        var clean = string.Join(' ', (name ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (clean.Length == 0) throw new InvalidOperationException("Escribe un nombre para la etiqueta.");
        return clean.Length > MaxName ? clean[..MaxName].TrimEnd() : clean;
    }

    /// <summary>«#RRGGBB» en mayúsculas, o null si no es un color válido.</summary>
    public static string? NormalizeColor(string? color)
    {
        var c = color?.Trim();
        if (string.IsNullOrEmpty(c)) return null;
        if (!c.StartsWith('#')) c = "#" + c;
        return c.Length == 7 && int.TryParse(c.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _) ? c.ToUpperInvariant() : null;
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.CurrentCultureIgnoreCase);
}
