using System.IO;
using LibVLCSharp.Shared;

namespace Koma.Player.Engine;

/// <summary>
/// Arranque de libvlc con su índice de complementos (<c>plugins\plugins.dat</c>). Sin él, libvlc abre sus ~320 complementos
/// (unos 100 MB) cada vez que arranca: la primera reproducción de cada sesión, con el disco y el antivirus en frío, tardaba
/// 13–16 s en abrir el reproductor. Con el índice solo carga los que usa. Si falta y la carpeta se puede escribir (la
/// instalación es por usuario), este arranque lo crea; la publicación lo deja hecho con <c>--selftest</c>.
/// </summary>
public static class VlcRuntime
{
    /// <summary>La carpeta de los complementos junto a Koma.exe (donde la deja VideoLAN.LibVLC.Windows).</summary>
    public static string PluginsDirectory => Path.Combine(AppContext.BaseDirectory, "libvlc", "win-x64", "plugins");

    public static string CacheFile => Path.Combine(PluginsDirectory, "plugins.dat");

    /// <summary>Un <see cref="LibVLC"/> con estas opciones; si falta el índice y se puede escribir, lo crea de paso.</summary>
    public static LibVLC Create(params string[] options)
    {
        Core.Initialize();
        return new LibVLC(NeedsCache() ? [.. options, "--reset-plugins-cache"] : options);
    }

    private static bool NeedsCache()
    {
        if (File.Exists(CacheFile) || !Directory.Exists(PluginsDirectory)) return false;
        try
        {
            var probe = Path.Combine(PluginsDirectory, $".koma-{Environment.ProcessId}.tmp");
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false; // instalada donde no se puede escribir: libvlc funciona igual, solo sin índice
        }
    }
}
