using Koma.Compressor.Pipeline;
using Koma.Formats.Pdf;

namespace Koma.Compressor;

/// <summary>
/// El ayudante que dibuja páginas de PDF (<c>Koma.exe --pdf-render</c>): lo lanza el Compresor (<see cref="PdfHelperLauncher"/>)
/// para repartir un PDF entre varios PDFium, uno por proceso. Recibe el pedido por la entrada estándar y devuelve cada página
/// ya codificada en WebP (o JPEG de calidad alta sin WebP) con el codificador de Koma.Cbz, el mismo que usa la tubería.
/// </summary>
/// <remarks>No escribe nada más en la salida estándar (es binaria) ni abre el registro: no necesita la carpeta de datos.</remarks>
public static class CompressorPdfHelper
{
    /// <summary>0 bien; 1 no se pudo leer el PDF o la app ya no está; 2 pedido mal formado (los de <see cref="PdfRenderHelper.Run"/>).</summary>
    public static int Run()
    {
        using var stdin = Console.OpenStandardInput();
        using var stdout = Console.OpenStandardOutput();
        return Run(stdin, stdout);
    }

    public static int Run(Stream stdin, Stream stdout) => PdfRenderHelper.Run(stdin, stdout, PipelineEnvironment.PdfEncoder);
}
