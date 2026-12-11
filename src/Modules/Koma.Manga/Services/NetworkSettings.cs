namespace Koma.Manga.Services;

/// <summary>
/// Configuración › Red y ritmo. Los valores por defecto son los de la versión 1.x (config/app.php). El ritmo se aplica
/// por fuente: más núcleos o más colas nunca aumentan las peticiones a un sitio.
/// </summary>
public sealed record NetworkSettings(
    double RequestsPerSecond = 4,
    int DelayBetweenMs = 100,
    int MaxRetries = 3,
    int RetryBackoffMs = 1500,
    int TimeoutSeconds = 30,
    int ConnectTimeoutSeconds = 10,
    string UserAgent = NetworkSettings.DefaultUserAgent,
    string AcceptLanguage = "es-ES,es;q=0.9,en;q=0.8",
    int CacheSeconds = 600)
{
    public const string DefaultUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/141.0.0.0 Safari/537.36";

    public const string Key = "network";

    public static NetworkSettings Default { get; } = new();

    /// <summary>Lo que entiende Koma.Net (todo menos la caché de páginas, que es de las fuentes).</summary>
    public Koma.Net.NetworkOptions ToOptions() => new(RequestsPerSecond, DelayBetweenMs, MaxRetries, RetryBackoffMs, TimeoutSeconds,
        ConnectTimeoutSeconds, UserAgent, AcceptLanguage);

    /// <summary>Errores de validación (vacío si es correcta), con mensajes para el usuario.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (RequestsPerSecond is < 0.2 or > 10) errors.Add("Peticiones por segundo: entre 0,2 y 10.");
        if (DelayBetweenMs is < 0 or > 10_000) errors.Add("Pausa entre peticiones: entre 0 y 10.000 ms.");
        if (MaxRetries is < 1 or > 10) errors.Add("Intentos por petición: entre 1 y 10.");
        if (TimeoutSeconds is < 5 or > 300) errors.Add("Tiempo de espera: entre 5 y 300 s.");
        if (CacheSeconds is < 0 or > 86_400) errors.Add("Caché de páginas: entre 0 y 86.400 s.");
        if (string.IsNullOrWhiteSpace(UserAgent) || UserAgent.Any(char.IsControl)) errors.Add("Identificación del navegador no válida.");
        if (string.IsNullOrWhiteSpace(AcceptLanguage) || AcceptLanguage.Any(char.IsControl)) errors.Add("Idioma no válido.");
        return errors;
    }
}