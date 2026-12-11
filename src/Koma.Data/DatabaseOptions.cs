using Microsoft.Data.Sqlite;

namespace Koma.Data;

/// <summary>
/// Dónde está una base de Koma y cómo se llaman sus copias. Lo construye quien conoce las rutas (Koma.Hosting o las
/// pruebas): aquí no hay rutas fijas.
/// </summary>
/// <param name="DatabasePath">Archivo de la base (p. ej. %LOCALAPPDATA%\Koma\core.db).</param>
/// <param name="BackupsDirectory">Carpeta de las copias de seguridad (compartida por todas las bases).</param>
/// <param name="BackupPrefix">Prefijo de los nombres de las copias («core», «manga», «series»): separa las de cada base.</param>
/// <param name="DisplayName">Nombre para los mensajes al usuario («la base de ajustes», «la biblioteca de manga»…).</param>
/// <param name="RequiredTables">Tablas que tiene que tener una copia para reconocerla como de esta base.</param>
public sealed record DatabaseOptions(
    string DatabasePath,
    string BackupsDirectory,
    string BackupPrefix,
    string DisplayName,
    IReadOnlyList<string> RequiredTables)
{
    public string DatabasePath { get; init; } = Path.GetFullPath(DatabasePath);
    public string BackupsDirectory { get; init; } = Path.GetFullPath(BackupsDirectory);

    /// <summary>Cadena de conexión: claves foráneas activas en cada conexión (no se guardan en el archivo) y grupo de conexiones.</summary>
    public string ConnectionString => new SqliteConnectionStringBuilder
    {
        DataSource = DatabasePath,
        ForeignKeys = true,
        Pooling = true,
    }.ToString();

    /// <summary>Crea la carpeta de la base y la de las copias.</summary>
    public void EnsureDirectories()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        Directory.CreateDirectory(BackupsDirectory);
    }
}
