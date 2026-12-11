using Koma.Data;
using Koma.Manga.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Koma.Manga.Services;

/// <summary>
/// Preferencias del módulo en la tabla Settings de manga.db como JSON, sobre el
/// <see cref="SettingsStore{TContext}"/> común de Koma.Data (claves fijas, así una base copiada conserva
/// sus ajustes).
/// </summary>
public sealed class SettingsService(IDbContextFactory<MangaDbContext> contextFactory)
{
    private readonly SettingsStore<MangaDbContext> _store = new(contextFactory);

    public ISettingsStore Store => _store;

    public Task<T?> GetAsync<T>(string key, CancellationToken ct = default) => _store.GetAsync<T>(key, ct);

    public Task SetAsync<T>(string key, T value, CancellationToken ct = default) => _store.SetAsync(key, value, ct);

    public Task<bool> RemoveAsync(string key, CancellationToken ct = default) => _store.RemoveAsync(key, ct);
}
