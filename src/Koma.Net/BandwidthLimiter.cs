using System.Diagnostics;

namespace Koma.Net;

/// <summary>
/// Límite de velocidad global (bytes por segundo, 0 = sin límite) repartido entre todas las
/// descargas a la vez: un «cubo de fichas» que se rellena con el tiempo. El límite se lee en cada
/// bloque, así que un cambio en la configuración (o de franja del horario) se aplica al momento.
/// </summary>
public sealed class BandwidthLimiter(Func<long> bytesPerSecond)
{
    private readonly object _gate = new();
    private volatile Func<long> _limit = bytesPerSecond;
    private double _tokens;
    private long _last = Stopwatch.GetTimestamp();

    /// <summary>Sin límite hasta que se indique de dónde sale.</summary>
    public BandwidthLimiter() : this(() => 0)
    {
    }

    /// <summary>Cambia de dónde sale el límite (el motor lo toma del horario de descargas o del límite general).</summary>
    public void SetSource(Func<long> bytesPerSecond) => _limit = bytesPerSecond;

    /// <summary>Hay un límite configurado ahora mismo (mayor que 0).</summary>
    public bool Active => _limit() > 0;

    public async ValueTask ConsumeAsync(int bytes, CancellationToken ct)
    {
        while (true)
        {
            var limit = _limit();
            if (limit <= 0)
            {
                return;
            }
            double waitSeconds;
            lock (_gate)
            {
                var now = Stopwatch.GetTimestamp();
                _tokens = Math.Min(limit, _tokens + (now - _last) / (double)Stopwatch.Frequency * limit);
                _last = now;
                // Un bloque mayor que el límite pasa cuando el cubo está lleno (queda en negativo y espera después).
                if (_tokens >= Math.Min(bytes, limit))
                {
                    _tokens -= bytes;
                    return;
                }
                waitSeconds = (Math.Min(bytes, limit) - _tokens) / limit;
            }
            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(waitSeconds, 0.01, 1)), ct);
        }
    }
}
