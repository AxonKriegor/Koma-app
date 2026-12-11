using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Koma.Data;

/// <summary>Convenciones comunes de todas las bases de Koma (core.db, manga.db, series.db).</summary>
public static class ModelBuilderExtensions
{
    /// <summary>Largo máximo de los enumerados guardados como texto.</summary>
    public const int EnumMaxLength = 24;

    /// <summary>
    /// Fechas en UTC (SQLite no conserva <see cref="DateTime.Kind"/>) y enumerados como texto: la base se puede leer y no
    /// depende del orden de los valores. Se llama desde <c>ConfigureConventions</c>.
    /// </summary>
    public static ModelConfigurationBuilder UseKomaConventions(this ModelConfigurationBuilder builder)
    {
        builder.Properties<DateTime>().HaveConversion<UtcDateTimeConverter>();
        builder.Properties<DateTime?>().HaveConversion<NullableUtcDateTimeConverter>();
        builder.Properties<Enum>().HaveConversion<string>().HaveMaxLength(EnumMaxLength);
        return builder;
    }

    /// <summary>Tabla <c>Settings</c> (clave → JSON) para <see cref="SettingsStore{TContext}"/>.</summary>
    public static ModelBuilder MapSettings(this ModelBuilder builder)
    {
        builder.Entity<Setting>(e =>
        {
            e.ToTable("Settings");
            e.HasKey(x => x.Key);
            e.Property(x => x.Key).HasMaxLength(Setting.MaxKeyLength);
        });
        return builder;
    }
}

/// <summary>Guarda en UTC y devuelve con <see cref="DateTimeKind.Utc"/>.</summary>
public sealed class UtcDateTimeConverter() : ValueConverter<DateTime, DateTime>(
    v => v.Kind == DateTimeKind.Utc ? v : v.ToUniversalTime(),
    v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

public sealed class NullableUtcDateTimeConverter() : ValueConverter<DateTime?, DateTime?>(
    v => v.HasValue ? (v.Value.Kind == DateTimeKind.Utc ? v : v.Value.ToUniversalTime()) : v,
    v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v);
