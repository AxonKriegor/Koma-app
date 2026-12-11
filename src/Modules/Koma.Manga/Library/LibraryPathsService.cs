using Koma.Manga.Services;
using Microsoft.Extensions.Logging;

namespace Koma.Manga.Library;

/// <summary>
/// Las rutas de la biblioteca que manda el shell (Ajustes › Rutas, D-11): se validan, se aplican en caliente a
/// <see cref="LibraryPaths"/> y se guardan en manga.db (<see cref="MangaLibraryPaths.SettingKey"/>) para que el módulo pueda
/// arrancar solo con las últimas conocidas (colas pendientes) antes de que el shell conecte.
/// </summary>
public sealed class LibraryPathsService(LibraryPaths library, SettingsService settings, ILogger<LibraryPathsService> logger)
{
    public MangaLibraryPaths Current => library.Current;

    /// <summary>Al arrancar: las guardadas, si las hay y son válidas (si no, se quedan las de la configuración del host).</summary>
    public async Task LoadAsync(CancellationToken ct = default)
    {
        var stored = await settings.GetAsync<MangaLibraryPaths>(MangaLibraryPaths.SettingKey, ct);
        if (stored is null) return;
        var normalized = stored with { Extra = stored.Extra ?? [] };
        if (normalized.Validate().Count > 0)
        {
            logger.LogWarning("Las rutas guardadas de la biblioteca no son válidas; se usan las de la configuración");
            return;
        }
        library.Set(normalized);
    }

    /// <summary>Valida, aplica y guarda. Devuelve los errores (vacío si se aplicaron).</summary>
    public async Task<IReadOnlyList<string>> SetAsync(MangaLibraryPaths value, CancellationToken ct = default)
    {
        value = value with { Extra = value.Extra ?? [] };
        var errors = value.Validate();
        if (errors.Count > 0) return errors;
        var normalized = value.Normalized();
        await settings.SetAsync(MangaLibraryPaths.SettingKey, normalized, ct);
        library.Set(normalized);
        logger.LogInformation("Rutas de la biblioteca: {Manga} (+{Extra} adicionales), Listas {Ready}", normalized.Manga, normalized.Extra.Count, normalized.Ready);
        return [];
    }
}
