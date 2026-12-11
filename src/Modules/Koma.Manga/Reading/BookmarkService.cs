using Microsoft.EntityFrameworkCore;
using Koma.Core;
using Koma.Manga.Domain;
using Koma.Core.Naming;
using Koma.Core.IO;
using Koma.Core.Imaging;
using Koma.Core.Text;
using Koma.Manga.Downloads;
using Koma.Cbz;
using Koma.Cbz.Optimize;
using Koma.Manga.Persistence;

namespace Koma.Manga.Reading;

/// <summary>Un marcador con el capítulo al que pertenece.</summary>
/// <param name="Page">Página marcada (su índice original en el capítulo, desde 1: el que se ve en «Página 5»).</param>
public sealed record BookmarkRow(int Id, int LocalChapterId, string ChapterLabel, int Page, string? Note, DateTime CreatedAt)
{
    public bool HasNote => !string.IsNullOrWhiteSpace(Note);
}

/// <summary>
/// Marcadores del lector: una página de un capítulo con una nota opcional. Se listan por capítulo o por serie (en orden
/// de lectura) y se borran solos si el capítulo desaparece del índice.
/// </summary>
public sealed class BookmarkService(IDbContextFactory<MangaDbContext> contextFactory, IClock clock)
{
    /// <summary>Largo máximo de la nota (el de la columna).</summary>
    public const int MaxNote = 1000;

    /// <summary>Nota limpia: sin espacios sobrantes, recortada al máximo; vacía = sin nota.</summary>
    public static string? CleanNote(string? note)
    {
        var n = note?.Trim();
        if (string.IsNullOrEmpty(n)) return null;
        return n.Length > MaxNote ? n[..MaxNote] : n;
    }

    public async Task<IReadOnlyList<BookmarkRow>> ChapterAsync(int localChapterId, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        return Sort(await Query(db).Where(b => b.LocalChapterId == localChapterId).ToListAsync(ct));
    }

    /// <summary>Los de todos los capítulos de una serie, en orden de lectura (capítulo y página).</summary>
    public async Task<IReadOnlyList<BookmarkRow>> SeriesAsync(int seriesId, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        return Sort(await Query(db).Where(b => b.SeriesId == seriesId).ToListAsync(ct));
    }

    public async Task<BookmarkRow?> FindAsync(int localChapterId, int page, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        return Sort(await Query(db).Where(b => b.LocalChapterId == localChapterId && b.Page == page).ToListAsync(ct)).FirstOrDefault();
    }

    /// <summary>Marca una página (si ya lo estaba, solo cambia la nota cuando se da una). Null si el capítulo no existe.</summary>
    public async Task<BookmarkRow?> AddAsync(int localChapterId, int page, string? note = null, CancellationToken ct = default)
    {
        await using (var db = await contextFactory.CreateDbContextAsync(ct))
        {
            var row = await db.Bookmarks.FirstOrDefaultAsync(b => b.LocalChapterId == localChapterId && b.Page == page, ct);
            if (row is null)
            {
                if (!await db.LocalChapters.AnyAsync(c => c.Id == localChapterId, ct)) return null;
                db.Bookmarks.Add(new Bookmark { LocalChapterId = localChapterId, Page = Math.Max(1, page), Note = CleanNote(note), CreatedAt = clock.UtcNow });
            }
            else if (CleanNote(note) is { } n) row.Note = n;
            await db.SaveChangesAsync(ct);
        }
        return await FindAsync(localChapterId, Math.Max(1, page), ct);
    }

    /// <summary>Quita el marcador de la página si lo tiene y, si no, lo pone. Devuelve el nuevo, o null si se quitó.</summary>
    public async Task<BookmarkRow?> ToggleAsync(int localChapterId, int page, CancellationToken ct = default) =>
        await RemoveAsync(localChapterId, page, ct) ? null : await AddAsync(localChapterId, page, null, ct);

    public async Task<bool> RemoveAsync(int localChapterId, int page, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        return await db.Bookmarks.Where(b => b.LocalChapterId == localChapterId && b.Page == page).ExecuteDeleteAsync(ct) > 0;
    }

    public async Task<bool> RemoveAsync(int id, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        return await db.Bookmarks.Where(b => b.Id == id).ExecuteDeleteAsync(ct) > 0;
    }

    /// <summary>Cambia (o quita, con vacío) la nota de un marcador.</summary>
    public async Task<bool> SetNoteAsync(int id, string? note, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var clean = CleanNote(note);
        return await db.Bookmarks.Where(b => b.Id == id).ExecuteUpdateAsync(x => x.SetProperty(b => b.Note, clean), ct) > 0;
    }

    // Con inicializadores (no constructor): EF puede seguir filtrando después de la proyección.
    private sealed class Raw
    {
        public int Id { get; init; }
        public int LocalChapterId { get; init; }
        public int? SeriesId { get; init; }
        public string? Number { get; init; }
        public string RelativePath { get; init; } = "";
        public int Page { get; init; }
        public string? Note { get; init; }
        public DateTime CreatedAt { get; init; }
    }

    private static IQueryable<Raw> Query(MangaDbContext db) =>
        db.Bookmarks.AsNoTracking().Select(b => new Raw
        {
            Id = b.Id,
            LocalChapterId = b.LocalChapterId,
            SeriesId = b.LocalChapter!.SeriesId,
            Number = b.LocalChapter.ChapterNumber ?? b.LocalChapter.ChapterVersion!.Chapter!.Number,
            RelativePath = b.LocalChapter.RelativePath,
            Page = b.Page,
            Note = b.Note,
            CreatedAt = b.CreatedAt,
        });

    private static List<BookmarkRow> Sort(List<Raw> rows) =>
        rows.OrderBy(r => ChapterNumber.TryParse(r.Number, out var n) ? n.SortKey : double.MaxValue)
            .ThenBy(r => r.RelativePath, NaturalComparer.Instance)
            .ThenBy(r => r.Page)
            .ThenBy(r => r.Id)
            .Select(r => new BookmarkRow(r.Id, r.LocalChapterId, ReaderService.LabelOf(r.Number, Path.GetFileNameWithoutExtension(r.RelativePath)),
                r.Page, r.Note, r.CreatedAt))
            .ToList();
}
