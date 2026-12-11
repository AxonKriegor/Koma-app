using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Koma.Metadata;

/// <summary>
/// Lectura tolerante de JSON: rutas con puntos («data.Page.media», «items.0.id»),
/// null ante cualquier forma inesperada, nunca excepciones. Las APIs cambian campos de tipo (número o texto) sin avisar.
/// </summary>
internal static class JsonRead
{
    public static JsonNode? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            return JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static JsonNode? At(this JsonNode? node, string? path)
    {
        if (string.IsNullOrEmpty(path)) return node;
        foreach (var part in path.Split('.'))
        {
            node = node switch
            {
                JsonObject o => o.TryGetPropertyValue(part, out var v) ? v : null,
                JsonArray a when int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var i) && i < a.Count => a[i],
                _ => null,
            };
            if (node is null) return null;
        }
        return node;
    }

    /// <summary>Texto recortado (o el número como texto); null si falta o está vacío.</summary>
    public static string? Str(this JsonNode? node, string? path = null)
    {
        if (node.At(path) is not JsonValue v) return null;
        var s = v.GetValueKind() switch
        {
            JsonValueKind.String => v.GetValue<string>(),
            JsonValueKind.Number => v.ToJsonString(),
            _ => null,
        };
        s = s?.Trim();
        return string.IsNullOrEmpty(s) ? null : s;
    }

    public static long? Long(this JsonNode? node, string? path = null)
    {
        if (node.At(path) is not JsonValue v) return null;
        if (v.GetValueKind() == JsonValueKind.Number)
        {
            if (v.TryGetValue<long>(out var l)) return l;
            return v.TryGetValue<double>(out var d) && d is >= long.MinValue and <= long.MaxValue ? (long)d : null;
        }
        return long.TryParse(v.Str(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : null;
    }

    public static int? Int(this JsonNode? node, string? path = null) =>
        node.Long(path) is { } l && l is >= int.MinValue and <= int.MaxValue ? (int)l : null;

    public static double? Double(this JsonNode? node, string? path = null)
    {
        if (node.At(path) is not JsonValue v) return null;
        if (v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<double>(out var d)) return d;
        return double.TryParse(v.Str(), NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? p : null;
    }

    public static bool? Bool(this JsonNode? node, string? path = null) =>
        node.At(path) is JsonValue v ? v.GetValueKind() switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null } : null;

    /// <summary>Elementos de una lista, o los valores de un objeto (MangaDex devuelve objetos o listas vacías).</summary>
    public static IEnumerable<JsonNode> Items(this JsonNode? node, string? path = null) => node.At(path) switch
    {
        JsonArray a => a.OfType<JsonNode>(),
        JsonObject o => o.Select(kv => kv.Value).OfType<JsonNode>(),
        _ => [],
    };

    /// <summary>Textos de una lista de cadenas (vacíos y repetidos fuera).</summary>
    public static IReadOnlyList<string> Strings(this JsonNode? node, string? path = null) =>
        node.Items(path).Select(n => n.Str()).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
}
