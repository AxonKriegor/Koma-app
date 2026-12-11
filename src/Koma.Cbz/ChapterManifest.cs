using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Koma.Cbz;

/// <summary>
/// Lo que se sabe de un capítulo al empezar a bajarlo: es lo que va
/// a un chapter.json nuevo. Koma.Cbz no conoce las fuentes; el módulo Manga lo arma con lo que devuelve cada una.
/// </summary>
public sealed record ChapterSeed
{
    public string? Source { get; init; }
    public string? SourceUrl { get; init; }
    public string? UploadId { get; init; }
    public string? MangaTitle { get; init; }
    public string? MangaUrl { get; init; }
    public string? ChapterNumber { get; init; }
    public string? ChapterTitle { get; init; }
    public string? ScanName { get; init; }
    public string? ScanUrl { get; init; }
    public string? PublishedAt { get; init; }
    public IReadOnlyList<string> Authors { get; init; } = [];
    public IReadOnlyList<string> Artists { get; init; } = [];
    public IReadOnlyList<string> Genres { get; init; } = [];
    public string? MangaType { get; init; }
    public string? CoverUrl { get; init; }
    /// <summary>Páginas que anuncia el sitio (null: las de <see cref="Pages"/>).</summary>
    public int? PageCount { get; init; }
    public IReadOnlyList<(int Index, string? ImageUrl)> Pages { get; init; } = [];
}

/// <summary>
/// chapter.json de cada capítulo: permite verificar, reanudar,
/// detectar duplicados, construir el CBZ y leer sin conexión. Solo datos obtenidos del sitio.
/// </summary>
/// <remarks>
/// <para>
/// <b>El formato no se toca</b>: hay unos 108 000 CBZ con él. Se trabaja sobre el
/// <see cref="JsonObject"/> leído (no sobre una clase), así un campo que no se conoce aquí se conserva; se escribe con las
/// mismas opciones (sangría, sin escapar tildes ni barras: lo que daba <c>JSON_UNESCAPED_UNICODE | JSON_UNESCAPED_SLASHES</c>
/// en PHP), de modo que leer y volver a escribir sin cambios da los mismos bytes. Solo se pueden <b>agregar</b> campos
/// opcionales, nunca renombrarlos ni quitarlos.
/// </para>
/// <para>Campos: identidad (app, source, sourceUrl, uploadId, sourceChapterId); obra y capítulo (manga, mangaUrl, chapter,
/// title, scan, scanUrl, publishedAt, authors, artists, genres, mangaType, coverUrl); páginas (pageCount, padding, status,
/// pages[{index, filename, url, bytes, error, failedAt}], excludedPages, pagesEdited); otros (optimizedQuality,
/// optimizedAt, seriesName, createdAt, updatedAt).</para>
/// </remarks>
public sealed class ChapterManifest(JsonObject data)
{
    public const string FileName = "chapter.json";

    /// <summary>Calidad WebP con la que se optimizó (no se vuelve a recomprimir a una calidad igual o mayor).</summary>
    public const string QualityKey = "optimizedQuality";

    public const string EditedKey = "pagesEdited";

    private static readonly JsonSerializerOptions Pretty = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // como JSON_UNESCAPED_UNICODE | JSON_UNESCAPED_SLASHES
    };

    public JsonObject Data { get; } = data;

    public static string Now() => DateTimeOffset.Now.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    /// <summary>El chapter.json de un capítulo que se empieza a bajar (siempre las mismas claves y en el mismo orden).</summary>
    /// <param name="app">Quién lo escribe: «Koma 0.1.0».</param>
    public static ChapterManifest Create(ChapterSeed c, int padding, string? app = null) => new(new JsonObject
    {
        ["app"] = app ?? "Koma " + (typeof(ChapterManifest).Assembly.GetName().Version?.ToString(3) ?? "1"),
        ["source"] = c.Source,
        ["sourceUrl"] = c.SourceUrl,
        ["uploadId"] = c.UploadId,
        ["sourceChapterId"] = c.UploadId,
        ["manga"] = c.MangaTitle,
        ["mangaUrl"] = c.MangaUrl,
        ["chapter"] = c.ChapterNumber,
        ["title"] = c.ChapterTitle,
        ["scan"] = c.ScanName,
        ["scanUrl"] = c.ScanUrl,
        ["publishedAt"] = c.PublishedAt,
        ["authors"] = Strings(c.Authors),
        ["artists"] = Strings(c.Artists),
        ["genres"] = Strings(c.Genres),
        ["mangaType"] = c.MangaType,
        ["coverUrl"] = c.CoverUrl,
        ["pageCount"] = c.PageCount ?? c.Pages.Count,
        ["padding"] = padding,
        ["status"] = "DOWNLOADING",
        ["pages"] = new JsonArray(c.Pages.Select(p => (JsonNode)new JsonObject
        {
            ["index"] = p.Index, ["filename"] = null, ["url"] = p.ImageUrl, ["bytes"] = null,
        }).ToArray()),
        ["createdAt"] = Now(),
        ["updatedAt"] = Now(),
    });

    private static JsonArray Strings(IEnumerable<string> v) => new(v.Select(s => (JsonNode)s).ToArray());

    public static ChapterManifest? Load(string file)
    {
        if (!File.Exists(file))
        {
            return null;
        }
        try
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Parse(fs);
        }
        catch (IOException)
        {
            return null;
        }
    }

    public static ChapterManifest? Parse(Stream json)
    {
        try
        {
            return JsonNode.Parse(json) is JsonObject o ? new ChapterManifest(o) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static ChapterManifest? Parse(string json)
    {
        try
        {
            return JsonNode.Parse(json) is JsonObject o ? new ChapterManifest(o) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public string ToJson() => Data.ToJsonString(Pretty);

    /// <summary>Copia independiente (para cambiarla sin tocar esta).</summary>
    public ChapterManifest Clone() => new((JsonObject)Data.DeepClone());

    /// <summary>Escritura atómica; además cambia la fecha de la carpeta del manga (el índice la relee).</summary>
    public void Save(string file)
    {
        Data["updatedAt"] = Now();
        var tmp = file + ".tmp";
        File.WriteAllText(tmp, ToJson());
        File.Move(tmp, file, overwrite: true);
        if (Path.GetDirectoryName(Path.GetDirectoryName(file)) is { } mangaDir && Directory.Exists(mangaDir)) CbzWriter.Touch(mangaDir);
    }

    /// <summary>Id del capítulo en la fuente (uploadId en ZonaTMO; sourceChapterId en las demás fuentes).</summary>
    public string? UploadId => (Data["sourceChapterId"] ?? Data["uploadId"]) is JsonValue v ? (v.TryGetValue<string>(out var s) ? s : v.ToJsonString()) : null;

    public int PageCount => Data["pageCount"] is JsonValue v && TryInt(v, out var n) ? n : (Data["pages"] as JsonArray)?.Count ?? 0;

    public int? Padding => Data["padding"] is JsonValue v && TryInt(v, out var p) ? p : null;

    public string Status
    {
        get => Data["status"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "UNKNOWN";
        set => Data["status"] = value;
    }

    /// <summary>
    /// El usuario insertó o movió páginas: los números ya no coinciden con los del sitio, así que el capítulo no se
    /// vuelve a bajar encima (solo forzando, que lo reemplaza entero).
    /// </summary>
    public bool PagesEdited => Data[EditedKey] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    /// <summary>Calidad con la que se optimizó (null: nunca).</summary>
    public int? OptimizedQuality => Data[QualityKey] is JsonValue v && TryInt(v, out var q) ? q : null;

    /// <summary>Páginas que el usuario quitó (publicidad, créditos): ni se muestran, ni van al CBZ, ni se descargan.</summary>
    public List<int> ExcludedPages() =>
        (Data["excludedPages"] as JsonArray ?? []).OfType<JsonValue>()
            .Select(v => TryInt(v, out var i) ? i : 0).Where(i => i > 0).Distinct().Order().ToList();

    public void SetExcludedPages(IEnumerable<int> indexes)
    {
        var max = PageCount;
        Data["excludedPages"] = new JsonArray(indexes.Where(i => i >= 1 && (max == 0 || i <= max)).Distinct().Order().Select(i => (JsonNode)i).ToArray());
    }

    public void UpdatePage(int index, string filename, long bytes, string url)
    {
        foreach (var p in (Data["pages"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (p["index"] is JsonValue v && TryInt(v, out var i) && i == index)
            {
                p["filename"] = filename;
                p["bytes"] = bytes > 0 ? bytes : null;
                p["url"] = url;
                p.Remove("error");
                p.Remove("failedAt");
            }
        }
    }

    /// <summary>
    /// La página cambió de archivo sin bajarse otra vez (optimizada: «001.jpg» → «001.webp»): solo su nombre y su peso;
    /// la dirección de origen y lo demás quedan.
    /// </summary>
    public void RenamePage(int index, string filename, long bytes)
    {
        foreach (var p in (Data["pages"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (p["index"] is JsonValue v && TryInt(v, out var i) && i == index)
            {
                p["filename"] = filename;
                p["bytes"] = bytes;
            }
        }
    }

    /// <summary>La página no se pudo descargar: se guarda el motivo para mostrarlo al revisar o leer el capítulo.</summary>
    public void MarkFailed(int index, string reason)
    {
        foreach (var p in (Data["pages"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (p["index"] is JsonValue v && TryInt(v, out var i) && i == index)
            {
                p["error"] = reason;
                p["failedAt"] = Now();
            }
        }
    }

    /// <summary>Páginas cuya última descarga falló → motivo.</summary>
    public Dictionary<int, string> FailedPages() => FailedPages(Data);

    public static Dictionary<int, string> FailedPages(JsonObject? data)
    {
        var map = new Dictionary<int, string>();
        foreach (var p in (data?["pages"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (p["index"] is JsonValue v && TryInt(v, out var i)
                && p["error"] is JsonValue e && e.TryGetValue<string>(out var reason) && !string.IsNullOrWhiteSpace(reason))
            {
                map[i] = reason;
            }
        }
        return map;
    }

    /// <summary>Índice → nombre de archivo registrado en el manifiesto.</summary>
    public Dictionary<int, string> RecordedNames() => RecordedNames(Data);

    public static Dictionary<int, string> RecordedNames(JsonObject? data)
    {
        var map = new Dictionary<int, string>();
        if (data?["pages"] is JsonArray pages)
        {
            foreach (var p in pages.OfType<JsonObject>())
            {
                if (p["index"] is JsonValue iv && TryInt(iv, out var i) && p["filename"] is JsonValue fv && fv.TryGetValue<string>(out var f) && f.Length > 0)
                {
                    map[i] = f;
                }
            }
        }
        return map;
    }

    /// <summary>Datos para el ComicInfo.xml y el nombre del CBZ.</summary>
    public string? Text(string key) => Data[key] is JsonValue v ? (v.TryGetValue<string>(out var s) ? s : v.ToJsonString()) : null;

    public IReadOnlyList<string> List(string key) => (Data[key] as JsonArray ?? []).Select(n => n?.ToString()).OfType<string>().ToList();

    /// <summary>Un número escrito como número, con decimales o como texto (los chapter.json de PHP traen de todo).</summary>
    public static bool TryInt(JsonValue v, out int i)
    {
        if (v.TryGetValue(out i))
        {
            return true;
        }
        if (v.TryGetValue<double>(out var d))
        {
            i = (int)d;
            return true;
        }
        return v.TryGetValue<string>(out var s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out i);
    }
}
