using Koma.Manga.Downloads;
using Koma.Manga.Library;
using Koma.Manga.Services;

namespace Koma.Manga.Engine;

/// <summary>
/// Configuración › Descargas: se valida, se guarda y se aplica al momento (el motor la lee en cada capítulo). Las carpetas
/// no se guardan con ella: <see cref="Current"/> las toma siempre de <see cref="LibraryPaths"/> (Ajustes › Rutas, D-11).
/// </summary>
public sealed class DownloadSettingsService
{
    private readonly SettingsService _settings;
    private DownloadSettings _stored;

    public DownloadSettingsService(SettingsService settings, LibraryPaths library)
    {
        _settings = settings;
        Library = library;
        var stored = Task.Run(() => settings.GetAsync<DownloadSettings>(DownloadSettings.Key)).GetAwaiter().GetResult();
        _stored = stored is not null && stored.Validate().Count == 0 ? stored : DownloadSettings.Default;
        library.Changed += _ => Changed?.Invoke(Current);
    }

    /// <summary>Solo pruebas: ajustes fijos sin leer la base; si traen carpetas, pasan a ser las de la biblioteca.</summary>
    internal DownloadSettingsService(DownloadSettings fixedSettings, SettingsService settings, LibraryPaths library)
    {
        _settings = settings;
        Library = library;
        _stored = fixedSettings;
        if (fixedSettings.DownloadsRoot.Length > 0 && fixedSettings.ReadyRoot.Length > 0)
        {
            var lib = library.Current;
            library.Set(lib with
            {
                Manga = fixedSettings.DownloadsRoot,
                Ready = fixedSettings.ReadyRoot,
                Exports = fixedSettings.ExportRoot.Length > 0 ? fixedSettings.ExportRoot : Path.Combine(fixedSettings.DownloadsRoot, "Exportados"),
            });
        }
        library.Changed += _ => Changed?.Invoke(Current);
    }

    /// <summary>Rutas vigentes de la biblioteca (y dónde está cada serie).</summary>
    public LibraryPaths Library { get; }

    /// <summary>Lo guardado más las carpetas vigentes.</summary>
    public DownloadSettings Current
    {
        get
        {
            var lib = Library.Current;
            return _stored with { DownloadsRoot = lib.Manga, ReadyRoot = lib.Ready, ExportRoot = lib.Exports };
        }
    }

    public event Action<DownloadSettings>? Changed;

    public async Task<IReadOnlyList<string>> SaveAsync(DownloadSettings value, CancellationToken ct = default)
    {
        var errors = value.Validate();
        if (errors.Count > 0) return errors;
        await _settings.SetAsync(DownloadSettings.Key, value, ct);
        _stored = value with { DownloadsRoot = "", ReadyRoot = "", ExportRoot = "" };
        Changed?.Invoke(Current);
        return [];
    }
}
