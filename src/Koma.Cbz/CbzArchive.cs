using Koma.Core.Imaging;
using SkiaSharp;

namespace Koma.Cbz;

/// <summary>Imagen ya decodificada y reducida: píxeles BGRA (premultiplicados), fila tras fila.</summary>
public sealed record PixelImage(int Width, int Height, byte[] Bgra);

/// <summary>Un CBZ visto por fuera: páginas, capítulos (carpetas dentro) y cuál es la portada.</summary>
public sealed record CbzSummary(string Path, long Size, DateTime Modified, int Pages, int Chapters, string? CoverName);

/// <summary>Un archivo dentro de un CBZ, ya descomprimido.</summary>
/// <param name="Deflated">Cómo estaba guardado (null: nuevo). Al volver a guardar se decide igual, sin probar otra vez.</param>
public sealed record CbzItem(string Name, byte[] Data, DateTime Modified, bool? Deflated = null)
{
    public bool IsImage => ImageFormat.IsImageName(Name);
}

/// <summary>
/// Ver y editar un CBZ ya hecho: leer sus archivos, y guardarlo con los cambios (renombrados, borrados, portada). Al
/// guardar, las imágenes van en orden de páginas (la primera es la portada, como la ven los lectores), el ComicInfo.xml
/// se pone al día, cada página se comprime solo si gana y el archivo se comprueba antes de reemplazar.
/// </summary>
/// <remarks>
/// Lo que solo mira (resumen, primeras páginas, datos, miniatura) ahora lee por streaming con
/// <see cref="CbzReader"/>: no carga el archivo entero. <see cref="Read"/> sí, porque es para editar y volver a guardar.
/// </remarks>
public static class CbzArchive
{
    /// <summary>Para achicar imágenes: lineal con mipmaps (suave, sin el «escalonado» del vecino más cercano).</summary>
    internal static readonly SKSamplingOptions Smooth = new(SKFilterMode.Linear, SKMipmapMode.Linear);

    /// <summary>Todos los archivos del CBZ a memoria (para editarlo y guardarlo con <see cref="SaveAsync"/>).</summary>
    public static List<CbzItem> Read(string path)
    {
        using var reader = CbzReader.Open(path);
        return reader.Entries.Select(e => new CbzItem(e.Name, reader.ReadEntry(e), e.Modified, e.Deflated)).ToList();
    }

    /// <summary>Los datos del CBZ (de su ComicInfo.xml; vacíos si no tiene).</summary>
    public static ComicMetadata Metadata(IEnumerable<CbzItem> items) =>
        ComicInfo.Read(items.FirstOrDefault(i => i.Name.Equals(ComicInfo.FileName, StringComparison.OrdinalIgnoreCase)) is { } info
            ? System.Text.Encoding.UTF8.GetString(info.Data) : null);

    /// <summary>Lee solo el ComicInfo.xml (sin las páginas).</summary>
    public static ComicMetadata ReadMetadata(string path)
    {
        using var reader = CbzReader.Open(path);
        return reader.ReadMetadata();
    }

    /// <summary>
    /// Cambia algunos datos de un CBZ sin tocar sus páginas (para pasar la serie, los autores… a varios): solo los campos
    /// de <paramref name="fields"/> que no estén vacíos en <paramref name="values"/>.
    /// </summary>
    public static async Task SetMetadataAsync(string path, ComicMetadata values, IReadOnlyList<string> fields, CancellationToken ct = default)
    {
        var items = await Task.Run(() => Read(path), ct);
        var merged = fields.Aggregate(Metadata(items), (m, f) => values.Get(f).Length > 0 ? m.With(f, values.Get(f)) : m);
        await SaveAsync(path, items, CompressionMode.Best, merged, ct);
    }

    /// <summary>Nombre válido dentro del CBZ, o el motivo por el que no lo es.</summary>
    public static string? CheckName(string name, IEnumerable<string> others)
    {
        name = name.Trim();
        if (name.Length == 0) return "El nombre no puede quedar vacío.";
        if (name.Length > 200) return "El nombre es demasiado largo.";
        if (name.IndexOfAny(['\\', ':', '*', '?', '"', '<', '>', '|', '\0']) >= 0 || name.StartsWith('/') || name.Split('/').Any(p => p is "" or "." or ".."))
        {
            return "El nombre no puede llevar \\ : * ? \" < > | ni rutas raras.";
        }
        if (others.Contains(name, StringComparer.OrdinalIgnoreCase)) return "Ya hay otro archivo con ese nombre.";
        return null;
    }

    /// <summary>Guarda el CBZ con estos archivos (en .part, comprobado, y luego reemplaza el original).</summary>
    /// <param name="metadata">Datos nuevos para ComicInfo.xml (null: los que tenía; si no tenía, no se crea).</param>
    public static async Task SaveAsync(string path, IReadOnlyList<CbzItem> items, CompressionMode compression, ComicMetadata? metadata = null,
        CancellationToken ct = default)
    {
        var images = PageOrder.Sort(items.Where(i => i.IsImage), i => i.Name).ToList();
        var others = items.Where(i => !i.IsImage).ToList();
        var info = others.FirstOrDefault(i => i.Name.Equals(ComicInfo.FileName, StringComparison.OrdinalIgnoreCase));
        if (info is not null || metadata is not null)
        {
            // Mismos datos de la serie (o los editados); páginas y portada según cómo quedó.
            var xml = ComicInfo.Build(info is null ? null : System.Text.Encoding.UTF8.GetString(info.Data), Path.GetFileNameWithoutExtension(path),
                images.Select(i => i.Data.LongLength).ToList(), set: metadata);
            var updated = new CbzItem(ComicInfo.FileName, System.Text.Encoding.UTF8.GetBytes(xml), DateTime.Now);
            if (info is null) others.Add(updated);
            else others[others.IndexOf(info)] = updated;
        }
        var ordered = images.Concat(others).ToList();
        var entries = new ZipEntryData[ordered.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, ordered.Count), new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount, CancellationToken = ct },
            (i, _) =>
            {
                var it = ordered[i];
                entries[i] = EntryPacker.Pack(it.Name, it.Data, compression, it.Modified, it.Deflated).Entry;
                return ValueTask.CompletedTask;
            });
        await Task.Run(() => CbzWriter.WriteVerified(path, entries), ct);
    }

    /// <inheritdoc cref="PageOrder.Sort{T}"/>
    public static IOrderedEnumerable<T> InPageOrder<T>(IEnumerable<T> items, Func<T, string> name) => PageOrder.Sort(items, name);

    /// <summary>Carpeta (capítulo) de una entrada: «Cap 2/001.jpg» → «Cap 2»; «001.jpg» → «».</summary>
    public static string ChapterOf(string name) => PageOrder.FolderOf(name);

    /// <summary>Lo que se ve de un CBZ sin descomprimir sus páginas (solo el índice del ZIP).</summary>
    public static CbzSummary Summary(string path)
    {
        var fi = new FileInfo(path);
        using var reader = CbzReader.Open(path);
        var pages = reader.Pages;
        return new CbzSummary(path, fi.Length, fi.LastWriteTime, pages.Count, pages.Select(p => ChapterOf(p.Name)).Distinct().Count(c => c.Length > 0),
            pages.FirstOrDefault()?.Name);
    }

    /// <summary>Las primeras <paramref name="count"/> páginas de un CBZ (portada incluida), para comparar.</summary>
    public static List<(string Name, byte[] Data)> FirstPages(string path, int count)
    {
        using var reader = CbzReader.Open(path);
        return reader.Pages.Take(count).Select(e => (e.Name, reader.ReadEntry(e))).ToList();
    }

    /// <summary>Miniatura de la portada en JPEG (solo se lee esa página); null si no tiene páginas o no se puede leer.</summary>
    public static byte[]? Thumbnail(string path, int maxWidth, int maxHeight)
    {
        using var reader = CbzReader.Open(path);
        return reader.Pages.FirstOrDefault() is { } cover ? Preview(reader.ReadEntry(cover), maxWidth, maxHeight) : null;
    }

    /// <summary>
    /// La imagen reducida a lo que se va a mostrar, ya en píxeles BGRA (sin volver a codificarla en JPEG). En JPEG se
    /// decodifica directamente a menor tamaño, que es mucho más rápido. null si no se puede leer.
    /// </summary>
    public static PixelImage? Render(byte[] image, int maxWidth, int maxHeight)
    {
        try
        {
            using var codec = SKCodec.Create(new SKMemoryStream(image));
            if (codec is null) return null;
            var (w, h) = (codec.Info.Width, codec.Info.Height);
            var scale = Math.Min(1.0, Math.Min((double)maxWidth / w, (double)maxHeight / h));
            var (tw, th) = (Math.Max(1, (int)Math.Round(w * scale)), Math.Max(1, (int)Math.Round(h * scale)));
            var dims = codec.GetScaledDimensions((float)scale);
            var info = new SKImageInfo(dims.Width, dims.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var decoded = new SKBitmap(info);
            var r = codec.GetPixels(info, decoded.GetPixels());
            if (r is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
            {
                return null;
            }
            if (decoded.Width == tw && decoded.Height == th)
            {
                return new PixelImage(tw, th, decoded.Bytes);
            }
            using var resized = decoded.Resize(new SKImageInfo(tw, th, SKColorType.Bgra8888, SKAlphaType.Premul), Smooth);
            return resized is null ? null : new PixelImage(tw, th, resized.Bytes);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Miniatura (o vista grande) en JPEG para mostrar; null si la imagen no se puede leer.</summary>
    public static byte[]? Preview(byte[] image, int maxWidth, int maxHeight)
    {
        try
        {
            using var bitmap = SKBitmap.Decode(image);
            if (bitmap is null) return null;
            var scale = Math.Min(1.0, Math.Min((double)maxWidth / bitmap.Width, (double)maxHeight / bitmap.Height));
            using var resized = scale < 1
                ? bitmap.Resize(new SKImageInfo(Math.Max(1, (int)(bitmap.Width * scale)), Math.Max(1, (int)(bitmap.Height * scale))), Smooth)
                : bitmap.Copy();
            if (resized is null) return null;
            using var img = SKImage.FromBitmap(resized);
            using var data = img.Encode(SKEncodedImageFormat.Jpeg, 88);
            return data?.ToArray();
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Ancho y alto de una imagen sin decodificarla entera (null si no se puede leer).</summary>
    public static (int Width, int Height)? Size(byte[] image)
    {
        try
        {
            using var codec = SKCodec.Create(new SKMemoryStream(image));
            return codec is null ? null : (codec.Info.Width, codec.Info.Height);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}
