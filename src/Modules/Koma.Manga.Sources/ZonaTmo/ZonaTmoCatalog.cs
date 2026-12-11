using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Koma.Net;
using Koma.Manga.Sources.Html;

namespace Koma.Manga.Sources.ZonaTmo;

/// <summary>
/// Catálogo de ZonaTMO (port del de la versión anterior): galería con filtros (/biblioteca en modo JSON), índice completo
/// (sitemap-mangas.xml), búsqueda en él y últimas subidas. Los Parse* son puros (se prueban con fixtures); el resto pide
/// al sitio y guarda una caché corta en memoria. Los filtros (24 h) y el índice se guardan además en la caché de la app.
/// </summary>
public sealed partial class ZonaTmoCatalog(SourceConfig sel, IHttpFetcher? web, string? cacheDir)
{
    private static readonly TimeSpan TtlBrowse = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan TtlLatest = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan TtlFilters = TimeSpan.FromHours(24);

    private readonly ConcurrentDictionary<string, (DateTime At, string Body)> _cache = new();
    private readonly ConcurrentDictionary<string, (DateTime At, CatalogPage Page)> _pages = new();
    private readonly object _gate = new();
    private (DateTimeOffset At, CatalogFilters Filters)? _filters;
    private Task<(CatalogFilters Filters, CatalogPage Page)>? _firstPage;
    private Task<(int Count, DateTimeOffset? FetchedAt)>? _indexTask;
    private List<(string Type, string Id, string Slug)>? _index;
    private (int Count, DateTimeOffset? FetchedAt)? _info;

    private string Base => "https://" + sel.String("canonical_host", "zonatmo.org");

    private IHttpFetcher Web => web ?? throw new InvalidOperationException("Sin acceso a la red.");

    private string? FiltersFile => cacheDir is null ? null : Path.Combine(cacheDir, "zonatmo_filters.json");

    private string? IndexFile => cacheDir is null ? null : Path.Combine(cacheDir, "zonatmo_index.json");

    // ================================================================ galería

    /// <summary>
    /// Una página de la galería (5 min en memoria). Si todavía no hay filtros guardados, la página 1 sin filtros sale de la
    /// misma petición a /biblioteca que trae los filtros: una petición en lugar de dos.
    /// </summary>
    public async Task<CatalogPage> BrowseAsync(CatalogQuery query, NetPriority priority, CancellationToken ct = default)
    {
        var url = BuildBrowseUrl(query);
        var key = "browse:" + url;
        var number = Math.Max(1, query.Page);
        if (_pages.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.At < TtlBrowse) return hit.Page with { Page = number };
        if (IsFirstPlainPage(query) && CachedFilters() is null)
        {
            var first = await FirstPageAsync(priority, ct);
            if (first.Page.Items.Count > 0) return first.Page with { Page = 1 };
        }
        var headers = sel.Pairs("catalog.browse_headers").ToDictionary(kv => kv.Key, kv => SourceConfig.Text(kv.Value) ?? "");
        var r = await Web.GetAsync(url, headers, headers.GetValueOrDefault("Accept") ?? "application/json", priority, ct);
        if (!r.Ok)
            throw new SourceException("No se pudo leer el catálogo: " + r.Describe(), null, r.Status) { RetryAfterSeconds = r.RetryAfterSeconds, IsBlocked = r.IsChallenge };
        var parsed = ParseBrowse(BrowseHtml(r));
        RememberPage(key, parsed);
        return parsed with { Page = number };
    }

    /// <summary>Las tarjetas de la respuesta: {"html": "…"} en modo JSON o, si el sitio dejara de responder JSON, la página completa.</summary>
    private string BrowseHtml(WebResponse r)
    {
        var key = sel.String("catalog.json_html_key", "html");
        try
        {
            if (JsonNode.Parse(r.Text) is JsonObject data && data[key] is JsonValue v && v.TryGetValue<string>(out var h)) return h;
        }
        catch (JsonException)
        {
            // no es JSON: se prueba como HTML
        }
        return r.ContentType.Contains("html") ? r.Text
            : throw new SourceException($"Respuesta inesperada del catálogo ({(r.ContentType.Length > 0 ? r.ContentType : "sin tipo")}).");
    }

    /// <summary>Página 1 sin ningún filtro (la que se ve al entrar en Explorar).</summary>
    private static bool IsFirstPlainPage(CatalogQuery query) =>
        Math.Max(1, query.Page) == 1 && query.Values().Where(kv => kv.Key != "page").All(kv => kv.Value.All(string.IsNullOrWhiteSpace));

    private void RememberPage(string key, CatalogPage page)
    {
        var now = DateTime.UtcNow;
        foreach (var (k, v) in _pages)
        {
            if (now - v.At >= TtlBrowse) _pages.TryRemove(k, out _);
        }
        _pages[key] = (now, page);
    }

    /// <summary>
    /// /biblioteca completa en una sola petición: el formulario de los filtros y las 24 primeras tarjetas. Quien la pida
    /// mientras está en curso (filtros y galería a la vez) espera la misma.
    /// </summary>
    private Task<(CatalogFilters Filters, CatalogPage Page)> FirstPageAsync(NetPriority priority, CancellationToken ct)
    {
        Task<(CatalogFilters Filters, CatalogPage Page)> task;
        lock (_gate)
        {
            // Sin el token de quien la pidió: si ese deja de esperar, la petición sigue sirviendo a los demás.
            task = _firstPage ??= Task.Run(() => FetchFirstPageAsync(priority));
        }
        return task.WaitAsync(ct);
    }

    private async Task<(CatalogFilters Filters, CatalogPage Page)> FetchFirstPageAsync(NetPriority priority)
    {
        try
        {
            var r = await Web.GetAsync(Base + sel.String("catalog.browse_path", "/biblioteca"), priority: priority);
            if (!r.Ok)
                throw new SourceException("No se pudo leer el catálogo: " + r.Describe(), null, r.Status) { RetryAfterSeconds = r.RetryAfterSeconds, IsBlocked = r.IsChallenge };
            var filters = ParseFilters(r.Text);
            StoreFilters(filters, DateTimeOffset.Now);
            var page = ParseBrowse(r.Text);
            if (page.Items.Count > 0) RememberPage("browse:" + BuildBrowseUrl(new CatalogQuery()), page);
            return (filters, page);
        }
        finally
        {
            lock (_gate) _firstPage = null;
        }
    }

    public string BuildBrowseUrl(CatalogQuery query)
    {
        var values = query.Values().ToDictionary(kv => kv.Key, kv => kv.Value);
        var parts = new List<string>();
        foreach (var (key, param) in sel.Pairs("catalog.params"))
        {
            if (!values.TryGetValue(key, out var list)) continue;
            foreach (var raw in list)
            {
                var v = raw.Trim();
                if (v.Length > 0 && v.Length <= 200) parts.Add(Uri.EscapeDataString(SourceConfig.Text(param) ?? key) + "=" + Uri.EscapeDataString(v));
            }
        }
        return Base + sel.String("catalog.browse_path", "/biblioteca") + "?" + string.Join("&", parts);
    }

    [GeneratedRegex(@"/library/(?<type>[a-z0-9_\-]+)/(?<id>\d+)/", RegexOptions.IgnoreCase)]
    private static partial Regex LibraryUrl();

    [GeneratedRegex(@"(\d+)")]
    private static partial Regex Digits();

    public CatalogPage ParseBrowse(string html)
    {
        var doc = new HtmlDoc("<html><body>" + html + "</body></html>");
        var items = new List<CatalogItem>();
        var seen = new HashSet<string>();
        foreach (var node in doc.Nodes(sel.String("catalog.items")))
        {
            var href = doc.First(sel.String("catalog.link"), node);
            if (href is null) continue;
            var url = UrlResolver.Resolve(href, Base);
            if (!seen.Add(url)) continue;
            var m = LibraryUrl().Match(url);
            var chapters = doc.First(sel.String("catalog.chapters"), node);
            var cover = doc.First(sel.List("catalog.cover"), node);
            var chaptersMatch = chapters is null ? null : Digits().Match(chapters);
            items.Add(new CatalogItem(
                HtmlDoc.Attr(node, sel.String("catalog.id_attr", "data-identifier")) ?? (m.Success ? m.Groups["id"].Value : null),
                url,
                doc.First(sel.List("catalog.title"), node) ?? "(sin título)",
                cover is null ? null : UrlResolver.Resolve(cover, Base),
                doc.First(sel.String("catalog.type"), node) ?? (m.Success ? m.Groups["type"].Value.ToUpperInvariant() : null),
                doc.First(sel.String("catalog.score"), node),
                doc.First(sel.String("catalog.status"), node),
                chaptersMatch is { Success: true } ? int.Parse(chaptersMatch.Groups[1].Value, CultureInfo.InvariantCulture) : null,
                doc.First(sel.String("catalog.demography"), node),
                doc.First(sel.String("catalog.mature"), node)));
        }
        return new CatalogPage(1, items, doc.First(sel.String("catalog.next")) is not null, doc.First(sel.String("catalog.prev")) is not null);
    }

    // ================================================================ filtros

    /// <summary>Opciones de los filtros: de memoria o del archivo de caché si tienen menos de 24 h; si no, del formulario de /biblioteca.</summary>
    public async Task<CatalogFilters> FiltersAsync(bool refresh, NetPriority priority, CancellationToken ct = default)
    {
        if (!refresh && CachedFilters() is { } stored) return stored;
        return (await FirstPageAsync(priority, ct)).Filters;
    }

    /// <summary>Filtros guardados de menos de 24 h (memoria o disco), sin ir a la red; null si no hay.</summary>
    public CatalogFilters? CachedFilters()
    {
        (DateTimeOffset At, CatalogFilters Filters)? known;
        lock (_gate) known = _filters;
        if (known is null && LoadFilters() is { } disk)
        {
            lock (_gate) known = _filters ??= disk; // si mientras tanto llegaron unos de la red, mandan esos
        }
        return known is { } f && IsFresh(f.At) ? f.Filters : null;
    }

    private static bool IsFresh(DateTimeOffset at)
    {
        var age = DateTimeOffset.Now - at;
        return age < TtlFilters && age > -TimeSpan.FromHours(1); // un reloj adelantado al guardarlos no los deja fijos
    }

    /// <summary>Guarda los filtros en memoria y en disco (vacíos no: si el sitio cambió, se vuelven a pedir).</summary>
    private void StoreFilters(CatalogFilters filters, DateTimeOffset at)
    {
        lock (_gate) _filters = (at, filters);
        if (FiltersFile is not { } file || filters.Genres.Count == 0 && filters.Selects.Values.All(v => v.Count == 0)) return;
        try
        {
            var json = new JsonObject
            {
                ["fetchedAt"] = at.ToString("O", CultureInfo.InvariantCulture),
                ["selects"] = new JsonObject(filters.Selects.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)ChoicesJson(kv.Value)))),
                ["genres"] = ChoicesJson(filters.Genres),
            };
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var tmp = file + "." + Environment.CurrentManagedThreadId + ".tmp";
            File.WriteAllText(tmp, json.ToJsonString());
            File.Move(tmp, file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // sin archivo: siguen en memoria y en el próximo arranque se piden otra vez
        }
    }

    private static JsonArray ChoicesJson(IEnumerable<FilterChoice> choices) =>
        new(choices.Select(c => (JsonNode?)new JsonArray(c.Value, c.Label)).ToArray());

    private (DateTimeOffset At, CatalogFilters Filters)? LoadFilters()
    {
        try
        {
            if (FiltersFile is not { } file || !File.Exists(file) || JsonNode.Parse(File.ReadAllText(file)) is not JsonObject data
                || !DateTimeOffset.TryParse(SourceConfig.Text(data["fetchedAt"]), CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
                return null;
            var selects = new Dictionary<string, IReadOnlyList<FilterChoice>>();
            if (data["selects"] is JsonObject s)
            {
                foreach (var (key, list) in s) selects[key] = Choices(list);
            }
            return (at, new CatalogFilters(selects, Choices(data["genres"])));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return null; // dañado o en uso: se piden al sitio
        }
    }

    private static List<FilterChoice> Choices(JsonNode? node) => node is JsonArray list
        ? list.OfType<JsonArray>().Where(p => p.Count >= 2).Select(p => new FilterChoice(SourceConfig.Text(p[0]) ?? "", SourceConfig.Text(p[1]) ?? "")).ToList()
        : [];

    public CatalogFilters ParseFilters(string html)
    {
        var doc = new HtmlDoc(html);
        var selects = new Dictionary<string, IReadOnlyList<FilterChoice>>();
        foreach (var (key, nameOrIdNode) in sel.Pairs("catalog.filter_selects"))
        {
            var nameOrId = SourceConfig.Text(nameOrIdNode) ?? key;
            selects[key] = doc.Nodes($"//select[@name='{nameOrId}' or @id='{nameOrId}']/option")
                .Select(opt => new FilterChoice(HtmlDoc.Attr(opt, "value") ?? "", HtmlDoc.Text(opt))).ToList();
        }
        // Las etiquetas se recorren una sola vez: para cada @for, el texto de la primera que no esté vacía.
        var labels = new Dictionary<string, string>();
        foreach (var label in doc.Nodes("//label[@for]"))
        {
            if (HtmlDoc.Attr(label, "for") is { } target && !labels.ContainsKey(target) && HtmlDoc.Text(label) is { Length: > 0 } text) labels[target] = text;
        }
        var genres = new Dictionary<string, FilterChoice>();
        foreach (var input in doc.Nodes(sel.String("catalog.genre_inputs")))
        {
            var id = HtmlDoc.Attr(input, "id");
            var value = HtmlDoc.Attr(input, "value");
            if (value is not null && id is not null && labels.TryGetValue(id, out var label)) genres[value] = new FilterChoice(value, label);
        }
        var sorted = genres.Values.OrderBy(g => g.Label, StringComparer.Create(CultureInfo.GetCultureInfo("es-ES"), CompareOptions.IgnoreCase)).ToList();
        return new CatalogFilters(selects, sorted);
    }

    // ================================================================ últimas subidas

    public async Task<IReadOnlyList<LatestUpload>> LatestAsync(int page, NetPriority priority, CancellationToken ct = default)
    {
        page = Math.Clamp(page, 1, 20);
        var url = Base + sel.String("catalog.latest_path", "/ultimas-subidas") + (page > 1 ? "?page=" + page : "");
        var html = await CachedAsync("latest:" + page, TtlLatest, async () =>
        {
            var r = await Web.GetAsync(url, priority: priority, ct: ct);
            return r.Ok ? r.Text
                : throw new SourceException("No se pudieron leer las últimas subidas: " + r.Describe(), null, r.Status) { IsBlocked = r.IsChallenge, RetryAfterSeconds = r.RetryAfterSeconds };
        });
        return ParseLatest(html);
    }

    [GeneratedRegex(@"/view_uploads/(\d+)")]
    private static partial Regex UploadUrl();

    public IReadOnlyList<LatestUpload> ParseLatest(string html)
    {
        var doc = new HtmlDoc(html);
        var output = new List<LatestUpload>();
        var coverRe = sel.String("catalog.latest_cover_regex", "#url\\('([^']+)'\\)#");
        foreach (var node in doc.Nodes(sel.String("catalog.latest_items")))
        {
            var href = doc.First(".//a[contains(@href, '/view_uploads/')]/@href", node);
            if (href is null || UploadUrl().Match(href) is not { Success: true } m) continue;
            string? cover = null;
            if (SourceConfig.Match(coverRe, HtmlDoc.OuterHtml(node)) is { } cm) cover = UrlResolver.Resolve(cm.Groups[1].Value, Base);
            output.Add(new LatestUpload(
                m.Groups[1].Value,
                UrlResolver.Resolve(href, Base),
                doc.First(sel.String("catalog.latest_title"), node),
                doc.First(sel.String("catalog.latest_type"), node),
                doc.First(sel.String("catalog.latest_chapter"), node),
                doc.First(sel.String("catalog.latest_scan"), node),
                doc.First(sel.String("catalog.latest_age"), node),
                cover));
        }
        return output;
    }

    // ================================================================ índice completo y búsqueda

    /// <summary>Series en el índice y cuándo se descargó (null si nunca); solo la primera vez se mira el archivo.</summary>
    public (int Count, DateTimeOffset? FetchedAt) IndexInfo()
    {
        lock (_gate)
        {
            if (_info is { } known) return known;
        }
        var read = ReadIndexInfo();
        lock (_gate) return _info ??= read;
    }

    /// <summary>Cuenta las filas y lee la fecha del archivo del índice sin construir el documento.</summary>
    private (int Count, DateTimeOffset? FetchedAt) ReadIndexInfo()
    {
        try
        {
            if (IndexFile is not { } file || !File.Exists(file)) return (0, null);
            ReadOnlySpan<byte> json = File.ReadAllBytes(file);
            if (json.Length >= 3 && json[0] == 0xEF && json[1] == 0xBB && json[2] == 0xBF) json = json[3..]; // BOM
            var reader = new Utf8JsonReader(json);
            DateTimeOffset? at = null;
            var count = 0;
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1) continue;
                var name = reader.GetString();
                reader.Read();
                if (name == "fetchedAt" && reader.TokenType == JsonTokenType.String
                    && DateTimeOffset.TryParse(reader.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                {
                    at = d;
                }
                else if (name == "items" && reader.TokenType == JsonTokenType.StartArray)
                {
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        count++;
                        reader.Skip(); // la fila [tipo, id, slug]
                    }
                }
                else
                {
                    reader.Skip();
                }
            }
            return (count, at);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return (0, null);
        }
    }

    /// <summary>
    /// Descarga el índice de todas las series del sitio (sitemap) y lo guarda. Quien lo pida mientras está en curso espera
    /// la misma descarga; si deja de esperar, la descarga sigue y la aprovecha la siguiente.
    /// </summary>
    public Task<(int Count, DateTimeOffset? FetchedAt)> RefreshIndexAsync(NetPriority priority, CancellationToken ct = default)
    {
        Task<(int Count, DateTimeOffset? FetchedAt)> task;
        lock (_gate)
        {
            task = _indexTask ??= Task.Run(() => FetchIndexAsync(priority));
        }
        return task.WaitAsync(ct);
    }

    private async Task<(int Count, DateTimeOffset? FetchedAt)> FetchIndexAsync(NetPriority priority)
    {
        try
        {
            var r = await Web.GetAsync(Base + sel.String("catalog.sitemap_path", "/sitemap-mangas.xml"), accept: "application/xml,text/xml,*/*", priority: priority);
            if (!r.Ok) throw new SourceException("No se pudo descargar el índice del sitio: " + r.Describe(), null, r.Status) { IsBlocked = r.IsChallenge };
            var items = ParseSitemap(r.Text);
            if (items.Count == 0) throw new SourceException("El índice del sitio no contiene series (¿cambió el formato del sitemap?).");
            SaveIndex(items);
            return IndexInfo();
        }
        finally
        {
            lock (_gate) _indexTask = null; // un fallo no queda guardado: la siguiente petición lo intenta otra vez
        }
    }

    public void SaveIndex(List<(string Type, string Id, string Slug)> items)
    {
        var at = DateTimeOffset.Now;
        if (IndexFile is { } file)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var json = new JsonObject
            {
                ["fetchedAt"] = at.ToString("O", CultureInfo.InvariantCulture),
                ["items"] = new JsonArray(items.Select(i => (JsonNode)new JsonArray(i.Type, i.Id, i.Slug)).ToArray()),
            };
            var tmp = file + ".tmp";
            File.WriteAllText(tmp, json.ToJsonString());
            File.Move(tmp, file, overwrite: true);
        }
        lock (_gate)
        {
            _index = items;
            _info = (items.Count, at);
        }
    }

    [GeneratedRegex(@"<loc>\s*https?://[^/<]+/library/([a-z0-9_\-]+)/(\d+)/([^<\s]+)\s*</loc>", RegexOptions.IgnoreCase)]
    private static partial Regex SitemapLoc();

    /// <summary>[tipo, id, slug] de cada serie del sitemap, sin repetir.</summary>
    public static List<(string Type, string Id, string Slug)> ParseSitemap(string xml)
    {
        var output = new List<(string, string, string)>();
        var seen = new HashSet<string>();
        foreach (Match m in SitemapLoc().Matches(xml))
        {
            if (seen.Add(m.Groups[2].Value)) output.Add((m.Groups[1].Value.ToLowerInvariant(), m.Groups[2].Value, m.Groups[3].Value));
        }
        return output;
    }

    private List<(string Type, string Id, string Slug)> LoadIndex()
    {
        lock (_gate)
        {
            if (_index is not null) return _index;
        }
        var list = new List<(string, string, string)>();
        if (IndexFile is { } file && File.Exists(file) && JsonNode.Parse(File.ReadAllText(file)) is JsonObject data && data["items"] is JsonArray items)
        {
            foreach (var row in items.OfType<JsonArray>())
            {
                if (row.Count >= 3) list.Add((SourceConfig.Text(row[0]) ?? "", SourceConfig.Text(row[1]) ?? "", SourceConfig.Text(row[2]) ?? ""));
            }
            var at = DateTimeOffset.TryParse(SourceConfig.Text(data["fetchedAt"]), CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : (DateTimeOffset?)null;
            lock (_gate) _info ??= (items.Count, at);
        }
        lock (_gate) return _index ??= list;
    }

    /// <summary>Búsqueda por palabras en el nombre (slug) de todas las series del sitio. Descarga el índice si falta.</summary>
    public async Task<IReadOnlyList<IndexHit>> SearchAsync(string query, int limit, NetPriority priority, CancellationToken ct = default)
    {
        if (IndexInfo().Count == 0) await RefreshIndexAsync(priority, ct);
        return SearchIndex(query, limit);
    }

    public IReadOnlyList<IndexHit> SearchIndex(string query, int limit = 60)
    {
        var tokens = Normalize(query).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return [];
        var phrase = string.Join('-', tokens);
        var results = new List<(int Score, int Len, string Type, string Id, string Slug)>();
        foreach (var (type, id, slug) in LoadIndex())
        {
            var words = slug.ToLowerInvariant().Split('-');
            var score = 0;
            var all = true;
            foreach (var t in tokens)
            {
                var hit = 0;
                foreach (var w in words)
                {
                    if (w == t)
                    {
                        hit = 3;
                        break;
                    }
                    if (hit < 2 && w.StartsWith(t, StringComparison.Ordinal)) hit = 2;
                }
                if (hit == 0)
                {
                    all = false; // todas las palabras deben aparecer
                    break;
                }
                score += hit;
            }
            if (!all) continue;
            var lower = slug.ToLowerInvariant();
            if (lower.StartsWith(phrase, StringComparison.Ordinal)) score += 6;
            else if (lower.Contains(phrase, StringComparison.Ordinal)) score += 3;
            results.Add((score, slug.Length, type, id, slug));
        }
        return results.OrderByDescending(r => r.Score).ThenBy(r => r.Len).Take(limit)
            .Select(r => new IndexHit(r.Id, r.Type.ToUpperInvariant(), TitleFromSlug(r.Slug), $"{Base}/library/{r.Type}/{r.Id}/{r.Slug}"))
            .ToList();
    }

    /// <summary>Minúsculas, sin tildes y solo letras y números separados por un espacio.</summary>
    public static string Normalize(string text)
    {
        var lower = text.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(lower.Length);
        foreach (var ch in lower)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) sb.Append(ch is >= 'a' and <= 'z' or >= '0' and <= '9' ? ch : ' ');
        }
        return Spaces().Replace(sb.ToString(), " ").Trim();
    }

    [GeneratedRegex(" +")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"-(?=[a-z0-9]*[A-Z])[A-Za-z0-9]{6}$")]
    private static partial Regex RandomSuffix();

    /// <summary>Título legible desde el slug (sin el sufijo aleatorio tipo "-4Of8Qm").</summary>
    public static string TitleFromSlug(string slug)
    {
        var s = RandomSuffix().Replace(slug, "");
        if (s.Length == 0) s = slug;
        s = s.Replace('-', ' ');
        return s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
    }

    private async Task<string> CachedAsync(string key, TimeSpan ttl, Func<Task<string>> fetch)
    {
        if (_cache.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.At < ttl) return hit.Body;
        var body = await fetch();
        _cache[key] = (DateTime.UtcNow, body);
        return body;
    }
}
