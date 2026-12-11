using Koma.Data;
using Koma.Hosting;
using Koma.Manga.Library;
using Koma.Manga.Persistence;

namespace Koma.Manga;

/// <summary>
/// Carpetas del módulo Manga. Los datos internos (manga.db, caché, selectores, portadas propias) van en la carpeta de
/// datos de Koma (<see cref="AppPaths"/>); las de contenido del usuario (biblioteca, Listas, descargas en curso,
/// exportaciones) no son fijas: llegan por configuración (<see cref="LibraryPaths"/>, D-11).
/// </summary>
public sealed class MangaPaths
{
    public MangaPaths(string dataDirectory, LibraryPaths? library = null, string? backupsDirectory = null)
    {
        DataDirectory = Path.GetFullPath(dataDirectory);
        Library = library ?? new LibraryPaths(MangaLibraryPaths.Under(Path.Combine(DataDirectory, "Biblioteca")));
        BackupsDirectory = Path.GetFullPath(backupsDirectory ?? Path.Combine(DataDirectory, "Backups"));
    }

    /// <summary>Las de Koma: %LOCALAPPDATA%\Koma (o <c>--data-dir</c>), con la biblioteca que diga la configuración.</summary>
    public static MangaPaths From(AppPaths app, LibraryPaths library) => new(app.DataDirectory, library, app.BackupsDirectory);

    public string DataDirectory { get; }

    /// <summary>manga.db.</summary>
    public string DatabasePath => Path.Combine(DataDirectory, "manga.db");

    public string BackupsDirectory { get; }
    public string CacheDirectory => Path.Combine(DataDirectory, "Cache");
    public string LogsDirectory => Path.Combine(DataDirectory, "Logs");

    /// <summary>Selectores de fuentes que sustituyen a los incluidos (%LOCALAPPDATA%\Koma\sources\).</summary>
    public string SourceOverridesDirectory => Path.Combine(DataDirectory, "sources");

    /// <summary>Portadas elegidas por el usuario (no es caché: no se borran al vaciarla).</summary>
    public string CustomCoversDirectory => Path.Combine(DataDirectory, "Portadas");

    /// <summary>Rutas de la biblioteca (D-11): cambian en caliente cuando el shell manda las de Ajustes › Rutas.</summary>
    public LibraryPaths Library { get; }

    /// <summary>Páginas de los capítulos que se están descargando (<c>paths.work</c>; se borran al terminar).</summary>
    public string WorkDirectory => Library.Current.Work;

    public string ConnectionString => Database.ConnectionString;

    /// <summary>Opciones de manga.db para Koma.Data (copias con el prefijo «manga»).</summary>
    public DatabaseOptions Database => new(DatabasePath, BackupsDirectory, "manga", "la biblioteca de manga", MangaDatabase.RequiredTables);

    public void EnsureCreated()
    {
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(BackupsDirectory);
        Directory.CreateDirectory(CacheDirectory);
        Directory.CreateDirectory(LogsDirectory);
    }
}
