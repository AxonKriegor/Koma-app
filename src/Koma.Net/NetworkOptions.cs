namespace Koma.Net;

/// <summary>
/// Configuración › Red y ritmo. Los valores por defecto son los de la versión 1.x (config/app.php). El ritmo se aplica
/// por fuente: más núcleos o más colas nunca aumentan las peticiones a un sitio. Quién la guarde y la lea (la tabla de
/// ajustes) no es cosa de esta biblioteca: se entrega a <see cref="SourceNetwork"/> y se cambia con
/// <see cref="SourceNetwork.Apply"/>.
/// </summary>
public sealed record NetworkOptions(
    double RequestsPerSecond = 4,
    int DelayBetweenMs = 100,
    int MaxRetries = 3,
    int RetryBackoffMs = 1500,
    int TimeoutSeconds = 30,
    int ConnectTimeoutSeconds = 10,
    string UserAgent = NetworkOptions.DefaultUserAgent,
    string AcceptLanguage = "es-ES,es;q=0.9,en;q=0.8")
{
    public const string DefaultUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/141.0.0.0 Safari/537.36";

    public static NetworkOptions Default { get; } = new();

    /// <summary>Errores de validación (vacío si es correcta), con mensajes para el usuario.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (RequestsPerSecond is < 0.2 or > 10 || double.IsNaN(RequestsPerSecond)) errors.Add("Peticiones por segundo: entre 0,2 y 10.");
        if (DelayBetweenMs is < 0 or > 10_000) errors.Add("Pausa entre peticiones: entre 0 y 10.000 ms.");
        if (MaxRetries is < 1 or > 10) errors.Add("Intentos por petición: entre 1 y 10.");
        if (RetryBackoffMs is < 0 or > 60_000) errors.Add("Espera entre intentos: entre 0 y 60.000 ms.");
        if (TimeoutSeconds is < 5 or > 300) errors.Add("Tiempo de espera: entre 5 y 300 s.");
        if (ConnectTimeoutSeconds is < 1 or > 120) errors.Add("Tiempo de conexión: entre 1 y 120 s.");
        if (string.IsNullOrWhiteSpace(UserAgent) || UserAgent.Any(char.IsControl)) errors.Add("Identificación del navegador no válida.");
        if (string.IsNullOrWhiteSpace(AcceptLanguage) || AcceptLanguage.Any(char.IsControl)) errors.Add("Idioma no válido.");
        return errors;
    }
}

/// <summary>
/// Lo propio de una fuente (o de una API) en la red. Todo es opcional: lo que falta sale de <see cref="NetworkOptions"/>.
/// </summary>
/// <param name="UserAgent">Identificación propia (MangaDex y AniList exigen una de la app, no la de un navegador).</param>
/// <param name="MaxRequestsPerSecond">Tope que nunca se supera aunque el ajuste general sea mayor (AniList: 30/min = 0,5).</param>
/// <param name="RequestsPerSecond">
/// Ritmo fijo de una API con límite documentado, que sustituye al general aunque sea mayor (TMDB: 20 por segundo).
/// Con él, la pausa general entre peticiones no se aplica (solo <paramref name="MinDelayMs"/>, si se indica).
/// <paramref name="MaxRequestsPerSecond"/> sigue mandando si es menor.
/// </param>
/// <param name="MinDelayMs">Pausa mínima entre dos inicios para esta fuente (null = la general, o 0 con ritmo fijo).</param>
/// <param name="Headers">Cabeceras fijas de la fuente (p. ej. Accept: application/json); las de cada petición mandan.</param>
/// <param name="MaxBodyBytes">Tamaño máximo de una respuesta (null = 64 MB).</param>
public sealed record SourceProfile(
    string? UserAgent = null,
    double? MaxRequestsPerSecond = null,
    double? RequestsPerSecond = null,
    int? MinDelayMs = null,
    IReadOnlyDictionary<string, string>? Headers = null,
    long? MaxBodyBytes = null)
{
    public static SourceProfile Default { get; } = new();

    /// <summary>Peticiones por segundo efectivas con estos ajustes generales.</summary>
    public double RateWith(NetworkOptions options)
    {
        var rate = RequestsPerSecond ?? options.RequestsPerSecond;
        return MaxRequestsPerSecond is { } max ? Math.Min(max, rate) : rate;
    }

    /// <summary>Pausa mínima efectiva entre dos inicios con estos ajustes generales.</summary>
    public int DelayWith(NetworkOptions options) => MinDelayMs ?? (RequestsPerSecond is null ? options.DelayBetweenMs : 0);
}

/// <summary>Opciones ya resueltas de un <see cref="SiteClient"/> (ajustes generales + perfil de la fuente).</summary>
public sealed record SiteClientOptions(
    string UserAgent,
    IReadOnlyDictionary<string, string> DefaultHeaders,
    TimeSpan Timeout,
    TimeSpan ConnectTimeout,
    int MaxRedirects = 5,
    int MaxRetries = 3,
    int RetryBackoffMs = 1500,
    long MaxBodyBytes = SiteClientOptions.DefaultMaxBodyBytes)
{
    public const long DefaultMaxBodyBytes = 64L << 20;

    /// <summary>Opciones de un cliente a partir de los ajustes generales y, si lo hay, el perfil de su fuente.</summary>
    public static SiteClientOptions From(NetworkOptions options, SourceProfile? profile = null)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Accept-Language"] = options.AcceptLanguage };
        if (profile?.Headers is { } extra)
        {
            foreach (var (k, v) in extra) headers[k] = v;
        }
        return new SiteClientOptions(
            profile?.UserAgent is { Length: > 0 } ua ? ua : options.UserAgent,
            headers,
            TimeSpan.FromSeconds(options.TimeoutSeconds),
            TimeSpan.FromSeconds(options.ConnectTimeoutSeconds),
            MaxRetries: options.MaxRetries,
            RetryBackoffMs: options.RetryBackoffMs,
            MaxBodyBytes: profile?.MaxBodyBytes ?? DefaultMaxBodyBytes);
    }
}
