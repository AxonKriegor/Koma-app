using Microsoft.EntityFrameworkCore;
using Koma.Manga.Domain;
using Koma.Manga.Engine;
using Koma.Manga.Library;
using Koma.Manga.Persistence;

namespace Koma.Manga.Services;

/// <summary>Configuración › Sistema: ventana y avisos de Windows (el inicio con Windows se guarda en el registro).</summary>
/// <param name="Tray">Al cerrar la ventana, la app sigue en la bandeja y las descargas continúan.</param>
/// <param name="Notify">Avisos de Windows al terminar una cola o encontrar novedades (solo con la ventana oculta).</param>
/// <param name="NewsToasts">Notificaciones de Windows con «Leer» y «Ver» cuando hay capítulos nuevos (y de versión nueva).</param>
public sealed record SystemSettings(bool Tray = true, bool Notify = true, bool NewsToasts = true)
{
    public const string Key = "system";
}

public sealed record CacheInfo(long CoversBytes, int CoverFiles, long CatalogBytes, int LibraryChapters);

/// <summary>Diagnóstico › Mantenimiento: cachés que se pueden vaciar (se rehacen solas) y releer la biblioteca.</summary>
public sealed class MaintenanceService(MangaPaths paths, IDbContextFactory<MangaDbContext> contextFactory, LibraryIndexer indexer,
    LibraryWatcher watcher)
{
    private string CoversDirectory => Path.Combine(paths.CacheDirectory, "covers");

    private IEnumerable<string> CatalogFiles() => Directory.Exists(paths.CacheDirectory)
        ? Directory.EnumerateFiles(paths.CacheDirectory, "zonatmo_*.json")
        : [];

    public async Task<CacheInfo> InfoAsync(CancellationToken ct = default)
    {
        var (coverBytes, coverFiles) = await Task.Run(() =>
        {
            if (!Directory.Exists(CoversDirectory)) return (0L, 0);
            var files = new DirectoryInfo(CoversDirectory).EnumerateFiles("*.jpg").ToList();
            return (files.Sum(f => f.Length), files.Count);
        }, ct);
        var catalog = CatalogFiles().Sum(f => new FileInfo(f).Length);
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        return new CacheInfo(coverBytes, coverFiles, catalog, await db.LocalChapters.CountAsync(ct));
    }

    /// <summary>Borra las portadas en caché (las de las carpetas de las series no se tocan). Devuelve los archivos borrados.</summary>
    public Task<int> ClearCoversAsync() => Task.Run(() =>
    {
        if (!Directory.Exists(CoversDirectory)) return 0;
        var n = 0;
        foreach (var f in Directory.EnumerateFiles(CoversDirectory, "*.jpg"))
        {
            try { File.Delete(f); n++; }
            catch (IOException) { } // en uso: se queda
        }
        return n;
    });

    /// <summary>Borra los filtros y el índice completo guardados del catálogo de ZonaTMO.</summary>
    public Task<int> ClearCatalogAsync() => Task.Run(() =>
    {
        var n = 0;
        foreach (var f in CatalogFiles().ToList())
        {
            try { File.Delete(f); n++; }
            catch (IOException) { }
        }
        return n;
    });

    /// <summary>Relee entera la carpeta de mangas y la de Listas (normalmente no hace falta: los cambios se detectan solos).</summary>
    public async Task<(int Folders, int Chapters)> ReindexAsync(CancellationToken ct = default)
    {
        using var pause = watcher.Pause();
        int folders = 0, chapters = 0;
        foreach (var root in new[] { LibraryRoot.Downloads, LibraryRoot.Ready })
        {
            // Todas las carpetas físicas de la raíz; las que están sin conexión no se tocan.
            var r = await indexer.RefreshAsync(root, full: true, ct);
            folders += r.FoldersRead;
            chapters += r.Chapters;
        }
        return (folders, chapters);
    }
}
