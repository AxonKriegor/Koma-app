using Koma.Hosting.Paths;
using Koma.Server.Library;
using Microsoft.Extensions.Logging;

namespace Koma.Server;

/// <summary>
/// Carpeta de exportaciones (D-11): la propia de Compartir si el usuario eligió una; si no, la de Ajustes › Rutas
/// (<c>paths.exports</c>, que el módulo Manga recibe del shell); y si el módulo Manga no responde, la de por defecto de la raíz
/// (<c>Documentos\Koma\Exportaciones</c>).
/// </summary>
public sealed class ShareExportFolder(ShareSettingsService settings, IShareLibrary library, PathEnvironment environment, ILogger<ShareExportFolder> logger)
{
    public async Task<string> GetAsync(CancellationToken ct = default)
    {
        if (settings.Current.ExportDirectory is { } own) return Path.GetFullPath(own);
        try
        {
            if ((await library.RootsAsync(ct)).Exports is { } fromPaths) return Path.GetFullPath(fromPaths);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogDebug(e, "Compartir: sin la carpeta de exportaciones del módulo Manga; se usa la de por defecto");
        }
        return new PathResolver(new PathSettings(), environment).Get(PathCategory.Exports);
    }
}
