using Koma.Core;
using Koma.Series.Catalog;
using SkiaSharp;

namespace Koma.Series.Services;

/// <summary>
/// Carátulas elegidas por el usuario o descargadas de TMDB y AniList. Se copian a la caché de la aplicación para no
/// depender de que el archivo original siga en su sitio (el original nunca se modifica). En la base de datos se guarda
/// solo el nombre del archivo; a las vistas (en el proceso del shell) se les da la ruta completa para que la lean.
/// </summary>
/// <param name="directory">Carpeta de las carátulas (Cache\Posters de la carpeta de datos).</param>
public sealed class PosterStore(string directory, IClock clock)
{
    public static readonly IReadOnlySet<string> AllowedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".bmp", ".webp" };
    public const long MaxBytes = 20 * 1024 * 1024;

    /// <summary>Tamaño máximo de una carátula guardada (proporción 2:3 de póster); las más grandes se reducen.</summary>
    public const int MaxWidth = 600, MaxHeight = 900;

    /// <summary>Tamaño máximo de un fondo (la portada del modo cine y la cabecera de la ficha: imagen ancha).</summary>
    public const int MaxBackdropWidth = 1920, MaxBackdropHeight = 1080;

    public string Directory { get; } = Path.GetFullPath(directory);

    /// <summary>Ruta completa de una carátula guardada, o null si no existe.</summary>
    public string? Resolve(string? fileName)
    {
        var full = PathOf(fileName);
        return full is not null && File.Exists(full) ? full : null;
    }

    /// <summary>Ruta completa (sin comprobar que exista; la vista muestra la carátula generada si falta), o null.</summary>
    public string? PathOf(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName) || fileName != Path.GetFileName(fileName)) return null;
        return Path.Combine(Directory, fileName);
    }

    /// <summary>Copia una imagen elegida a mano, reducida y en JPEG («serie-&lt;id&gt;-&lt;marca&gt;.jpg»).</summary>
    public string Import(int seriesId, string sourceFile)
    {
        var info = new FileInfo(sourceFile);
        if (!info.Exists) throw new CatalogValidationException("No se encuentra el archivo de imagen elegido.");
        if (!AllowedExtensions.Contains(info.Extension))
            throw new CatalogValidationException("La carátula debe ser una imagen JPG, PNG, WebP o BMP.");
        if (info.Length > MaxBytes) throw new CatalogValidationException("La imagen es demasiado grande (máximo 20 MB).");

        var jpeg = Thumbnail(File.ReadAllBytes(info.FullName)) ?? throw new CatalogValidationException("No se pudo leer la imagen elegida.");
        return Write($"serie-{seriesId}-{clock.UtcNow.Ticks}.jpg", jpeg);
    }

    /// <summary>
    /// Guarda una imagen descargada (de TMDB) con el nombre indicado. Solo se aceptan JPG o PNG reales,
    /// comprobados por su cabecera, y nombres sin rutas.
    /// </summary>
    public string SaveDownloaded(string fileName, byte[] data)
    {
        if (fileName != Path.GetFileName(fileName) || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new CatalogValidationException("Nombre de imagen no válido.");
        var isJpeg = data.Length > 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF;
        var isPng = data.Length > 8 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47;
        if (!isJpeg && !isPng) throw new CatalogValidationException("La imagen descargada no es un JPG ni un PNG válido.");
        if (data.Length > MaxBytes) throw new CatalogValidationException("La imagen descargada es demasiado grande.");
        return Write(fileName, data);
    }

    /// <summary>Como <see cref="SaveDownloaded"/>, pero decodifica cualquier formato y la guarda reducida en JPEG. null si no es una imagen.</summary>
    public string? SaveCover(string fileName, byte[] data)
    {
        if (fileName != Path.GetFileName(fileName) || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new CatalogValidationException("Nombre de imagen no válido.");
        if (data.Length > MaxBytes || Thumbnail(data) is not { } jpeg) return null;
        return Write(fileName, jpeg);
    }

    /// <summary>Copia una imagen elegida a mano como fondo, reducida y en JPEG («fondo-&lt;id&gt;-&lt;marca&gt;.jpg»).</summary>
    public string ImportBackdrop(int seriesId, string sourceFile)
    {
        var info = new FileInfo(sourceFile);
        if (!info.Exists) throw new CatalogValidationException("No se encuentra el archivo de imagen elegido.");
        if (!AllowedExtensions.Contains(info.Extension))
            throw new CatalogValidationException("El fondo debe ser una imagen JPG, PNG, WebP o BMP.");
        if (info.Length > MaxBytes) throw new CatalogValidationException("La imagen es demasiado grande (máximo 20 MB).");
        var jpeg = Thumbnail(File.ReadAllBytes(info.FullName), MaxBackdropWidth, MaxBackdropHeight)
                   ?? throw new CatalogValidationException("No se pudo leer la imagen elegida.");
        return Write($"fondo-{seriesId}-{clock.UtcNow.Ticks}.jpg", jpeg);
    }

    /// <summary>Un fondo descargado (el banner de AniList), reducido y en JPEG. null si no es una imagen.</summary>
    public string? SaveBackdrop(string fileName, byte[] data)
    {
        if (fileName != Path.GetFileName(fileName) || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new CatalogValidationException("Nombre de imagen no válido.");
        if (data.Length > MaxBytes || Thumbnail(data, MaxBackdropWidth, MaxBackdropHeight) is not { } jpeg) return null;
        return Write(fileName, jpeg);
    }

    /// <summary>Decodifica (JPEG, PNG, WebP, BMP, GIF), reduce a <see cref="MaxWidth"/> × <see cref="MaxHeight"/> y codifica en JPEG. null si no es una imagen.</summary>
    public static byte[]? Thumbnail(byte[] data) => Thumbnail(data, MaxWidth, MaxHeight);

    /// <summary>Como <see cref="Thumbnail(byte[])"/> con otro tamaño máximo (los fondos son más grandes).</summary>
    public static byte[]? Thumbnail(byte[] data, int maxWidth, int maxHeight)
    {
        // SKBitmap.Decode lanza si no reconoce el formato: primero se comprueba que hay un códec.
        using var codec = SKCodec.Create(new SKMemoryStream(data));
        if (codec is null) return null;
        using var bitmap = SKBitmap.Decode(codec);
        if (bitmap is null || bitmap.Width < 8 || bitmap.Height < 8) return null;
        var scale = Math.Min(1.0, Math.Min((double)maxWidth / bitmap.Width, (double)maxHeight / bitmap.Height));
        using var resized = scale < 1
            ? bitmap.Resize(new SKImageInfo((int)(bitmap.Width * scale), (int)(bitmap.Height * scale)), new SKSamplingOptions(SKCubicResampler.Mitchell))
            : bitmap.Copy();
        if (resized is null) return null;
        using var image = SKImage.FromBitmap(resized);
        using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, 88);
        return encoded?.ToArray();
    }

    private string Write(string fileName, byte[] data)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var full = Path.Combine(Directory, fileName);
        var temp = full + ".tmp";
        File.WriteAllBytes(temp, data);
        File.Move(temp, full, overwrite: true);
        return fileName;
    }

    public IReadOnlyList<FileInfo> ListFiles() =>
        System.IO.Directory.Exists(Directory) ? new DirectoryInfo(Directory).GetFiles() : [];

    public void Delete(string fileName)
    {
        var full = Resolve(fileName);
        if (full is null) return;
        try { File.Delete(full); }
        catch (IOException) { /* si está en uso se queda en la caché; no afecta a los datos */ }
    }
}
