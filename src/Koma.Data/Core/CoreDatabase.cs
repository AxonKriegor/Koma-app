using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Koma.Data.Core;

/// <summary>Opciones de core.db a partir de las carpetas que da Koma.Hosting (o las pruebas).</summary>
public static class CoreDatabase
{
    public const string FileName = "core.db";
    public const string BackupPrefix = "core";

    /// <param name="dataDirectory">Carpeta de datos (%LOCALAPPDATA%\Koma o la de <c>--data-dir</c>).</param>
    /// <param name="backupsDirectory">Carpeta de copias (<c>paths.backups</c>); por defecto, «Backups» dentro de la de datos.</param>
    public static DatabaseOptions Options(string dataDirectory, string? backupsDirectory = null) => new(
        Path.Combine(dataDirectory, FileName),
        backupsDirectory ?? Path.Combine(dataDirectory, "Backups"),
        BackupPrefix,
        "la base de ajustes de Koma (core.db)",
        ["Settings", "ExternalIds"]);

    /// <summary>Opciones de EF para core.db (sin inyección de dependencias: pruebas y herramientas).</summary>
    public static DbContextOptions<CoreDbContext> ContextOptions(DatabaseOptions options) =>
        new DbContextOptionsBuilder<CoreDbContext>().UseSqlite(options.ConnectionString).Options;
}

/// <summary>Solo para las herramientas de migraciones (dotnet ef). No se usa en tiempo de ejecución.</summary>
internal sealed class CoreDesignTimeDbContextFactory : IDesignTimeDbContextFactory<CoreDbContext>
{
    public CoreDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<CoreDbContext>().UseSqlite("Data Source=design-time.db").Options);
}
