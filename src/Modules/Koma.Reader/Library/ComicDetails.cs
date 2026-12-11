using System.Globalization;
using System.IO;
using Koma.Cbz;
using Koma.Formats;

namespace Koma.Reader.Library;

/// <summary>Una fila de la ventana de información.</summary>
public sealed record InfoRow(string Label, string Value);

/// <summary>
/// Lo que se sabe de un cómic abierto: su ComicInfo.xml (Koma.Cbz lo interpreta), su chapter.json (el de las descargas de Koma) y lo
/// que declara un PDF. De aquí salen el modo manga automático, las páginas quitadas a mano y la ventana de información.
/// </summary>
public sealed class ComicDetails
{
    private ComicDetails(ComicMetadata info, ChapterManifest? manifest, SourceMetadata? raw)
    {
        Info = info;
        Manifest = manifest;
        Raw = raw;
    }

    public ComicMetadata Info { get; }
    public ChapterManifest? Manifest { get; }
    public SourceMetadata? Raw { get; }

    public static ComicDetails None { get; } = new(new ComicMetadata(), null, null);

    public static ComicDetails From(SourceMetadata? raw) =>
        raw is null ? None : new ComicDetails(ComicInfo.Read(raw.ComicInfoXml), raw.ChapterJson is { } j ? ChapterManifest.Parse(j) : null, raw);

    /// <summary>Tipo de la obra según el chapter.json («manga», «manhwa»…), o null.</summary>
    public string? MangaType => Manifest?.Text("mangaType");

    /// <summary>
    /// Modo manga automático: lo que diga el ComicInfo (<c>Manga=YesAndRightToLeft</c> sí, <c>Manga=No</c> no) y, si no
    /// dice nada, el tipo de la serie (el de la biblioteca o el del chapter.json): «Manga» se lee de derecha a izquierda.
    /// </summary>
    public bool RightToLeft(string? seriesType = null)
    {
        if (Info.RightToLeft) return true;
        if (Info.Manga.Equals("No", StringComparison.OrdinalIgnoreCase)) return false;
        var type = seriesType ?? MangaType;
        return type is not null && type.Trim().Equals("manga", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Nombres de archivo de las páginas que el usuario quitó del capítulo (chapter.json → excludedPages): ni se
    /// muestran ni cuentan.
    /// </summary>
    public IReadOnlySet<string> HiddenFiles()
    {
        if (Manifest is null) return new HashSet<string>();
        var names = Manifest.RecordedNames();
        return Manifest.ExcludedPages().Select(i => names.GetValueOrDefault(i)).OfType<string>()
            .Select(Path.GetFileName).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Las filas de la ventana de información: el archivo, el ComicInfo, el chapter.json y el PDF.</summary>
    public IReadOnlyList<InfoRow> Rows(string path, string kind, int pages, int currentPage)
    {
        var rows = new List<InfoRow>
        {
            new("Archivo", Path.GetFileName(path.TrimEnd('\\', '/'))),
            new("Carpeta", Path.GetDirectoryName(path.TrimEnd('\\', '/')) ?? ""),
            new("Formato", kind),
        };
        try
        {
            if (File.Exists(path)) rows.Add(new("Tamaño", Size(new FileInfo(path).Length)));
            var date = File.Exists(path) ? File.GetLastWriteTime(path) : Directory.GetLastWriteTime(path);
            rows.Add(new("Modificado", date.ToString("g", CultureInfo.CurrentCulture)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        rows.Add(new("Páginas", pages.ToString(CultureInfo.CurrentCulture)));
        rows.Add(new("Página actual", (currentPage + 1).ToString(CultureInfo.CurrentCulture)));

        void Add(string label, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) rows.Add(new(label, value.Trim()));
        }
        var i = Info;
        Add("Serie", i.Series);
        Add("Número", i.Number);
        Add("Tomo", i.Volume);
        Add("Título", i.Title);
        Add("Guion", i.Writer);
        Add("Dibujo", i.Penciller);
        Add("Editorial", i.Publisher);
        Add("Año", i.Year);
        Add("Género", i.Genre);
        Add("Etiquetas", i.Tags);
        Add("Traducción", i.Translator);
        Add("Idioma", i.LanguageISO);
        Add("Manga", i.Manga);
        Add("Web", i.Web);
        Add("Resumen", i.Summary);
        if (Manifest is { } m)
        {
            rows.Add(new("chapter.json", "sí"));
            Add("Fuente", m.Text("source"));
            Add("Scan", m.Text("scan"));
            Add("Tipo", m.Text("mangaType"));
            Add("Estado", m.Status);
            Add("Publicado", m.Text("publishedAt"));
            var excluded = m.ExcludedPages().Count;
            if (excluded > 0) rows.Add(new("Páginas quitadas", excluded.ToString(CultureInfo.CurrentCulture)));
            Add("Dirección", m.Text("sourceUrl"));
        }
        Add("Título del PDF", Raw?.DocumentTitle);
        Add("Autor del PDF", Raw?.DocumentAuthor);
        return rows;
    }

    public static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => (bytes / (double)(1L << 30)).ToString("0.0# 'GB'", CultureInfo.CurrentCulture),
        >= 1L << 20 => (bytes / (double)(1L << 20)).ToString("0.0 'MB'", CultureInfo.CurrentCulture),
        >= 1L << 10 => (bytes / 1024.0).ToString("0 'KB'", CultureInfo.CurrentCulture),
        _ => bytes + " B",
    };

    /// <summary>Nombre del formato para la información y la barra de estado.</summary>
    public static string KindName(string path) => PageSource.KindOf(path) switch
    {
        PageSourceKind.Folder => "Carpeta de imágenes",
        PageSourceKind.Zip => Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase) ? "ZIP" : "CBZ",
        PageSourceKind.Pdf => "PDF",
        PageSourceKind.Archive => Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".cbr" or ".rar" => "CBR (RAR)",
            ".cb7" or ".7z" => "CB7 (7z)",
            ".cbt" or ".tar" => "CBT (TAR)",
            _ => "Archivo comprimido",
        },
        _ => "Desconocido",
    };
}
