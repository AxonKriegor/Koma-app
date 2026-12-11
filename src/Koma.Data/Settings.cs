using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Koma.Data;

/// <summary>
/// Un ajuste: clave → JSON. Es la misma tabla <c>Settings (Key TEXT(100) PK, Value TEXT NOT NULL)</c> que ya tienen
/// manga.db y series.db, así que los módulos pueden usar esta entidad sin una migración nueva.
/// </summary>
public sealed class Setting
{
    public const int MaxKeyLength = 100;

    public required string Key { get; set; }
    public string Value { get; set; } = "";
}

/// <summary>Ajustes guardados como JSON (clave → valor).</summary>
public interface ISettingsStore
{
    /// <summary>El valor guardado, o el valor por defecto de <typeparamref name="T"/> si no hay o está dañado.</summary>
    Task<T?> GetAsync<T>(string key, CancellationToken ct = default);

    Task SetAsync<T>(string key, T value, CancellationToken ct = default);

    /// <summary>Guarda un JSON ya serializado (si no es JSON válido lanza <see cref="JsonException"/> y no guarda nada).</summary>
    Task SetJsonAsync(string key, string json, CancellationToken ct = default);

    /// <summary>El JSON tal cual, o null si no hay.</summary>
    Task<string?> GetJsonAsync(string key, CancellationToken ct = default);

    Task<bool> ContainsAsync(string key, CancellationToken ct = default);

    /// <summary>Quita el ajuste (se vuelve al valor por defecto). Devuelve si existía.</summary>
    Task<bool> RemoveAsync(string key, CancellationToken ct = default);
}

/// <summary>
/// Preferencias guardadas en la tabla Settings como JSON (para cualquier
/// DbContext que mapee <see cref="Setting"/> con <see cref="ModelBuilderExtensions.MapSettings"/>). Un contexto corto por operación.
/// </summary>
public sealed class SettingsStore<TContext>(IDbContextFactory<TContext> contextFactory) : ISettingsStore
    where TContext : DbContext
{
    public async Task<T?> GetAsync<T>(string key, CancellationToken ct = default)
    {
        var json = await GetJsonAsync(key, ct);
        if (json is null) return default;
        try { return JsonSerializer.Deserialize<T>(json); }
        catch (JsonException) { return default; } // valor dañado: se usan los valores por defecto
    }

    public Task SetAsync<T>(string key, T value, CancellationToken ct = default) => SetJsonAsync(key, JsonSerializer.Serialize(value), ct);

    /// <summary>Guarda un JSON ya serializado (lo comprueba antes: un valor que no es JSON no se guarda).</summary>
    public async Task SetJsonAsync(string key, string json, CancellationToken ct = default)
    {
        Validate(key);
        using (JsonDocument.Parse(json)) { } // lanza JsonException si no es JSON
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var row = await db.Set<Setting>().FindAsync([key], ct);
        if (row is null) db.Set<Setting>().Add(new Setting { Key = key, Value = json });
        else row.Value = json;
        await db.SaveChangesAsync(ct);
    }

    public async Task<string?> GetJsonAsync(string key, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var row = await db.Set<Setting>().AsNoTracking().FirstOrDefaultAsync(s => s.Key == key, ct);
        return row?.Value;
    }

    public async Task<bool> ContainsAsync(string key, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        return await db.Set<Setting>().AnyAsync(s => s.Key == key, ct);
    }

    public async Task<bool> RemoveAsync(string key, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        return await db.Set<Setting>().Where(s => s.Key == key).ExecuteDeleteAsync(ct) > 0;
    }

    private static void Validate(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("La clave del ajuste no puede estar vacía.", nameof(key));
        if (key.Length > Setting.MaxKeyLength) throw new ArgumentException($"La clave del ajuste no puede pasar de {Setting.MaxKeyLength} caracteres.", nameof(key));
    }
}
