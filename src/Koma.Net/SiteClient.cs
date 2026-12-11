using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;

namespace Koma.Net;

/// <summary>
/// Cliente HTTP único de la app (como HttpClient de PHP): toda la red pasa por aquí.
///  - cada destino se valida con <see cref="UrlGuard"/> y la conexión va a la IP validada (sin DNS rebinding);
///  - las redirecciones se siguen a mano validando cada salto (y sin llevar credenciales a otro origen);
///  - reintentos con espera exponencial y respeto de Retry-After; ante una verificación anti-bot no se reintenta
///    (se avisa con <see cref="ChallengeDetected"/>);
///  - cookies solo en memoria (nunca se guardan ni se registran);
///  - con <see cref="RateLimiter"/>, las peticiones respetan el ritmo configurado.
/// </summary>
public sealed class SiteClient : IHttpFetcher, IDisposable
{
    /// <summary>Intentos como mucho de una petición <see cref="NetPriority.Interactive"/>.</summary>
    public const int InteractiveAttempts = 2;

    /// <summary>Espera entre intentos de una petición interactiva (salvo Retry-After de hasta 5 s).</summary>
    public const int InteractiveBackoffMs = 1000;

    /// <summary>Retry-After máximo que espera una petición interactiva; con más se devuelve el error.</summary>
    public const int InteractiveMaxRetryAfterSeconds = 5;

    /// <summary>Espera máxima entre dos intentos (aunque Retry-After pida más).</summary>
    public const int MaxBackoffMs = 60_000;

    /// <summary>Cabeceras con credenciales: no se llevan a otro origen al seguir una redirección.</summary>
    private static readonly string[] SensitiveHeaders = ["Authorization", "Proxy-Authorization", "Cookie"];

    private readonly UrlGuard _guard;
    private readonly SiteClientOptions _options;
    private readonly RateLimiter? _limiter;
    private readonly Func<int, CancellationToken, Task> _sleep;
    private readonly HttpClient _http;

    /// <param name="sleeper">Espera entre intentos (null = Task.Delay); las pruebas la simulan.</param>
    public SiteClient(UrlGuard guard, SiteClientOptions options, RateLimiter? limiter = null, Func<int, CancellationToken, Task>? sleeper = null)
        : this(guard, options, limiter, sleeper, null)
    {
    }

    /// <param name="handler">Solo pruebas: red simulada (sin conexión real); null = la red de verdad a la IP validada.</param>
    internal SiteClient(UrlGuard guard, SiteClientOptions options, RateLimiter? limiter, Func<int, CancellationToken, Task>? sleeper, HttpMessageHandler? handler)
    {
        _guard = guard;
        _options = options;
        _limiter = limiter;
        _sleep = sleeper ?? ((ms, ct) => Task.Delay(ms, ct));
        if (handler is not null)
        {
            _http = new HttpClient(handler, disposeHandler: false) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
            return;
        }
        var sockets = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = true,
            CookieContainer = new CookieContainer(),
            // Sin proxy del sistema: la conexión tiene que ir a la IP que validó el guard, no a un intermediario.
            UseProxy = false,
            ConnectTimeout = options.ConnectTimeout,
            // La conexión abierta se aprovecha unos minutos sin tráfico (abrirla cuesta 130–170 ms) y se renueva
            // cada 12 min; siempre a la IP que validó el guard (ConnectCallback).
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(4),
            PooledConnectionLifetime = TimeSpan.FromMinutes(12),
            MaxConnectionsPerServer = 8,
            ConnectCallback = (context, ct) => ConnectAsync(context.DnsEndPoint, ct),
        };
        _http = new HttpClient(sockets) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
    }

    public UrlGuard Guard => _guard;

    public SiteClientOptions Options => _options;

    /// <summary>Plazo por intento de la configuración (el que usa una petición sin plazo explícito).</summary>
    public TimeSpan Timeout => _options.Timeout;

    /// <summary>Plazo por intento de una petición interactiva (nunca más que el de la configuración ni que uno explícito).</summary>
    public TimeSpan InteractiveTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Límite de velocidad compartido (descargas de páginas); null = sin límite.</summary>
    public BandwidthLimiter? Bandwidth { get; set; }

    /// <summary>
    /// El sitio respondió con una verificación anti-bot (Cloudflare, Turnstile…). No se reintenta ni se intenta evadir:
    /// quien escuche marca la fuente como bloqueada. Se avisa una vez por llamada.
    /// </summary>
    public event Action<WebResponse>? ChallengeDetected;

    /// <summary>Conexión a la IP que validó el guard (no a la que resuelva el DNS en ese momento).</summary>
    internal async ValueTask<Stream> ConnectAsync(DnsEndPoint endPoint, CancellationToken ct)
    {
        var addresses = await ResolveForConnectAsync(endPoint, ct);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, endPoint.Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Direcciones a las que se conecta: la validada por el guard (o la literal); lanza si el destino no es seguro.</summary>
    internal async ValueTask<IPAddress[]> ResolveForConnectAsync(DnsEndPoint endPoint, CancellationToken ct)
    {
        var host = endPoint.Host;
        var port = endPoint.Port;
        var scheme = port == 80 ? "http" : "https";
        var target = _guard.Check($"{scheme}://{(host.Contains(':') ? $"[{host}]" : host)}:{port}/");
        return target.Ip is { } pinned ? [pinned]
            : IPAddress.TryParse(target.Host, out var literal) ? [literal]
            : await Dns.GetHostAddressesAsync(host, ct); // solo con AllowPrivate (sin comprobación de IP)
    }

    /// <summary>GET con reintentos. No lanza por estados HTTP: el llamador decide.</summary>
    /// <param name="priority">Interactive: plazo y reintentos cortos (ver <see cref="NetPriority"/>); el ritmo no cambia.</param>
    public Task<WebResponse> GetAsync(string url, IReadOnlyDictionary<string, string>? headers = null, string? accept = null,
        int? retries = null, TimeSpan? timeout = null, CancellationToken ct = default, NetPriority priority = NetPriority.Background) =>
        WithRetriesAsync(new Call(HttpMethod.Get, url, headers, accept, null, null), retries, timeout, priority, ct);

    Task<WebResponse> IHttpFetcher.GetAsync(string url, IReadOnlyDictionary<string, string>? headers, string? accept, NetPriority priority, CancellationToken ct, int? retries) =>
        GetAsync(url, headers, accept, retries, ct: ct, priority: priority);

    /// <summary>POST con un cuerpo de texto (UTF-8) del tipo indicado, con reintentos.</summary>
    public Task<WebResponse> PostAsync(string url, string body, string contentType, IReadOnlyDictionary<string, string>? headers = null,
        string? accept = null, NetPriority priority = NetPriority.Background, CancellationToken ct = default) =>
        WithRetriesAsync(new Call(HttpMethod.Post, url, headers, accept ?? IHttpFetcher.PostAccept, body, contentType), null, null, priority, ct);

    /// <summary>POST de formulario con reintentos (la lista de capítulos de los sitios Madara).</summary>
    public Task<WebResponse> PostFormAsync(string url, string body, IReadOnlyDictionary<string, string>? headers = null,
        NetPriority priority = NetPriority.Background, CancellationToken ct = default) =>
        PostAsync(url, body, IHttpFetcher.FormContentType, headers, IHttpFetcher.PostAccept, priority, ct);

    /// <summary>POST con un cuerpo JSON ya serializado (GraphQL de AniList), con reintentos.</summary>
    public Task<WebResponse> PostJsonAsync(string url, string json, IReadOnlyDictionary<string, string>? headers = null,
        NetPriority priority = NetPriority.Background, CancellationToken ct = default) =>
        PostAsync(url, json, IHttpFetcher.JsonContentType, headers, "application/json", priority, ct);

    public Task<WebResponse> HeadAsync(string url, IReadOnlyDictionary<string, string>? headers = null, string? accept = null,
        int? retries = null, CancellationToken ct = default) =>
        WithRetriesAsync(new Call(HttpMethod.Head, url, headers, accept, null, null), retries, null, NetPriority.Background, ct);

    /// <summary>Lo que se pide (igual en cada intento).</summary>
    private sealed record Call(HttpMethod Method, string Url, IReadOnlyDictionary<string, string>? Headers, string? Accept, string? Body,
        string? ContentType);

    private async Task<WebResponse> WithRetriesAsync(Call call, int? retries, TimeSpan? timeout, NetPriority priority, CancellationToken ct)
    {
        var interactive = priority == NetPriority.Interactive;
        var attempts = Math.Max(1, retries ?? _options.MaxRetries);
        var perAttempt = timeout ?? _options.Timeout;
        if (interactive)
        {
            attempts = Math.Min(attempts, InteractiveAttempts);
            // Un plazo explícito (el índice completo, 7 MB) se respeta; si no, 15 s como mucho.
            perAttempt = timeout ?? (_options.Timeout < InteractiveTimeout ? _options.Timeout : InteractiveTimeout);
        }
        WebResponse response = null!;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            response = await SendAsync(call, perAttempt, ct);
            if (response.IsChallenge)
            {
                RaiseChallenge(response);
                break; // nunca se insiste ante una verificación anti-bot
            }
            if (response.Ok || !response.IsRetryable || attempt == attempts)
            {
                break;
            }
            if (interactive && response.RetryAfterSeconds > InteractiveMaxRetryAfterSeconds)
            {
                break; // el usuario no espera tanto: se devuelve el error (Describe dice cuánto pide esperar el sitio)
            }
            await _sleep(interactive ? InteractiveBackoff(response) : BackoffMs(attempt, response), ct);
        }
        return response;
    }

    private void RaiseChallenge(WebResponse response)
    {
        try
        {
            ChallengeDetected?.Invoke(response);
        }
        catch (Exception)
        {
            // Un fallo de quien escucha no cambia la respuesta de la red.
        }
    }

    /// <summary>Espera antes del segundo intento interactivo: el Retry-After (hasta 5 s) o 1 s.</summary>
    private static int InteractiveBackoff(WebResponse response) =>
        response.RetryAfterSeconds is { } s ? Math.Clamp(s, 0, InteractiveMaxRetryAfterSeconds) * 1000 : InteractiveBackoffMs;

    /// <summary>Espera antes del reintento: Retry-After si lo hay; si no, exponencial (el doble en 429) con algo de azar.</summary>
    public int BackoffMs(int attempt, WebResponse? response = null)
    {
        if (response?.RetryAfterSeconds is { } retryAfter)
        {
            return (int)Math.Min(MaxBackoffMs, retryAfter * 1000L);
        }
        var b = (long)_options.RetryBackoffMs << Math.Clamp(attempt - 1, 0, 20);
        if (response?.Status == 429)
        {
            b *= 2;
        }
        b = Math.Min(MaxBackoffMs, b);
        // Hasta 250 ms de variación (nunca más de la mitad): cada espera es siempre mayor que la anterior.
        return (int)Math.Min(MaxBackoffMs, b + Random.Shared.Next(0, (int)Math.Min(250, b / 2) + 1));
    }

    /// <summary>Una petición siguiendo redirecciones validadas, sin reintentos.</summary>
    private async Task<WebResponse> SendAsync(Call call, TimeSpan timeout, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var redirects = 0;
        var current = call.Url;
        var method = call.Method;
        var crossOrigin = false;
        if (_limiter is not null)
        {
            await _limiter.AcquireAsync(ct);
        }
        while (true)
        {
            try
            {
                _guard.Check(current);
            }
            catch (UnsafeUrlException e)
            {
                return Fail(current, NetError.Unsafe, e.Message, sw, redirects);
            }
            using var request = new HttpRequestMessage(method, current)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            };
            foreach (var (name, value) in MergeHeaders(call.Headers, call.Accept, crossOrigin))
            {
                request.Headers.TryAddWithoutValidation(name, value);
            }
            if (method == HttpMethod.Post)
            {
                request.Content = new StringContent(call.Body ?? "", Encoding.UTF8, call.ContentType ?? IHttpFetcher.FormContentType);
            }
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            HttpResponseMessage resp;
            try
            {
                resp = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return Fail(current, NetError.Timeout, "timeout", sw, redirects);
            }
            catch (HttpRequestException e)
            {
                return Fail(current, Classify(e), e.InnerException?.Message ?? e.Message, sw, redirects);
            }
            using (resp)
            {
                var respHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (k, v) in resp.Headers) respHeaders[k.ToLowerInvariant()] = string.Join(", ", v);
                foreach (var (k, v) in resp.Content.Headers) respHeaders[k.ToLowerInvariant()] = string.Join(", ", v);
                var status = (int)resp.StatusCode;
                if (status is >= 300 and < 400 && resp.Headers.Location is { } location)
                {
                    if (++redirects > _options.MaxRedirects)
                    {
                        return new WebResponse(status, respHeaders, [], current, NetError.None, "", sw.Elapsed.TotalMilliseconds, redirects - 1);
                    }
                    var next = UrlResolver.Resolve(location.OriginalString, current);
                    // Las credenciales (Authorization, Cookie) no viajan a otro origen, como en los navegadores.
                    crossOrigin |= !UrlResolver.SameOrigin(next, call.Url);
                    current = next;
                    // Como los navegadores: tras un POST, 301/302/303 siguen con GET (307/308 repiten el POST).
                    if (method == HttpMethod.Post && status is 301 or 302 or 303) method = HttpMethod.Get;
                    continue;
                }
                byte[] body = [];
                if (method != HttpMethod.Head)
                {
                    if (resp.Content.Headers.ContentLength > _options.MaxBodyBytes)
                    {
                        return Fail(current, NetError.TooLarge, "", sw, redirects);
                    }
                    try
                    {
                        body = await ReadLimitedAsync(await resp.Content.ReadAsStreamAsync(cts.Token), _options.MaxBodyBytes, Bandwidth, cts, timeout, ct);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        return Fail(current, NetError.Timeout, "timeout", sw, redirects);
                    }
                    catch (InvalidDataException)
                    {
                        return Fail(current, NetError.TooLarge, "", sw, redirects);
                    }
                    catch (IOException e)
                    {
                        return Fail(current, NetError.Other, e.Message, sw, redirects);
                    }
                    catch (HttpRequestException e)
                    {
                        return Fail(current, Classify(e), e.InnerException?.Message ?? e.Message, sw, redirects);
                    }
                }
                return new WebResponse(status, respHeaders, body, current, NetError.None, "", sw.Elapsed.TotalMilliseconds, redirects);
            }
        }
    }

    private IEnumerable<KeyValuePair<string, string>> MergeHeaders(IReadOnlyDictionary<string, string>? headers, string? accept, bool crossOrigin)
    {
        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["User-Agent"] = _options.UserAgent,
            ["Accept"] = accept ?? "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8",
        };
        foreach (var (k, v) in _options.DefaultHeaders) merged[k] = v;
        if (headers is not null)
        {
            foreach (var (k, v) in headers) merged[k] = v;
        }
        if (crossOrigin)
        {
            foreach (var name in SensitiveHeaders) merged.Remove(name);
        }
        return merged.Where(kv => !string.IsNullOrEmpty(kv.Value));
    }

    /// <summary>
    /// Lee el cuerpo con tope de tamaño. Con límite de velocidad, la espera por turno no cuenta como
    /// lentitud del servidor: el plazo se detiene mientras se espera el turno y vuelve a empezar con cada
    /// bloque (pasa a ser de inactividad), aunque un turno dure más que el propio plazo. Sin límite (0, el
    /// valor por defecto) el plazo es el total de la petición, como sin limitador: un servidor que entrega a
    /// cuentagotas agota el plazo y se reintenta. Se mira en cada bloque: un cambio de la opción se aplica al momento.
    /// </summary>
    private static async Task<byte[]> ReadLimitedAsync(Stream stream, long max, BandwidthLimiter? bandwidth, CancellationTokenSource timeoutCts,
        TimeSpan timeout, CancellationToken userCt)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[bandwidth is { Active: true } ? 16384 : 81920];
        int n;
        while ((n = await stream.ReadAsync(buffer, timeoutCts.Token)) > 0)
        {
            if (bandwidth is { Active: true })
            {
                timeoutCts.CancelAfter(System.Threading.Timeout.InfiniteTimeSpan);
                await bandwidth.ConsumeAsync(n, userCt);
                timeoutCts.CancelAfter(timeout);
            }
            if (ms.Length + n > max)
            {
                throw new InvalidDataException("demasiado grande");
            }
            ms.Write(buffer, 0, n);
        }
        return ms.ToArray();
    }

    private static NetError Classify(HttpRequestException e)
    {
        for (Exception? x = e; x is not null; x = x.InnerException)
        {
            switch (x)
            {
                case UnsafeUrlException: return NetError.Unsafe;
                case AuthenticationException: return NetError.Tls;
                case SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain }: return NetError.Dns;
                case SocketException: return NetError.Connect;
            }
        }
        return NetError.Other;
    }

    private static WebResponse Fail(string url, NetError error, string message, Stopwatch sw, int redirects) =>
        new(0, new Dictionary<string, string>(), [], url, error, message, sw.Elapsed.TotalMilliseconds, redirects);

    public void Dispose() => _http.Dispose();
}
