using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Koma.Server;

/// <summary>
/// PIN del servidor: huella PBKDF2-SHA256 con sal, sesiones firmadas (HMAC) para el lector web y bloqueo temporal tras
/// varios intentos fallidos desde la misma IP. Las apps OPDS usan Basic Auth (cualquier usuario, el PIN como contraseña).
/// </summary>
public sealed class ShareAuth(Func<ShareSettings> settings, Func<DateTime>? now = null)
{
    public const string CookieName = "koma_session";
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(30);
    private const int Iterations = 120_000;
    private const int MaxFailures = 8;
    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan LockTime = TimeSpan.FromMinutes(10);

    private readonly Func<DateTime> _now = now ?? (() => DateTime.UtcNow);
    private readonly ConcurrentDictionary<string, Failures> _failures = new();
    // Huella rápida (SHA-256) del último PIN correcto: Basic Auth llega en cada petición (cada página) y PBKDF2 tarda.
    private (string Salt, byte[] Quick)? _verified;

    private sealed class Failures
    {
        public int Count;
        public DateTime First;
        public DateTime? LockedUntil;
    }

    public static (string Hash, string Salt) HashPin(string pin)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(pin), salt, Iterations, HashAlgorithmName.SHA256, 32);
        return (Convert.ToBase64String(hash), Convert.ToBase64String(salt));
    }

    public static string NewSessionKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    /// <summary>¿Es el PIN guardado? (comparación en tiempo constante). Sin PIN configurado, nada vale.</summary>
    public bool VerifyPin(string? pin)
    {
        var s = settings();
        if (!s.HasPin || string.IsNullOrEmpty(pin) || pin.Length > 256) return false;
        pin = pin.Trim();
        var quick = SHA256.HashData(Encoding.UTF8.GetBytes(s.PinSalt + "\n" + pin));
        if (_verified is { } v && v.Salt == s.PinSalt && CryptographicOperations.FixedTimeEquals(v.Quick, quick)) return true;
        byte[] expected, salt;
        try
        {
            expected = Convert.FromBase64String(s.PinHash!);
            salt = Convert.FromBase64String(s.PinSalt!);
        }
        catch (FormatException)
        {
            return false;
        }
        var actual = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(pin), salt, Iterations, HashAlgorithmName.SHA256, expected.Length);
        if (!CryptographicOperations.FixedTimeEquals(actual, expected)) return false;
        _verified = (s.PinSalt!, quick);
        return true;
    }

    /// <summary>Basic Auth: «Basic base64(usuario:pin)». El usuario da igual.</summary>
    public bool VerifyBasic(string? authorization)
    {
        if (authorization is null || !authorization.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) return false;
        string decoded;
        try { decoded = Encoding.UTF8.GetString(Convert.FromBase64String(authorization[6..].Trim())); }
        catch (FormatException) { return false; }
        var colon = decoded.IndexOf(':');
        return colon >= 0 && VerifyPin(decoded[(colon + 1)..]);
    }

    /// <summary>Valor de la cookie de sesión: «caducidad.firma» (la firma usa la clave de sesión actual).</summary>
    public string? CreateSession()
    {
        var key = KeyBytes();
        if (key is null) return null;
        var expires = new DateTimeOffset(_now() + SessionLifetime).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        return expires + "." + Sign(key, expires);
    }

    public bool VerifySession(string? cookie)
    {
        if (string.IsNullOrEmpty(cookie) || cookie.Length > 200) return false;
        var key = KeyBytes();
        var dot = cookie.IndexOf('.');
        if (key is null || dot <= 0) return false;
        var expires = cookie[..dot];
        if (!long.TryParse(expires, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var unix)) return false;
        if (DateTimeOffset.FromUnixTimeSeconds(Math.Min(unix, 253402300799)).UtcDateTime < _now()) return false;
        var expected = Encoding.ASCII.GetBytes(Sign(key, expires));
        return CryptographicOperations.FixedTimeEquals(expected, Encoding.ASCII.GetBytes(cookie[(dot + 1)..]));
    }

    /// <summary>¿Esta IP está bloqueada por demasiados intentos fallidos?</summary>
    public bool IsLocked(string client)
    {
        if (!_failures.TryGetValue(client, out var f)) return false;
        lock (f)
        {
            if (f.LockedUntil is { } until && until > _now()) return true;
            if (f.LockedUntil is not null) _failures.TryRemove(client, out _);
            return false;
        }
    }

    public void RegisterFailure(string client)
    {
        var f = _failures.GetOrAdd(client, _ => new Failures { First = _now() });
        lock (f)
        {
            if (_now() - f.First > FailureWindow)
            {
                f.Count = 0;
                f.First = _now();
            }
            if (++f.Count >= MaxFailures) f.LockedUntil = _now() + LockTime;
        }
    }

    public void RegisterSuccess(string client) => _failures.TryRemove(client, out _);

    /// <summary>Olvida el PIN verificado (al cambiarlo).</summary>
    public void Reset() => _verified = null;

    private byte[]? KeyBytes()
    {
        var s = settings();
        if (!s.HasPin || string.IsNullOrEmpty(s.SessionKey)) return null;
        try { return Convert.FromBase64String(s.SessionKey); }
        catch (FormatException) { return null; }
    }

    private static string Sign(byte[] key, string payload) =>
        Convert.ToBase64String(HMACSHA256.HashData(key, Encoding.ASCII.GetBytes("v1|" + payload))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
