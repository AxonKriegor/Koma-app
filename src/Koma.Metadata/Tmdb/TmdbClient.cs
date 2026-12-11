using System.Text.Json;
using System.Text.RegularExpressions;
using Koma.Net;

namespace Koma.Metadata.Tmdb;

/// <summary>
/// Cliente mínimo de la API v3 de TMDB sobre la red de la app. Admite la clave de API (v3, como
/// parámetro) o el token de lectura (v4, Bearer); la clave se pasa en cada llamada y nunca se guarda, se registra ni
/// aparece en los mensajes. El ritmo (20 por segundo) y los reintentos ante 429 o errores del servidor los pone la red
/// (perfil <see cref="MetadataNetworks.Tmdb"/>). Solo se envían la consulta de búsqueda y los identificadores de TMDB:
/// nunca datos personales.
/// </summary>
/// <param name="api">La red de <see cref="MetadataNetworks.Tmdb"/>.</param>
/// <param name="images">La red de <see cref="MetadataNetworks.TmdbImages"/> (null = sin descarga de imágenes).</param>
public sealed partial class TmdbClient(IHttpFetcher api, IHttpFetcher? images = null)
{
    public const string Provider = "tmdb";
    public const string ApiBase = "https://api.themoviedb.org/3/";
    public const string ImageBase = "https://image.tmdb.org/t/p/";
    private const string Name = "TMDB";

    /// <summary>Idiomas admitidos, en el orden en que se completan los textos que falten.</summary>
    public static IReadOnlyList<string> Languages { get; } = ["es-ES", "es-MX", "en-US"];

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, PropertyNameCaseInsensitive = true };

    // ===================== Clave =====================

    [GeneratedRegex(@"^[A-Za-z0-9._\-]{16,1024}$")]
    private static partial Regex KeyPattern();

    /// <summary>Comprueba el formato (no la validez) de una clave v3 o un token v4.</summary>
    public static bool LooksLikeKey(string? key) => key is not null && KeyPattern().IsMatch(key);

    /// <summary>Los tokens de lectura v4 son JWT (tres partes separadas por puntos); la clave v3 es hexadecimal.</summary>
    internal static bool IsBearer(string key) => key.Count(c => c == '.') == 2;

    // ===================== Operaciones =====================

    /// <summary>Comprueba que la clave es aceptada por TMDB.</summary>
    public Task ValidateKeyAsync(string key, CancellationToken ct = default) =>
        GetAsync<JsonElement>(key, "authentication", NetPriority.Interactive, ct);

    public async Task<IReadOnlyList<TmdbSearchResult>> SearchAsync(string key, string query, int? year, string language, CancellationToken ct = default)
    {
        var q = $"search/tv?query={Uri.EscapeDataString(query)}&include_adult=false&page=1&language={Uri.EscapeDataString(language)}";
        if (year is not null) q += $"&first_air_date_year={year}";
        var page = await GetAsync<TmdbSearchPage>(key, q, NetPriority.Interactive, ct);
        return page.Results ?? [];
    }

    public Task<TmdbSeries> GetSeriesAsync(string key, int tmdbId, string language, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default) =>
        GetAsync<TmdbSeries>(key, $"tv/{tmdbId}?language={Uri.EscapeDataString(language)}", priority, ct);

    public Task<TmdbSeason> GetSeasonAsync(string key, int tmdbId, int season, string language, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default) =>
        GetAsync<TmdbSeason>(key, $"tv/{tmdbId}/season/{season}?language={Uri.EscapeDataString(language)}", priority, ct);

    /// <summary>Pósteres, fondos y logos (en español, inglés o sin texto).</summary>
    public Task<TmdbImages> GetImagesAsync(string key, int tmdbId, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default) =>
        GetAsync<TmdbImages>(key, $"tv/{tmdbId}/images?include_image_language=es,en,null", priority, ct);

    // ===================== Idiomas =====================

    /// <summary>El idioma elegido primero y después el resto de <see cref="Languages"/> (es-ES → es-MX → en-US).</summary>
    public static IReadOnlyList<string> LanguageChain(string? preferred)
    {
        var first = Languages.FirstOrDefault(l => string.Equals(l, preferred, StringComparison.OrdinalIgnoreCase)) ?? Languages[0];
        return [first, .. Languages.Where(l => l != first)];
    }

    [GeneratedRegex(@"^(Episodio|Episode|Capítulo|Cap\.?|Ep\.?)\s*\d+$", RegexOptions.IgnoreCase)]
    private static partial Regex GenericEpisodeName();

    /// <summary>Nombre que TMDB pone cuando no hay traducción («Episodio 2»), o vacío.</summary>
    public static bool IsGenericEpisodeName(string? name) => string.IsNullOrWhiteSpace(name) || GenericEpisodeName().IsMatch(name.Trim());

    /// <summary>
    /// Ficha en el idioma elegido; la sinopsis, el nombre o los géneros que falten se completan con los idiomas
    /// siguientes (una petición más por idioma, solo si hace falta).
    /// </summary>
    public async Task<TmdbSeries> GetSeriesLocalizedAsync(string key, int tmdbId, string? language = null, NetPriority priority = NetPriority.Interactive,
        CancellationToken ct = default)
    {
        var chain = LanguageChain(language);
        var series = await GetSeriesAsync(key, tmdbId, chain[0], priority, ct);
        foreach (var lang in chain.Skip(1))
        {
            if (!NeedsText(series)) break;
            var other = await GetSeriesAsync(key, tmdbId, lang, priority, ct);
            series = series with
            {
                Name = string.IsNullOrWhiteSpace(series.Name) ? other.Name : series.Name,
                Overview = string.IsNullOrWhiteSpace(series.Overview) ? other.Overview : series.Overview,
                Genres = series.Genres?.Select(g => string.IsNullOrWhiteSpace(g.Name) ? other.Genres?.FirstOrDefault(o => o.Id == g.Id) ?? g : g).ToList(),
            };
        }
        return series;
    }

    private static bool NeedsText(TmdbSeries s) =>
        string.IsNullOrWhiteSpace(s.Name) || string.IsNullOrWhiteSpace(s.Overview) || s.Genres?.Any(g => string.IsNullOrWhiteSpace(g.Name)) == true;

    /// <summary>Temporada en el idioma elegido; los títulos genéricos y las sinopsis vacías se completan con los siguientes.</summary>
    public async Task<TmdbSeason> GetSeasonLocalizedAsync(string key, int tmdbId, int season, string? language = null,
        NetPriority priority = NetPriority.Interactive, CancellationToken ct = default)
    {
        var chain = LanguageChain(language);
        var result = await GetSeasonAsync(key, tmdbId, season, chain[0], priority, ct);
        foreach (var lang in chain.Skip(1))
        {
            if (result.Episodes is not { } episodes || !episodes.Any(e => IsGenericEpisodeName(e.Name) || string.IsNullOrWhiteSpace(e.Overview))) break;
            var other = (await GetSeasonAsync(key, tmdbId, season, lang, priority, ct)).Episodes?.ToDictionary(e => e.Id) ?? [];
            result = result with
            {
                Episodes = episodes.Select(e => other.TryGetValue(e.Id, out var o)
                    ? e with
                    {
                        Name = IsGenericEpisodeName(e.Name) && !IsGenericEpisodeName(o.Name) ? o.Name : e.Name,
                        Overview = string.IsNullOrWhiteSpace(e.Overview) ? o.Overview : e.Overview,
                    }
                    : e).ToList(),
            };
        }
        return result;
    }

    // ===================== Imágenes =====================

    [GeneratedRegex(@"^/[A-Za-z0-9_\-]{1,100}\.(jpg|jpeg|png|svg)$", RegexOptions.IgnoreCase)]
    private static partial Regex ImagePathPattern();

    [GeneratedRegex(@"^(w\d{2,4}|h\d{2,4}|original)$")]
    private static partial Regex SizePattern();

    /// <summary>Ruta de imagen de TMDB válida («/abc123.jpg»): impide formar otras URL a partir de la respuesta.</summary>
    public static bool IsValidImagePath(string? path) => path is not null && ImagePathPattern().IsMatch(path);

    public static string ImageUrl(string path, string size) => ImageBase + size + path;

    /// <summary>Descarga una imagen (máximo 10 MB). Las imágenes no requieren clave.</summary>
    public async Task<byte[]> GetImageAsync(string path, string size, NetPriority priority = NetPriority.Interactive, CancellationToken ct = default)
    {
        if (images is null) throw new InvalidOperationException("El cliente de TMDB se creó sin acceso a las imágenes.");
        if (!IsValidImagePath(path) || !SizePattern().IsMatch(size))
            throw new MetadataException(Provider, MetadataErrorKind.NotFound, "La imagen indicada por TMDB no es válida.");
        var r = await images.GetAsync(ImageUrl(path, size), accept: "image/avif,image/webp,image/*,*/*;q=0.8", priority: priority, ct: ct);
        if (!r.Ok) throw MetadataException.From(Provider, Name, r);
        if (r.Body.LongLength > MetadataNetworks.MaxImageBytes)
            throw new MetadataException(Provider, MetadataErrorKind.Server, "La imagen de TMDB es demasiado grande.");
        if (r.Body.Length == 0) throw MetadataException.Unreadable(Provider, Name);
        return r.Body;
    }

    // ===================== Transporte =====================

    private async Task<T> GetAsync<T>(string key, string pathAndQuery, NetPriority priority, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new MetadataException(Provider, MetadataErrorKind.NoKey, "Configura tu clave de TMDB en Configuración › TMDB.");
        if (!LooksLikeKey(key)) throw new MetadataException(Provider, MetadataErrorKind.InvalidKey, "La clave de TMDB no tiene un formato válido.");

        var url = ApiBase + pathAndQuery;
        var bearer = IsBearer(key);
        if (!bearer) url += (url.Contains('?') ? "&" : "?") + "api_key=" + Uri.EscapeDataString(key);
        var headers = bearer ? new Dictionary<string, string> { ["Authorization"] = "Bearer " + key } : null;

        var r = await api.GetAsync(url, headers, "application/json", priority, ct);
        if (!r.Ok)
        {
            // Los mensajes nunca llevan la URL (con la clave v3); el 401 se explica con un mensaje propio.
            if (r.Error == NetError.None && r.Status == 401)
                throw new MetadataException(Provider, MetadataErrorKind.InvalidKey, "TMDB no acepta la clave configurada. Revísala en Configuración › TMDB.");
            throw MetadataException.From(Provider, Name, r);
        }
        try
        {
            return JsonSerializer.Deserialize<T>(r.Body, Json) ?? throw new MetadataException(Provider, MetadataErrorKind.BadResponse, "TMDB ha devuelto una respuesta vacía.");
        }
        catch (JsonException ex)
        {
            throw MetadataException.Unreadable(Provider, Name, ex);
        }
    }
}
