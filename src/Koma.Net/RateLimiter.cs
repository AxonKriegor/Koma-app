using System.Diagnostics;

namespace Koma.Net;

/// <summary>
/// Limita el ritmo de inicio de peticiones (como RateLimiter de PHP): como máximo
/// <c>requestsPerSecond</c> y con una separación mínima de <c>minDelayMs</c> entre dos inicios.
/// Seguro entre hilos: todas las peticiones al sitio comparten el mismo turno.
/// </summary>
public sealed class RateLimiter
{
    /// <summary>Ritmo mínimo admitido (una petición cada 20 s).</summary>
    public const double MinRequestsPerSecond = 0.05;

    private readonly object _gate = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _next;
    private double _interval;

    public RateLimiter(double requestsPerSecond, int minDelayMs = 0) => Configure(requestsPerSecond, minDelayMs);

    public double IntervalSeconds
    {
        get
        {
            lock (_gate) return _interval;
        }
    }

    /// <summary>Cambia el ritmo (la configuración puede cambiar mientras la app está abierta).</summary>
    public void Configure(double requestsPerSecond, int minDelayMs = 0)
    {
        var rps = double.IsNaN(requestsPerSecond) ? MinRequestsPerSecond : Math.Max(MinRequestsPerSecond, requestsPerSecond);
        lock (_gate)
        {
            _interval = Math.Max(1 / rps, Math.Max(0, minDelayMs) / 1000.0);
        }
    }

    private double Now => _clock.Elapsed.TotalSeconds;

    /// <summary>Reserva un turno sin esperar (false si todavía no toca).</summary>
    public bool TryAcquire()
    {
        lock (_gate)
        {
            var now = Now;
            if (now + 0.0005 < _next)
            {
                return false;
            }
            _next = Math.Max(now, _next) + _interval;
            return true;
        }
    }

    /// <summary>Espera su turno (sin bloquear el hilo).</summary>
    public async Task AcquireAsync(CancellationToken ct = default)
    {
        double wait;
        lock (_gate)
        {
            var now = Now;
            var start = Math.Max(now, _next);
            wait = start - now;
            _next = start + _interval;
        }
        if (wait > 0)
        {
            await Task.Delay(TimeSpan.FromSeconds(wait), ct);
        }
    }
}
