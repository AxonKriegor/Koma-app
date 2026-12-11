using Koma.Core.IO;
using Koma.Formats.Pdf;

namespace Koma.Formats;

/// <summary>
/// Un PDF como cómic: cada página es una imagen. De una página escaneada se entrega su JPEG original (sin volver a
/// dibujarlo: es lo más rápido y no pierde nada); las demás se dibujan con PDFium a 300 ppp (alto máximo 2400 px) y se
/// guardan con <see cref="PageSourceOptions.PdfEncoder"/> (PNG si no se dio otro).
/// </summary>
/// <remarks>
/// El PDF se lee a memoria una vez (PDFium lo necesita fijo en memoria) y no se vuelve a tocar el disco. Para el lector,
/// cada página se dibuja aquí, cuando se pide; para convertir un PDF entero (el Compresor) está
/// <see cref="RenderPagesAsync"/>, que reparte las páginas entre procesos ayudantes.
/// </remarks>
public sealed class PdfPageSource : IPageSource
{
    private readonly PdfDocument _pdf;
    private readonly PdfPageEncoder _encoder;
    private readonly string _path;

    private PdfPageSource(string path, PdfDocument pdf, PdfPageEncoder encoder)
    {
        _path = path;
        _pdf = pdf;
        _encoder = encoder;
        Title = Path.GetFileNameWithoutExtension(path);
        var modified = File.GetLastWriteTime(path);
        Pages = Enumerable.Range(1, pdf.Count).Select(n => new PageEntry($"{n:00000}.pdf", 0, modified)).ToList();
        var title = pdf.Meta("Title");
        var author = pdf.Meta("Author");
        Metadata = title is null && author is null ? null : new SourceMetadata(DocumentTitle: title, DocumentAuthor: author);
    }

    public string Title { get; }
    public int Count => Pages.Count;
    public IReadOnlyList<PageEntry> Pages { get; }
    public SourceMetadata? Metadata { get; }

    /// <summary>El PDF abierto (para quien necesite más, como el Compresor).</summary>
    public PdfDocument Document => _pdf;

    /// <exception cref="InvalidDataException">No es un PDF válido, está dañado o tiene contraseña.</exception>
    public static async Task<PdfPageSource> OpenAsync(string path, PageSourceOptions? options = null, CancellationToken ct = default)
    {
        options ??= PageSourceOptions.Default;
        byte[] bytes;
        using (await options.GateAsync(path, ct))
        {
            bytes = await Task.Run(() => DiskGate.ReadAll(path), ct);
        }
        var pdf = await Task.Run(() => new PdfDocument(bytes), ct);
        return new PdfPageSource(path, pdf, options.PdfEncoder ?? PngWriter.Encoder);
    }

    public ValueTask<PageInfo> InfoAsync(int index, CancellationToken ct = default) => new(Task.Run(() =>
    {
        if (_pdf.Original(index) is { } jpeg && ImageHeader.Jpeg(jpeg) is { } j)
        {
            return new PageInfo(index, Pages[index].Name, jpeg.Length, "jpg", j.Width, j.Height);
        }
        var (w, h) = _pdf.PageSize(index);
        var (pw, ph) = PdfPages.PixelSize(w, h);
        return new PageInfo(index, Pages[index].Name, 0, null, pw, ph);
    }, ct));

    public ValueTask<Stream> OpenAsync(int index, CancellationToken ct = default) =>
        new(Task.Run<Stream>(() => new MemoryStream(Page(index, null), writable: false), ct));

    /// <summary>La página: su JPEG original si es un escaneo; si no, dibujada y codificada.</summary>
    public byte[] Page(int index, int? quality) => _pdf.Original(index) ?? _encoder(_pdf.Render(index), quality);

    /// <summary>
    /// Todas las páginas pedidas, para convertir el PDF: las escaneadas con su JPEG original, al instante; las demás, si
    /// son muchas, en procesos ayudantes (<paramref name="helpers"/>), y lo que no llegue de ellos, aquí.
    /// </summary>
    /// <param name="deliver">Cada página (índice, bytes, ¿es la foto original?), en el orden en que va saliendo.</param>
    /// <returns>Cuántas salieron con su foto original.</returns>
    public async Task<int> RenderPagesAsync(IReadOnlyList<int> pages, int? quality, Func<int, byte[], bool, ValueTask> deliver,
        PdfHelperLauncher? helpers = null, CancellationToken ct = default)
    {
        var draw = new List<int>();
        var originals = 0;
        foreach (var i in pages)
        {
            ct.ThrowIfCancellationRequested();
            if (_pdf.Original(i) is { } jpeg)
            {
                originals++;
                await deliver(i, jpeg, true);
            }
            else
            {
                draw.Add(i);
            }
        }
        var rest = helpers is not null && draw.Count >= PdfHelperLauncher.MinPagesForHelpers
            ? await helpers.RenderAsync(_path, draw, quality, (i, b) => deliver(i, b, false), ct)
            : draw;
        foreach (var i in rest)
        {
            ct.ThrowIfCancellationRequested();
            var bytes = await Task.Run(() => _encoder(_pdf.Render(i), quality), ct);
            await deliver(i, bytes, false);
        }
        return originals;
    }

    public ValueTask DisposeAsync()
    {
        _pdf.Dispose();
        return ValueTask.CompletedTask;
    }
}
