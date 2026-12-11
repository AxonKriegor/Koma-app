namespace Koma.Formats;

/// <summary>
/// Origen de las páginas de un cómic, sea cual sea el formato (ver «Origen de páginas» en lector.md): CBZ/ZIP
/// por streaming, RAR/7z/TAR, PDF o una carpeta. Lo usan el Lector y el Compresor. Se puede pedir más de una página a la
/// vez (la precarga del lector); cada implementación se ocupa de no leer dos veces el mismo archivo a la vez si no puede.
/// </summary>
public interface IPageSource : IAsyncDisposable
{
    /// <summary>Nombre para mostrar (el del archivo o la carpeta, sin extensión).</summary>
    string Title { get; }

    /// <summary>Páginas, ya en orden (la primera es la portada).</summary>
    int Count { get; }

    /// <summary>Nombre, peso y fecha de cada página, sin leerlas.</summary>
    IReadOnlyList<PageEntry> Pages { get; }

    /// <summary>
    /// ComicInfo.xml y chapter.json tal cual (Koma.Formats no los interpreta: eso es de Koma.Cbz, con
    /// <c>ComicInfo.Read</c> y <c>ChapterManifest.Parse</c>), más lo que diga un PDF de sí mismo. null si no hay nada.
    /// </summary>
    SourceMetadata? Metadata { get; }

    /// <summary>Tamaño, formato y si es una página doble, leyendo solo la cabecera de la imagen.</summary>
    ValueTask<PageInfo> InfoAsync(int index, CancellationToken ct = default);

    /// <summary>La imagen de la página (quien la recibe la cierra). Nunca carga el archivo entero, solo esa página.</summary>
    ValueTask<Stream> OpenAsync(int index, CancellationToken ct = default);
}

/// <summary>Una página tal como está en el origen.</summary>
/// <param name="Name">Nombre relativo con «/» («Cap 2/001.jpg»; en un PDF, «00001.pdf»).</param>
/// <param name="Bytes">Peso (0 si no se sabe, como en un PDF).</param>
public sealed record PageEntry(string Name, long Bytes, DateTime Modified);

/// <summary>Lo que se sabe de una página sin decodificarla.</summary>
/// <param name="Format">«jpg», «png», «webp»… según sus primeros bytes; null si no se reconoce (o un PDF que se dibuja).</param>
/// <param name="Width">Ancho en píxeles tal como se ve (con el giro EXIF aplicado); 0 si no se pudo leer de la cabecera.</param>
public sealed record PageInfo(int Index, string Name, long Bytes, string? Format, int Width, int Height)
{
    /// <summary>Más ancha que alta: en doble página va sola.</summary>
    public bool IsWide => Height > 0 && Width > Height;

    /// <summary>Ancho / alto (0 si no se sabe).</summary>
    public double Aspect => Height > 0 ? (double)Width / Height : 0;
}

/// <summary>Los metadatos que trae el origen, sin interpretar.</summary>
/// <param name="ComicInfoXml">El ComicInfo.xml del archivo o de la carpeta.</param>
/// <param name="ChapterJson">El chapter.json de un capítulo descargado.</param>
/// <param name="DocumentTitle">Título que declara un PDF.</param>
/// <param name="DocumentAuthor">Autor que declara un PDF.</param>
public sealed record SourceMetadata(string? ComicInfoXml = null, string? ChapterJson = null, string? DocumentTitle = null, string? DocumentAuthor = null)
{
    public bool IsEmpty => ComicInfoXml is null && ChapterJson is null && DocumentTitle is null && DocumentAuthor is null;
}
