using Koma.Manga.Sources.Madara;
using Koma.Manga.Sources.MangaDex;
using Koma.Manga.Sources.MangaOni;
using Koma.Manga.Sources.ManhwaWeb;
using Koma.Manga.Sources.Olympus;
using Koma.Manga.Sources.Sites;
using Koma.Manga.Sources.VisorJpg;
using Koma.Manga.Sources.ZonaTmo;
using Koma.Net;
using Microsoft.Extensions.Logging;

namespace Koma.Manga.Sources;

/// <summary>Estado guardado de una fuente integrada (Configuración › Fuentes). Lo guarda y lo lee el módulo Manga.</summary>
/// <param name="Domain">Dominio personalizado (null = el de siempre); solo en las fuentes de <see cref="SourceFactory.DomainEditable"/>.</param>
/// <param name="Api">URL de la API personalizada (MangaDex, ManhwaWeb); null = la de siempre.</param>
public sealed record SourceSetting(string Id, bool Enabled, string? Domain, string? Api);

/// <summary>Un sitio Madara añadido por el usuario (lo guarda el módulo Manga).</summary>
public sealed record MadaraSetting(int Id, string Name, string BaseUrl, bool Enabled);

/// <summary>
/// Carpetas y caché que las fuentes reciben de fuera.
/// </summary>
/// <param name="OverridesDirectory">
/// Selectores personalizados (&lt;id&gt;.json que sustituye al incluido). En Koma, %LOCALAPPDATA%\Koma\sources\. null = solo los incluidos.
/// </param>
/// <param name="CacheDirectory">Caché en disco de ZonaTMO (filtros del catálogo e índice completo). null = solo en memoria.</param>
/// <param name="CacheTtl">Cuánto vale en memoria una ficha o el HTML de un capítulo ya analizado (null = 10 min). Se lee en cada uso.</param>
public sealed record SourceFactoryOptions(string? OverridesDirectory = null, string? CacheDirectory = null, Func<TimeSpan>? CacheTtl = null);

/// <summary>
/// Crea las fuentes activas con su acceso a la red (<see cref="SourceNetwork"/>), su perfil (MangaDex exige su propio
/// User-Agent; los sitios pequeños, menos peticiones por segundo) y sus selectores o dominios personalizados. El bloqueo
/// por verificación anti-bot lo lleva <see cref="SourceNetwork"/> y lo avisa con <see cref="SourceNetwork.BlockChanged"/>:
/// las fuentes no guardan estado.
/// </summary>
public static class SourceFactory
{
    /// <summary>Identificación propia ante la API de MangaDex (no admite la de un navegador).</summary>
    public const string MangaDexUserAgent = "Koma/1.0 (uso personal)";

    /// <summary>Ritmo máximo de MangaDex (su límite documentado es 5 peticiones/s).</summary>
    public const double MangaDexRate = 5;

    /// <summary>Ritmo máximo de ManhwaWeb.</summary>
    public const double ManhwaWebRate = 4;

    /// <summary>Ritmo máximo de los sitios pequeños (Olympus, MangaOni, sitios HTML, VisorJPG y Madara).</summary>
    public const double SmallSiteRate = 2;

    /// <summary>Todas las fuentes integradas activas, sin ajustes guardados (pruebas y primer arranque).</summary>
    public static SourceRegistry Create(SourceNetwork network, SourceFactoryOptions? options = null, ILogger? logger = null)
    {
        var registry = new SourceRegistry([]);
        Apply(registry, network, [], [], options, logger);
        return registry;
    }

    /// <summary>Monta la lista de fuentes según los ajustes y la pone en el registro (en caliente).</summary>
    public static void Apply(SourceRegistry registry, SourceNetwork network, IReadOnlyCollection<SourceSetting> settings,
        IReadOnlyCollection<MadaraSetting> madara, SourceFactoryOptions? options = null, ILogger? logger = null)
    {
        options ??= new SourceFactoryOptions();
        var setProfile = network.SetProfile;
        var active = new List<IMangaSource>();
        var disabled = new List<SourceDescriptor>();
        SourceSetting Setting(string id) => settings.FirstOrDefault(s => s.Id == id) ?? new SourceSetting(id, true, null, null);

        void Add(string id, Func<SourceSetting, IMangaSource> create)
        {
            var s = Setting(id);
            var source = create(s);
            if (s.Enabled) active.Add(source); else disabled.Add(source.Descriptor);
        }

        // ZonaTMO va con el ritmo general (sin perfil propio).
        Add(SourceCatalog.ZonaTmo, _ =>
        {
            var config = SourceConfig.Load(SourceCatalog.ZonaTmo, options.OverridesDirectory, ZonaTmoSource.RequiredKeys, out var problem);
            if (problem is not null) logger?.LogWarning("{Problem}", problem);
            if (config.Origin != "incluida") logger?.LogInformation("ZonaTMO usa selectores personalizados: {File}", config.Origin);
            return new ZonaTmoSource(config, network.For(SourceCatalog.ZonaTmo), options.CacheTtl, options.CacheDirectory);
        });

        setProfile(SourceCatalog.MangaDex, new SourceProfile(MangaDexUserAgent, MangaDexRate));
        Add(SourceCatalog.MangaDex, s => new MangaDexSource(network.For(SourceCatalog.MangaDex), s.Api ?? "https://api.mangadex.org"));

        setProfile(SourceCatalog.ManhwaWeb, new SourceProfile(MaxRequestsPerSecond: ManhwaWebRate));
        Add(SourceCatalog.ManhwaWeb, s => new ManhwaWebSource(network.For(SourceCatalog.ManhwaWeb), s.Domain ?? "manhwaweb.com",
            s.Api ?? "https://manhwawebbackend-production.up.railway.app"));

        setProfile(SourceCatalog.Olympus, new SourceProfile(MaxRequestsPerSecond: SmallSiteRate));
        Add(SourceCatalog.Olympus, s => new OlympusSource(network.For(SourceCatalog.Olympus), s.Domain ?? "olympusxyz.com"));

        setProfile(SourceCatalog.MangaOni, new SourceProfile(MaxRequestsPerSecond: SmallSiteRate));
        Add(SourceCatalog.MangaOni, s => new MangaOniSource(network.For(SourceCatalog.MangaOni), s.Domain ?? "manga-oni.com"));

        AddSite(SourceCatalog.VisorManga, (web, d) => new VisorMangaSource(web, d ?? "visormanga.com"));
        AddSite(SourceCatalog.LectorManga, (web, d) => new LectorMangaSource(web, d ?? "lector-mangas.lat"));
        AddSite(SourceCatalog.LeerCapitulo, (web, d) => new LeerCapituloSource(web, d ?? "leercapitulo.co"));
        AddSite(SourceCatalog.AnimeBbg, (web, d) => new AnimeBbgSource(web, d ?? "animebbg.net"));
        AddSite(SourceCatalog.VisorJpg, (web, d) => new VisorJpgSource(web, d ?? "visorjpg.lat"));

        void AddSite(string id, Func<IHttpFetcher, string?, IMangaSource> create)
        {
            setProfile(id, new SourceProfile(MaxRequestsPerSecond: SmallSiteRate));
            Add(id, s => create(network.For(id), s.Domain));
        }

        foreach (var site in madara)
        {
            var info = new MadaraSiteInfo(site.Id, site.Name, site.BaseUrl);
            SourceCatalog.RegisterName(info.SourceId, site.Name);
            setProfile(info.SourceId, new SourceProfile(MaxRequestsPerSecond: SmallSiteRate));
            var source = new MadaraSource(network.For(info.SourceId), info);
            if (site.Enabled) active.Add(source); else disabled.Add(source.Descriptor);
        }
        registry.Set(active, disabled);
    }

    /// <summary>¿Esta fuente admite cambiar el dominio? (las que se mudan a menudo).</summary>
    public static bool DomainEditable(string id) => id is SourceCatalog.ManhwaWeb or SourceCatalog.Olympus or SourceCatalog.MangaOni
        or SourceCatalog.VisorManga or SourceCatalog.LectorManga or SourceCatalog.LeerCapitulo or SourceCatalog.AnimeBbg or SourceCatalog.VisorJpg;
}
