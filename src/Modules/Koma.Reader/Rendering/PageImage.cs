using System.Windows.Media;
using System.Windows.Media.Imaging;
using Koma.Reader.Engine;

namespace Koma.Reader.Rendering;

/// <summary>
/// Página lista para la interfaz: la imagen congelada (vale en cualquier hilo) y lo que hace falta saber de ella. Se crea
/// en el hilo de trabajo; los píxeles decodificados se sueltan en cuanto se copian a la imagen.
/// </summary>
/// <param name="Aspect">Ancho / alto de lo que se ve (con el recorte de bordes, el de la parte que queda).</param>
/// <param name="NaturalHeight">Alto a tamaño original de lo que se ve (para el ajuste 1:1).</param>
/// <param name="FullResolution">Ya es la imagen original: no hace falta volver a decodificarla al ampliar.</param>
public sealed record PageImage(BitmapSource Image, int PixelWidth, int PixelHeight, double Aspect, int NaturalHeight, bool FullResolution)
{
    /// <summary>Memoria que ocupa (BGRA).</summary>
    public long Cost => (long)PixelWidth * PixelHeight * 4;

    public ImageSource Source => Image;

    public static PageImage From(DecodedPage page)
    {
        var img = page.Image;
        var bmp = BitmapSource.Create(img.Width, img.Height, 96, 96, PixelFormats.Pbgra32, null, img.Pixels, img.Stride);
        bmp.Freeze();
        return new PageImage(bmp, img.Width, img.Height, page.Aspect, page.NaturalHeight, page.FullResolution);
    }

    /// <summary>Decodifica una página (para <see cref="PageLoader{T}"/>).</summary>
    public static PageImage? Decode(byte[] bytes, PageLoader<PageImage>.Request r)
    {
        // El ancho no se limita: una página apaisada mide lo que mida a ese alto.
        var page = PageDecoder.Decode(bytes, 0, r.MaxHeight, r.Crop);
        return page is null ? null : From(page);
    }

    /// <summary>Un cargador de páginas para la interfaz sobre un origen.</summary>
    public static PageLoader<PageImage> Loader(Koma.Formats.IPageSource source, string key, DecodedPageCache<PageImage> cache, int workers = 0) =>
        new(source, key, cache, Decode, p => p.Cost, p => p.PixelHeight, p => p.FullResolution, workers);
}
