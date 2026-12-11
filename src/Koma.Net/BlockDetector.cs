using System.Text;

namespace Koma.Net;

/// <summary>
/// Reconoce una verificación anti-bot (Cloudflare y similares) a partir de la respuesta. La app nunca intenta
/// evadirla: la fuente se marca como bloqueada y la descarga se detiene con un mensaje claro.
/// </summary>
public static class BlockDetector
{
    /// <summary>Marcas en el cuerpo de una página de verificación (solo se miran en respuestas 403/429/503).</summary>
    private static readonly string[] BodyMarkers =
    [
        "challenge-platform/h/", "cf-chl-", "<title>Just a moment", "Attention Required! | Cloudflare",
        "Verificando tu navegador", "Checking your browser", "challenges.cloudflare.com/turnstile",
    ];

    public static bool IsChallenge(int status, Func<string, string?> header, byte[] body)
    {
        if (header("cf-mitigated") is { } mitigated && mitigated.Contains("challenge", StringComparison.OrdinalIgnoreCase)) return true;
        if (status is not (403 or 429 or 503)) return false;
        var text = Encoding.UTF8.GetString(body, 0, Math.Min(body.Length, 200_000));
        return BodyMarkers.Any(m => text.Contains(m, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>¿El HTML de una respuesta 200 es en realidad una página de verificación? (algunos sitios responden 200).</summary>
    public static bool LooksLikeChallengePage(string html)
    {
        var head = html.Length > 20_000 ? html[..20_000] : html;
        return head.Contains("<title>Just a moment", StringComparison.OrdinalIgnoreCase)
            || head.Contains("Verificando tu navegador", StringComparison.OrdinalIgnoreCase)
            || head.Contains("cf-chl-", StringComparison.Ordinal);
    }

    public static string Message(int status) =>
        $"HTTP {status}: el sitio muestra una verificación anti-bot (Cloudflare). La aplicación no intenta evadirla; "
        + "abre la URL en tu navegador y vuelve a intentarlo más tarde.";
}
