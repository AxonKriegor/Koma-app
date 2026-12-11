using System.IO;
using System.Windows.Media.Imaging;

namespace Koma.UI.Imaging;

/// <summary>
/// De dónde salen las imágenes de los controles (portadas, carátulas, lomos). La clave es una ruta o cualquier texto que
/// el cargador entienda (p. ej. la primera página de un CBZ): así los controles no dependen de dónde se guardan.
/// </summary>
public interface IImageLoader
{
    /// <summary>
    /// Imagen decodificada, reducida a <paramref name="decodeWidth"/> píxeles de ancho y congelada (se usa desde otros
    /// hilos), o null si no existe o no se puede leer. Se llama fuera del hilo de la interfaz.
    /// </summary>
    BitmapSource? Load(string key, int decodeWidth);
}

/// <summary>Cargador por defecto: archivos locales, leídos enteros al cargarlos (no se quedan bloqueados).</summary>
public sealed class FileImageLoader : IImageLoader
{
    public BitmapSource? Load(string key, int decodeWidth)
    {
        try
        {
            if (!File.Exists(key)) return null;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            image.UriSource = new Uri(key);
            if (decodeWidth > 0) image.DecodePixelWidth = decodeWidth;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception e) when (e is IOException or NotSupportedException or UriFormatException or ArgumentException or InvalidOperationException
                                      or System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        {
            return null; // imagen dañada o formato no admitido: el control muestra su alternativa
        }
    }
}

/// <summary>Imágenes decodificadas y congeladas, las más recientes primero (como mucho <see cref="Capacity"/>).</summary>
public static class ImageCache
{
    public const int Capacity = 400;
    private static readonly object Gate = new();
    private static readonly Dictionary<string, LinkedListNode<(string Key, BitmapSource Image)>> Map = [];
    private static readonly LinkedList<(string Key, BitmapSource Image)> Order = new();
    private static readonly Dictionary<string, Task<BitmapSource?>> Pending = [];
    private static readonly SemaphoreSlim Decoders = new(Math.Clamp(Environment.ProcessorCount / 2, 2, 4));
    private static IImageLoader _loader = new FileImageLoader();

    /// <summary>Cargador de todas las imágenes de Koma.UI. La aplicación puede poner el suyo al arrancar.</summary>
    public static IImageLoader Loader
    {
        get => _loader;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            _loader = value;
            Clear();
        }
    }

    private static string Key(string path, int width) => $"{width}|{path}";

    public static BitmapSource? TryGet(string path, int width)
    {
        lock (Gate)
        {
            if (!Map.TryGetValue(Key(path, width), out var node)) return null;
            Order.Remove(node);
            Order.AddFirst(node);
            return node.Value.Image;
        }
    }

    /// <summary>Decodifica en segundo plano (una sola vez aunque la pidan varios controles a la vez) y la guarda.</summary>
    public static Task<BitmapSource?> LoadAsync(string path, int width)
    {
        var key = Key(path, width);
        lock (Gate)
        {
            if (Map.TryGetValue(key, out var node)) return Task.FromResult<BitmapSource?>(node.Value.Image);
            if (Pending.TryGetValue(key, out var running)) return running;
            var task = Task.Run(async () =>
            {
                await Decoders.WaitAsync().ConfigureAwait(false);
                try { return Decode(path, width); }
                finally { Decoders.Release(); }
            });
            Pending[key] = task;
            _ = task.ContinueWith(t =>
            {
                lock (Gate)
                {
                    Pending.Remove(key);
                    if (t.Status == TaskStatus.RanToCompletion && t.Result is { } image) Add(key, image);
                }
            }, TaskScheduler.Default);
            return task;
        }
    }

    /// <summary>Decodifica al momento con <see cref="Loader"/> (sin guardarla). Un fallo del cargador cuenta como «sin imagen».</summary>
    public static BitmapSource? Decode(string path, int width)
    {
        try
        {
            return _loader.Load(path, width);
        }
        catch (Exception e) when (e is IOException or NotSupportedException or InvalidOperationException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>La guarda en la caché (también la usa el convertidor de imágenes con lo que decodifica al momento).</summary>
    public static void Add(string path, int width, BitmapSource image)
    {
        lock (Gate) Add(Key(path, width), image);
    }

    private static void Add(string key, BitmapSource image)
    {
        if (Map.TryGetValue(key, out var old)) Order.Remove(old);
        Map[key] = Order.AddFirst((key, image));
        while (Order.Count > Capacity)
        {
            Map.Remove(Order.Last!.Value.Key);
            Order.RemoveLast();
        }
    }

    /// <summary>Al cambiar una portada (personalizada), las copias anteriores de ese archivo dejan de valer.</summary>
    public static void Forget(string path)
    {
        lock (Gate)
        {
            foreach (var node in Order.Where(n => n.Key.EndsWith("|" + path, StringComparison.Ordinal)).ToList())
            {
                Map.Remove(node.Key);
                Order.Remove(node);
            }
        }
    }

    public static void Clear()
    {
        lock (Gate)
        {
            Map.Clear();
            Order.Clear();
        }
    }
}
