using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Koma.Manga.Domain;

namespace Koma.Manga.Persistence;

/// <summary>
/// Series marcadas o desmarcadas como +18 a mano (⋯ › Marcar como +18). Se guardan en Settings («adult.manual»: id →
/// sí/no) para que ni el arranque ni la actualización de la ficha deshagan la decisión del usuario.
/// </summary>
public static class AdultOverrides
{
    public const string Key = "adult.manual";

    public static Dictionary<int, bool> Read(MangaDbContext db)
    {
        var row = db.Settings.AsNoTracking().FirstOrDefault(s => s.Key == Key);
        if (row is null) return [];
        try { return JsonSerializer.Deserialize<Dictionary<int, bool>>(row.Value) ?? []; }
        catch (JsonException) { return []; }
    }

    public static async Task<Dictionary<int, bool>> ReadAsync(MangaDbContext db, CancellationToken ct = default)
    {
        var row = await db.Settings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == Key, ct);
        if (row is null) return [];
        try { return JsonSerializer.Deserialize<Dictionary<int, bool>>(row.Value) ?? []; }
        catch (JsonException) { return []; }
    }

    public static async Task SetAsync(MangaDbContext db, int seriesId, bool adult, CancellationToken ct = default)
    {
        var map = await ReadAsync(db, ct);
        map[seriesId] = adult;
        var json = JsonSerializer.Serialize(map);
        var row = await db.Settings.FirstOrDefaultAsync(s => s.Key == Key, ct);
        if (row is null) db.Settings.Add(new Koma.Data.Setting { Key = Key, Value = json });
        else row.Value = json;
        await db.SaveChangesAsync(ct);
    }
}
