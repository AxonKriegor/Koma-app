using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Koma.Manga.Sources;

/// <summary>
/// Selectores y reglas de una fuente HTML, en un archivo JSON. El de cada fuente va incluido en la aplicación y se
/// puede sustituir sin recompilar con un &lt;id&gt;.json en la carpeta de selectores personalizados que recibe
/// <see cref="Load"/> (en Koma, %LOCALAPPDATA%\Koma\sources\), si el sitio cambia su HTML.
/// Las expresiones regulares mantienen el formato PCRE de la versión 1.x («#…#i», «/…/u») y se convierten al usarlas.
/// </summary>
public sealed class SourceConfig
{
    private readonly JsonObject _config;

    public SourceConfig(JsonObject config, string origin, IReadOnlyList<string> required)
    {
        _config = config;
        Origin = origin;
        foreach (var key in required)
        {
            if (Get(key) is null) throw new FormatException($"Configuración de la fuente incompleta: falta «{key}».");
        }
    }

    /// <summary>«incluida» o la ruta del archivo personalizado.</summary>
    public string Origin { get; }

    public static SourceConfig FromJson(string json, string origin, IReadOnlyList<string> required)
    {
        var node = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })
            as JsonObject ?? throw new FormatException("La configuración de la fuente no es un objeto JSON.");
        return new SourceConfig(node, origin, required);
    }

    /// <summary>
    /// La configuración de <paramref name="id"/>: el archivo personalizado si existe y es válido; si no, la incluida.
    /// <paramref name="problem"/> explica por qué no se usó el personalizado.
    /// </summary>
    public static SourceConfig Load(string id, string? overridesDirectory, IReadOnlyList<string> required, out string? problem)
    {
        problem = null;
        if (overridesDirectory is not null)
        {
            var file = Path.Combine(overridesDirectory, id + ".json");
            if (File.Exists(file))
            {
                try
                {
                    return FromJson(File.ReadAllText(file), file, required);
                }
                catch (Exception e) when (e is JsonException or FormatException or IOException)
                {
                    problem = $"No se usa {file}: {e.Message} Se usan los selectores incluidos.";
                }
            }
        }
        return FromJson(Embedded(id), "incluida", required);
    }

    /// <summary>JSON incluido en la aplicación para la fuente.</summary>
    public static string Embedded(string id)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"sources.{id}.json")
            ?? throw new InvalidOperationException($"No hay selectores incluidos para la fuente «{id}».");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>Acceso por ruta con puntos: Get("chapter.title_regex").</summary>
    public JsonNode? Get(string path)
    {
        JsonNode? value = _config;
        foreach (var segment in path.Split('.'))
        {
            if (value is not JsonObject obj || !obj.TryGetPropertyValue(segment, out value)) return null;
        }
        return value;
    }

    /// <summary>Lista de textos (un valor suelto cuenta como lista de uno).</summary>
    public IReadOnlyList<string> List(string path) => Get(path) switch
    {
        JsonArray arr => arr.Select(Text).OfType<string>().ToList(),
        JsonObject obj => obj.Select(kv => Text(kv.Value)).OfType<string>().ToList(),
        JsonValue v when Text(v) is { } s => [s],
        _ => [],
    };

    /// <summary>Lista de objetos (estrategias de páginas).</summary>
    public IReadOnlyList<JsonObject> Objects(string path) => Get(path) is JsonArray arr ? arr.OfType<JsonObject>().ToList() : [];

    /// <summary>Pares clave → valor (cabeceras, parámetros).</summary>
    public IReadOnlyList<KeyValuePair<string, JsonNode?>> Pairs(string path) =>
        Get(path) is JsonObject obj ? obj.ToList() : [];

    public string String(string path, string fallback = "") => Get(path) is JsonValue v && v.TryGetValue<string>(out var s) ? s : fallback;

    public static string? Text(JsonNode? n) => n is JsonValue v
        ? v.TryGetValue<string>(out var s) ? s : v.ToJsonString()
        : null;

    // ------------------------------------------------------------ expresiones regulares PCRE → .NET

    private static readonly ConcurrentDictionary<string, Regex?> Cache = new();

    /// <summary>
    /// Convierte una regex con delimitadores y modificadores («#^/view_uploads/(?&lt;id&gt;\d+)/?$#i») a <see cref="Regex"/>.
    /// null si no es válida (se ignora, como hacía la versión 1.x).
    /// </summary>
    public static Regex? Pcre(string pattern) => Cache.GetOrAdd(pattern, p =>
    {
        if (p.Length < 2) return null;
        var delimiter = p[0];
        var close = delimiter switch { '(' => ')', '{' => '}', '[' => ']', '<' => '>', _ => delimiter };
        var end = p.LastIndexOf(close);
        if (end <= 0) return null;
        var body = p[1..end];
        var options = RegexOptions.CultureInvariant;
        foreach (var flag in p[(end + 1)..])
        {
            options |= flag switch
            {
                'i' => RegexOptions.IgnoreCase,
                's' => RegexOptions.Singleline,
                'm' => RegexOptions.Multiline,
                'x' => RegexOptions.IgnorePatternWhitespace,
                _ => RegexOptions.None, // 'u' (Unicode) y 'D' no cambian nada en .NET
            };
        }
        try
        {
            return new Regex(body, options, TimeSpan.FromSeconds(2));
        }
        catch (ArgumentException)
        {
            return null;
        }
    });

    /// <summary>La primera coincidencia, o null.</summary>
    public static Match? Match(string pattern, string input) => Pcre(pattern)?.Match(input) is { Success: true } m ? m : null;
}