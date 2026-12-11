using System.Net;
using System.Text.RegularExpressions;

namespace Koma.Net;

/// <summary>Resuelve URLs relativas (//host/x, /x, x, ../x) respecto de una base (como UrlResolver de PHP).</summary>
public static partial class UrlResolver
{
    [GeneratedRegex("^[a-z][a-z0-9+.-]*:", RegexOptions.IgnoreCase)]
    private static partial Regex HasScheme();

    public static string Resolve(string relative, string baseUrl)
    {
        relative = WebUtility.HtmlDecode(relative).Trim();
        if (relative.Length == 0)
        {
            return baseUrl;
        }
        if (HasScheme().IsMatch(relative))
        {
            return relative;
        }
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var b) || string.IsNullOrEmpty(b.Host))
        {
            return relative;
        }
        var origin = b.Scheme + "://" + b.Host + (b.IsDefaultPort ? "" : ":" + b.Port);
        if (relative.StartsWith("//", StringComparison.Ordinal))
        {
            return b.Scheme + ":" + relative;
        }
        if (relative.StartsWith('/'))
        {
            return origin + NormalizePath(relative);
        }
        var path = b.AbsolutePath.Length > 0 ? b.AbsolutePath : "/";
        if (relative[0] is '?' or '#')
        {
            return origin + path + relative;
        }
        var dir = path[..(path.LastIndexOf('/') + 1)];
        return origin + NormalizePath(dir + relative);
    }

    private static string NormalizePath(string path)
    {
        var query = "";
        var cut = path.IndexOfAny(['?', '#']);
        if (cut >= 0)
        {
            query = path[cut..];
            path = path[..cut];
        }
        var output = new List<string>();
        foreach (var seg in path.Split('/'))
        {
            if (seg == "..")
            {
                if (output.Count > 0) output.RemoveAt(output.Count - 1);
            }
            else if (seg != ".")
            {
                output.Add(seg);
            }
        }
        var result = string.Join('/', output);
        return (result.StartsWith('/') ? result : "/" + result) + query;
    }

    /// <summary>Host en minúsculas ("" si la URL no es válida).</summary>
    public static string Host(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host.ToLowerInvariant() : "";

    /// <summary>Ruta de la URL sin decodificar (como parse_url(..., PHP_URL_PATH)).</summary>
    public static string PathOf(string url) =>
        Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) ? u.AbsolutePath : "";

    /// <summary>¿Las dos URLs son del mismo origen (esquema, host y puerto)? false si alguna no es válida.</summary>
    public static bool SameOrigin(string a, string b) =>
        Uri.TryCreate(a, UriKind.Absolute, out var x) && Uri.TryCreate(b, UriKind.Absolute, out var y)
        && string.Equals(x.Scheme, y.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(x.IdnHost, y.IdnHost, StringComparison.OrdinalIgnoreCase)
        && x.Port == y.Port;
}
