using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Koma.Net;

namespace Koma.Metadata.Translation;

/// <summary>
/// Traduce al español las descripciones que llegan en otro idioma (las de AniList están en inglés). Usa el traductor web de
/// Google (sin clave), por la red de la app con su perfil (<see cref="MetadataNetworks.Translate"/>). Solo se llama cuando el
/// usuario pulsa «Traducir»: el texto de la descripción es lo único que sale del equipo.
/// </summary>
public sealed class Translator(IHttpFetcher web, string endpoint = Translator.Endpoint)
{
    public const string Provider = "translate";
    public const string Endpoint = "https://translate.googleapis.com/translate_a/single";

    private const string Name = "El traductor";

    /// <summary>Largo máximo de cada trozo (va en la URL).</summary>
    internal const int MaxChunk = 1500;

    /// <summary>El texto en español (los párrafos se conservan). Lanza <see cref="MetadataException"/> si no se puede.</summary>
    public async Task<string> ToSpanishAsync(string text, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        var result = new StringBuilder();
        foreach (var chunk in Chunks(text.ReplaceLineEndings("\n").Trim()))
            result.Append(await TranslateChunkAsync(chunk, ct));
        return result.ToString().Trim();
    }

    private async Task<string> TranslateChunkAsync(string chunk, CancellationToken ct)
    {
        var url = $"{endpoint}?client=gtx&sl=auto&tl=es&dt=t&q={Uri.EscapeDataString(chunk)}";
        var r = await web.GetAsync(url, accept: "application/json", priority: NetPriority.Interactive, ct: ct);
        if (!r.Ok) throw MetadataException.From(Provider, Name, r);
        try
        {
            return Parse(JsonNode.Parse(r.Text)) ?? throw MetadataException.Unreadable(Provider, Name);
        }
        catch (JsonException e)
        {
            throw MetadataException.Unreadable(Provider, Name, e);
        }
    }

    /// <summary>Respuesta [[["traducido","original",…],…],…]: se juntan las frases traducidas. null si no tiene esa forma.</summary>
    internal static string? Parse(JsonNode? root)
    {
        if (root is not JsonArray { Count: > 0 } all || all[0] is not JsonArray sentences) return null;
        var text = new StringBuilder();
        foreach (var sentence in sentences)
        {
            if (sentence is JsonArray { Count: > 0 } parts && parts[0] is JsonValue value && value.TryGetValue<string>(out var piece))
                text.Append(piece);
        }
        return text.Length == 0 ? null : text.ToString();
    }

    /// <summary>Trozos de hasta <see cref="MaxChunk"/> caracteres, cortados en un párrafo, una frase o un espacio.</summary>
    internal static IEnumerable<string> Chunks(string text)
    {
        var rest = text;
        while (rest.Length > MaxChunk)
        {
            var window = rest[..MaxChunk];
            var cut = window.LastIndexOf('\n');
            if (cut < MaxChunk / 2) cut = window.LastIndexOf(". ", StringComparison.Ordinal) + 1;
            if (cut < MaxChunk / 2) cut = window.LastIndexOf(' ');
            // El salto o el espacio donde se corta va con el trozo de antes; si no hubo dónde cortar, se corta al tope.
            var end = cut > 0 ? cut + 1 : MaxChunk;
            yield return rest[..end];
            rest = rest[end..];
        }
        if (rest.Length > 0) yield return rest;
    }
}
