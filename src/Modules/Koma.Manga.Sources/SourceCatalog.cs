namespace Koma.Manga.Sources;

public enum SourceFamily { Api, Html, Madara }

/// <summary>Descripción fija de una fuente integrada (ver docs/fuentes.md).</summary>
public sealed record SourceDescriptor(
    string Id,
    string Name,
    string Domain,
    SourceFamily Family,
    string Languages,
    string Rate,
    string Images,
    IReadOnlyList<string> Features);

/// <summary>Fuentes de la versión 1. Los sitios Madara añadidos por el usuario se guardan aparte.</summary>
public static class SourceCatalog
{
    public const string ZonaTmo = "zonatmo";
    public const string MangaDex = "mangadex";
    public const string ManhwaWeb = "manhwaweb";
    public const string Olympus = "olympus";
    public const string MangaOni = "mangaoni";
    public const string VisorManga = "visormanga";
    public const string LectorManga = "lectormanga";
    public const string LeerCapitulo = "leercapitulo";
    public const string AnimeBbg = "animebbg";
    public const string VisorJpg = "visorjpg";
    /// <summary>Prefijo de los sitios WordPress Madara («madara:3»).</summary>
    public const string MadaraPrefix = "madara:";

    public static IReadOnlyList<SourceDescriptor> BuiltIn { get; } =
    [
        new(ZonaTmo, "ZonaTMO", "zonatmo.org", SourceFamily.Html, "Español", "4 peticiones/s", "img*.zonatmo.org", ["Catálogo", "Índice completo", "Novedades"]),
        new(MangaDex, "MangaDex", "mangadex.org", SourceFamily.Api, "es-la y es", "5 peticiones/s · 40 servidores de imágenes/min", "uploads.mangadex.org (servidor oficial)", ["Catálogo", "Novedades"]),
        new(ManhwaWeb, "ManhwaWeb", "manhwaweb.com", SourceFamily.Api, "Español", "4 peticiones/s", "img2mw.xyz · cabecera Referer del sitio", ["Catálogo", "Novedades"]),
        new(Olympus, "Olympus Scans", "olympusxyz.com", SourceFamily.Html, "Español", "2 peticiones/s", "media.imagesolymp.xyz", ["Catálogo", "Novedades"]),
        new(MangaOni, "MangaOni", "manga-oni.com", SourceFamily.Html, "Español", "2 peticiones/s", "Servidor propio del sitio", ["Catálogo"]),
        new(VisorManga, "VisorManga", "visormanga.com", SourceFamily.Html, "Español", "2 peticiones/s", "v2.imgvtmo.com", ["Catálogo", "Novedades"]),
        new(LectorManga, "LectorManga", "lector-mangas.lat", SourceFamily.Html, "Español", "2 peticiones/s", "media.ikigaicomics.lat", ["Catálogo", "Novedades"]),
        new(LeerCapitulo, "LeerCapitulo", "leercapitulo.co", SourceFamily.Html, "Español", "2 peticiones/s", "Servidores que cambian en cada capítulo", ["Catálogo", "Novedades"]),
        new(AnimeBbg, "AnimeBBG", "animebbg.net", SourceFamily.Html, "Español", "2 peticiones/s", "*.animebbg.net", ["Catálogo", "Novedades"]),
        new(VisorJpg, "VisorJPG", "visorjpg.lat", SourceFamily.Api, "Español", "2 peticiones/s", "media.lectorjpg.com", ["Catálogo", "Novedades"]),
    ];

    public static SourceDescriptor? Find(string id) => BuiltIn.FirstOrDefault(s => s.Id == id);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Names = new(StringComparer.Ordinal);

    /// <summary>Nombre de un sitio Madara añadido por el usuario (lo registra la fábrica de fuentes).</summary>
    public static void RegisterName(string id, string name) => Names[id] = name;

    /// <summary>Nombre para mostrar de una fuente (integrada o sitio Madara); el id si no se conoce.</summary>
    public static string NameOf(string? id) => id is null ? "—" : Find(id)?.Name ?? Names.GetValueOrDefault(id) ?? id;
}