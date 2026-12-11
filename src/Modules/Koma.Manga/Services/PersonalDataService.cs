using Microsoft.EntityFrameworkCore;
using Koma.Core;
using Koma.Core.Naming;
using Koma.Manga.Domain;
using Koma.Manga.Persistence;

namespace Koma.Manga.Services;

/// <summary>
/// Datos personales de una serie: valoración (1–10, que la interfaz muestra como 1–5 estrellas con medias), nota o reseña
/// y estado de lectura, con su cambio automático (Leyendo al abrir un capítulo; Completada al terminar el último de una
/// serie finalizada).
/// </summary>
public sealed class PersonalDataService(IDbContextFactory<MangaDbContext> contextFactory, IClock clock)
{
    public const int MaxNote = 4000;

    /// <summary>Lo reciente que tiene que ser una lectura para cambiar el estado sola.</summary>
    public static readonly TimeSpan AutoWindow = TimeSpan.FromHours(6);

    /// <summary>Valoración de 1 a 10 (null o 0: sin valorar).</summary>
    public async Task SetRatingAsync(int seriesId, int? rating, CancellationToken ct = default)
    {
        int? value = rating is null or <= 0 ? null : Math.Clamp(rating.Value, 1, 10);
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        await db.Series.Where(s => s.Id == seriesId).ExecuteUpdateAsync(s => s.SetProperty(x => x.Rating, value), ct);
    }

    /// <summary>Nota o reseña (vacía: se quita). Se guarda como mucho <see cref="MaxNote"/> caracteres.</summary>
    public async Task<string?> SetNoteAsync(int seriesId, string? note, CancellationToken ct = default)
    {
        var text = string.IsNullOrWhiteSpace(note) ? null : note.Trim().ReplaceLineEndings("\n");
        if (text is { Length: > MaxNote }) text = text[..MaxNote];
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        await db.Series.Where(s => s.Id == seriesId).ExecuteUpdateAsync(s => s.SetProperty(x => x.UserNote, text), ct);
        return text;
    }

    public async Task SetReadStatusAsync(int seriesId, ReadStatus status, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        await db.Series.Where(s => s.Id == seriesId).ExecuteUpdateAsync(s => s.SetProperty(x => x.ReadStatus, status), ct);
    }

    /// <summary>
    /// Estado automático tras leer: una serie sin estado con un capítulo abierto en el lector hace poco pasa a «Leyendo»;
    /// una serie finalizada sin estado o «Leyendo» cuyo último capítulo se terminó hace poco pasa a «Completada». Los
    /// demás estados (Pendiente, En pausa, Abandonada) los decide el usuario y no se tocan. Devuelve el estado nuevo o
    /// null si no cambió.
    /// </summary>
    /// <param name="notBefore">Solo cuentan las lecturas posteriores (p. ej. a un cambio de estado hecho a mano).</param>
    public async Task<ReadStatus?> AutoStatusAsync(int seriesId, DateTime? notBefore = null, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var s = await db.Series.AsNoTracking().Where(x => x.Id == seriesId)
            .Select(x => new { x.ReadStatus, x.PublicationStatus }).FirstOrDefaultAsync(ct);
        if (s is null || s.ReadStatus is not (ReadStatus.None or ReadStatus.Reading)) return null;
        var since = clock.UtcNow - AutoWindow;
        if (notBefore > since) since = notBefore.Value;
        var positions = await db.ReadingPositions.AsNoTracking().Where(p => p.LocalChapter!.SeriesId == seriesId)
            .Select(p => new { p.Finished, p.UpdatedAt, p.ViewedAt, Number = p.LocalChapter!.ChapterNumber }).ToListAsync(ct);
        var recent = positions.Where(p => p.ViewedAt >= since).ToList();
        if (recent.Count == 0) return null;
        var target = s.ReadStatus;
        if (s.PublicationStatus == PublicationStatus.Finished)
        {
            // El último capítulo: el mayor de la ficha o, sin ficha, el mayor del disco.
            var last = await db.Chapters.Where(c => c.SeriesId == seriesId).MaxAsync(c => (double?)c.SortKey, ct);
            var onDisk = await db.LocalChapters.Where(l => l.SeriesId == seriesId && l.ChapterNumber != null).Select(l => l.ChapterNumber!).ToListAsync(ct);
            var lastOnDisk = onDisk.Select(n => ChapterNumber.TryParse(n, out var v) ? v.SortKey : -1).DefaultIfEmpty(-1).Max();
            var max = Math.Max(last ?? -1, lastOnDisk);
            if (max >= 0 && recent.Any(p => p.Finished && ChapterNumber.TryParse(p.Number, out var n) && n.SortKey >= max))
                target = ReadStatus.Completed;
        }
        if (target == ReadStatus.None) target = ReadStatus.Reading;
        if (target == s.ReadStatus) return null;
        await db.Series.Where(x => x.Id == seriesId).ExecuteUpdateAsync(x => x.SetProperty(v => v.ReadStatus, target), ct);
        return target;
    }

    /// <summary>Texto del estado («Leyendo»…); null = sin estado.</summary>
    public static string? Label(ReadStatus status) => status switch
    {
        ReadStatus.Reading => "Leyendo", ReadStatus.Planned => "Pendiente", ReadStatus.OnHold => "En pausa",
        ReadStatus.Dropped => "Abandonada", ReadStatus.Completed => "Completada", _ => null,
    };
}
