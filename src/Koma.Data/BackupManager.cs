using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Koma.Data;

public enum BackupKind { Manual, Automatic, BeforeRestore, BeforeMigration }

public enum BackupFrequency { Never, Daily, Weekly }

/// <summary>Cuándo se hacen las copias automáticas y cuántas se conservan (se guarda en los ajustes con la clave <see cref="Key"/>).</summary>
/// <param name="Keep">Copias automáticas que se conservan (las más recientes), de 1 a 100.</param>
/// <param name="KeepSafetyCopies">Copias previas a migrar y a restaurar que se conservan de cada tipo, de 1 a 100.</param>
/// <param name="MirrorFolder">«Copiar también en…»: otra carpeta (OneDrive, un disco externo…) o null.</param>
/// <param name="MirrorKeep">Copias de esta base que se conservan en esa carpeta (las más recientes), de 1 a 100.</param>
public sealed record BackupPolicy(BackupFrequency Frequency = BackupFrequency.Daily, int Keep = 10, int KeepSafetyCopies = 3,
    string? MirrorFolder = null, int MirrorKeep = 10)
{
    public const string Key = "backup";

    public static BackupPolicy Default { get; } = new();

    /// <summary>Corrige los valores fuera de rango (un ajuste dañado no debe dejar sin copias).</summary>
    public BackupPolicy Normalize() => this with
    {
        Keep = Keep is < 1 or > 100 ? Default.Keep : Keep,
        KeepSafetyCopies = KeepSafetyCopies is < 1 or > 100 ? Default.KeepSafetyCopies : KeepSafetyCopies,
        MirrorFolder = string.IsNullOrWhiteSpace(MirrorFolder) ? null : MirrorFolder.Trim(),
        MirrorKeep = MirrorKeep is < 1 or > 100 ? Default.MirrorKeep : MirrorKeep,
    };
}

public sealed record BackupInfo(string Path, string FileName, DateTime CreatedAt, long SizeBytes, BackupKind Kind, string? SchemaVersion);

/// <summary>Resultado de la última copia en la carpeta espejo (para Ajustes › Copias de seguridad).</summary>
public sealed record MirrorResult(bool Ok, string Message, DateTime At);

/// <summary>No se puede hacer o restaurar la copia: el mensaje es para el usuario.</summary>
public sealed class BackupException(string message) : Exception(message);

/// <summary>
/// Copias de seguridad de una base: consistentes (copia en
/// caliente de SQLite), comprobadas con <c>PRAGMA integrity_check</c> y guardadas en la carpeta de copias con el prefijo de
/// la base. Solo se borran las automáticas sobrantes y las previas a migrar o restaurar más antiguas; las manuales nunca.
/// Restaurar crea antes una copia del estado actual y aplica después las migraciones pendientes. Opcionalmente, cada copia
/// automática (y las que se pidan con <see cref="Mirror"/>) se replica en una carpeta espejo (OneDrive, un disco externo).
/// </summary>
/// <remarks>Solo lo usa el proceso que escribe esa base; quien restaura detiene antes el trabajo que la usa.</remarks>
public sealed class BackupManager<TContext>(
    DatabaseOptions options,
    IDbContextFactory<TContext> contextFactory,
    DatabaseInitializer<TContext> initializer,
    TimeProvider clock,
    ILogger<BackupManager<TContext>> logger)
    where TContext : DbContext
{
    private static readonly Dictionary<BackupKind, string> Suffix = new()
    {
        [BackupKind.Manual] = "manual",
        [BackupKind.Automatic] = "auto",
        [BackupKind.BeforeRestore] = "antes-de-restaurar",
        [BackupKind.BeforeMigration] = DatabaseInitializer<TContext>.BeforeMigrationSuffix,
    };

    private string Prefix => options.BackupPrefix + "_";

    /// <summary>Carpeta de las copias.</summary>
    public string Folder => options.BackupsDirectory;

    // ===================== Crear y listar =====================

    public async Task<BackupInfo> CreateAsync(BackupKind kind, CancellationToken ct = default)
    {
        if (!File.Exists(options.DatabasePath)) throw new BackupException($"Todavía no existe {options.DisplayName}.");
        var path = BackupNaming.NewPath(options, clock, Suffix[kind]);
        await Task.Run(() => SqliteBackup.Copy(options.DatabasePath, path), ct);
        logger.LogInformation("Copia de seguridad creada: {File}", Path.GetFileName(path));
        return Describe(path)!;
    }

    /// <summary>Copias de esta base, de la más reciente a la más antigua.</summary>
    public IReadOnlyList<BackupInfo> List()
    {
        if (!Directory.Exists(options.BackupsDirectory)) return [];
        return Directory.EnumerateFiles(options.BackupsDirectory, Prefix + "*" + SqliteBackup.Extension)
            .Select(Describe).OfType<BackupInfo>()
            .OrderByDescending(b => b.CreatedAt).ThenByDescending(b => b.FileName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private BackupInfo? Describe(string path) => Describe(path, readSchema: true);

    private BackupInfo? Describe(string path, bool readSchema)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return null;
        var name = info.Name;
        var kind = Suffix.FirstOrDefault(s => name.EndsWith($"_{s.Value}{SqliteBackup.Extension}", StringComparison.OrdinalIgnoreCase)).Key;
        // La fecha va en el nombre («core_20261012_183000_…»): no cambia si el archivo se copia o se mueve.
        var stampLength = BackupNaming.StampFormat.Length;
        var created = name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) && name.Length >= Prefix.Length + stampLength
            && DateTime.TryParseExact(name.Substring(Prefix.Length, stampLength), BackupNaming.StampFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal, out var stamp)
            ? stamp.ToUniversalTime() : info.LastWriteTimeUtc;
        return new BackupInfo(info.FullName, name, created, info.Length, kind, readSchema ? SqliteBackup.ReadSchemaVersion(path) : null);
    }

    /// <summary>Borra una copia. Solo se aceptan copias de esta base dentro de la carpeta de copias.</summary>
    public async Task DeleteAsync(string path, CancellationToken ct = default)
    {
        var full = Path.GetFullPath(path);
        if (!PathUtil.IsInside(full, options.BackupsDirectory) || !Path.GetFileName(full).StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
            || !full.EndsWith(SqliteBackup.Extension, StringComparison.OrdinalIgnoreCase))
            throw new BackupException($"Solo se pueden eliminar copias de {options.DisplayName} de la carpeta de copias de seguridad.");
        await Task.Run(() => File.Delete(full), ct);
    }

    // ===================== Restaurar =====================

    /// <summary>
    /// Comprueba que el archivo es una copia íntegra de esta base y de una versión que esta aplicación conoce.
    /// Devuelve el problema (para el usuario) o null si es válida.
    /// </summary>
    public async Task<string?> ValidateAsync(string path, CancellationToken ct = default)
    {
        if (!File.Exists(path)) return "No se encuentra el archivo.";
        try
        {
            if (!SqliteBackup.IsIntact(path)) return "El archivo está dañado: no supera la comprobación de integridad.";
            await using var c = new SqliteConnection(SqliteBackup.ConnectionString(path, readOnly: true));
            await c.OpenAsync(ct);
            await using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table'";
            var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using (var r = await cmd.ExecuteReaderAsync(ct))
                while (await r.ReadAsync(ct)) tables.Add(r.GetString(0));
            if (!tables.Contains("__EFMigrationsHistory") || options.RequiredTables.Any(t => !tables.Contains(t)))
                return $"El archivo no es una copia de seguridad de {options.DisplayName}.";

            cmd.CommandText = "SELECT MigrationId FROM __EFMigrationsHistory";
            var applied = new List<string>();
            await using (var r = await cmd.ExecuteReaderAsync(ct))
                while (await r.ReadAsync(ct)) applied.Add(r.GetString(0));
            await using var db = await contextFactory.CreateDbContextAsync(ct);
            var known = db.Database.GetMigrations().ToHashSet();
            if (applied.Any(m => !known.Contains(m)))
                return "La copia es de una versión más nueva de Koma. Actualiza la aplicación antes de restaurarla.";
            return null;
        }
        catch (SqliteException)
        {
            return "El archivo no es una base de datos válida.";
        }
    }

    /// <summary>
    /// Sustituye la base por la copia. Antes guarda una copia del estado actual (que se devuelve) y después aplica las
    /// migraciones pendientes si la copia es de una versión anterior. Devuelve esa copia previa (null si aún no había base).
    /// </summary>
    public async Task<BackupInfo?> RestoreAsync(string path, CancellationToken ct = default)
    {
        var error = await ValidateAsync(path, ct);
        if (error is not null) throw new BackupException(error);

        // Se copia antes a un temporal: si el archivo elegido está en Backups, la copia previa no puede pisarlo.
        Directory.CreateDirectory(options.BackupsDirectory);
        var staged = Path.Combine(options.BackupsDirectory, $"restaurando-{Guid.NewGuid():N}.tmp");
        File.Copy(path, staged);
        try
        {
            BackupInfo? previous = null;
            if (File.Exists(options.DatabasePath))
            {
                previous = await CreateAsync(BackupKind.BeforeRestore, ct);
                await using (var db = await contextFactory.CreateDbContextAsync(ct))
                    await db.Database.ExecuteSqlRawAsync("PRAGMA wal_checkpoint(TRUNCATE);", ct);
            }
            // Solo las conexiones de esta base: vaciar todos los grupos podría cortar otras en uso.
            using (var pooled = new SqliteConnection(options.ConnectionString)) SqliteConnection.ClearPool(pooled);

            foreach (var suffix in new[] { "-wal", "-shm" })
                if (File.Exists(options.DatabasePath + suffix)) File.Delete(options.DatabasePath + suffix);
            File.Copy(staged, options.DatabasePath, overwrite: true);

            initializer.Initialize(); // migraciones pendientes y modo WAL
            logger.LogInformation("Base de datos restaurada desde {File}", Path.GetFileName(path));
            return previous;
        }
        finally
        {
            if (File.Exists(staged)) File.Delete(staged);
        }
    }

    // ===================== Copias automáticas =====================

    /// <summary>Crea la copia automática si toca según la frecuencia y borra las que sobran. Devuelve la nueva, o null.</summary>
    public async Task<BackupInfo?> RunScheduledAsync(BackupPolicy policy, CancellationToken ct = default)
    {
        policy = policy.Normalize();
        if (policy.Frequency == BackupFrequency.Never || !File.Exists(options.DatabasePath)) return null;
        var last = List().Where(b => b.Kind == BackupKind.Automatic).Select(b => (DateTime?)b.CreatedAt).FirstOrDefault();
        var interval = policy.Frequency == BackupFrequency.Daily ? TimeSpan.FromDays(1) : TimeSpan.FromDays(7);
        if (last is not null && clock.GetUtcNow().UtcDateTime - last.Value < interval) return null;

        var created = await CreateAsync(BackupKind.Automatic, ct);
        Prune(policy);
        if (policy.MirrorFolder is { } mirror) await Task.Run(() => Mirror(created.Path, mirror, policy.MirrorKeep), ct);
        return created;
    }

    // ===================== Copia espejo en otra carpeta =====================

    /// <summary>Resultado de la última copia en la carpeta espejo, o null si aún no se hizo ninguna.</summary>
    public MirrorResult? LastMirror { get; private set; }

    /// <summary>
    /// Comprueba que la carpeta espejo sirve: ruta completa, distinta de la carpeta de copias (y no dentro de ella), y se
    /// puede crear y escribir. Devuelve el problema (para el usuario) o null; una carpeta vacía (sin espejo) es válida.
    /// </summary>
    public static string? ValidateMirrorFolder(string? folder, string backupsFolder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return null;
        if (!Path.IsPathFullyQualified(folder)) return "La carpeta tiene que ser una ruta completa (p. ej. C:\\Users\\…\\OneDrive\\Koma).";
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var backups = Path.TrimEndingDirectorySeparator(Path.GetFullPath(backupsFolder));
        if (string.Equals(full, backups, StringComparison.OrdinalIgnoreCase) || PathUtil.IsInside(full, backups))
            return "Elige una carpeta distinta de la de las copias de seguridad de Koma.";
        try
        {
            Directory.CreateDirectory(full);
            var probe = Path.Combine(full, $".koma-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return "No se puede escribir en esa carpeta: " + e.Message;
        }
    }

    /// <summary>
    /// Copia una copia de seguridad en la carpeta espejo: primero como «.part», se comprueba que es idéntica (SHA-256) y
    /// solo entonces toma su nombre. Después borra las más antiguas de esta base en esa carpeta hasta dejar
    /// <paramref name="keep"/>. Un fallo no afecta a la copia local: se registra y se devuelve (y queda en <see cref="LastMirror"/>).
    /// </summary>
    public MirrorResult Mirror(string backupPath, string folder, int keep)
    {
        MirrorResult result;
        try
        {
            if (ValidateMirrorFolder(folder, options.BackupsDirectory) is { } problem) throw new IOException(problem);
            var target = Path.Combine(Path.GetFullPath(folder), Path.GetFileName(backupPath));
            var part = target + ".part";
            File.Copy(backupPath, part, overwrite: true);
            try
            {
                if (!SameContent(backupPath, part)) throw new IOException("la copia no coincide con el original");
                File.Move(part, target, overwrite: true);
            }
            finally
            {
                if (File.Exists(part)) File.Delete(part);
            }
            var pruned = PruneMirror(folder, keep);
            result = new MirrorResult(true, $"Copiada y comprobada en {folder}" + (pruned > 0 ? $" (se borraron {pruned} antiguas)" : ""),
                clock.GetUtcNow().UtcDateTime);
            logger.LogInformation("Copia de seguridad copiada en {Folder}", folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            result = new MirrorResult(false, $"No se pudo copiar en {folder}: {e.Message}", clock.GetUtcNow().UtcDateTime);
            logger.LogWarning("No se pudo copiar la copia de seguridad en {Folder}: {Message}", folder, e.Message);
        }
        LastMirror = result;
        return result;
    }

    /// <summary>Copias de esta base en la carpeta espejo, de la más reciente a la más antigua (sin abrirlas: puede estar en la nube).</summary>
    public IReadOnlyList<BackupInfo> ListMirror(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return [];
        return Directory.EnumerateFiles(folder, Prefix + "*" + SqliteBackup.Extension)
            .Select(p => Describe(p, readSchema: false)).OfType<BackupInfo>()
            .OrderByDescending(b => b.CreatedAt).ThenByDescending(b => b.FileName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Deja en la carpeta espejo solo las <paramref name="keep"/> copias más recientes de esta base. Devuelve cuántas borró.</summary>
    public int PruneMirror(string folder, int keep)
    {
        var deleted = 0;
        foreach (var b in ListMirror(folder).Skip(Math.Clamp(keep, 1, 100)))
        {
            try
            {
                File.Delete(b.Path);
                deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogInformation("No se pudo borrar la copia antigua {File} de {Folder}", b.FileName, folder);
            }
        }
        return deleted;
    }

    private static bool SameContent(string a, string b)
    {
        if (new FileInfo(a).Length != new FileInfo(b).Length) return false;
        using var fa = File.OpenRead(a);
        using var fb = File.OpenRead(b);
        return System.Security.Cryptography.SHA256.HashData(fa).AsSpan().SequenceEqual(System.Security.Cryptography.SHA256.HashData(fb));
    }

    /// <summary>
    /// Borra las automáticas que sobran y deja solo las <see cref="BackupPolicy.KeepSafetyCopies"/> últimas previas a migrar y
    /// a restaurar. Las manuales no se borran nunca. Devuelve cuántas se borraron.
    /// </summary>
    public int Prune(BackupPolicy policy)
    {
        policy = policy.Normalize();
        var all = List();
        var old = all.Where(b => b.Kind == BackupKind.Automatic).Skip(policy.Keep)
            .Concat(all.Where(b => b.Kind == BackupKind.BeforeMigration).Skip(policy.KeepSafetyCopies))
            .Concat(all.Where(b => b.Kind == BackupKind.BeforeRestore).Skip(policy.KeepSafetyCopies));
        var deleted = 0;
        foreach (var b in old)
        {
            try
            {
                File.Delete(b.Path);
                deleted++;
                logger.LogInformation("Copia antigua borrada: {File}", b.FileName);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { logger.LogWarning(ex, "No se pudo borrar la copia antigua {File}", b.FileName); }
        }
        return deleted;
    }

    /// <summary>
    /// Mantenimiento de la carpeta de copias: las guardadas en modo WAL pasan a un solo archivo, se quitan los -wal, -shm
    /// y temporales que quedaron, se aplica la poda y se activa la compresión de NTFS de la carpeta.
    /// </summary>
    public void Tidy(BackupPolicy policy)
    {
        if (!Directory.Exists(options.BackupsDirectory)) return;
        foreach (var file in Directory.EnumerateFiles(options.BackupsDirectory, Prefix + "*" + SqliteBackup.Extension))
        {
            try { SqliteBackup.Settle(file); }
            catch (SqliteException ex) { logger.LogInformation("No se pudo ordenar la copia {File}: {Message}", Path.GetFileName(file), ex.Message); }
        }
        var stale = clock.GetUtcNow().UtcDateTime.AddMinutes(-2);
        foreach (var file in Directory.EnumerateFiles(options.BackupsDirectory))
        {
            var name = Path.GetFileName(file);
            var ours = name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) || name.StartsWith("restaurando-", StringComparison.OrdinalIgnoreCase);
            var leftover = name.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) || name.EndsWith("-shm", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".tmp-journal", StringComparison.OrdinalIgnoreCase);
            if (!ours || !leftover || File.GetLastWriteTimeUtc(file) > stale) continue;
            // Un -wal con datos solo puede ser de una copia que no se pudo ordenar: se deja.
            if (name.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) && new FileInfo(file).Length > 0) continue;
            try { File.Delete(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* en uso: la próxima vez */ }
        }
        Prune(policy);
        NtfsCompression.TryEnable(options.BackupsDirectory, logger);
    }
}

internal static class PathUtil
{
    /// <summary>¿Está <paramref name="path"/> dentro de <paramref name="folder"/> (sin contar la propia carpeta)?</summary>
    public static bool IsInside(string path, string folder)
    {
        var full = Path.GetFullPath(path);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && full.Length > root.Length;
    }
}
