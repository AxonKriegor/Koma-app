using Microsoft.Data.Sqlite;

namespace Koma.Data;

/// <summary>
/// Copia consistente de una base SQLite en uso, con la API de copia en caliente de SQLite.
/// La copia queda en un solo archivo (sin -wal ni -shm) y se comprueba con
/// <c>PRAGMA integrity_check</c> antes de darle su nombre.
/// </summary>
public static class SqliteBackup
{
    /// <summary>Extensión de las copias: son bases SQLite normales y se pueden abrir con cualquier herramienta.</summary>
    public const string Extension = ".db";

    /// <summary>Copia <paramref name="sourcePath"/> en <paramref name="destinationPath"/> y comprueba su integridad.</summary>
    /// <exception cref="InvalidDataException">La copia no supera <c>PRAGMA integrity_check</c>.</exception>
    /// <exception cref="IOException">Ya existe un archivo con el nombre de destino.</exception>
    public static void Copy(string sourcePath, string destinationPath)
    {
        if (File.Exists(destinationPath)) throw new IOException($"Ya existe el archivo {destinationPath}.");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destinationPath))!);
        var tempPath = destinationPath + ".tmp";
        try
        {
            // Si otra conexión está escribiendo justo en ese momento, SQLite responde «ocupada» (5) o
            // «bloqueada» (6): se reintenta unas veces con esperas crecientes (hasta unos 6 s en total).
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                    using var source = new SqliteConnection(ConnectionString(sourcePath, readOnly: true));
                    using var target = new SqliteConnection(ConnectionString(tempPath, readOnly: false));
                    source.Open();
                    target.Open();
                    source.BackupDatabase(target);
                    // La copia queda en un solo archivo (sin -wal ni -shm al abrirla después) y sin páginas libres.
                    using (var cmd = target.CreateCommand())
                    {
                        cmd.CommandText = "PRAGMA journal_mode=DELETE; VACUUM;";
                        cmd.ExecuteNonQuery();
                    }
                    break;
                }
                catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6 && attempt < 12)
                {
                    Thread.Sleep(100 * attempt);
                }
            }

            if (!IsIntact(tempPath))
                throw new InvalidDataException("La copia de seguridad no ha superado la comprobación de integridad.");

            File.Move(tempPath, destinationPath, overwrite: false);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    /// <summary>¿Supera el archivo <c>PRAGMA integrity_check</c>? Lo abre solo para leer.</summary>
    public static bool IsIntact(string path)
    {
        try
        {
            using var connection = new SqliteConnection(ConnectionString(path, readOnly: true));
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA integrity_check;";
            return string.Equals(command.ExecuteScalar() as string, "ok", StringComparison.OrdinalIgnoreCase);
        }
        // SQLITE_CORRUPT (11) y SQLITE_NOTADB (26): tan dañado que SQLite ni siquiera llega a comprobarlo.
        catch (SqliteException ex) when (ex.SqliteErrorCode is 11 or 26)
        {
            return false;
        }
    }

    /// <summary>
    /// Pasa una copia antigua (guardada en modo WAL) a un solo archivo: integra lo que hubiera en su -wal y deja de crear
    /// -wal y -shm cada vez que se abre para leerla. El contenido no cambia.
    /// </summary>
    public static void Settle(string path)
    {
        using var connection = new SqliteConnection(ConnectionString(path, readOnly: false));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode;";
        if (!string.Equals(command.ExecuteScalar() as string, "wal", StringComparison.OrdinalIgnoreCase)) return;
        command.CommandText = "PRAGMA journal_mode=DELETE;";
        command.ExecuteNonQuery();
    }

    /// <summary>Última migración aplicada en la base del archivo, o null si no es una base de EF Core.</summary>
    public static string? ReadSchemaVersion(string path)
    {
        try
        {
            using var c = new SqliteConnection(ConnectionString(path, readOnly: true));
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId DESC LIMIT 1";
            return cmd.ExecuteScalar() as string;
        }
        catch (SqliteException)
        {
            return null;
        }
    }

    // Sin grupo de conexiones: así el archivo queda libre en cuanto se cierra (se mueve, se borra o se restaura).
    internal static string ConnectionString(string path, bool readOnly) => new SqliteConnectionStringBuilder
    {
        DataSource = path,
        Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
        Pooling = false,
    }.ToString();
}
