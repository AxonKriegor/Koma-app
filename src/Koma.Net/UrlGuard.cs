using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace Koma.Net;

/// <summary>URL que no se puede pedir (esquema, host local o interno, credenciales, puerto…).</summary>
public sealed class UnsafeUrlException(string message) : Exception(message);

/// <summary>Destino validado: la conexión se hace a <see cref="Ip"/> (evita DNS rebinding).</summary>
public sealed record SafeTarget(string Scheme, string Host, int Port, IPAddress? Ip);

/// <summary>
/// Protección SSRF (como UrlGuard de PHP): solo http/https hacia hosts públicos. Bloquea file://,
/// localhost, 127.0.0.1, redes privadas y reservadas, credenciales en la URL y puertos no estándar.
/// Devuelve la IP resuelta para conectarse exactamente a ella.
/// </summary>
/// <remarks>
/// La resolución de cada dominio se guarda un rato (<see cref="DefaultDnsCacheTtl"/>): mientras dura, todas las
/// comprobaciones y conexiones usan la misma IP ya validada, aunque el DNS cambie de respuesta (DNS rebinding).
/// Al caducar se vuelve a resolver y se vuelve a validar. Un dominio que no se resuelve no se guarda.
/// </remarks>
public sealed partial class UrlGuard
{
    /// <summary>Lo que dura la resolución guardada de un dominio.</summary>
    public static readonly TimeSpan DefaultDnsCacheTtl = TimeSpan.FromMinutes(10);

    private const int MaxCachedHosts = 4096;

    private readonly bool _allowPrivate;
    private readonly Func<string, IReadOnlyList<IPAddress>> _resolve;
    private readonly TimeSpan _ttl;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, (IReadOnlyList<IPAddress> Ips, long At)> _dns = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="allowPrivate">Solo pruebas o redes de confianza: sin comprobación de host, IP ni puerto.</param>
    /// <param name="resolver">Resolución DNS (null = la del sistema). Las pruebas la simulan.</param>
    /// <param name="dnsCacheTtl">Lo que dura la resolución guardada (null = <see cref="DefaultDnsCacheTtl"/>).</param>
    /// <param name="time">Reloj (null = el del sistema).</param>
    public UrlGuard(bool allowPrivate = false, Func<string, IReadOnlyList<IPAddress>>? resolver = null, TimeSpan? dnsCacheTtl = null,
        TimeProvider? time = null)
    {
        _allowPrivate = allowPrivate;
        _resolve = resolver ?? DefaultResolve;
        _ttl = dnsCacheTtl ?? DefaultDnsCacheTtl;
        _time = time ?? TimeProvider.System;
    }

    public bool AllowPrivate => _allowPrivate;

    [GeneratedRegex(@"[\x00-\x20\x7F]")]
    private static partial Regex ControlChars();

    /// <exception cref="UnsafeUrlException">Si la URL no es segura.</exception>
    public SafeTarget Check(string url)
    {
        url = url.Trim();
        if (url.Length == 0 || url.Length > 4096 || ControlChars().IsMatch(url))
        {
            throw new UnsafeUrlException("URL vacía o con caracteres no válidos.");
        }
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
        {
            throw new UnsafeUrlException("URL mal formada.");
        }
        var scheme = uri.Scheme.ToLowerInvariant();
        if (scheme is not ("http" or "https"))
        {
            throw new UnsafeUrlException($"Esquema no permitido: {scheme}:// (solo http y https).");
        }
        if (uri.UserInfo.Length > 0)
        {
            throw new UnsafeUrlException("No se permiten credenciales dentro de la URL.");
        }
        var host = uri.IdnHost.TrimEnd('.').Trim('[', ']').ToLowerInvariant();
        var port = uri.Port;
        if (_allowPrivate)
        {
            return new SafeTarget(scheme, host, port, null);
        }
        if (port is not (80 or 443))
        {
            throw new UnsafeUrlException($"Puerto no permitido: {port}.");
        }
        var literal = IPAddress.TryParse(host, out var literalIp);
        if (host == "localhost" || host.EndsWith(".localhost", StringComparison.Ordinal) || host.EndsWith(".local", StringComparison.Ordinal)
            || (!host.Contains('.') && !literal))
        {
            throw new UnsafeUrlException($"Host local no permitido: {host}.");
        }
        var ips = literal ? [literalIp!] : Resolve(host);
        if (ips.Count == 0)
        {
            throw new UnsafeUrlException($"No se pudo resolver el dominio {host}.");
        }
        foreach (var ip in ips)
        {
            if (!IsPublicIp(ip))
            {
                throw new UnsafeUrlException($"El host {host} apunta a una dirección interna ({ip}).");
            }
        }
        return new SafeTarget(scheme, host, port, literal ? null : ips[0]);
    }

    public bool IsSafe(string url)
    {
        try
        {
            Check(url);
            return true;
        }
        catch (UnsafeUrlException)
        {
            return false;
        }
    }

    /// <summary>Resolución guardada (o nueva, si no la hay o caducó). La resolución se hace fuera del candado.</summary>
    private IReadOnlyList<IPAddress> Resolve(string host)
    {
        lock (_dns)
        {
            if (_dns.TryGetValue(host, out var cached) && _time.GetElapsedTime(cached.At) < _ttl)
            {
                return cached.Ips;
            }
        }
        var ips = _resolve(host);
        if (ips.Count > 0)
        {
            lock (_dns)
            {
                if (_dns.Count >= MaxCachedHosts)
                {
                    _dns.Clear();
                }
                _dns[host] = (ips, _time.GetTimestamp());
            }
        }
        return ips;
    }

    /// <summary>Dirección pública: ni privada, ni reservada, ni local, ni enlace local, ni CGNAT.</summary>
    public static bool IsPublicIp(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.None))
        {
            return false;
        }
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return !(b[0] == 0 || b[0] == 10 || b[0] == 127 || b[0] >= 224
                || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)   // 100.64.0.0/10 (CGNAT)
                || (b[0] == 169 && b[1] == 254)                  // enlace local (metadatos de la nube)
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 192 && b[1] == 0 && b[2] is 0 or 2)
                || (b[0] == 198 && b[1] is 18 or 19)
                || (b[0] == 198 && b[1] == 51 && b[2] == 100)
                || (b[0] == 203 && b[1] == 0 && b[2] == 113));
        }
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = ip.GetAddressBytes();
            // IPv4 incrustada: manda la IPv4 de dentro (NAT64 64:ff9b::/96, 6to4 2002::/16 e IPv4 compatible ::a.b.c.d).
            if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B && b.AsSpan(4, 8).IndexOfAnyExcept((byte)0) < 0)
            {
                return IsPublicIp(new IPAddress(b.AsSpan(12, 4)));
            }
            if (b[0] == 0x20 && b[1] == 0x02)
            {
                return IsPublicIp(new IPAddress(b.AsSpan(2, 4)));
            }
            if (b.AsSpan(0, 12).IndexOfAnyExcept((byte)0) < 0)
            {
                return IsPublicIp(new IPAddress(b.AsSpan(12, 4)));
            }
            return !(ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast
                || (b[0] & 0xFE) == 0xFC                                                 // fc00::/7 (única local)
                || (b[0] == 0x01 && b[1] == 0x00 && b.AsSpan(2, 6).IndexOfAnyExcept((byte)0) < 0) // 100::/64 (descarte)
                || (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0D && b[3] == 0xB8));      // documentación
        }
        return false;
    }

    private static IReadOnlyList<IPAddress> DefaultResolve(string host)
    {
        try
        {
            return Dns.GetHostAddresses(host);
        }
        catch (SocketException)
        {
            return [];
        }
    }
}
