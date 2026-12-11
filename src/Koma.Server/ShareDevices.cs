using System.Collections.Concurrent;

namespace Koma.Server;

/// <summary>Un dispositivo que se conectó (con el PIN correcto): su IP, qué parece ser y cuándo.</summary>
public sealed record ShareDevice(string Address, string Name, string Kind, DateTime FirstSeen, DateTime LastSeen, int Requests);

/// <summary>Dispositivos conectados recientemente (solo en memoria; se olvidan al cerrar la app).</summary>
public sealed class ShareDevices
{
    private readonly ConcurrentDictionary<string, ShareDevice> _devices = new();

    public event Action? Changed;

    public void Seen(string address, string? userAgent, bool opds)
    {
        var name = NameOf(userAgent);
        var kind = opds ? "App OPDS" : "Lector web";
        var key = address + "|" + name;
        var now = DateTime.UtcNow;
        var isNew = false;
        _devices.AddOrUpdate(key, _ =>
        {
            isNew = true;
            return new ShareDevice(address, name, kind, now, now, 1);
        }, (_, d) => d with { LastSeen = now, Requests = d.Requests + 1, Kind = opds || d.Kind == kind ? kind : d.Kind });
        if (_devices.Count > 100)
            foreach (var old in _devices.OrderBy(d => d.Value.LastSeen).Take(_devices.Count - 100)) _devices.TryRemove(old.Key, out _);
        if (isNew) Changed?.Invoke();
    }

    /// <summary>Los vistos en las últimas <paramref name="within"/>, el más reciente primero.</summary>
    public IReadOnlyList<ShareDevice> Recent(TimeSpan within)
    {
        var since = DateTime.UtcNow - within;
        return _devices.Values.Where(d => d.LastSeen >= since).OrderByDescending(d => d.LastSeen).ToList();
    }

    /// <summary>
    /// Nombre legible a partir del User-Agent: el sistema y el navegador (lector web) o, si no es un navegador, «App de
    /// lectura» con el sistema si se sabe (el catálogo OPDS). El nombre propio de cada app no se muestra.
    /// </summary>
    public static string NameOf(string? userAgent)
    {
        var ua = userAgent ?? "";
        if (string.IsNullOrWhiteSpace(ua)) return "Desconocido";
        bool Has(string s) => ua.Contains(s, StringComparison.OrdinalIgnoreCase);
        var system = Has("iPhone") ? "iPhone" : Has("iPad") ? "iPad" : Has("Kindle") ? "Kindle" : Has("Kobo") ? "Kobo"
            : Has("Android") ? "Android" : Has("Windows") ? "Windows" : Has("Macintosh") ? "Mac" : Has("Linux") ? "Linux" : null;
        // Los navegadores se anuncian como «Mozilla/5.0 …»; las apps de lectura, con su propio nombre.
        var browser = !ua.StartsWith("Mozilla/", StringComparison.OrdinalIgnoreCase) ? null
            : Has("Edg/") ? "Edge" : Has("Firefox") ? "Firefox" : Has("Chrome") ? "Chrome" : Has("Safari") ? "Safari" : "Navegador";
        if (browser is null) return system is null ? "App de lectura" : $"App de lectura ({system})";
        return system is null ? browser : $"{system} · {browser}";
    }
}
