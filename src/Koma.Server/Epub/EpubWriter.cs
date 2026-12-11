using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace Koma.Server.Epub;

/// <summary>Datos del libro para el OPF.</summary>
/// <param name="Identifier">urn:uuid estable (el mismo tomo exportado otra vez sustituye al anterior en el lector).</param>
/// <param name="ScreenWidth">Resolución de la pantalla de destino (0: la de la primera página).</param>
public sealed record EpubBook(string Title, string Identifier, string? Series = null, int? SeriesIndex = null, string? Authors = null, string? Description = null,
    IReadOnlyList<string>? Subjects = null, bool RightToLeft = false, int ScreenWidth = 0, int ScreenHeight = 0);

/// <summary>
/// EPUB 3 de imágenes con diseño fijo (pre-paginated): una página XHTML por imagen, portada, índice (nav y NCX para los
/// lectores antiguos) y los metadatos que usan Kindle (Send to Kindle) y Kobo para cómics. Las páginas se escriben según
/// llegan (el libro entero no está nunca en memoria). El primer archivo es «mimetype» sin comprimir, como pide la norma.
/// </summary>
public sealed class EpubWriter : IDisposable
{
    public const string MimeType = "application/epub+zip";
    private const string XhtmlNs = "http://www.w3.org/1999/xhtml";
    private const string OpsNs = "http://www.idpf.org/2007/ops";

    private readonly ZipArchive _zip;
    private readonly List<(int Width, int Height)> _pages = [];
    private readonly List<(string Title, int Page)> _toc = [];
    private bool _finished;

    public EpubWriter(Stream output)
    {
        _zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        using (var s = _zip.CreateEntry("mimetype", CompressionLevel.NoCompression).Open()) s.Write(Encoding.ASCII.GetBytes(MimeType));
        WriteText("META-INF/container.xml", """
            <?xml version="1.0" encoding="UTF-8"?>
            <container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container">
              <rootfiles>
                <rootfile full-path="OEBPS/content.opf" media-type="application/oebps-package+xml"/>
              </rootfiles>
            </container>
            """);
    }

    public int PageCount => _pages.Count;

    /// <summary>Empieza un capítulo: la siguiente página será su entrada en el índice.</summary>
    public void Chapter(string title) => _toc.Add((title, _pages.Count + 1));

    /// <summary>Añade una página (JPEG) y su XHTML con la ventana del tamaño de la imagen.</summary>
    public void AddPage(byte[] jpeg, int width, int height)
    {
        var n = _pages.Count + 1;
        var name = PageName(n);
        using (var s = _zip.CreateEntry($"OEBPS/Images/{name}.jpg", CompressionLevel.NoCompression).Open()) s.Write(jpeg);
        _pages.Add((width, height));
        WriteXml($"OEBPS/Text/{name}.xhtml", x =>
        {
            x.WriteDocType("html", null, null, null);
            x.WriteStartElement("html", XhtmlNs);
            x.WriteAttributeString("xmlns", "epub", null, OpsNs);
            x.WriteAttributeString("xml", "lang", null, "es");
            x.WriteStartElement("head", XhtmlNs);
            x.WriteStartElement("meta", XhtmlNs);
            x.WriteAttributeString("charset", "UTF-8");
            x.WriteEndElement();
            x.WriteElementString("title", XhtmlNs, $"Página {n}");
            x.WriteStartElement("meta", XhtmlNs);
            x.WriteAttributeString("name", "viewport");
            x.WriteAttributeString("content", $"width={width}, height={height}");
            x.WriteEndElement();
            x.WriteStartElement("link", XhtmlNs);
            x.WriteAttributeString("href", "../Styles/style.css");
            x.WriteAttributeString("type", "text/css");
            x.WriteAttributeString("rel", "stylesheet");
            x.WriteEndElement();
            x.WriteEndElement();
            x.WriteStartElement("body", XhtmlNs);
            x.WriteStartElement("div", XhtmlNs);
            x.WriteAttributeString("class", "page");
            x.WriteStartElement("img", XhtmlNs);
            x.WriteAttributeString("src", $"../Images/{name}.jpg");
            x.WriteAttributeString("alt", $"Página {n}");
            x.WriteAttributeString("width", width.ToString(CultureInfo.InvariantCulture));
            x.WriteAttributeString("height", height.ToString(CultureInfo.InvariantCulture));
            x.WriteEndElement();
            x.WriteEndElement();
            x.WriteEndElement();
            x.WriteEndElement();
        });
    }

    /// <summary>Hoja de estilos, índice (nav.xhtml y toc.ncx) y paquete (content.opf). La portada es la primera página.</summary>
    public void Finish(EpubBook book, DateTime modifiedUtc)
    {
        if (_pages.Count == 0) throw new InvalidOperationException("El EPUB no tiene páginas.");
        if (_finished) return;
        _finished = true;
        var toc = _toc.Count > 0 ? _toc : [(book.Title, 1)];
        var (sw, sh) = book.ScreenWidth > 0 && book.ScreenHeight > 0 ? (book.ScreenWidth, book.ScreenHeight) : _pages[0];
        WriteText("OEBPS/Styles/style.css", """
            @page { margin: 0; }
            html, body { margin: 0; padding: 0; width: 100%; height: 100%; background: #fff; }
            div.page { width: 100%; height: 100%; margin: 0; padding: 0; text-align: center; }
            div.page img { width: 100%; height: 100%; margin: 0; padding: 0; object-fit: contain; display: block; }
            """);

        WriteXml("OEBPS/nav.xhtml", x =>
        {
            x.WriteDocType("html", null, null, null);
            x.WriteStartElement("html", XhtmlNs);
            x.WriteAttributeString("xmlns", "epub", null, OpsNs);
            x.WriteAttributeString("xml", "lang", null, "es");
            x.WriteStartElement("head", XhtmlNs);
            x.WriteElementString("title", XhtmlNs, book.Title);
            x.WriteEndElement();
            x.WriteStartElement("body", XhtmlNs);
            x.WriteStartElement("nav", XhtmlNs);
            x.WriteAttributeString("type", OpsNs, "toc");
            x.WriteAttributeString("id", "toc");
            x.WriteElementString("h1", XhtmlNs, "Índice");
            x.WriteStartElement("ol", XhtmlNs);
            foreach (var (title, page) in toc)
            {
                x.WriteStartElement("li", XhtmlNs);
                x.WriteStartElement("a", XhtmlNs);
                x.WriteAttributeString("href", $"Text/{PageName(page)}.xhtml");
                x.WriteString(title);
                x.WriteEndElement();
                x.WriteEndElement();
            }
            x.WriteEndElement();
            x.WriteEndElement();
            x.WriteStartElement("nav", XhtmlNs);
            x.WriteAttributeString("type", OpsNs, "landmarks");
            x.WriteAttributeString("id", "landmarks");
            x.WriteAttributeString("hidden", "hidden");
            x.WriteStartElement("ol", XhtmlNs);
            foreach (var (type, title) in new[] { ("cover", "Portada"), ("bodymatter", "Comienzo") })
            {
                x.WriteStartElement("li", XhtmlNs);
                x.WriteStartElement("a", XhtmlNs);
                x.WriteAttributeString("type", OpsNs, type);
                x.WriteAttributeString("href", $"Text/{PageName(1)}.xhtml");
                x.WriteString(title);
                x.WriteEndElement();
                x.WriteEndElement();
            }
            x.WriteEndElement();
            x.WriteEndElement();
            x.WriteEndElement();
            x.WriteEndElement();
        });

        WriteXml("OEBPS/toc.ncx", x =>
        {
            const string ncx = "http://www.daisy.org/z3986/2005/ncx/";
            x.WriteStartElement("ncx", ncx);
            x.WriteAttributeString("version", "2005-1");
            x.WriteStartElement("head", ncx);
            foreach (var (name, content) in new[] { ("dtb:uid", book.Identifier), ("dtb:depth", "1"), ("dtb:totalPageCount", "0"), ("dtb:maxPageNumber", "0") })
            {
                x.WriteStartElement("meta", ncx);
                x.WriteAttributeString("name", name);
                x.WriteAttributeString("content", content);
                x.WriteEndElement();
            }
            x.WriteEndElement();
            x.WriteStartElement("docTitle", ncx);
            x.WriteElementString("text", ncx, book.Title);
            x.WriteEndElement();
            x.WriteStartElement("navMap", ncx);
            var order = 0;
            foreach (var (title, page) in toc)
            {
                order++;
                x.WriteStartElement("navPoint", ncx);
                x.WriteAttributeString("id", $"nav{order}");
                x.WriteAttributeString("playOrder", order.ToString(CultureInfo.InvariantCulture));
                x.WriteStartElement("navLabel", ncx);
                x.WriteElementString("text", ncx, title);
                x.WriteEndElement();
                x.WriteStartElement("content", ncx);
                x.WriteAttributeString("src", $"Text/{PageName(page)}.xhtml");
                x.WriteEndElement();
                x.WriteEndElement();
            }
            x.WriteEndElement();
            x.WriteEndElement();
        });

        WriteXml("OEBPS/content.opf", x =>
        {
            const string opf = "http://www.idpf.org/2007/opf";
            const string dc = "http://purl.org/dc/elements/1.1/";
            x.WriteStartElement("package", opf);
            x.WriteAttributeString("version", "3.0");
            x.WriteAttributeString("unique-identifier", "bookid");
            x.WriteAttributeString("prefix", "rendition: http://www.idpf.org/vocab/rendition/#");
            x.WriteAttributeString("xml", "lang", null, "es");
            x.WriteStartElement("metadata", opf);
            x.WriteAttributeString("xmlns", "dc", null, dc);
            x.WriteStartElement("identifier", dc);
            x.WriteAttributeString("id", "bookid");
            x.WriteString(book.Identifier);
            x.WriteEndElement();
            x.WriteElementString("title", dc, book.Title);
            x.WriteElementString("language", dc, "es");
            if (!string.IsNullOrWhiteSpace(book.Authors)) x.WriteElementString("creator", dc, book.Authors);
            x.WriteElementString("publisher", dc, "Koma");
            if (!string.IsNullOrWhiteSpace(book.Description)) x.WriteElementString("description", dc, book.Description);
            foreach (var subject in book.Subjects ?? []) x.WriteElementString("subject", dc, subject);
            Meta(x, "dcterms:modified", modifiedUtc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
            if (!string.IsNullOrWhiteSpace(book.Series))
            {
                Meta(x, "belongs-to-collection", book.Series, "collection");
                Meta(x, "collection-type", "series", refines: "#collection");
                if (book.SeriesIndex is { } i) Meta(x, "group-position", i.ToString(CultureInfo.InvariantCulture), refines: "#collection");
            }
            Meta(x, "rendition:layout", "pre-paginated");
            Meta(x, "rendition:orientation", "portrait");
            Meta(x, "rendition:spread", "none");
            // Metadatos de Kindle y de la serie para Kobo y otros lectores de EPUB.
            OldMeta(x, "cover", "img-0001");
            OldMeta(x, "fixed-layout", "true");
            OldMeta(x, "book-type", "comic");
            OldMeta(x, "original-resolution", $"{sw}x{sh}");
            OldMeta(x, "orientation-lock", "portrait");
            OldMeta(x, "region-mag", "false");
            if (book.RightToLeft) OldMeta(x, "primary-writing-mode", "horizontal-rl");
            if (!string.IsNullOrWhiteSpace(book.Series))
            {
                OldMeta(x, "calibre:series", book.Series);
                if (book.SeriesIndex is { } i) OldMeta(x, "calibre:series_index", i.ToString(CultureInfo.InvariantCulture));
            }
            x.WriteEndElement();

            x.WriteStartElement("manifest", opf);
            Item(x, "nav", "nav.xhtml", "application/xhtml+xml", "nav");
            Item(x, "ncx", "toc.ncx", "application/x-dtbncx+xml");
            Item(x, "css", "Styles/style.css", "text/css");
            for (var n = 1; n <= _pages.Count; n++)
            {
                Item(x, $"img-{n:0000}", $"Images/{PageName(n)}.jpg", "image/jpeg", n == 1 ? "cover-image" : null);
                Item(x, $"page-{n:0000}", $"Text/{PageName(n)}.xhtml", "application/xhtml+xml");
            }
            x.WriteEndElement();

            x.WriteStartElement("spine", opf);
            x.WriteAttributeString("toc", "ncx");
            x.WriteAttributeString("page-progression-direction", book.RightToLeft ? "rtl" : "ltr");
            for (var n = 1; n <= _pages.Count; n++)
            {
                x.WriteStartElement("itemref", opf);
                x.WriteAttributeString("idref", $"page-{n:0000}");
                x.WriteEndElement();
            }
            x.WriteEndElement();
            x.WriteEndElement();
        });
    }

    internal static string PageName(int n) => "p" + n.ToString("0000", CultureInfo.InvariantCulture);

    private static void Meta(XmlWriter x, string property, string value, string? id = null, string? refines = null)
    {
        x.WriteStartElement("meta", "http://www.idpf.org/2007/opf");
        if (refines is not null) x.WriteAttributeString("refines", refines);
        x.WriteAttributeString("property", property);
        if (id is not null) x.WriteAttributeString("id", id);
        x.WriteString(value);
        x.WriteEndElement();
    }

    private static void OldMeta(XmlWriter x, string name, string content)
    {
        x.WriteStartElement("meta", "http://www.idpf.org/2007/opf");
        x.WriteAttributeString("name", name);
        x.WriteAttributeString("content", content);
        x.WriteEndElement();
    }

    private static void Item(XmlWriter x, string id, string href, string type, string? properties = null)
    {
        x.WriteStartElement("item", "http://www.idpf.org/2007/opf");
        x.WriteAttributeString("id", id);
        x.WriteAttributeString("href", href);
        x.WriteAttributeString("media-type", type);
        if (properties is not null) x.WriteAttributeString("properties", properties);
        x.WriteEndElement();
    }

    private void WriteText(string name, string text)
    {
        using var w = new StreamWriter(_zip.CreateEntry(name, CompressionLevel.Optimal).Open(), new UTF8Encoding(false));
        w.Write(text.ReplaceLineEndings("\n"));
    }

    private void WriteXml(string name, Action<XmlWriter> body)
    {
        using var s = _zip.CreateEntry(name, CompressionLevel.Optimal).Open();
        using var x = XmlWriter.Create(s, new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = true });
        x.WriteStartDocument();
        body(x);
        x.WriteEndDocument();
    }

    public void Dispose() => _zip.Dispose();
}
