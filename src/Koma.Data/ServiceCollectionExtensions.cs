using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Koma.Data;

/// <summary>Registro de una base de Koma en la inyección de dependencias.</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registra para <typeparamref name="TContext"/>: la fábrica de contextos (SQLite con claves foráneas), su
    /// <see cref="DatabaseInitializer{TContext}"/>, su <see cref="BackupManager{TContext}"/> y su
    /// <see cref="SettingsStore{TContext}"/>, todos singleton. Cada base lleva sus propias opciones, así que un mismo proceso
    /// puede registrar varias (aunque solo debe escribir la suya).
    /// </summary>
    public static IServiceCollection AddKomaDatabase<TContext>(this IServiceCollection services, DatabaseOptions options,
        Action<DbContextOptionsBuilder>? configure = null)
        where TContext : DbContext
    {
        services.AddDbContextFactory<TContext>(b =>
        {
            b.UseSqlite(options.ConnectionString);
            configure?.Invoke(b);
        });
        services.AddSingleton(sp => new DatabaseInitializer<TContext>(options, sp.GetRequiredService<IDbContextFactory<TContext>>(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System, Logger<DatabaseInitializer<TContext>>(sp)));
        services.AddSingleton(sp => new BackupManager<TContext>(options, sp.GetRequiredService<IDbContextFactory<TContext>>(),
            sp.GetRequiredService<DatabaseInitializer<TContext>>(), sp.GetService<TimeProvider>() ?? TimeProvider.System,
            Logger<BackupManager<TContext>>(sp)));
        services.AddSingleton(sp => new SettingsStore<TContext>(sp.GetRequiredService<IDbContextFactory<TContext>>()));
        return services;
    }

    private static ILogger<T> Logger<T>(IServiceProvider sp) =>
        sp.GetService<ILoggerFactory>()?.CreateLogger<T>() ?? NullLogger<T>.Instance;
}
