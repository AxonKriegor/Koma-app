using System.Globalization;
using System.Text;
using System.Xml;
using Koma.Server.Library;

namespace Koma.Server;

/// <summary>
/// Catálogo OPDS 1.2 (Atom) con OPDS-PSE 1.1 (páginas por streaming) y búsqueda OpenSearch. Solo enlaces por id: ninguna
/// URL lleva rutas de archivos. Las direcciones son relativas al servidor («/opds/…»).
/// </summary>
public static class OpdsFeeds
{
    public const string AtomNs = "http://www.w3.org/2005/Atom";
    public const string OpdsNs = "http://opds-spec.org/2010/catalog";
    public const string PseNs = "http://vaemendis.net/opds-pse/ns";
    public const string OpenSearchNs = "http://a9.com/-/spec/opensearch/1.1/";
    public const string DcNs = "http://purl.org/dc/terms/";

    public const string NavigationType = "application/atom+xml;profile=opds-catalog;kind=navigation";
    public const string AcquisitionType = "application/atom+xml;profile=opds-catalog;kind=acquisition";
    public const string OpenSearchType = "application/opensearchdescription+xml";
    public const string CbzType = "application/vnd.comicbook+zip";
    public const string AcquisitionRel = "http://opds-spec.org/acquisition";
    public const string ImageRel = "http://opds-spec.org/image";
    public const string ThumbnailRel = "http://opds-spec.org/image/thumbnail";
    public const string PseRel = "http://vaemendis.net/opds-pse/stream";
    public const int PageSize = 50;

    /// <summary>Raíz: seguir leyendo, Mis series, Listas, etiquetas y últimas descargas.</summary>
    public static byte[] Root(DateTime updated, int tags)
    {
        using var w = new FeedWriter("urn:koma:root", "Koma", "/opds", NavigationType, updated);
        w.Nav("urn:koma:continue", "Seguir leyendo", "/opds/continue", AcquisitionType, "Por donde lo dejaste, en el móvil o en el PC.", updated);
        w.Nav("urn:koma:library", "Biblioteca", "/opds/library", NavigationType, "Todas las series de la carpeta de mangas.", updated);
        w.Nav("urn:koma:ready", "Listas", "/opds/ready", NavigationType, "Las series que pasaste a Listas.", updated);
        if (tags > 0) w.Nav("urn:koma:tags", "Etiquetas", "/opds/tags", NavigationType, $"{tags} {(tags == 1 ? "etiqueta" : "etiquetas")}.", updated);
        w.Nav("urn:koma:latest", "Últimas descargas", "/opds/latest", AcquisitionType, "Los capítulos que llegaron al disco hace poco.", updated);
        return w.Finish();
    }

    /// <summary>Lista de series (navegación), paginada de <see cref="PageSize"/> en <see cref="PageSize"/>.</summary>
    public static byte[] SeriesList(string id, string title, string path, IReadOnlyList<ShareSeries> series, int page, DateTime updated)
    {
        var pages = Math.Max(1, (series.Count + PageSize - 1) / PageSize);
        page = Math.Clamp(page, 1, pages);
        var self = PageHref(path, page);
        using var w = new FeedWriter(id, title, self, NavigationType, updated);
        w.TotalResults(series.Count, PageSize, (page - 1) * PageSize + 1);
        if (page > 1)
        {
            w.Link("first", PageHref(path, 1), NavigationType);
            w.Link("previous", PageHref(path, page - 1), NavigationType);
        }
        if (page < pages)
        {
            w.Link("next", PageHref(path, page + 1), NavigationType);
            w.Link("last", PageHref(path, pages), NavigationType);
        }
        foreach (var s in series.Skip((page - 1) * PageSize).Take(PageSize)) w.Series(s);
        return w.Finish();
    }

    public static byte[] Tags(IReadOnlyList<ShareTag> tags, DateTime updated)
    {
        using var w = new FeedWriter("urn:koma:tags", "Etiquetas", "/opds/tags", NavigationType, updated);
        foreach (var t in tags)
            w.Nav($"urn:koma:tag:{t.Id}", t.Name, $"/opds/tag/{t.Id}", NavigationType, $"{t.Series} {(t.Series == 1 ? "serie" : "series")}", updated);
        return w.Finish();
    }

    /// <summary>Una serie: sus capítulos del disco en orden de lectura, con descarga del CBZ y páginas por streaming.</summary>
    public static byte[] Series(ShareSeriesDetail detail)
    {
        var s = detail.Series;
        using var w = new FeedWriter($"urn:koma:series:{s.Id}", s.Title, $"/opds/series/{s.Id}", AcquisitionType, s.Updated);
        w.Link(ImageRel, $"/cover/{s.Id}", "image/jpeg");
        w.Link(ThumbnailRel, $"/cover/{s.Id}", "image/jpeg");
        foreach (var c in detail.Chapters) w.Chapter(c, null, s.Authors);
        return w.Finish();
    }

    /// <summary>Lista de capítulos sueltos (últimas descargas, seguir leyendo): el título lleva la serie.</summary>
    public static byte[] Chapters(string id, string title, string self, IReadOnlyList<ShareChapter> chapters, DateTime updated, IReadOnlyDictionary<int, string>? notes = null)
    {
        using var w = new FeedWriter(id, title, self, AcquisitionType, updated);
        foreach (var c in chapters) w.Chapter(c, notes?.GetValueOrDefault(c.Id), null, withSeries: true);
        return w.Finish();
    }

    /// <summary>Descripción OpenSearch (la plantilla lleva la dirección completa con la que se llegó al servidor).</summary>
    public static byte[] OpenSearch(string origin)
    {
        var settings = new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = true };
        using var ms = new MemoryStream();
        using (var x = XmlWriter.Create(ms, settings))
        {
            x.WriteStartDocument();
            x.WriteStartElement("OpenSearchDescription", OpenSearchNs);
            x.WriteElementString("ShortName", OpenSearchNs, "Koma");
            x.WriteElementString("Description", OpenSearchNs, "Buscar series en Koma");
            x.WriteElementString("InputEncoding", OpenSearchNs, "UTF-8");
            x.WriteElementString("OutputEncoding", OpenSearchNs, "UTF-8");
            x.WriteStartElement("Url", OpenSearchNs);
            x.WriteAttributeString("type", NavigationType);
            x.WriteAttributeString("template", origin + "/opds/search?q={searchTerms}");
            x.WriteEndElement();
            x.WriteEndElement();
        }
        return ms.ToArray();
    }

    private static string PageHref(string path, int page) => page <= 1 ? path : $"{path}{(path.Contains('?') ? '&' : '?')}page={page}";

    internal static string Iso(DateTime utc) => DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>Texto del estado de lectura de un capítulo («leído», «pág. 4 de 20»…).</summary>
    public static string ReadText(ShareChapter c) => ShareText.ReadText(c);

    /// <summary>Escritor de un feed Atom con los espacios de nombres de OPDS.</summary>
    private sealed class FeedWriter : IDisposable
    {
        private readonly MemoryStream _ms = new();
        private readonly XmlWriter _x;

        public FeedWriter(string id, string title, string self, string type, DateTime updated)
        {
            _x = XmlWriter.Create(_ms, new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = true });
            _x.WriteStartDocument();
            _x.WriteStartElement("feed", AtomNs);
            _x.WriteAttributeString("xmlns", "opds", null, OpdsNs);
            _x.WriteAttributeString("xmlns", "pse", null, PseNs);
            _x.WriteAttributeString("xmlns", "opensearch", null, OpenSearchNs);
            _x.WriteAttributeString("xmlns", "dcterms", null, DcNs);
            _x.WriteElementString("id", AtomNs, id);
            _x.WriteElementString("title", AtomNs, title);
            _x.WriteElementString("updated", AtomNs, Iso(updated));
            _x.WriteStartElement("author", AtomNs);
            _x.WriteElementString("name", AtomNs, "Koma");
            _x.WriteEndElement();
            Link("self", self, type);
            Link("start", "/opds", NavigationType);
            Link("up", "/opds", NavigationType);
            Link("search", "/opds/search.xml", OpenSearchType, "Buscar");
            Link("search", "/opds/search?q={searchTerms}", NavigationType, "Buscar");
        }

        public void TotalResults(int total, int perPage, int start)
        {
            _x.WriteElementString("totalResults", OpenSearchNs, total.ToString(CultureInfo.InvariantCulture));
            _x.WriteElementString("itemsPerPage", OpenSearchNs, perPage.ToString(CultureInfo.InvariantCulture));
            _x.WriteElementString("startIndex", OpenSearchNs, start.ToString(CultureInfo.InvariantCulture));
        }

        public void Link(string rel, string href, string type, string? title = null)
        {
            _x.WriteStartElement("link", AtomNs);
            _x.WriteAttributeString("rel", rel);
            _x.WriteAttributeString("href", href);
            _x.WriteAttributeString("type", type);
            if (title is not null) _x.WriteAttributeString("title", title);
            _x.WriteEndElement();
        }

        public void Nav(string id, string title, string href, string type, string content, DateTime updated)
        {
            _x.WriteStartElement("entry", AtomNs);
            _x.WriteElementString("title", AtomNs, title);
            _x.WriteElementString("id", AtomNs, id);
            _x.WriteElementString("updated", AtomNs, Iso(updated));
            Content(content);
            Link("subsection", href, type);
            _x.WriteEndElement();
        }

        public void Series(ShareSeries s)
        {
            _x.WriteStartElement("entry", AtomNs);
            _x.WriteElementString("title", AtomNs, s.Title);
            _x.WriteElementString("id", AtomNs, $"urn:koma:series:{s.Id}");
            _x.WriteElementString("updated", AtomNs, Iso(s.Updated));
            Author(s.Authors);
            var text = $"{s.Chapters} {(s.Chapters == 1 ? "capítulo" : "capítulos")}" + (s.LastRead is { } lr ? $" · último leído: {lr}" : "");
            Content(string.IsNullOrWhiteSpace(s.Synopsis) ? text : text + "\n\n" + s.Synopsis);
            Link("subsection", $"/opds/series/{s.Id}", AcquisitionType);
            Link(ImageRel, $"/cover/{s.Id}", "image/jpeg");
            Link(ThumbnailRel, $"/cover/{s.Id}", "image/jpeg");
            _x.WriteEndElement();
        }

        public void Chapter(ShareChapter c, string? note, string? authors, bool withSeries = false)
        {
            _x.WriteStartElement("entry", AtomNs);
            var title = c.Label + (string.IsNullOrWhiteSpace(c.Title) ? "" : " · " + c.Title);
            _x.WriteElementString("title", AtomNs, withSeries ? $"{c.SeriesTitle} · {title}" : title);
            _x.WriteElementString("id", AtomNs, $"urn:koma:chapter:{c.Id}");
            _x.WriteElementString("updated", AtomNs, Iso(c.Modified));
            Author(authors ?? c.SeriesTitle);
            _x.WriteElementString("language", DcNs, "es");
            Content(string.Join(" · ", new[] { note, $"{c.Pages} {(c.Pages == 1 ? "página" : "páginas")}", ReadText(c) }.Where(x => !string.IsNullOrEmpty(x))));
            Link(ImageRel, $"/thumb/{c.Id}", "image/jpeg");
            Link(ThumbnailRel, $"/thumb/{c.Id}", "image/jpeg");
            Link(AcquisitionRel, $"/opds/chapter/{c.Id}/cbz", CbzType, "Descargar CBZ");
            // OPDS-PSE: {pageNumber} empieza en 0; {maxWidth} lo pone la app según su pantalla.
            _x.WriteStartElement("link", AtomNs);
            _x.WriteAttributeString("rel", PseRel);
            _x.WriteAttributeString("type", "image/jpeg");
            _x.WriteAttributeString("href", $"/opds/chapter/{c.Id}/page/{{pageNumber}}?width={{maxWidth}}");
            _x.WriteAttributeString("count", PseNs, c.Pages.ToString(CultureInfo.InvariantCulture));
            if (c.ReadPage is { } p && c.ViewedAt is { } at)
            {
                _x.WriteAttributeString("lastRead", PseNs, Math.Clamp(p - 1, 0, Math.Max(0, c.Pages - 1)).ToString(CultureInfo.InvariantCulture));
                _x.WriteAttributeString("lastReadDate", PseNs, Iso(at));
            }
            _x.WriteEndElement();
            _x.WriteEndElement();
        }

        private void Author(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            _x.WriteStartElement("author", AtomNs);
            _x.WriteElementString("name", AtomNs, name);
            _x.WriteEndElement();
        }

        private void Content(string text)
        {
            _x.WriteStartElement("content", AtomNs);
            _x.WriteAttributeString("type", "text");
            _x.WriteString(text);
            _x.WriteEndElement();
        }

        public byte[] Finish()
        {
            _x.WriteEndElement();
            _x.WriteEndDocument();
            _x.Flush();
            return _ms.ToArray();
        }

        public void Dispose()
        {
            _x.Dispose();
            _ms.Dispose();
        }
    }
}
