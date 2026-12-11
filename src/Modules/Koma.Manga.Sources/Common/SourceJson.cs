using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Koma.Manga.Sources.Common;

/// <summary>
/// Lectura tolerante de JSON de los sitios (API de MangaDex y ManhwaWeb, datos de Nuxt de Olympus): un campo que falta o
/// cambia de tipo da null, nunca una excepción.
/// </summary>
public static class SourceJson
{
    public static JsonNode? Parse(string text)
    {
        try { return JsonNode.Parse(text); }
        catch (JsonException) { return null; }
    }

    /// <summary>Valor en una ruta con puntos («attributes.title.es»); los índices de lista también valen («data.0.id»).</summary>
    public static JsonNode? At(this JsonNode? node, string path)
    {
        foreach (var part in path.Split('.'))
        {
            node = node switch
            {
                JsonObject o => o.TryGetPropertyValue(part, out var v) ? v : null,
                JsonArray a when int.TryParse(part, out var i) && i >= 0 && i < a.Count => a[i],
                _ => null,
            };
            if (node is null) return null;
        }
        return node;
    }

    /// <summary>Texto de un valor (números y booleanos como texto); null si no hay o está vacío.</summary>
    public static string? Str(this JsonNode? node, string? path = null)
    {
        var n = path is null ? node : node.At(path);
        if (n is not JsonValue v) return null;
        var s = v.GetValueKind() switch
        {
            JsonValueKind.String => v.GetValue<string>(),
            JsonValueKind.Number => v.ToJsonString(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null,
        };
        return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    }

    public static long? Long(this JsonNode? node, string? path = null) =>
        long.TryParse(node.Str(path), NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? l : null;

    public static bool Bool(this JsonNode? node, string? path = null) => node.Str(path) is "true" or "1";

    public static IEnumerable<JsonNode> Items(this JsonNode? node, string? path = null) =>
        (path is null ? node : node.At(path)) is JsonArray a ? a.OfType<JsonNode>() : [];

    /// <summary>Fecha ISO o «2026-10-07 03:02:01» → «2026-10-07»; null si no se entiende.</summary>
    public static string? Day(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;

    /// <summary>
    /// URL de una imagen lista para pedirla: sin espacios alrededor y con los caracteres especiales escapados
    /// («creditos 3.webp» → «creditos%203.webp»). null si no es una URL http(s) absoluta.
    /// </summary>
    public static string? CleanUrl(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var u) && u.Scheme is "http" or "https" ? u.AbsoluteUri : null;

    /// <summary>Milisegundos Unix → «2026-03-16».</summary>
    public static string? DayFromMillis(long? ms) =>
        ms is > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms.Value).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
}

/// <summary>
/// Datos que Nuxt incrusta en la página (<c>&lt;script id="__NUXT_DATA__"&gt;</c>): una lista JSON donde los objetos y
/// las listas guardan índices a otros elementos de la lista. Se reconstruye el árbol para leerlo como JSON normal.
/// </summary>
public static class NuxtPayload
{
    private static readonly System.Text.RegularExpressions.Regex Script =
        new(@"<script[^>]*id=""__NUXT_DATA__""[^>]*>(.*?)</script>", System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.Compiled);

    // Envolturas de reactividad de Vue: el valor está en el índice que acompañan.
    private static readonly HashSet<string> Wrappers = ["ShallowReactive", "Reactive", "Ref", "ShallowRef", "EmptyRef", "EmptyShallowRef", "NuxtError"];

    /// <summary>El árbol de datos de la página, o null si no los hay.</summary>
    public static JsonNode? FromHtml(string html)
    {
        var m = Script.Match(html);
        return m.Success ? Resolve(m.Groups[1].Value) : null;
    }

    public static JsonNode? Resolve(string payload)
    {
        if (SourceJson.Parse(payload) is not JsonArray table || table.Count == 0) return null;
        var depth = 0;
        JsonNode? Build(int index)
        {
            if (index < 0 || index >= table.Count || ++depth > 200) { depth--; return null; }
            try
            {
                switch (table[index])
                {
                    case JsonArray a when a.Count > 0 && a[0] is JsonValue tag && tag.GetValueKind() == JsonValueKind.String:
                        var name = tag.GetValue<string>();
                        if (Wrappers.Contains(name)) return a.Count > 1 ? Ref(a[1]) : null;
                        if (name == "Date") return a.Count > 1 ? a[1]?.DeepClone() : null;
                        return new JsonArray(a.Skip(1).Select(Ref).ToArray()); // Set y similares
                    case JsonArray a:
                        return new JsonArray(a.Select(Ref).ToArray());
                    case JsonObject o:
                        var obj = new JsonObject();
                        foreach (var (k, v) in o) obj[k] = Ref(v);
                        return obj;
                    case { } value:
                        return value.DeepClone();
                    default:
                        return null;
                }
            }
            finally { depth--; }
        }
        JsonNode? Ref(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<int>(out var i) ? Build(i) : n?.DeepClone();
        return Build(0);
    }
}
