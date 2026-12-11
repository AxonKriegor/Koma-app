using System.Globalization;
using System.Text;

namespace Koma.Net;

/// <summary>Tipo de fallo de red.</summary>
public enum NetError { None, Timeout, Connect, Dns, Tls, Unsafe, TooLarge, Other }

/// <summary>
/// Quién espera la petición. <see cref="Background"/>: colas y tareas automáticas, con el plazo y los reintentos de la
/// configuración. <see cref="Interactive"/>: lo que el usuario espera en pantalla: 15 s de plazo, 2 intentos y 1 s de
/// espera; si el sitio pide esperar más de 5 s se devuelve el error sin esperar. Nunca cambia el ritmo de peticiones.
/// </summary>
public enum NetPriority { Background, Interactive }

/// <summary>Respuesta HTTP (o fallo de red) con lo que necesitan los extractores y el diagnóstico.</summary>
/// <param name="Headers">Cabeceras con el nombre en minúsculas.</param>
public sealed record WebResponse(
    int Status, IReadOnlyDictionary<string, string> Headers, byte[] Body, string Url, NetError Error, string ErrorMessage,
    double TimeMs, int Redirects)
{
    public bool Ok => Error == NetError.None && Status is >= 200 and < 300;

    public string? Header(string name) => Headers.TryGetValue(name.ToLowerInvariant(), out var v) ? v : null;

    public string ContentType => (Header("content-type") ?? "").Split(';')[0].Trim().ToLowerInvariant();

    public bool IsTimeout => Error == NetError.Timeout;

    /// <summary>Texto del cuerpo (UTF-8 salvo que la cabecera diga otra cosa).</summary>
    public string Text
    {
        get
        {
            var charset = (Header("content-type") ?? "").Split(';').Select(p => p.Trim())
                .FirstOrDefault(p => p.StartsWith("charset=", StringComparison.OrdinalIgnoreCase))?[8..].Trim('"');
            try
            {
                return (charset is null ? Encoding.UTF8 : Encoding.GetEncoding(charset)).GetString(Body);
            }
            catch (ArgumentException)
            {
                return Encoding.UTF8.GetString(Body);
            }
        }
    }

    /// <summary>
    /// Estados en los que tiene sentido reintentar (DNS, certificado o URL no mejoran reintentando; 404, 410 y el resto
    /// de 4xx tampoco).
    /// </summary>
    public bool IsRetryable => Error switch
    {
        NetError.None => Status is 408 or 425 or 429 or 500 or 502 or 503 or 504 or (>= 520 and <= 524),
        NetError.Dns or NetError.Tls or NetError.Unsafe or NetError.TooLarge => false,
        _ => true,
    };

    public int? RetryAfterSeconds
    {
        get
        {
            var h = Header("retry-after")?.Trim();
            if (h is null) return null;
            if (int.TryParse(h, NumberStyles.None, CultureInfo.InvariantCulture, out var s)) return s;
            return DateTimeOffset.TryParse(h, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d)
                ? Math.Max(0, (int)(d - DateTimeOffset.UtcNow).TotalSeconds)
                : null;
        }
    }

    /// <summary>Verificación anti-bot: la app no intenta evadirla (ver <see cref="BlockDetector"/>).</summary>
    public bool IsChallenge => Error == NetError.None && BlockDetector.IsChallenge(Status, Header, Body);

    /// <summary>Mensaje claro en español.</summary>
    public string Describe()
    {
        if (Error != NetError.None)
        {
            return Error switch
            {
                NetError.Timeout => "Tiempo de espera agotado (timeout).",
                NetError.Connect or NetError.Dns => $"No se pudo conectar con el servidor ({ErrorMessage}).",
                NetError.Tls => "Error SSL/TLS: " + ErrorMessage,
                NetError.Unsafe => ErrorMessage,
                NetError.TooLarge => "La respuesta es demasiado grande.",
                _ => "Error de red: " + ErrorMessage,
            };
        }
        if (IsChallenge) return BlockDetector.Message(Status);
        // Si el sitio dice cuánto esperar (Retry-After), se explica: la interfaz no espera tanto y devuelve el error.
        return StatusText() + (Status is 429 or 503 && RetryAfterSeconds is > 0 and var wait
            ? $" El sitio pide esperar {wait} s antes de volver a intentarlo."
            : "");
    }

    private string StatusText() => Status switch
    {
        400 => "HTTP 400: petición incorrecta.",
        401 => "HTTP 401: se requiere autenticación.",
        403 => "HTTP 403: acceso denegado por el servidor.",
        404 => "HTTP 404: no encontrado.",
        410 => "HTTP 410: el recurso ya no existe.",
        429 => "HTTP 429: demasiadas peticiones; el servidor pide reducir la velocidad.",
        500 => "HTTP 500: error interno del servidor.",
        502 => "HTTP 502: puerta de enlace incorrecta (Bad Gateway).",
        503 => "HTTP 503: servicio no disponible temporalmente.",
        504 => "HTTP 504: el servidor tardó demasiado (Gateway Timeout).",
        >= 520 and <= 524 => $"HTTP {Status}: error de Cloudflare al contactar el servidor de origen.",
        _ => $"HTTP {Status}: respuesta inesperada.",
    };
}

/// <summary>Acceso a la red de una fuente (con su ritmo, cabeceras y cookies). Lo implementa <see cref="SiteClient"/>.</summary>
public interface IHttpFetcher
{
    /// <summary>Tipo de contenido de un formulario.</summary>
    public const string FormContentType = "application/x-www-form-urlencoded";

    /// <summary>Tipo de contenido JSON (GraphQL de AniList).</summary>
    public const string JsonContentType = "application/json";

    /// <summary>Accept por defecto de un POST.</summary>
    public const string PostAccept = "text/html,application/json,*/*;q=0.8";

    /// <param name="retries">Intentos como mucho (null = los de la configuración). El descargador de páginas pide 1 y reintenta él.</param>
    Task<WebResponse> GetAsync(string url, IReadOnlyDictionary<string, string>? headers = null, string? accept = null,
        NetPriority priority = NetPriority.Background, CancellationToken ct = default, int? retries = null);

    /// <summary>Espera antes de reintentar (Retry-After o exponencial), la misma que usa la red.</summary>
    int BackoffMs(int attempt, WebResponse? response = null);

    /// <summary>POST con un cuerpo de texto (UTF-8) del tipo indicado, con las mismas protecciones que GET.</summary>
    Task<WebResponse> PostAsync(string url, string body, string contentType, IReadOnlyDictionary<string, string>? headers = null,
        string? accept = null, NetPriority priority = NetPriority.Background, CancellationToken ct = default) =>
        throw new NotSupportedException("Este acceso a la red no admite POST.");

    /// <summary>
    /// POST con un formulario (application/x-www-form-urlencoded). Lo usan los sitios WordPress Madara para la lista de
    /// capítulos.
    /// </summary>
    Task<WebResponse> PostFormAsync(string url, string body, IReadOnlyDictionary<string, string>? headers = null,
        NetPriority priority = NetPriority.Background, CancellationToken ct = default) =>
        PostAsync(url, body, FormContentType, headers, PostAccept, priority, ct);

    /// <summary>POST con un cuerpo JSON ya serializado (p. ej. una consulta GraphQL).</summary>
    Task<WebResponse> PostJsonAsync(string url, string json, IReadOnlyDictionary<string, string>? headers = null,
        NetPriority priority = NetPriority.Background, CancellationToken ct = default) =>
        PostAsync(url, json, JsonContentType, headers, "application/json", priority, ct);
}

/// <summary>El acceso a la red de cada fuente (lo implementa <see cref="SourceNetwork"/>; las pruebas lo simulan).</summary>
public interface IFetcherProvider
{
    IHttpFetcher For(string sourceId);
}
