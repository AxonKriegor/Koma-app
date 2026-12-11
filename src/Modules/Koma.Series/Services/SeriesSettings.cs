using Koma.Contracts.Series;
using Koma.Data;
using Koma.Library;
using Koma.Metadata.Tmdb;
using Koma.Series.Catalog;

namespace Koma.Series.Services;

public sealed record TmdbSettings(string Language)
{
    public static TmdbSettings Default { get; } = new("es-ES");
}

/// <summary>
/// Preferencias del módulo guardadas en series.db › Settings con <see cref="ISettingsStore"/> de Koma.Data. Las claves y el JSON no cambian: una base existente conserva el escáner, el
/// reproductor y el idioma de TMDB.
/// </summary>
public sealed class SeriesSettings(ISettingsStore store)
{
    public const string ScanKey = "scan";
    public const string PlayerKey = "player";
    public const string TmdbKey = "tmdb";
    public const string PlaybackModeKey = "playback.mode";

    public ISettingsStore Store => store;

    /// <summary>Con qué se reproduce; sin guardar, el reproductor de Koma.</summary>
    public async Task<PlaybackMode> GetPlaybackModeAsync(CancellationToken ct = default) =>
        await store.GetAsync<PlaybackModeSetting>(PlaybackModeKey, ct) is { } s && Enum.IsDefined(s.Mode) ? s.Mode : PlaybackMode.Koma;

    public Task SavePlaybackModeAsync(PlaybackMode mode, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(mode)) throw new CatalogValidationException("Modo de reproducción no válido.");
        return store.SetAsync(PlaybackModeKey, new PlaybackModeSetting(mode), ct);
    }

    private sealed record PlaybackModeSetting(PlaybackMode Mode);

    public async Task<ScanSettings> GetScanSettingsAsync(CancellationToken ct = default)
    {
        var stored = await store.GetAsync<ScanSettings>(ScanKey, ct);
        return stored is null || stored.Extensions is not { Count: > 0 } ? ScanSettings.Default : stored with { IgnorePatterns = stored.IgnorePatterns ?? [] };
    }

    /// <summary>Guarda las extensiones normalizadas («.MKV» → «mkv»); rechaza las no válidas y una lista vacía.</summary>
    public Task SaveScanSettingsAsync(ScanSettings settings, CancellationToken ct = default)
    {
        var extensions = new List<string>();
        foreach (var raw in settings.Extensions ?? [])
        {
            var e = ScanRules.NormalizeExtension(raw) ?? throw new CatalogValidationException($"«{raw}» no es una extensión válida (de 2 a 5 letras o números).");
            if (!extensions.Contains(e)) extensions.Add(e);
        }
        if (extensions.Count == 0) throw new CatalogValidationException("Indica al menos una extensión de vídeo.");
        var patterns = (settings.IgnorePatterns ?? []).Select(p => p.Trim()).Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return store.SetAsync(ScanKey, new ScanSettings(extensions, patterns, settings.Recursive, settings.DetectMoved), ct);
    }

    /// <summary>Reproductor guardado, o null si aún no se ha configurado.</summary>
    public Task<PlayerSettings?> GetPlayerSettingsAsync(CancellationToken ct = default) => store.GetAsync<PlayerSettings>(PlayerKey, ct);

    public Task SavePlayerSettingsAsync(PlayerSettings settings, CancellationToken ct = default)
    {
        PlayerRules.Validate(settings);
        return store.SetAsync(PlayerKey, settings with { Arguments = settings.Arguments ?? [] }, ct);
    }

    public async Task<TmdbSettings> GetTmdbSettingsAsync(CancellationToken ct = default)
    {
        var s = await store.GetAsync<TmdbSettings>(TmdbKey, ct);
        return s is not null && TmdbClient.Languages.Contains(s.Language) ? s : TmdbSettings.Default;
    }

    public Task SaveTmdbSettingsAsync(TmdbSettings value, CancellationToken ct = default)
    {
        if (!TmdbClient.Languages.Contains(value.Language)) throw new CatalogValidationException("Idioma no admitido.");
        return store.SetAsync(TmdbKey, value, ct);
    }
}
