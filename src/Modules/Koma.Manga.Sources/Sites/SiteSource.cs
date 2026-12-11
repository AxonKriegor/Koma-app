using System.Text.RegularExpressions;
using Koma.Core.Naming;
using Koma.Core.Text;
using Koma.Net;

namespace Koma.Manga.Sources.Sites;

/// <summary>
/// Base de las fuentes HTML sencillas (VisorManga, LectorManga, LeerCapitulo, AnimeBBG): una página por ficha, con la
/// lista completa de capítulos, y una por capítulo, con las imágenes en etiquetas &lt;img&gt;. Nunca ejecuta JavaScript
/// ni intenta pasar verificaciones anti-bot: si el sitio pide una, la fuente queda bloqueada.
/// </summary>
public abstract partial class SiteSource(IHttpFetcher web, string id, string domain, IReadOnlyList<string>? aliases = null) : IMangaSource
{
    private readonly IReadOnlyList<string> _aliases = aliases ?? [];

    protected abstract Regex SeriesPath { get; }
    protected abstract Regex ChapterPath { get; }

    /// <summary>Forma de las URL para los mensajes de error («/manga/…»).</summary>
    protected abstract string SeriesHint { get; }
    protected abstract string ChapterHint { get; }

    protected string Name => Descriptor.Name;

    public string Domain => domain;
    public SourceDescriptor Descriptor => SourceCatalog.Find(id)! with { Domain = domain };

    public UrlKind? Recognize(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return null;
        var host = u.Host.ToLowerInvariant();
        if (host.StartsWith("www.", StringComparison.Ordinal)) host = host[4..];
        if (host != domain && !_aliases.Contains(host)) return null;
        if (ChapterPath.IsMatch(u.AbsolutePath)) return UrlKind.Chapter;
        if (SeriesPath.IsMatch(u.AbsolutePath)) return UrlKind.Series;
        return null;
    }

    /// <summary>https, el dominio principal (los alias redirigen a él) y la ruta sin consulta.</summary>
    public virtual string NormalizeUrl(string url) => $"https://{domain}{new Uri(url.Trim()).AbsolutePath}";

    public async Task<MangaInfo> GetSeriesAsync(string url, NetPriority priority, bool fresh = false, CancellationToken ct = default)
    {
        if (Recognize(url) != UrlKind.Series) throw new SourceException($"La URL no es la ficha de una serie de {Name} ({SeriesHint}).");
        url = NormalizeUrl(url);
        return await ReadSeriesAsync(await HtmlAsync(url, priority, ct), url, priority, ct);
    }

    /// <summary>Lee la ficha ya descargada (las fuentes con la lista repartida en páginas piden el resto aquí).</summary>
    protected abstract Task<MangaInfo> ReadSeriesAsync(string html, string url, NetPriority priority, CancellationToken ct);

    public async Task<ChapterInfo> AnalyzeChapterAsync(string url, NetPriority priority, CancellationToken ct = default)
    {
        if (Recognize(url) != UrlKind.Chapter) throw new SourceException($"La URL no es un capítulo de {Name} ({ChapterHint}).");
        url = NormalizeUrl(url);
        var chapter = ReadChapter(await HtmlAsync(url, priority, ct), url);
        if (chapter.Pages.Count == 0) throw new SourceException($"El capítulo de {Name} no tiene páginas (¿cambió la web?).");
        return chapter;
    }

    protected abstract ChapterInfo ReadChapter(string html, string url);

    public async Task<DiagnosticReport> DiagnoseAsync(string url, CancellationToken ct = default)
    {
        var report = new DiagnosticReport(url) { StrategyUsed = "ficha HTML · imágenes del lector" };
        try
        {
            if (Recognize(url) == UrlKind.Series)
            {
                var m = await GetSeriesAsync(url, NetPriority.Interactive, true, ct);
                report.Manga = report.Title = m.Title;
                report.ImagesFound = m.Chapters.Count;
                report.Strategies.Add(KeyValuePair.Create("capítulos", m.Chapters.Count));
            }
            else
            {
                var c = await AnalyzeChapterAsync(url, NetPriority.Interactive, ct);
                report.Manga = c.MangaTitle;
                report.Chapter = c.ChapterNumber;
                report.ImagesFound = c.PageCount;
                report.Hosts = c.Hosts;
            }
            report.HtmlOk = true;
            report.HttpStatus = 200;
        }
        catch (SourceException e)
        {
            report.HttpStatus = e.Status == 0 ? null : e.Status;
            report.Errors.Add(e.Message);
        }
        return report;
    }

    public IReadOnlyDictionary<string, string> ImageHeaders(ChapterInfo chapter) => new Dictionary<string, string> { ["Referer"] = $"https://{domain}/" };

    /// <summary>Los servidores de imágenes los indica cada capítulo (y cambian): cualquier https.</summary>
    public bool IsAllowedImageUrl(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == "https";

    protected async Task<string> HtmlAsync(string url, NetPriority priority, CancellationToken ct)
    {
        var r = await web.GetAsync(url, priority: priority, ct: ct);
        if (!r.Ok)
            throw new SourceException(r.Status == 404 ? $"{Name} no encuentra esa página." : r.Describe(), null, r.Status)
                { IsBlocked = r.IsChallenge, RetryAfterSeconds = r.RetryAfterSeconds };
        return r.Text;
    }

    // ------------------------------------------------------------ utilidades de los extractores

    /// <summary>«103.00» → «103»; «53.60» → «53.6»; null si no es un número.</summary>
    public static string? Number(string? text) =>
        text is not null && Regex.Match(text, @"\d+(?:[.,]\d+)?") is { Success: true } m && ChapterNumber.TryParse(m.Value, out var n) ? n.Text : null;

    /// <summary>Estado en español con las palabras de la app.</summary>
    public static string? Status(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        null or "" => null,
        var s when s.Contains("ongoing") || s.Contains("emisi") || s.Contains("curso") || s.Contains("publicand") || s.Contains("activo") => "Publicándose",
        var s when s.Contains("complet") || s.Contains("finaliz") || s.Contains("terminad") => "Finalizado",
        var s when s.Contains("hiatus") || s.Contains("paus") || s.Contains("hold") => "Pausado",
        var s when s.Contains("cancel") || s.Contains("abandon") || s.Contains("dropped") => "Cancelado",
        _ => text.Trim(),
    };

    /// <summary>Separa la demografía de los géneros (Shounen, Seinen…).</summary>
    public static void AddGenre(MangaInfo manga, string genre)
    {
        var g = genre.Trim();
        if (g.Length == 0) return;
        var demography = g.ToLowerInvariant() switch
        {
            "shounen" or "shōnen" or "shonen" => "Shounen", "shoujo" or "shōjo" or "shojo" => "Shoujo",
            "seinen" => "Seinen", "josei" => "Josei", _ => null,
        };
        if (demography is not null) manga.Demography ??= demography;
        else if (!manga.Genres.Contains(g, StringComparer.CurrentCultureIgnoreCase)) manga.Genres.Add(g);
    }

    /// <summary>Añade una versión a su capítulo (lo crea si hace falta) sin repetir subidas.</summary>
    public static void AddVersion(MangaInfo manga, string number, string? label, MangaVersion version)
    {
        var chapter = manga.Chapters.FirstOrDefault(c => c.Number == number);
        if (chapter is null) manga.Chapters.Add(chapter = new MangaChapter(number, string.IsNullOrWhiteSpace(label) ? null : label.Trim()));
        if (chapter.Versions.All(v => v.UploadId != version.UploadId)) chapter.Versions.Add(version);
    }

    /// <summary>URL absoluta respecto a la página (las rutas relativas «/covers/…» de algunos sitios).</summary>
    public static string? Absolute(string? href, string pageUrl) =>
        string.IsNullOrWhiteSpace(href) ? null : Uri.TryCreate(new Uri(pageUrl), href.Trim(), out var u) && u.Scheme is "http" or "https" ? u.AbsoluteUri : null;

    // ------------------------------------------------------------ utilidades del catálogo y las novedades

    [GeneratedRegex(@"^(?:hace\s+)?(?<n>\d+)\s*(?<u>[a-zñí]+)", RegexOptions.IgnoreCase)]
    private static partial Regex Relative();

    /// <summary>
    /// Día de una subida según el texto del sitio: relativo («32s», «28m», «3h», «9d», «2 mins», «3 days», «1 week»,
    /// «hace 2 horas») respecto a <paramref name="now"/>, o absoluto («8/14/2026», ISO). null si no se entiende.
    /// </summary>
    public static DateOnly? DayOf(string? text, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.Trim();
        if (DateTime.TryParseExact(t, "M/d/yyyy", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var us))
            return DateOnly.FromDateTime(us);
        if (Relative().Match(t) is { Success: true } m && int.TryParse(m.Groups["n"].Value, out var n))
        {
            TimeSpan? span = m.Groups["u"].Value.ToLowerInvariant() switch
            {
                "s" or "sec" or "secs" or "second" or "seconds" or "seg" or "segundo" or "segundos" => TimeSpan.FromSeconds(n),
                "m" or "min" or "mins" or "minute" or "minutes" or "minuto" or "minutos" => TimeSpan.FromMinutes(n),
                "h" or "hr" or "hrs" or "hour" or "hours" or "hora" or "horas" => TimeSpan.FromHours(n),
                "d" or "day" or "days" or "dia" or "dias" or "día" or "días" => TimeSpan.FromDays(n),
                "w" or "week" or "weeks" or "semana" or "semanas" => TimeSpan.FromDays(7 * n),
                "mo" or "month" or "months" or "mes" or "meses" => TimeSpan.FromDays(30 * n),
                "y" or "year" or "years" or "año" or "años" => TimeSpan.FromDays(365 * n),
                _ => null,
            };
            if (span is { } s) return DateOnly.FromDateTime((now - s).DateTime);
        }
        return DateTimeOffset.TryParse(t, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var d)
            ? DateOnly.FromDateTime(d.UtcDateTime) : null;
    }

    /// <summary>«2026-10-13» (para <see cref="LatestUpload.Age"/>).</summary>
    public static string? DayText(DateOnly? day) => day?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>«+18» si alguno de los géneros es de adultos (la marca de las tarjetas de Explorar).</summary>
    public static string? MatureOf(IEnumerable<string?> genres) => AdultContent.AnyAdult(genres) ? "+18" : null;

    /// <summary>¿Hay un enlace a la página siguiente? (cualquier «page=N+1» en la paginación).</summary>
    protected static bool HasPage(Html.HtmlDoc doc, int page)
    {
        var pattern = new Regex($@"[?&]page={page}(?:&|$)");
        return doc.Nodes("//a/@href").Any(h => pattern.IsMatch(Html.HtmlDoc.Text(h)));
    }
}
