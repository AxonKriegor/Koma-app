using System.Globalization;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Koma.Contracts.Compressor;

namespace Koma.Compressor.Views.ViewModels;

/// <summary>Una opción de una lista desplegable: el valor y su texto.</summary>
public sealed record Choice<T>(T Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>Lo que comparten las pantallas del Compresor: el servicio y de dónde salen las carpetas de Ajustes › Rutas.</summary>
/// <param name="Folders">Las carpetas «Por revisar» y «Listos» que eligió el usuario (las lee el shell de core.db); null = las del módulo.</param>
/// <param name="Reveal">Mostrar un archivo o una carpeta en el Explorador (las pruebas lo cambian).</param>
/// <param name="Read">Abrir un CBZ en el lector de Koma (en su propio proceso); null = sin lector (no se ofrece).</param>
public sealed record CompressorContext(ICompressorService Service, Func<CompressorFolders?>? Folders = null, Action<string>? Reveal = null,
    Action<string>? Read = null)
{
    public CompressorFolders? CurrentFolders => Folders?.Invoke();

    public bool CanRead => Read is not null;

    public void Show(string path) => (Reveal ?? Explorer.Reveal)(path);
}

/// <summary>Tamaños y tiempos legibles.</summary>
public static class Format
{
    public static string Bytes(long b) => b switch
    {
        >= 1L << 30 => (b / (double)(1L << 30)).ToString("0.00", CultureInfo.CurrentCulture) + " GB",
        >= 1L << 20 => (b / (double)(1L << 20)).ToString("0.0", CultureInfo.CurrentCulture) + " MB",
        >= 1L << 10 => (b / 1024.0).ToString("0", CultureInfo.CurrentCulture) + " KB",
        _ => b + " B",
    };

    /// <summary>«−66 %», «+2 %» o «igual».</summary>
    public static string Percent(long before, long after)
    {
        if (before <= 0) return "";
        var saving = 1 - (double)after / before;
        return saving >= 0.005 ? $"−{saving:P0}" : saving <= -0.005 ? $"+{-saving:P0}" : "igual";
    }

    public static string Clock(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t:mm\\:ss}" : t.ToString(@"mm\:ss");

    /// <summary>El mensaje de un error que llega del módulo (sin el envoltorio técnico del IPC).</summary>
    public static string Error(Exception e)
    {
        var message = e.Message;
        // StreamJsonRpc antepone el tipo de la excepción remota; lo útil para el usuario es el texto en español.
        var cut = message.IndexOf(": ", StringComparison.Ordinal);
        return cut > 0 && message[..cut].Contains("Exception", StringComparison.Ordinal) ? message[(cut + 2)..] : message;
    }
}

/// <summary>Imágenes que llegan del módulo (JPEG) listas para la pantalla.</summary>
public static class Images
{
    public static ImageSource? FromJpeg(byte[]? jpeg)
    {
        if (jpeg is null || jpeg.Length == 0) return null;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = new MemoryStream(jpeg, writable: false);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception e) when (e is NotSupportedException or FileFormatException or InvalidOperationException or IOException)
        {
            return null;
        }
    }
}

/// <summary>El Explorador de Windows (abrir una carpeta o marcar un archivo).</summary>
public static class Explorer
{
    public static void Reveal(string path)
    {
        try
        {
            var args = File.Exists(path) ? $"/select,\"{path}\"" : $"\"{path}\"";
            if (File.Exists(path) || Directory.Exists(path))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", args) { UseShellExecute = false });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // sin Explorador (raro): no pasa nada
        }
    }
}
