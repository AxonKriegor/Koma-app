using Microsoft.Extensions.Logging;

namespace Koma.Net;

/// <summary>Cambio del estado de bloqueo (verificación anti-bot) de una fuente.</summary>
/// <param name="Blocked">true: el sitio pidió una verificación y la fuente queda bloqueada; false: se levantó el bloqueo.</param>
/// <param name="Status">Estado HTTP de la respuesta que lo provocó (0 al levantar el bloqueo).</param>
/// <param name="Host">Host de esa respuesta (sin ruta ni consulta: nunca lleva claves).</param>
/// <param name="Message">Mensaje para el usuario.</param>
public sealed record SourceBlockChange(string SourceId, bool Blocked, int Status, string Host, string Message, DateTimeOffset At);

/// <summary>
/// Acceso a la red de cada fuente: un <see cref="SiteClient"/> propio (sus cookies, sus conexiones) con su propio
/// limitador de ritmo, todos con la misma protección anti-SSRF y el mismo límite de ancho de banda. Los ajustes y los
/// perfiles se pueden cambiar en caliente. El bloqueo por verificación anti-bot se lleva en memoria y se avisa con
/// <see cref="BlockChanged"/>: guardarlo (la salud de la fuente en la base) es cosa de quien escuche.
/// </summary>
public sealed class SourceNetwork : IFetcherProvider, IDisposable
{
    /// <summary>Lo que se espera antes de liberar un cliente sustituido (puede tener una petición en curso).</summary>
    private static readonly TimeSpan RetireDelay = TimeSpan.FromMinutes(2);

    private readonly UrlGuard _guard;
    private readonly ILogger<SourceNetwork>? _logger;
    private readonly Dictionary<string, (SiteClient Client, RateLimiter Limiter)> _clients = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SourceProfile> _profiles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SourceBlockChange> _blocked = new(StringComparer.Ordinal);
    private readonly Func<SiteClientOptions, RateLimiter, SiteClient>? _factory;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private bool _disposed;

    /// <param name="options">Ajustes generales de red.</param>
    /// <param name="profiles">Perfiles de partida por fuente (se pueden cambiar con <see cref="SetProfile"/>).</param>
    /// <param name="guard">Protección anti-SSRF compartida (null = una nueva, estricta).</param>
    /// <param name="factory">Creación de cada cliente (null = el real). Las pruebas inyectan uno con red simulada.</param>
    public SourceNetwork(NetworkOptions options, IReadOnlyDictionary<string, SourceProfile>? profiles = null, ILogger<SourceNetwork>? logger = null,
        UrlGuard? guard = null, Func<SiteClientOptions, RateLimiter, SiteClient>? factory = null, TimeProvider? time = null)
    {
        Options = options;
        _logger = logger;
        _guard = guard ?? new UrlGuard();
        _factory = factory;
        _time = time ?? TimeProvider.System;
        if (profiles is not null)
        {
            foreach (var (id, profile) in profiles) _profiles[id] = profile;
        }
    }

    public NetworkOptions Options { get; private set; }

    public UrlGuard Guard => _guard;

    /// <summary>Límite de velocidad total (descargas de páginas); se comparte entre fuentes. Sin límite hasta que se configure.</summary>
    public BandwidthLimiter Bandwidth { get; } = new();

    /// <summary>
    /// Una fuente pasó a bloqueada (verificación anti-bot) o se levantó su bloqueo. Se avisa solo en los cambios. Se
    /// llama en el hilo de la petición: quien escuche no debe bloquearlo.
    /// </summary>
    public event EventHandler<SourceBlockChange>? BlockChanged;

    /// <summary>
    /// El acceso a la red de una fuente. Es un intermediario: cada petición usa el cliente vigente, así que las fuentes
    /// no se quedan con uno antiguo cuando cambian los ajustes.
    /// </summary>
    public IHttpFetcher For(string sourceId) => new Proxy(this, sourceId);

    IHttpFetcher IFetcherProvider.For(string sourceId) => For(sourceId);

    private sealed class Proxy(SourceNetwork owner, string sourceId) : IHttpFetcher
    {
        public Task<WebResponse> GetAsync(string url, IReadOnlyDictionary<string, string>? headers = null, string? accept = null,
            NetPriority priority = NetPriority.Background, CancellationToken ct = default, int? retries = null) =>
            ((IHttpFetcher)owner.Get(sourceId)).GetAsync(url, headers, accept, priority, ct, retries);

        public int BackoffMs(int attempt, WebResponse? response = null) => owner.Get(sourceId).BackoffMs(attempt, response);

        public Task<WebResponse> PostAsync(string url, string body, string contentType, IReadOnlyDictionary<string, string>? headers = null,
            string? accept = null, NetPriority priority = NetPriority.Background, CancellationToken ct = default) =>
            owner.Get(sourceId).PostAsync(url, body, contentType, headers, accept, priority, ct);

        public Task<WebResponse> PostFormAsync(string url, string body, IReadOnlyDictionary<string, string>? headers = null,
            NetPriority priority = NetPriority.Background, CancellationToken ct = default) =>
            owner.Get(sourceId).PostFormAsync(url, body, headers, priority, ct);

        public Task<WebResponse> PostJsonAsync(string url, string json, IReadOnlyDictionary<string, string>? headers = null,
            NetPriority priority = NetPriority.Background, CancellationToken ct = default) =>
            owner.Get(sourceId).PostJsonAsync(url, json, headers, priority, ct);
    }

    // ===================== Perfiles =====================

    /// <summary>Perfil de red de una fuente (se aplica a su próximo cliente y a su ritmo al momento).</summary>
    public void SetProfile(string sourceId, SourceProfile profile)
    {
        lock (_gate)
        {
            _profiles[sourceId] = profile;
            if (_clients.Remove(sourceId, out var old))
            {
                Retire(old.Client);
            }
        }
    }

    public SourceProfile ProfileOf(string sourceId)
    {
        lock (_gate) return _profiles.GetValueOrDefault(sourceId) ?? SourceProfile.Default;
    }

    /// <summary>Peticiones por segundo efectivas de una fuente con los ajustes vigentes.</summary>
    public double RateOf(string sourceId)
    {
        lock (_gate) return ProfileLocked(sourceId).RateWith(Options);
    }

    private SourceProfile ProfileLocked(string sourceId) => _profiles.GetValueOrDefault(sourceId) ?? SourceProfile.Default;

    // ===================== Clientes =====================

    /// <summary>El cliente vigente de una fuente (se crea al primer uso).</summary>
    public SiteClient Get(string sourceId)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_clients.TryGetValue(sourceId, out var existing)) return existing.Client;
            var profile = ProfileLocked(sourceId);
            var limiter = new RateLimiter(profile.RateWith(Options), profile.DelayWith(Options));
            var client = Create(sourceId, SiteClientOptions.From(Options, profile), limiter);
            _clients[sourceId] = (client, limiter);
            return client;
        }
    }

    private SiteClient Create(string sourceId, SiteClientOptions options, RateLimiter limiter)
    {
        var client = _factory?.Invoke(options, limiter) ?? new SiteClient(_guard, options, limiter);
        client.Bandwidth = Bandwidth;
        client.ChallengeDetected += r => OnChallenge(sourceId, r);
        return client;
    }

    /// <summary>Aplica ajustes nuevos: el ritmo cambia al momento; plazos y cabeceras, en las conexiones nuevas.</summary>
    public void Apply(NetworkOptions options)
    {
        lock (_gate)
        {
            Options = options;
            foreach (var (id, entry) in _clients.ToList())
            {
                var profile = ProfileLocked(id);
                entry.Limiter.Configure(profile.RateWith(options), profile.DelayWith(options));
                // El cliente anterior puede tener una petición en curso: se libera un poco después.
                Retire(entry.Client);
                _clients[id] = (Create(id, SiteClientOptions.From(options, profile), entry.Limiter), entry.Limiter);
            }
        }
        _logger?.LogInformation("Ajustes de red aplicados: {Rps} peticiones/s, {Delay} ms, {Retries} intentos, {Timeout} s",
            options.RequestsPerSecond, options.DelayBetweenMs, options.MaxRetries, options.TimeoutSeconds);
    }

    private static void Retire(SiteClient client) =>
        _ = Task.Delay(RetireDelay).ContinueWith(_ => client.Dispose(), TaskScheduler.Default);

    // ===================== Bloqueo anti-bot =====================

    /// <summary>¿La fuente está marcada como bloqueada por una verificación anti-bot?</summary>
    public bool IsBlocked(string sourceId)
    {
        lock (_gate) return _blocked.ContainsKey(sourceId);
    }

    /// <summary>El último bloqueo de la fuente, o null si no está bloqueada.</summary>
    public SourceBlockChange? BlockOf(string sourceId)
    {
        lock (_gate) return _blocked.GetValueOrDefault(sourceId);
    }

    /// <summary>Fuentes bloqueadas ahora mismo.</summary>
    public IReadOnlyList<string> BlockedSources
    {
        get
        {
            lock (_gate) return [.. _blocked.Keys];
        }
    }

    /// <summary>
    /// Marca la fuente como bloqueada (p. ej. al recuperar el estado guardado, o porque una fuente detectó la verificación
    /// en una respuesta 200). No hace ninguna petición.
    /// </summary>
    public void MarkBlocked(string sourceId, string message, int status = 0, string host = "")
    {
        var change = new SourceBlockChange(sourceId, true, status, host, message, _time.GetUtcNow());
        lock (_gate)
        {
            if (!_blocked.TryAdd(sourceId, change)) return;
        }
        _logger?.LogWarning("La fuente {Source} pidió una verificación anti-bot ({Host}, HTTP {Status}): queda bloqueada y no se insiste",
            sourceId, host, status);
        Raise(change);
    }

    /// <summary>Levanta el bloqueo (el usuario lo pidió o una prueba de la fuente salió bien).</summary>
    public void ClearBlock(string sourceId)
    {
        lock (_gate)
        {
            if (!_blocked.Remove(sourceId)) return;
        }
        _logger?.LogInformation("La fuente {Source} deja de estar bloqueada", sourceId);
        Raise(new SourceBlockChange(sourceId, false, 0, "", "La fuente ya no está bloqueada.", _time.GetUtcNow()));
    }

    private void OnChallenge(string sourceId, WebResponse response) =>
        MarkBlocked(sourceId, response.Describe(), response.Status, UrlResolver.Host(response.Url));

    private void Raise(SourceBlockChange change)
    {
        try
        {
            BlockChanged?.Invoke(this, change);
        }
        catch (Exception e)
        {
            _logger?.LogWarning(e, "Fallo al avisar del bloqueo de {Source}", change.SourceId);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            foreach (var (client, _) in _clients.Values) client.Dispose();
            _clients.Clear();
        }
    }
}
