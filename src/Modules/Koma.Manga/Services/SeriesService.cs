using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Koma.Core;
using Koma.Manga.Domain;
using Koma.Core.Naming;
using Koma.Core.IO;
using Koma.Core.Imaging;
using Koma.Core.Text;
using Koma.Manga.Persistence;
using Koma.Manga.Sources;

namespace Koma.Manga.Services;

/// <summary>Resultado de agregar (o actualizar) una serie desde su ficha.</summary>
public sealed record SeriesSaveResult(int SeriesId, bool IsNew, int NewChapters, int NewVersions);

/// <summary>Biblioteca de series: alta y actualización desde la ficha de la fuente.</summary>
public sealed class SeriesService(IDbContextFactory<MangaDbContext> contextFactory, IClock clock)
{
    /// <summary>Identificador de la serie dentro de su fuente (el id del sitio o, si no lo hay, la URL).</summary>
    public static string KeyOf(MangaInfo manga) => string.IsNullOrWhiteSpace(manga.Id) ? manga.Url : manga.Id;

    public async Task<int?> FindIdAsync(string sourceId, string sourceKey, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        return await db.Series.Where(s => s.SourceId == sourceId && s.SourceKey == sourceKey).Select(s => (int?)s.Id).FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// Agrega la serie a Mis series o, si ya estaba, actualiza su ficha: datos, géneros y los capítulos y versiones nuevos.
    /// Nunca borra capítulos ni versiones que ya no aparezcan en la ficha (la fuente puede retirarlos).
    /// </summary>
    public async Task<SeriesSaveResult> SaveFromSourceAsync(string sourceId, MangaInfo manga, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var now = clock.UtcNow;
        var key = KeyOf(manga);
        var series = await db.Series.Include(s => s.Genres).Include(s => s.Chapters).ThenInclude(c => c.Versions)
            .FirstOrDefaultAsync(s => s.SourceId == sourceId && s.SourceKey == key, ct);
        var isNew = series is null;
        if (series is null)
        {
            series = new Series { SourceId = sourceId, SourceKey = key, Url = manga.Url, Title = manga.Title ?? manga.Url, AddedAt = now, Root = LibraryRoot.Downloads };
            db.Series.Add(series);
        }

        series.Url = manga.Url;
        if (!string.IsNullOrWhiteSpace(manga.Title)) series.Title = manga.Title;
        series.TitleNormalized = TitleNormalizer.Normalize(series.Title);
        series.AltTitles = manga.Synonyms.Count > 0 ? string.Join('\n', manga.Synonyms) : series.AltTitles;
        series.Type = MapType(manga.Type);
        series.Demography = manga.Demography ?? series.Demography;
        series.PublicationStatus = MapStatus(manga.Status);
        series.Authors = manga.Authors.Count > 0 ? string.Join(", ", manga.Authors) : series.Authors;
        series.Artists = manga.Artists.Count > 0 ? string.Join(", ", manga.Artists) : series.Artists;
        // Una sinopsis en español (la de la fuente o una traducida con «Traducir») no se cambia por otra en inglés.
        if (manga.Description is { } description && !(SynopsisLanguage.IsSpanish(series.Synopsis) && !SynopsisLanguage.IsSpanish(description)))
            series.Synopsis = description;
        series.CoverUrl = manga.CoverUrl ?? series.CoverUrl;
        series.UpdatedAt = now;
        series.CheckedAt = now;

        // Géneros: los de la ficha sustituyen a los anteriores.
        var names = manga.Genres.Where(g => !string.IsNullOrWhiteSpace(g)).Select(g => g.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var lowered = names.Select(n => n.ToLowerInvariant()).ToList();
        var known = await db.Genres.Where(g => lowered.Contains(g.Name.ToLower())).ToListAsync(ct);
        series.Genres.Clear();
        foreach (var name in names)
        {
            var genre = known.FirstOrDefault(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase));
            if (genre is null)
            {
                genre = new Genre { Name = name };
                db.Genres.Add(genre);
                known.Add(genre);
            }
            series.Genres.Add(new SeriesGenre { Series = series, Genre = genre });
        }
        // +18: lo declara la fuente o lo dicen sus géneros (portada difuminada si así está configurado).
        // Lo marcado o desmarcado a mano manda; si no, la fuente, los géneros o el texto (título y sinopsis).
        bool? manual = !isNew && (await AdultOverrides.ReadAsync(db, ct)).TryGetValue(series.Id, out var m) ? m : null;
        series.IsAdult = manual ?? (manga.IsAdult || AdultContent.AnyAdult(names) || AdultContent.LooksAdult(series.Title, series.Synopsis));

        // Capítulos y versiones nuevos.
        int newChapters = 0, newVersions = 0;
        var byNumber = series.Chapters.ToDictionary(c => c.Number, StringComparer.Ordinal);
        foreach (var entry in manga.Chapters)
        {
            var number = ChapterNumber.TryParse(entry.Number, out var n) ? n.Text : entry.Number.Trim();
            if (number.Length == 0) continue;
            if (!byNumber.TryGetValue(number, out var chapter))
            {
                chapter = new Chapter { Number = number, SortKey = ChapterNumber.TryParse(number, out var sk) ? sk.SortKey : 0 };
                series.Chapters.Add(chapter);
                byNumber[number] = chapter;
                newChapters++;
            }
            foreach (var v in entry.Versions)
            {
                var existing = chapter.Versions.FirstOrDefault(x => x.SourceChapterId == v.UploadId);
                if (existing is null)
                {
                    chapter.Versions.Add(new ChapterVersion
                    {
                        SourceChapterId = v.UploadId, Url = v.Url, GroupName = v.ScanName, PublishedAt = ParseDate(v.Date),
                    });
                    newVersions++;
                }
                else
                {
                    existing.Url = v.Url;
                    existing.GroupName = v.ScanName ?? existing.GroupName;
                    existing.PublishedAt = ParseDate(v.Date) ?? existing.PublishedAt;
                    existing.IsUnavailable = false;
                }
            }
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new SeriesSaveResult(series.Id, isNew, isNew ? series.Chapters.Count : newChapters, newVersions);
    }

    /// <summary>Scan preferido de la serie (null: el general de Configuración › Descargas).</summary>
    public async Task SetPreferredGroupAsync(int seriesId, string? group, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var value = string.IsNullOrWhiteSpace(group) ? null : group.Trim();
        await db.Series.Where(s => s.Id == seriesId).ExecuteUpdateAsync(s => s.SetProperty(x => x.PreferredGroup, value), ct);
    }

    /// <summary>Marca o desmarca la serie como +18 a mano (portada difuminada si así está configurado).</summary>
    public async Task SetAdultAsync(int seriesId, bool adult, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        await db.Series.Where(s => s.Id == seriesId).ExecuteUpdateAsync(s => s.SetProperty(x => x.IsAdult, adult), ct);
        await AdultOverrides.SetAsync(db, seriesId, adult, ct);
    }

    public static MangaType MapType(string? type) => (type ?? "").Trim().ToLowerInvariant() switch
    {
        "manga" => MangaType.Manga,
        "manhwa" => MangaType.Manhwa,
        "manhua" => MangaType.Manhua,
        "novela" or "novel" => MangaType.Novel,
        "one shot" or "one_shot" or "oneshot" => MangaType.OneShot,
        "doujinshi" => MangaType.Doujinshi,
        "" => MangaType.Unknown,
        _ => MangaType.Other,
    };

    public static PublicationStatus MapStatus(string? status)
    {
        var s = TitleNormalizer.Normalize(status);
        if (s.Length == 0) return PublicationStatus.Unknown;
        if (s.Contains("public") || s.Contains("emision") || s.Contains("ongoing") || s.Contains("curso")) return PublicationStatus.Ongoing;
        if (s.Contains("finaliz") || s.Contains("complet") || s.Contains("terminad")) return PublicationStatus.Finished;
        if (s.Contains("pausa") || s.Contains("hiatus")) return PublicationStatus.Paused;
        if (s.Contains("cancel")) return PublicationStatus.Cancelled;
        return PublicationStatus.Unknown;
    }

    private static DateOnly? ParseDate(string? date) =>
        DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
}