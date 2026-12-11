using Koma.Net;

namespace Koma.Manga.Sources;

/// <summary>Qué es una URL dentro de su fuente.</summary>
public enum UrlKind { Chapter, Series }

/// <summary>
/// Una fuente de manga. Cada una reconoce sus URL, lee fichas y capítulos con su propio acceso a la red
/// (<see cref="IHttpFetcher"/>, con el ritmo y las cabeceras de la fuente) y declara qué imágenes acepta.
/// </summary>
public interface IMangaSource
{
    SourceDescriptor Descriptor { get; }

    /// <summary>¿Es una URL de esta fuente? Devuelve su tipo, o null si no la reconoce.</summary>
    UrlKind? Recognize(string url);

    /// <summary>Forma canónica de la URL (https, host principal, sin consulta ni barra final).</summary>
    string NormalizeUrl(string url);

    /// <summary>Ficha de la serie con todos sus capítulos y versiones.</summary>
    Task<MangaInfo> GetSeriesAsync(string url, NetPriority priority, bool fresh = false, CancellationToken ct = default);

    /// <summary>Un capítulo con la lista ordenada de páginas (y los datos de la ficha si se pueden leer).</summary>
    Task<ChapterInfo> AnalyzeChapterAsync(string url, NetPriority priority, CancellationToken ct = default);

    /// <summary>Análisis sin caché con lo que encontró cada estrategia (pantalla Diagnóstico).</summary>
    Task<DiagnosticReport> DiagnoseAsync(string url, CancellationToken ct = default);

    /// <summary>Cabeceras para descargar las imágenes de un capítulo (p. ej. Referer del sitio).</summary>
    IReadOnlyDictionary<string, string> ImageHeaders(ChapterInfo chapter);

    /// <summary>¿Se puede descargar esta imagen? (solo hosts declarados por la fuente).</summary>
    bool IsAllowedImageUrl(string url);
}

/// <summary>
/// Fuentes activas: detecta a cuál pertenece una URL. Se puede sustituir la lista en caliente (Configuración › Fuentes:
/// activar, cambiar el dominio, añadir un sitio Madara); quien ya tenía una fuente la sigue usando hasta terminar.
/// </summary>
public sealed class SourceRegistry(IEnumerable<IMangaSource> sources)
{
    private volatile List<IMangaSource> _sources = sources.ToList();

    public IReadOnlyList<IMangaSource> All => _sources;

    /// <summary>Fuentes desactivadas en la configuración (para explicar por qué no se reconoce su URL).</summary>
    public IReadOnlyList<SourceDescriptor> Disabled { get; private set; } = [];

    public void Set(IEnumerable<IMangaSource> sources, IEnumerable<SourceDescriptor>? disabled = null)
    {
        _sources = sources.ToList();
        Disabled = disabled?.ToList() ?? [];
    }

    public IMangaSource? Find(string id) => _sources.FirstOrDefault(s => s.Descriptor.Id == id);

    /// <summary>La fuente y el tipo de la URL, o null si ninguna fuente la reconoce.</summary>
    public (IMangaSource Source, UrlKind Kind)? Detect(string url)
    {
        foreach (var s in _sources)
        {
            if (s.Recognize(url) is { } kind) return (s, kind);
        }
        return null;
    }

    /// <summary>¿La URL es de algún dominio de las fuentes, aunque no sea una ficha ni un capítulo?</summary>
    public IMangaSource? OwnerOfDomain(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u)) return null;
        var host = u.Host.ToLowerInvariant();
        return _sources.FirstOrDefault(s => host == s.Descriptor.Domain || host.EndsWith("." + s.Descriptor.Domain, StringComparison.Ordinal));
    }

    /// <summary>La fuente desactivada a la que pertenece el dominio de la URL, o null.</summary>
    public SourceDescriptor? DisabledOwnerOf(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u)) return null;
        var host = u.Host.ToLowerInvariant();
        return Disabled.FirstOrDefault(d => host == d.Domain || host.EndsWith("." + d.Domain, StringComparison.Ordinal));
    }
}