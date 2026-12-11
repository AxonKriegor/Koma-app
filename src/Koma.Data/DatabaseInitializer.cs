using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Koma.Data;

public sealed record DatabaseStatus(string DatabasePath, string? SchemaVersion, int AppliedMigrations, string? PreMigrationBackupPath);

/// <summary>
/// Prepara una base de datos al arrancar. Si ya existe y hay migraciones pendientes, crea antes una copia de seguridad;
/// así un fallo durante la migración nunca deja los datos sin respaldo. Después deja la base en modo WAL y comprueba que
/// la conexión tiene las claves foráneas activas. Es común a core.db,
/// manga.db y series.db.
/// </summary>
/// <remarks>Solo lo llama el proceso que escribe esa base (un único escritor por base).</remarks>
public sealed class DatabaseInitializer<TContext>(
    DatabaseOptions options,
    IDbContextFactory<TContext> contextFactory,
    TimeProvider clock,
    ILogger<DatabaseInitializer<TContext>> logger)
    where TContext : DbContext
{
    /// <summary>Sufijo de las copias previas a migrar (lo usa también <see cref="BackupManager{TContext}"/>).</summary>
    internal const string BeforeMigrationSuffix = "antes-de-migrar";

    public DatabaseOptions Options => options;

    public DatabaseStatus Initialize()
    {
        options.EnsureDirectories();
        using var db = contextFactory.CreateDbContext();

        var pending = db.Database.GetPendingMigrations().ToList();
        string? backupPath = null;

        if (pending.Count > 0 && DatabaseHasData())
        {
            backupPath = BackupNaming.NewPath(options, clock, BeforeMigrationSuffix);
            SqliteBackup.Copy(options.DatabasePath, backupPath);
            logger.LogInformation("Copia previa a la migración creada en {BackupPath}", backupPath);
        }

        if (pending.Count > 0)
        {
            logger.LogInformation("Aplicando {Count} migraciones: {Migrations}", pending.Count, string.Join(", ", pending));
            db.Database.Migrate();
        }

        // WAL: se puede leer mientras se escribe (escaneo, motor de descargas). Es persistente en el archivo.
        db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
        // Las claves foráneas son por conexión: la cadena de conexión las activa; aquí se asegura también en esta.
        db.Database.ExecuteSqlRaw("PRAGMA foreign_keys=ON;");
        // Estadísticas para que SQLite elija bien los índices (solo trabaja si hace falta; unos ms).
        db.Database.ExecuteSqlRaw("PRAGMA optimize=0x10002;");

        var applied = db.Database.GetAppliedMigrations().ToList();
        return new DatabaseStatus(options.DatabasePath, applied.LastOrDefault(), applied.Count, backupPath);
    }

    private bool DatabaseHasData()
    {
        var info = new FileInfo(options.DatabasePath);
        return info.Exists && info.Length > 0;
    }
}

/// <summary>Nombres de las copias: «{prefijo}_AAAAMMDD_HHMMSS_{tipo}.db», con la hora local del momento de la copia.</summary>
internal static class BackupNaming
{
    public const string StampFormat = "yyyyMMdd_HHmmss";

    public static string NewPath(DatabaseOptions options, TimeProvider clock, string suffix)
    {
        Directory.CreateDirectory(options.BackupsDirectory);
        var stamp = clock.GetLocalNow().ToString(StampFormat, CultureInfo.InvariantCulture);
        var path = Path.Combine(options.BackupsDirectory, $"{options.BackupPrefix}_{stamp}_{suffix}{SqliteBackup.Extension}");
        for (var i = 2; File.Exists(path); i++)
            path = Path.Combine(options.BackupsDirectory, $"{options.BackupPrefix}_{stamp}-{i}_{suffix}{SqliteBackup.Extension}");
        return path;
    }
}
