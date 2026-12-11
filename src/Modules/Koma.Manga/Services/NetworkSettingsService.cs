using Koma.Net;

namespace Koma.Manga.Services;

/// <summary>
/// Configuración › Red y ritmo: se valida, se guarda en manga.db (clave «network») y se aplica
/// al momento a todas las fuentes. En Koma.Net los ajustes son <see cref="NetworkOptions"/> sin persistencia; la caché de
/// páginas (<see cref="NetworkSettings.CacheSeconds"/>) se entrega a las fuentes por <see cref="CacheTtl"/>.
/// </summary>
public sealed class NetworkSettingsService
{
    private readonly SettingsService _settings;
    private SourceNetwork? _network;

    public NetworkSettingsService(SettingsService settings)
    {
        _settings = settings;
        Current = Load(settings);
    }

    public NetworkSettings Current { get; private set; }

    /// <summary>Lo que vale en memoria una ficha o el HTML de un capítulo ya analizado (se lee en cada uso).</summary>
    public TimeSpan CacheTtl() => TimeSpan.FromSeconds(Current.CacheSeconds);

    /// <summary>La red a la que se aplican los cambios (se crea con estos ajustes).</summary>
    public void Attach(SourceNetwork network) => _network = network;

    /// <summary>Lee los ajustes guardados (los valores por defecto si no hay o están dañados).</summary>
    public static NetworkSettings Load(SettingsService settings)
    {
        var stored = Task.Run(() => settings.GetAsync<NetworkSettings>(NetworkSettings.Key)).GetAwaiter().GetResult();
        return stored is not null && stored.Validate().Count == 0 ? stored : NetworkSettings.Default;
    }

    /// <summary>Guarda y aplica. Devuelve los errores de validación (vacío si se guardó).</summary>
    public async Task<IReadOnlyList<string>> SaveAsync(NetworkSettings value, CancellationToken ct = default)
    {
        var errors = value.Validate();
        if (errors.Count > 0) return errors;
        await _settings.SetAsync(NetworkSettings.Key, value, ct);
        Current = value;
        _network?.Apply(value.ToOptions());
        return [];
    }
}
