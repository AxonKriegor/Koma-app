using System.Windows.Media;
using System.Windows.Media.Imaging;
using Koma.UI.Imaging;

namespace Koma.UI.Controls;

/// <summary>Portada lista para los lomos: la imagen reducida y los colores del lomo.</summary>
public sealed record SpineArtInfo(BitmapSource? Image, BookcaseLayout.SpineColors Colors);

/// <summary>
/// Portadas de los lomos del estante: se decodifican una vez por serie (con <see cref="ImageCache.Loader"/>), fuera del
/// hilo de la interfaz y reducidas (cada lomo enseña solo una franja). Los colores del lomo se guardan para toda la
/// sesión; las imágenes, solo las últimas que se han usado (con unas 1.800 series no caben todas en memoria).
/// </summary>
public static class SpineArt
{
    /// <summary>Ancho al que se decodifica la portada: de sobra para una franja de 30–40 px.</summary>
    public const int DecodeWidth = 150;
    private const int MaxImages = 260;

    private static readonly object Gate = new();
    private static readonly Dictionary<string, BookcaseLayout.SpineColors> Colors = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, LinkedListNode<(string Path, BitmapSource Image)>> Images = new(StringComparer.OrdinalIgnoreCase);
    private static readonly LinkedList<(string Path, BitmapSource Image)> Recent = new();
    private static readonly Dictionary<string, Task<SpineArtInfo?>> Pending = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>La portada si ya está en memoria (sin esperar).</summary>
    public static SpineArtInfo? TryGet(string path)
    {
        lock (Gate)
        {
            if (!Colors.TryGetValue(path, out var colors)) return null;
            if (!Images.TryGetValue(path, out var node)) return new SpineArtInfo(null, colors);
            Recent.Remove(node);
            Recent.AddFirst(node);
            return new SpineArtInfo(node.Value.Image, colors);
        }
    }

    /// <summary>Decodifica la portada (una sola vez aunque la pidan muchos lomos a la vez).</summary>
    public static Task<SpineArtInfo?> GetAsync(string path)
    {
        if (TryGet(path) is { Image: not null } ready) return Task.FromResult<SpineArtInfo?>(ready);
        lock (Gate)
        {
            if (Pending.TryGetValue(path, out var running)) return running;
            var task = Task.Run(() => Load(path));
            Pending[path] = task;
            return task;
        }
    }

    /// <summary>Al cambiar una portada, se olvidan su imagen y sus colores.</summary>
    public static void Forget(string path)
    {
        lock (Gate)
        {
            Colors.Remove(path);
            if (Images.Remove(path, out var node)) Recent.Remove(node);
        }
    }

    private static SpineArtInfo? Load(string path)
    {
        try
        {
            var image = ImageCache.Decode(path, DecodeWidth);
            if (image is null) return null;

            BookcaseLayout.SpineColors colors;
            bool known;
            lock (Gate) known = Colors.TryGetValue(path, out colors);
            if (!known)
            {
                colors = ColorsOf(image);
                lock (Gate) Colors[path] = colors;
            }
            lock (Gate)
            {
                if (Images.TryGetValue(path, out var old)) Recent.Remove(old);
                Images[path] = Recent.AddFirst((path, image));
                while (Recent.Count > MaxImages)
                {
                    var last = Recent.Last!;
                    Recent.RemoveLast();
                    Images.Remove(last.Value.Path);
                }
            }
            return new SpineArtInfo(image, colors);
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
        finally
        {
            lock (Gate) Pending.Remove(path);
        }
    }

    /// <summary>Colores a partir de una versión diminuta de la portada (24 px de ancho).</summary>
    private static BookcaseLayout.SpineColors ColorsOf(BitmapSource image)
    {
        var scale = Math.Min(1, 24d / Math.Max(1, image.PixelWidth));
        BitmapSource small = new TransformedBitmap(image, new ScaleTransform(scale, scale));
        small = new FormatConvertedBitmap(small, PixelFormats.Bgra32, null, 0);
        var stride = small.PixelWidth * 4;
        var pixels = new byte[stride * small.PixelHeight];
        small.CopyPixels(pixels, stride, 0);
        return BookcaseLayout.ColorsFrom(pixels);
    }
}
