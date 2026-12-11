using System.Windows;
using System.Windows.Controls;
using Koma.UI.Imaging;

namespace Koma.UI.Controls;

/// <summary>
/// Portadas sin bloquear la interfaz: <c>c:AsyncImage.Path</c> pone en un <see cref="Image"/> la imagen decodificada en
/// segundo plano por <see cref="ImageCache.Loader"/> (reducida a <c>DecodeWidth</c>) y la guarda en una caché en memoria.
/// Al recorrer el carrusel o la cuadrícula, una portada ya vista aparece al instante y una nueva no detiene la animación
/// mientras se lee del disco.
/// </summary>
public static class AsyncImage
{
    public static readonly DependencyProperty PathProperty =
        DependencyProperty.RegisterAttached("Path", typeof(string), typeof(AsyncImage), new PropertyMetadata(null, OnChanged));

    public static readonly DependencyProperty DecodeWidthProperty =
        DependencyProperty.RegisterAttached("DecodeWidth", typeof(int), typeof(AsyncImage), new PropertyMetadata(360, OnChanged));

    public static string? GetPath(DependencyObject d) => (string?)d.GetValue(PathProperty);
    public static void SetPath(DependencyObject d, string? value) => d.SetValue(PathProperty, value);
    public static int GetDecodeWidth(DependencyObject d) => (int)d.GetValue(DecodeWidthProperty);
    public static void SetDecodeWidth(DependencyObject d, int value) => d.SetValue(DecodeWidthProperty, value);

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Image image) return;
        var path = GetPath(image);
        var width = GetDecodeWidth(image);
        if (string.IsNullOrEmpty(path))
        {
            image.Source = null;
            return;
        }
        if (ImageCache.TryGet(path, width) is { } cached)
        {
            image.Source = cached;
            return;
        }
        // Otra portada (elemento reciclado): fuera la anterior mientras llega la nueva.
        image.Source = null;
        _ = LoadAsync(image, path, width);
    }

    private static async Task LoadAsync(Image image, string path, int width)
    {
        var source = await ImageCache.LoadAsync(path, width);
        // Si mientras tanto la imagen pasó a otra serie, no se pisa.
        if (source is not null && GetPath(image) == path && GetDecodeWidth(image) == width) image.Source = source;
    }
}
