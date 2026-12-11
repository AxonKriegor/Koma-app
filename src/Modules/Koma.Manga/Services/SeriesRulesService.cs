using Microsoft.EntityFrameworkCore;
using Koma.Manga.Engine;
using Koma.Manga.Persistence;

namespace Koma.Manga.Services;

/// <summary>Lo que muestra el diálogo «Reglas de descarga…» de una serie.</summary>
public sealed record SeriesRulesInfo(int SeriesId, string Title, string? PreferredGroup, SeriesRules Rules, bool IsUnifiedFeeder);

/// <summary>Lee y guarda las reglas automáticas de una serie (<c>Series.Rules</c>) y su scan preferido (<c>Series.PreferredGroup</c>).</summary>
public sealed class SeriesRulesService(IDbContextFactory<MangaDbContext> contextFactory)
{
    public async Task<SeriesRulesInfo?> GetAsync(int seriesId, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var s = await db.Series.AsNoTracking().Where(x => x.Id == seriesId)
            .Select(x => new { x.Id, x.Title, x.PreferredGroup, x.Rules, x.UnifiedIntoId }).FirstOrDefaultAsync(ct);
        return s is null ? null : new SeriesRulesInfo(s.Id, s.Title, s.PreferredGroup, SeriesRules.Parse(s.Rules), s.UnifiedIntoId is not null);
    }

    /// <summary>Guarda las reglas (conservando lo demás que haya en el campo) y el scan preferido (null: el general).</summary>
    public async Task SaveAsync(int seriesId, SeriesRules rules, string? preferredGroup, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var s = await db.Series.FirstOrDefaultAsync(x => x.Id == seriesId, ct) ?? throw new InvalidOperationException("La serie ya no está en la biblioteca.");
        s.Rules = rules.Merge(s.Rules);
        s.PreferredGroup = string.IsNullOrWhiteSpace(preferredGroup) ? null : preferredGroup.Trim();
        await db.SaveChangesAsync(ct);
    }
}
