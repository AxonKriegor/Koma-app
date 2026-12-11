using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Koma.Contracts.Manga;
using Koma.Server.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Koma.Server;

/// <summary>
/// Todas las peticiones del servidor de Compartir. Antes de nada: solo clientes de la red local, solo con el nombre de host
/// esperado (contra el «DNS rebinding») y siempre con PIN (cookie de sesión del lector web o Basic Auth de las apps OPDS).
/// Todo es de solo lectura salvo guardar la posición de lectura. Las URL solo llevan ids, nunca rutas.
/// </summary>
public sealed class ShareHandler(IShareLibrary library, ShareContent content, ShareSettingsService settings, ShareAuth auth, ShareDevices devices,
    ILogger<ShareHandler> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly ConcurrentDictionary<string, byte[]> Assets = new();
    private readonly ILogger _logger = logger;
    private readonly PseProgress _pse = new(logger);

    private const string Csp = "default-src 'self'; img-src 'self' data:; style-src 'self'; script-src 'self'; connect-src 'self'; " +
        "frame-ancestors 'none'; form-action 'self'; base-uri 'none'";

    /// <summary>
    /// Nombres de host aceptados (las IP donde escucha, «localhost» y el nombre del equipo). Null: no se comprueba
    /// (pruebas).
    /// </summary>
    public IReadOnlySet<string>? AllowedHosts { get; set; }

    /// <summary>Espera sin peticiones antes de deducir el progreso de una app OPDS (las pruebas la acortan).</summary>
    internal TimeSpan PseQuietTime
    {
        get => _pse.QuietTime;
        set => _pse.QuietTime = value;
    }

    public async Task HandleAsync(HttpContext ctx)
    {
        var request = ctx.Request;
        var response = ctx.Response;
        var headers = response.Headers;
        headers["X-Content-Type-Options"] = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        headers["X-Frame-Options"] = "DENY";
        headers["Cross-Origin-Resource-Policy"] = "same-origin";

        var remote = ctx.Connection.RemoteIpAddress;
        if (!ShareNetwork.IsAllowedClient(remote))
        {
            await Text(ctx, 403, "Solo se atiende a la red local.");
            return;
        }
        if (AllowedHosts is { } hosts && !hosts.Contains((request.Host.Host ?? "").Trim('[', ']').ToLowerInvariant()))
        {
            await Text(ctx, 400, "Dirección no válida.");
            return;
        }
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method) && !HttpMethods.IsPost(request.Method))
        {
            headers.Allow = "GET, HEAD, POST";
            await Text(ctx, 405, "Método no permitido.");
            return;
        }
        if (!settings.Current.HasPin)
        {
            await Text(ctx, 503, "Configura un PIN en Koma › Compartir.");
            return;
        }

        var path = (request.Path.Value ?? "/").TrimEnd('/');
        if (path.Length == 0) path = "/";
        var seg = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var client = (remote!.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote).ToString();
        try
        {
            // Sin sesión: la hoja de estilos, el icono y la página de entrada.
            if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method))
            {
                if (path is "/app.css" or "/favicon.svg") { await Asset(ctx, path[1..]); return; }
                if (path == "/login") { await LoginPage(ctx, request.Query["error"].ToString()); return; }
            }
            if (path == "/login" && HttpMethods.IsPost(request.Method)) { await Login(ctx, client); return; }

            var opds = seg.Length > 0 && seg[0] == "opds";
            if (auth.IsLocked(client))
            {
                await Text(ctx, 429, "Demasiados intentos con un PIN incorrecto. Espera unos minutos.");
                return;
            }
            if (!Authenticated(ctx, client))
            {
                if (opds || request.Headers.Authorization.Count > 0 || seg is ["api", ..] or ["page", ..] or ["cover", ..] or ["thumb", ..])
                {
                    headers.WWWAuthenticate = "Basic realm=\"Koma\", charset=\"UTF-8\"";
                    await Text(ctx, 401, "Hace falta el PIN de Koma.");
                }
                else
                {
                    response.StatusCode = 302;
                    headers.Location = "/login";
                }
                return;
            }
            devices.Seen(client, request.Headers.UserAgent.ToString(), opds);

            if (HttpMethods.IsPost(request.Method))
            {
                if (path == "/api/progress") await Progress(ctx);
                else if (path == "/logout") Logout(ctx);
                else await Text(ctx, 404, "No encontrado.");
                return;
            }
            var ct = ctx.RequestAborted;
            var done = seg switch
            {
                [] => await Asset(ctx, "index.html"),
                ["app.js"] => await Asset(ctx, "app.js"),
                ["opds", ..] => await Opds(ctx, seg[1..], client),
                ["cover", var id] when Id(id) is { } sid => await Image(ctx, await content.CoverAsync(sid, ct), 3600),
                ["thumb", var id] when Id(id) is { } cid => await Image(ctx, await content.ChapterThumbAsync(cid, ct), 3600),
                ["page", var id, var n] when Id(id) is { } cid && Index(n) is { } i =>
                    await Image(ctx, await content.PageAsync(cid, i, Width(request.Query["w"]), compatible: false, ct), 600),
                ["api", ..] => await Api(ctx, seg[1..]),
                _ => false,
            };
            if (!done) await Text(ctx, 404, "No encontrado.");
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
        {
            // El cliente cerró la conexión.
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Compartir: error en {Method} {Path}", request.Method, path);
            if (!response.HasStarted) await Text(ctx, 500, "Error interno. Los detalles están en el registro de Koma.");
        }
    }

    // ===================================================================== sesión

    private bool Authenticated(HttpContext ctx, string client)
    {
        if (auth.VerifySession(ctx.Request.Cookies[ShareAuth.CookieName])) return true;
        var header = ctx.Request.Headers.Authorization.ToString();
        if (string.IsNullOrEmpty(header)) return false;
        if (auth.VerifyBasic(header))
        {
            auth.RegisterSuccess(client);
            return true;
        }
        auth.RegisterFailure(client);
        return false;
    }

    private async Task Login(HttpContext ctx, string client)
    {
        if (auth.IsLocked(client))
        {
            Redirect(ctx, "/login?error=locked");
            return;
        }
        if (!ctx.Request.HasFormContentType || ctx.Request.ContentLength is > 4096)
        {
            await Text(ctx, 400, "Petición no válida.");
            return;
        }
        var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
        if (!auth.VerifyPin(form["pin"].ToString()))
        {
            auth.RegisterFailure(client);
            Redirect(ctx, auth.IsLocked(client) ? "/login?error=locked" : "/login?error=pin");
            return;
        }
        auth.RegisterSuccess(client);
        ctx.Response.Cookies.Append(ShareAuth.CookieName, auth.CreateSession()!, new CookieOptions
        {
            HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/", MaxAge = ShareAuth.SessionLifetime, IsEssential = true,
        });
        Redirect(ctx, "/");
    }

    private static void Logout(HttpContext ctx)
    {
        ctx.Response.Cookies.Delete(ShareAuth.CookieName, new CookieOptions { Path = "/" });
        Redirect(ctx, "/login");
    }

    private static void Redirect(HttpContext ctx, string to)
    {
        ctx.Response.StatusCode = 303;
        ctx.Response.Headers.Location = to;
    }

    private static Task LoginPage(HttpContext ctx, string error)
    {
        var message = error switch
        {
            "pin" => "PIN incorrecto.",
            "locked" => "Demasiados intentos. Espera unos minutos y vuelve a probar.",
            _ => null,
        };
        var html = $$"""
            <!doctype html>
            <html lang="es"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <meta name="color-scheme" content="light dark"><title>Koma</title>
            <link rel="icon" href="/favicon.svg" type="image/svg+xml"><link rel="stylesheet" href="/app.css"></head>
            <body class="login"><main class="login-box">
            <h1>Koma</h1><p class="muted">Escribe el PIN que configuraste en el PC, en <b>Compartir</b>.</p>
            {{(message is null ? "" : $"<p class=\"error\" role=\"alert\">{WebUtility.HtmlEncode(message)}</p>")}}
            <form method="post" action="/login"><label for="pin">PIN</label>
            <input id="pin" name="pin" type="password" inputmode="text" autocomplete="current-password" autofocus required maxlength="64">
            <button class="btn" type="submit">Entrar</button></form></main></body></html>
            """;
        ctx.Response.Headers.ContentSecurityPolicy = Csp;
        ctx.Response.Headers.CacheControl = "no-store";
        return Bytes(ctx, Encoding.UTF8.GetBytes(html), "text/html; charset=utf-8");
    }

    // ===================================================================== OPDS

    private async Task<bool> Opds(HttpContext ctx, string[] seg, string client)
    {
        var ct = ctx.RequestAborted;
        var q = ctx.Request.Query;
        var page = int.TryParse(q["page"], NumberStyles.None, CultureInfo.InvariantCulture, out var p) ? p : 1;
        var now = DateTime.UtcNow;
        byte[]? feed;
        var type = OpdsFeeds.NavigationType;
        switch (seg)
        {
            case []:
                feed = OpdsFeeds.Root(now, (await library.TagsAsync(ct)).Count);
                break;
            case ["library"]:
                feed = OpdsFeeds.SeriesList("urn:koma:library", "Biblioteca", "/opds/library", await library.SeriesAsync(MangaRoot.Downloads, ct: ct), page, now);
                break;
            case ["ready"]:
                feed = OpdsFeeds.SeriesList("urn:koma:ready", "Listas", "/opds/ready", await library.SeriesAsync(MangaRoot.Ready, ct: ct), page, now);
                break;
            case ["tags"]:
                feed = OpdsFeeds.Tags(await library.TagsAsync(ct), now);
                break;
            case ["tag", var id] when Id(id) is { } tagId:
                if ((await library.TagsAsync(ct)).FirstOrDefault(t => t.Id == tagId) is not { } tag) return false;
                feed = OpdsFeeds.SeriesList($"urn:koma:tag:{tagId}", tag.Name, $"/opds/tag/{tagId}", await library.SeriesAsync(null, tagId, ct: ct), page, now);
                break;
            case ["latest"]:
                feed = OpdsFeeds.Chapters("urn:koma:latest", "Últimas descargas", "/opds/latest", await library.LatestAsync(60, ct), now);
                type = OpdsFeeds.AcquisitionType;
                break;
            case ["continue"]:
            {
                var items = await library.ContinueAsync(20, ct);
                var notes = items.GroupBy(x => x.Continue.Chapter.Id).ToDictionary(g => g.Key, g => g.First().Continue.Kind switch
                {
                    MangaContinueKind.Resume => "Seguir donde lo dejaste",
                    MangaContinueKind.Next => "Siguiente capítulo",
                    _ => "Empezar",
                });
                feed = OpdsFeeds.Chapters("urn:koma:continue", "Seguir leyendo", "/opds/continue", items.Select(x => x.Continue.Chapter).ToList(), now, notes);
                type = OpdsFeeds.AcquisitionType;
                break;
            }
            case ["search.xml"]:
                ctx.Response.Headers.CacheControl = "no-store";
                await Bytes(ctx, OpdsFeeds.OpenSearch($"http://{ctx.Request.Host}"), OpdsFeeds.OpenSearchType);
                return true;
            case ["search"]:
            {
                var term = q["q"].ToString().Trim();
                if (term.Length > 100) term = term[..100];
                feed = OpdsFeeds.SeriesList("urn:koma:search", $"Buscar: {term}", "/opds/search?q=" + Uri.EscapeDataString(term),
                    term.Length == 0 ? [] : await library.SeriesAsync(null, null, term, ct), page, now);
                break;
            }
            case ["series", var id] when Id(id) is { } seriesId:
                if (await library.SeriesDetailAsync(seriesId, ct) is not { } detail) return false;
                feed = OpdsFeeds.Series(detail);
                type = OpdsFeeds.AcquisitionType;
                break;
            case ["chapter", var id, "cbz"] when Id(id) is { } chapterId:
            {
                if (await content.CbzAsync(chapterId, ct) is not { } file) return false;
                ctx.Response.Headers.ContentDisposition = ContentDisposition(file.FileName);
                ctx.Response.Headers.CacheControl = "private, max-age=600";
                await Bytes(ctx, file.Bytes, file.ContentType);
                return true;
            }
            case ["chapter", var id, "page", var n] when Id(id) is { } chapterId && Index(n) is { } index:
            {
                var image = await content.PageAsync(chapterId, index, Width(q["width"]), compatible: true, ct);
                if (image is null) return false;
                if (settings.Current.OpdsProgress && await content.OpenAsync(chapterId, ct: ct) is { } chapter)
                    _pse.Requested(client, chapterId, index, chapter.Pages.Count, library);
                return await Image(ctx, image, 600);
            }
            default:
                return false;
        }
        ctx.Response.Headers.CacheControl = "no-store";
        await Bytes(ctx, feed, type + ";charset=utf-8");
        return true;
    }

    // ===================================================================== API del lector web

    private async Task<bool> Api(HttpContext ctx, string[] seg)
    {
        var ct = ctx.RequestAborted;
        var q = ctx.Request.Query;
        object? body;
        switch (seg)
        {
            case ["library"]:
            {
                var root = q["root"].ToString() == "ready" ? MangaRoot.Ready : MangaRoot.Downloads;
                var term = q["q"].ToString().Trim();
                if (term.Length > 100) term = term[..100];
                var series = await library.SeriesAsync(term.Length > 0 ? null : root, Id(q["tag"]), term.Length > 0 ? term : null, ct);
                body = new
                {
                    root = root == MangaRoot.Ready ? "ready" : "downloads",
                    series = series.Select(s => new { s.Id, s.Title, s.Chapters, s.LastRead, Adult = s.IsAdult, s.Updated }),
                };
                break;
            }
            case ["tags"]:
                body = new { tags = await library.TagsAsync(ct) };
                break;
            case ["continue"]:
                body = new
                {
                    items = (await library.ContinueAsync(12, ct)).Select(x => new
                    {
                        SeriesId = x.Series.Id, x.Series.Title, ChapterId = x.Continue.Chapter.Id, x.Continue.Chapter.Label,
                        Kind = x.Continue.Kind.ToString().ToLowerInvariant(), Page = x.Continue.StartIndex + 1, x.Continue.Chapter.Pages, Adult = x.Series.IsAdult,
                    }),
                };
                break;
            case ["latest"]:
                body = new { chapters = (await library.LatestAsync(40, ct)).Select(ChapterJson) };
                break;
            case ["series", var id] when Id(id) is { } seriesId:
            {
                if (await library.SeriesDetailAsync(seriesId, ct) is not { } d) return false;
                body = new
                {
                    d.Series.Id, d.Series.Title, d.Series.Authors, d.Series.Synopsis, d.Genres, Adult = d.Series.IsAdult,
                    Type = d.Series.Kind.ToString().ToLowerInvariant(),
                    Chapters = d.Chapters.Select(ChapterJson),
                    Continue = d.Continue is { } c ? new { ChapterId = c.Chapter.Id, c.Chapter.Label, Kind = c.Kind.ToString().ToLowerInvariant(), Page = c.StartIndex + 1 } : null,
                };
                break;
            }
            case ["chapter", var id] when Id(id) is { } chapterId:
            {
                // Siempre la posición recién leída (puede haber cambiado en el PC hace un momento).
                if (await content.OpenAsync(chapterId, fresh: true, ct) is not { } c) return false;
                var f = c.File;
                body = new
                {
                    f.Id, f.SeriesId, Series = f.SeriesTitle, f.Label, f.Title, Count = c.Pages.Count,
                    Missing = c.Pages.Where(x => x.IsMissing).Select(x => x.Index),
                    Sizes = await content.PageSizesAsync(c, ct),
                    Start = c.Pages.Count == 0 ? 0 : Math.Clamp(f.StartPage - 1, 0, c.Pages.Count - 1),
                    Saved = f.SavedPage is { } sp ? new { Page = sp, Pages = f.SavedPages ?? c.Pages.Count, f.Finished } : null,
                    Prev = f.Prev is { } pr ? new { pr.Id, pr.Label } : null,
                    Next = f.Next is { } nx ? new { nx.Id, nx.Label } : null,
                };
                break;
            }
            default:
                return false;
        }
        ctx.Response.Headers.CacheControl = "no-store";
        await Bytes(ctx, JsonSerializer.SerializeToUtf8Bytes(body, Json), "application/json; charset=utf-8");
        return true;
    }

    private static object ChapterJson(ShareChapter c) => new
    {
        c.Id, c.SeriesId, Series = c.SeriesTitle, c.Label, c.Title, c.Pages, Page = c.ReadPage, Total = c.ReadPages, c.Finished,
        Reading = c.ReadPage is { } p && c.ReadPages is { } n && p < n, c.ViewedAt,
    };

    /// <summary>
    /// POST /api/progress {chapter, page (desde 1), pages, finished}: solo JSON y del mismo origen (un formulario de otra web
    /// no puede enviarlo).
    /// </summary>
    private async Task Progress(HttpContext ctx)
    {
        var request = ctx.Request;
        var origin = request.Headers.Origin.ToString();
        if (origin.Length > 0 && !string.Equals(origin, $"http://{request.Host}", StringComparison.OrdinalIgnoreCase))
        {
            await Text(ctx, 403, "Origen no permitido.");
            return;
        }
        if (request.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) != true || request.ContentLength is > 4096)
        {
            await Text(ctx, 415, "Se espera JSON.");
            return;
        }
        ProgressBody? data;
        try
        {
            using var limited = new MemoryStream();
            var buffer = new byte[1024];
            int n;
            while ((n = await request.Body.ReadAsync(buffer, ctx.RequestAborted)) > 0)
            {
                limited.Write(buffer, 0, n);
                if (limited.Length > 4096) throw new JsonException();
            }
            data = JsonSerializer.Deserialize<ProgressBody>(limited.ToArray(), Json);
        }
        catch (JsonException)
        {
            await Text(ctx, 400, "JSON no válido.");
            return;
        }
        if (data is null || data.Chapter <= 0 || data.Pages <= 0 || data.Page <= 0 || data.Pages > 100_000)
        {
            await Text(ctx, 400, "Datos no válidos.");
            return;
        }
        var ok = await library.SaveProgressAsync(data.Chapter, Math.Min(data.Page, data.Pages), data.Pages, data.Finished, ctx.RequestAborted);
        if (!ok)
        {
            await Text(ctx, 404, "El capítulo ya no está en la biblioteca.");
            return;
        }
        ctx.Response.Headers.CacheControl = "no-store";
        await Bytes(ctx, """{"ok":true}"""u8.ToArray(), "application/json; charset=utf-8");
    }

    private sealed record ProgressBody(int Chapter, int Page, int Pages, bool Finished);

    // ===================================================================== utilidades

    private static int? Id(string? s) => int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : null;

    private static int? Index(string? s) => int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v >= 0 ? v : null;

    /// <summary>Ancho máximo pedido (las apps a veces envían la plantilla sin rellenar: se ignora).</summary>
    private static int? Width(string? s) => int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v >= 100 ? Math.Min(v, 4000) : null;

    private static async Task<bool> Image(HttpContext ctx, ShareImage? image, int maxAge)
    {
        if (image is null) return false;
        ctx.Response.Headers.CacheControl = $"private, max-age={maxAge}";
        await Bytes(ctx, image.Bytes, image.ContentType);
        return true;
    }

    private static async Task<bool> Asset(HttpContext ctx, string name)
    {
        var bytes = Assets.GetOrAdd(name, n =>
        {
            using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("web/" + n);
            if (s is null) return [];
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        });
        if (bytes.Length == 0) return false;
        var type = Path.GetExtension(name) switch
        {
            ".html" => "text/html; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".js" => "text/javascript; charset=utf-8",
            ".svg" => "image/svg+xml",
            _ => "application/octet-stream",
        };
        if (name.EndsWith(".html", StringComparison.Ordinal)) ctx.Response.Headers.ContentSecurityPolicy = Csp;
        ctx.Response.Headers.CacheControl = "no-cache";
        await Bytes(ctx, bytes, type);
        return true;
    }

    private static Task Text(HttpContext ctx, int status, string message)
    {
        ctx.Response.StatusCode = status;
        return Bytes(ctx, Encoding.UTF8.GetBytes(message), "text/plain; charset=utf-8");
    }

    private static async Task Bytes(HttpContext ctx, byte[] data, string type)
    {
        ctx.Response.ContentType = type;
        ctx.Response.ContentLength = data.Length;
        if (!HttpMethods.IsHead(ctx.Request.Method)) await ctx.Response.Body.WriteAsync(data, ctx.RequestAborted);
    }

    /// <summary>attachment con el nombre en ASCII y en UTF-8 (RFC 6266).</summary>
    private static string ContentDisposition(string fileName)
    {
        var ascii = new string(fileName.Select(ch => ch is >= ' ' and < (char)127 and not '"' and not '\\' ? ch : '_').ToArray());
        return $"attachment; filename=\"{ascii}\"; filename*=UTF-8''{Uri.EscapeDataString(fileName)}";
    }

    /// <summary>
    /// Progreso desde las apps OPDS (no lo envían): se deduce de las páginas que piden por streaming. Se espera a que pasen 2 s
    /// sin peticiones de ese capítulo; si en ese tramo se pidieron muchas páginas seguidas, era una descarga para leer sin
    /// conexión y no cuenta. Si no, la posición es la primera página del tramo (las apps piden por adelantado alguna más).
    /// Pedir solo la primera página de un capítulo que ya tiene lectura no cambia nada.
    /// </summary>
    private sealed class PseProgress(ILogger logger)
    {
        private readonly ConcurrentDictionary<(string, int), Burst> _bursts = new();

        public TimeSpan QuietTime { get; set; } = TimeSpan.FromSeconds(2);

        private sealed class Burst
        {
            public readonly HashSet<int> Pages = [];
            public int Count;
            public Timer? Timer;
        }

        public void Requested(string client, int chapterId, int index, int count, IShareLibrary library)
        {
            var key = (client, chapterId);
            var burst = _bursts.GetOrAdd(key, _ => new Burst());
            lock (burst)
            {
                burst.Pages.Add(index);
                burst.Count = count;
                burst.Timer ??= new Timer(_ => Flush(key, library), null, Timeout.Infinite, Timeout.Infinite);
                burst.Timer.Change(QuietTime, Timeout.InfiniteTimeSpan);
            }
        }

        private void Flush((string, int) key, IShareLibrary library)
        {
            if (!_bursts.TryRemove(key, out var burst)) return;
            int first, last, count, n;
            lock (burst)
            {
                burst.Timer?.Dispose();
                n = burst.Pages.Count;
                if (n == 0) return;
                first = burst.Pages.Min();
                last = burst.Pages.Max();
                count = burst.Count;
            }
            if (n > 6) return; // descarga entera para leer sin conexión
            var finished = last >= count - 1 && count > 1;
            _ = SaveAsync(library, key.Item2, finished ? count : first + 1, count, finished, onlyCover: last == 0);
        }

        private async Task SaveAsync(IShareLibrary library, int chapterId, int page, int count, bool finished, bool onlyCover)
        {
            try
            {
                // Solo la primera página de un capítulo que ya tiene lectura: suele ser una miniatura o un vistazo, no una relectura.
                if (onlyCover && await library.ChapterAsync(chapterId) is { SavedPage: not null }) return;
                await library.SaveProgressAsync(chapterId, page, count, finished);
            }
            catch (Exception e) { logger.LogWarning(e, "Compartir: no se pudo guardar el progreso del capítulo {Id} (OPDS)", chapterId); }
        }
    }
}
