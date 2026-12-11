using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Koma.Core.Naming;

namespace Koma.Cbz;

/// <summary>
/// Los datos de un CBZ que leen los lectores de cómics (ComicInfo.xml): serie, número, tomo,
/// autores… Vacío = sin ese dato. <see cref="Manga"/>: «Yes», «YesAndRightToLeft» (se lee de derecha a izquierda), «No».
/// </summary>
/// <remarks>
/// Incluye los datos que se escriben en los capítulos descargados y que el editor no muestra
/// (<see cref="Translator"/> = el scan, <see cref="Month"/>, <see cref="Day"/>, <see cref="ScanInformation"/>). Esos
/// cuatro se leen y se escriben, pero no están en <see cref="Fields"/> (los del editor): editar un CBZ no los borra.
/// </remarks>
public sealed record ComicMetadata
{
    public string Series { get; init; } = "";
    public string Title { get; init; } = "";
    public string Number { get; init; } = "";
    public string Volume { get; init; } = "";
    public string Year { get; init; } = "";
    public string Writer { get; init; } = "";
    public string Penciller { get; init; } = "";
    public string Publisher { get; init; } = "";
    public string Genre { get; init; } = "";
    public string Tags { get; init; } = "";
    public string LanguageISO { get; init; } = "";
    public string Manga { get; init; } = "";
    public string Web { get; init; } = "";
    public string Summary { get; init; } = "";
    public string Translator { get; init; } = "";
    public string Month { get; init; } = "";
    public string Day { get; init; } = "";
    public string ScanInformation { get; init; } = "";

    /// <summary>Los elementos de ComicInfo.xml que se editan en el Compresor (los demás que traiga el archivo se conservan).</summary>
    public static readonly IReadOnlyList<string> Fields =
        ["Title", "Series", "Number", "Volume", "Summary", "Year", "Writer", "Penciller", "Publisher", "Genre", "Tags", "Web", "LanguageISO", "Manga"];

    /// <summary>Los que valen para toda una serie (no el título, el número ni el tomo de cada CBZ).</summary>
    public static readonly IReadOnlyList<string> SeriesFields =
        ["Series", "Summary", "Year", "Writer", "Penciller", "Publisher", "Genre", "Tags", "Web", "LanguageISO", "Manga"];

    /// <summary>Todos los que se leen: <see cref="Fields"/> y los que agrega un capítulo descargado.</summary>
    public static readonly IReadOnlyList<string> AllFields = [.. Fields, "Translator", "Month", "Day", "ScanInformation"];

    public string Get(string field) => field switch
    {
        "Series" => Series, "Title" => Title, "Number" => Number, "Volume" => Volume, "Year" => Year, "Writer" => Writer,
        "Penciller" => Penciller, "Publisher" => Publisher, "Genre" => Genre, "Tags" => Tags, "LanguageISO" => LanguageISO,
        "Manga" => Manga, "Web" => Web, "Summary" => Summary, "Translator" => Translator, "Month" => Month, "Day" => Day,
        "ScanInformation" => ScanInformation,
        _ => throw new ArgumentOutOfRangeException(nameof(field)),
    };

    public ComicMetadata With(string field, string? value)
    {
        value = (value ?? "").Trim();
        return field switch
        {
            "Series" => this with { Series = value }, "Title" => this with { Title = value }, "Number" => this with { Number = value },
            "Volume" => this with { Volume = value }, "Year" => this with { Year = value }, "Writer" => this with { Writer = value },
            "Penciller" => this with { Penciller = value }, "Publisher" => this with { Publisher = value }, "Genre" => this with { Genre = value },
            "Tags" => this with { Tags = value }, "LanguageISO" => this with { LanguageISO = value }, "Manga" => this with { Manga = value },
            "Web" => this with { Web = value }, "Summary" => this with { Summary = value }, "Translator" => this with { Translator = value },
            "Month" => this with { Month = value }, "Day" => this with { Day = value }, "ScanInformation" => this with { ScanInformation = value },
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };
    }

    public bool IsEmpty => AllFields.All(f => Get(f).Length == 0);

    /// <summary>Se lee de derecha a izquierda (manga japonés).</summary>
    public bool RightToLeft => Manga.Equals("YesAndRightToLeft", StringComparison.OrdinalIgnoreCase);

    /// <summary>Lo que falta aquí, tomado de <paramref name="other"/> (lo que ya hay no se toca).</summary>
    public ComicMetadata FillFrom(ComicMetadata other) =>
        AllFields.Aggregate(this, (m, f) => m.Get(f).Length == 0 && other.Get(f).Length > 0 ? m.With(f, other.Get(f)) : m);

    /// <summary>Qué tiene que no sea válido (el año y el tomo son números), o null.</summary>
    public string? Problem()
    {
        if (Year.Length > 0 && !(int.TryParse(Year, out var y) && y is >= 1800 and <= 2200)) return "El año tiene que ser un número como 2021.";
        if (Month.Length > 0 && !(int.TryParse(Month, out var mo) && mo is >= 1 and <= 12)) return "El mes tiene que ser un número del 1 al 12.";
        if (Day.Length > 0 && !(int.TryParse(Day, out var d) && d is >= 1 and <= 31)) return "El día tiene que ser un número del 1 al 31.";
        if (Volume.Length > 0 && !int.TryParse(Volume, out _)) return "El tomo tiene que ser un número entero.";
        if (Number.Length > 50 || AllFields.Any(f => Get(f).Length > 4000)) return "Hay un dato demasiado largo.";
        return null;
    }
}

/// <summary>Una página para la lista &lt;Pages&gt; de ComicInfo.xml.</summary>
/// <param name="Deleted">Está en el ZIP pero el usuario la quitó (chapter.json → excludedPages): Type="Deleted".</param>
public readonly record struct ComicPage(long Size, bool Deleted = false);

/// <summary>
/// ComicInfo.xml (esquema Anansi 2.0) con la lista de páginas y la primera marcada como portada
/// (Type="FrontCover"), que es lo que leen los lectores de cómics para elegirla. Si el archivo
/// ya traía uno, se conservan sus datos (serie, número, autores…) y los elementos que no se conocen aquí, en el orden del
/// esquema, y solo se rehacen las páginas.
/// </summary>
/// <remarks>
/// La lectura y la escritura respetan el orden y conservan lo desconocido; los datos de un capítulo salen de su
/// chapter.json (<see cref="FromManifest"/>), que también lleva &lt;Pages&gt;. Los datos deducidos de los nombres vienen de
/// <see cref="MangaNameParser"/> (Koma.Core).
/// </remarks>
public static partial class ComicInfo
{
    public const string FileName = "ComicInfo.xml";

    /// <summary>Orden de los elementos en el esquema (algunos lectores lo esperan así).</summary>
    private static readonly string[] Order =
    [
        "Title", "Series", "Number", "Count", "Volume", "AlternateSeries", "AlternateNumber", "AlternateCount", "Summary", "Notes", "Year", "Month",
        "Day", "Writer", "Penciller", "Inker", "Colorist", "Letterer", "CoverArtist", "Editor", "Translator", "Publisher", "Imprint", "Genre", "Tags",
        "Web", "PageCount", "LanguageISO", "Format", "BlackAndWhite", "Manga", "Characters", "Teams", "Locations", "ScanInformation", "StoryArc",
        "StoryArcNumber", "SeriesGroup", "AgeRating", "Pages", "CommunityRating", "MainCharacterOrTeam", "Review", "GTIN",
    ];

    /// <summary>Los datos que salen de un chapter.json: se reemplazan al rehacer el ComicInfo.xml de un capítulo.</summary>
    public static readonly IReadOnlyList<string> ManifestFields =
        ["Title", "Series", "Number", "Year", "Month", "Day", "Writer", "Penciller", "Translator", "Genre", "Web", "LanguageISO", "Manga", "ScanInformation"];

    /// <param name="title">Título si el archivo no trae ni título ni serie (el nombre del CBZ).</param>
    /// <param name="set">Datos editados: reemplazan a los del archivo (un dato vacío se quita).</param>
    /// <param name="fill">Datos adivinados (de los nombres): solo completan los que falten.</param>
    /// <param name="setFields">Qué datos de <paramref name="set"/> se aplican (null: <see cref="ComicMetadata.Fields"/>, los del editor).</param>
    public static string Build(string? existing, string title, IReadOnlyList<long> pageSizes, ComicMetadata? set = null, ComicMetadata? fill = null,
        IReadOnlyList<string>? setFields = null) =>
        Build(existing, title, pageSizes.Select(s => new ComicPage(s)).ToList(), pageSizes.Count, set, fill, setFields);

    /// <param name="pageCount">Lo que va en &lt;PageCount&gt; (sin contar las páginas quitadas).</param>
    public static string Build(string? existing, string title, IReadOnlyList<ComicPage> pages, int pageCount, ComicMetadata? set = null,
        ComicMetadata? fill = null, IReadOnlyList<string>? setFields = null)
    {
        var doc = Parse(existing) ?? New();
        var root = doc.Root!;
        var ns = root.Name.Namespace;
        if (set is not null)
        {
            foreach (var f in setFields ?? ComicMetadata.Fields) Put(root, f, set.Get(f));
        }
        if (root.Element(ns + "Title") is null && root.Element(ns + "Series") is null) Put(root, "Title", title);
        if (fill is not null)
        {
            foreach (var f in ComicMetadata.AllFields)
            {
                if (fill.Get(f).Length > 0 && string.IsNullOrWhiteSpace(root.Element(ns + f)?.Value)) Put(root, f, fill.Get(f));
            }
        }
        Put(root, "PageCount", pageCount.ToString(System.Globalization.CultureInfo.InvariantCulture));
        root.Elements(ns + "Pages").Remove();
        var cover = -1;
        for (var i = 0; i < pages.Count && cover < 0; i++)
        {
            if (!pages[i].Deleted) cover = i;
        }
        Insert(root, new XElement(ns + "Pages", pages.Select((p, i) =>
        {
            var page = new XElement(ns + "Page", new XAttribute("Image", i));
            if (i == cover) page.Add(new XAttribute("Type", "FrontCover"));
            else if (p.Deleted) page.Add(new XAttribute("Type", "Deleted"));
            page.Add(new XAttribute("ImageSize", p.Size));
            return page;
        })));
        using var sw = new Utf8Writer();
        using (var w = XmlWriter.Create(sw, new XmlWriterSettings { Indent = true, Encoding = new System.Text.UTF8Encoding(false) }))
        {
            doc.Save(w);
        }
        return sw.ToString();
    }

    /// <summary>
    /// ComicInfo.xml de un capítulo descargado: los datos de su chapter.json (serie, número, autores, scan, fecha,
    /// sentido de lectura, «es») sobre el ComicInfo.xml que ya tuviera (se conserva lo demás) y las páginas del ZIP.
    /// </summary>
    /// <param name="pages">Las imágenes del ZIP en orden; las de <c>excludedPages</c> van como Type="Deleted".</param>
    public static string FromManifest(ChapterManifest m, IReadOnlyList<(string Name, long Size)> pages, string? existing = null)
    {
        var excluded = m.ExcludedPages().ToHashSet();
        var list = pages.Select(p => new ComicPage(p.Size, ChapterArchive.PageIndex(p.Name) is { } i && excluded.Contains(i))).ToList();
        // PageCount son las del sitio sin las quitadas (si no hay pageCount, las que hay).
        var count = m.PageCount > 0 ? Math.Max(0, m.PageCount - excluded.Count) : list.Count(p => !p.Deleted);
        return Build(existing, m.Text("manga") ?? "", list, count, Metadata(m), setFields: ManifestFields);
    }

    /// <summary>Los datos de ComicInfo.xml según un chapter.json.</summary>
    public static ComicMetadata Metadata(ChapterManifest m)
    {
        var meta = new ComicMetadata
        {
            Title = m.Text("title") ?? "",
            // «seriesName»: el nombre de la serie unificada a la que se juntó el capítulo (si no, el de su página).
            Series = m.Text("seriesName") ?? m.Text("manga") ?? "",
            Number = m.Text("chapter") ?? "",
            Writer = string.Join(", ", m.List("authors")),
            Penciller = string.Join(", ", m.List("artists")),
            Translator = m.Text("scan") ?? "",
            ScanInformation = m.Text("scan") ?? "",
            Genre = string.Join(", ", m.List("genres")),
            Web = m.Text("sourceUrl") ?? "",
            LanguageISO = "es",
        };
        if (m.Text("publishedAt") is { } pub && PublishedRx().Match(pub) is { Success: true } d)
        {
            meta = meta with { Year = d.Groups[1].Value, Month = d.Groups[2].Value.TrimStart('0'), Day = d.Groups[3].Value.TrimStart('0') };
        }
        // manhwa/manhua: lectura de izquierda a derecha o vertical
        var type = m.Text("mangaType");
        return meta with { Manga = type is not null && !type.Contains("manga", StringComparison.OrdinalIgnoreCase) ? "No" : "YesAndRightToLeft" };
    }

    [GeneratedRegex(@"^(\d{4})-(\d{2})-(\d{2})")]
    private static partial Regex PublishedRx();

    /// <summary>Los datos de un ComicInfo.xml (vacíos si no hay o no se puede leer).</summary>
    public static ComicMetadata Read(string? xml)
    {
        var root = Parse(xml)?.Root;
        if (root is null) return new ComicMetadata();
        var ns = root.Name.Namespace;
        return ComicMetadata.AllFields.Aggregate(new ComicMetadata(), (m, f) => root.Element(ns + f) is { } e ? m.With(f, e.Value) : m);
    }

    private static XDocument? Parse(string? xml)
    {
        if (xml is null) return null;
        try
        {
            var doc = XDocument.Parse(xml.TrimStart('﻿'));
            return doc.Root?.Name.LocalName == "ComicInfo" ? doc : null;
        }
        catch (XmlException)
        {
            return null;
        }
    }

    /// <summary>Pone (o quita, si es vacío) un elemento, en su lugar según el esquema.</summary>
    private static void Put(XElement root, string name, string value)
    {
        var ns = root.Name.Namespace;
        var e = root.Element(ns + name);
        if (value.Length == 0)
        {
            e?.Remove();
            return;
        }
        if (e is not null) e.Value = value;
        else Insert(root, new XElement(ns + name, value));
    }

    private static void Insert(XElement root, XElement e)
    {
        var rank = Array.IndexOf(Order, e.Name.LocalName);
        var after = rank < 0 ? null : root.Elements().FirstOrDefault(x => Array.IndexOf(Order, x.Name.LocalName) > rank);
        if (after is null) root.Add(e);
        else after.AddBeforeSelf(e);
    }

    private static XDocument New()
    {
        XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";
        XNamespace xsd = "http://www.w3.org/2001/XMLSchema";
        return new XDocument(new XElement("ComicInfo", new XAttribute(XNamespace.Xmlns + "xsi", xsi), new XAttribute(XNamespace.Xmlns + "xsd", xsd)));
    }

    // ------------------------------------------------------------ datos desde los nombres (Koma.Core)

    /// <summary>
    /// Serie, número y tomo adivinados del nombre («One Piece - Cap 1050», «Berserk Tomo 3», «Capítulo 12» dentro de la
    /// carpeta de la serie…) con <see cref="MangaNameParser.Guess"/>. Si el nombre no trae número ni tomo no se adivina nada.
    /// </summary>
    /// <param name="parent">La carpeta que lo contiene: la serie, si el nombre solo dice «Capítulo 12».</param>
    public static ComicMetadata Guess(string name, string? parent)
    {
        var m = MangaNameParser.Guess(name, parent);
        return new ComicMetadata { Series = m.Series, Number = m.Number, Volume = m.Volume };
    }

    /// <inheritdoc cref="MangaNameParser.SeriesFromFolder"/>
    public static string SeriesFromFolder(string folder) => MangaNameParser.SeriesFromFolder(folder);

    /// <inheritdoc cref="MangaNameParser.FileNameFor"/>
    public static string? FileNameFor(string series, ComicMetadata m) =>
        MangaNameParser.FileNameFor(series, new MangaName(m.Series, m.Number, m.Volume));

    /// <summary>StringWriter que declara UTF-8 (el XML dice encoding="utf-8", no utf-16).</summary>
    private sealed class Utf8Writer : StringWriter
    {
        public override System.Text.Encoding Encoding => new System.Text.UTF8Encoding(false);
    }
}
