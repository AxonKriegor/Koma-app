using Koma.Net;

namespace Koma.Metadata;

/// <summary>Tipo de fallo de un proveedor de metadatos.</summary>
public enum MetadataErrorKind
{
    /// <summary>Falta la clave (TMDB).</summary>
    NoKey,
    /// <summary>La clave no tiene formato válido o el servicio no la acepta.</summary>
    InvalidKey,
    NotFound,
    /// <summary>Sin conexión, DNS o tiempo de espera agotado.</summary>
    Offline,
    /// <summary>El servicio pide esperar (429 o cupo agotado).</summary>
    RateLimited,
    /// <summary>El servicio respondió con un error.</summary>
    Server,
    /// <summary>La respuesta no se puede leer (no es JSON o no tiene la forma esperada).</summary>
    BadResponse,
}

/// <summary>
/// Error de un proveedor de metadatos con un mensaje apto para el usuario: nunca lleva la clave, la URL ni detalles
/// técnicos.
/// </summary>
public sealed class MetadataException(string provider, MetadataErrorKind kind, string message, Exception? inner = null) : Exception(message, inner)
{
    public string Provider { get; } = provider;

    public MetadataErrorKind Kind { get; } = kind;

    /// <summary>Problema de red o del servicio (no de la obra): en lote, varios seguidos deberían detener la tarea.</summary>
    public bool IsNetwork => Kind is MetadataErrorKind.Offline or MetadataErrorKind.RateLimited or MetadataErrorKind.Server or MetadataErrorKind.BadResponse;

    /// <summary>
    /// Error a partir de una respuesta fallida de la red. <paramref name="name"/> es el nombre que ve el usuario
    /// («AniList»). El mensaje no incluye la URL (en TMDB v3 lleva la clave).
    /// </summary>
    internal static MetadataException From(string provider, string name, WebResponse r)
    {
        if (r.Error != NetError.None)
        {
            return r.Error is NetError.Unsafe or NetError.TooLarge
                ? new MetadataException(provider, MetadataErrorKind.Server, $"{name} devolvió una respuesta que no se puede aceptar.")
                : new MetadataException(provider, MetadataErrorKind.Offline, $"No se puede conectar con {name}. Comprueba tu conexión a Internet; tus datos guardados siguen disponibles.");
        }
        return r.Status switch
        {
            401 => new MetadataException(provider, MetadataErrorKind.InvalidKey, $"{name} no acepta la clave configurada."),
            404 => new MetadataException(provider, MetadataErrorKind.NotFound, $"{name} no tiene ese contenido (puede que se haya retirado)."),
            429 => new MetadataException(provider, MetadataErrorKind.RateLimited,
                $"{name} está limitando las peticiones." + (r.RetryAfterSeconds is > 0 and var s ? $" Pide esperar {s} s." : " Inténtalo dentro de un momento.")),
            _ => new MetadataException(provider, MetadataErrorKind.Server, $"{name} no ha podido atender la petición (código {r.Status}). Inténtalo más tarde."),
        };
    }

    internal static MetadataException Unreadable(string provider, string name, Exception? inner = null) =>
        new(provider, MetadataErrorKind.BadResponse, $"{name} ha devuelto una respuesta que no se puede leer.", inner);
}
