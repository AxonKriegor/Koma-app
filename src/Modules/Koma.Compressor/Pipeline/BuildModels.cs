using Koma.Cbz;
using Koma.Cbz.Optimize;
using Koma.Contracts.Compressor;
using Koma.Formats;
using Koma.Formats.Pdf;

namespace Koma.Compressor.Pipeline;

/// <param name="Renumber">Páginas renombradas 001, 002… en orden: la primera (la portada) va primero en cualquier lector.</param>
/// <param name="WebpQuality">Pasar las páginas JPG/PNG a WebP con esta calidad (con pérdida); null = dejarlas como vienen.</param>
/// <param name="Recycle">
/// Manda un archivo a la papelera. Si un .cbz rehecho en su sitio tiene páginas pasadas a WebP, el original va a la papelera
/// en vez de pisarse (la conversión pierde calidad: así se puede recuperar).
/// </param>
/// <param name="OnPage">Cada página terminada, desde los hilos que comprimen (para mostrar el trabajo en vivo): que sea rápido.</param>
/// <param name="SplitStrips">
/// Con WebP: las tiras de webtoon más altas que lo que admite WebP (16383 px) se cortan en partes («005_01», «005_02»…)
/// y cada parte va en WebP. Sin esto, esas tiras quedan como venían. Nunca en un capítulo con chapter.json.
/// </param>
/// <param name="GuessInfo">Completar en ComicInfo.xml la serie, el número y el tomo que digan los nombres (sin pisar lo que ya traiga).</param>
/// <param name="WebpForChapters">
/// Un capítulo descargado por Koma (con chapter.json) conserva siempre los nombres de sus páginas y solo pasa a WebP con esto
/// (D-06): «001.jpg» → «001.webp», el chapter.json al día y <c>optimizedQuality</c> anotado.
/// </param>
public sealed record BuildOptions(
    CompressionMode Compression = CompressionMode.Best, bool OptimizePng = true, bool Renumber = true,
    ExistingFileMode Existing = ExistingFileMode.KeepBoth, int? WebpQuality = null, Action<string>? Recycle = null,
    Action<PageDone>? OnPage = null, bool SplitStrips = true, bool GuessInfo = true, bool WebpForChapters = false);

public sealed record BuildProgress(int Done, int Total, string Stage);

/// <summary>Una página ya lista para el CBZ: cómo venía y cómo quedó.</summary>
/// <param name="From">Formato original (jpg, png…; pdf si se dibujó de un PDF).</param>
/// <param name="FromBytes">Lo que pesaba (0 en una página de PDF dibujada: no tiene peso propio).</param>
/// <param name="ToBytes">Lo que ocupa dentro del CBZ (una tira cortada: todas sus partes).</param>
/// <param name="Parts">En cuántas partes se cortó (1: no se cortó).</param>
public sealed record PageDone(string Cbz, string Name, string From, long FromBytes, string To, long ToBytes, int Parts = 1);

/// <param name="InputBytes">Lo que ocupaba el original (las imágenes, o el archivo comprimido).</param>
/// <param name="Deflated">Páginas que se guardaron comprimidas (las demás, tal cual: no ganaban nada).</param>
/// <param name="PngOptimized">PNG que quedaron más chicos sin cambiar ningún píxel.</param>
/// <param name="Webp">Páginas pasadas a WebP.</param>
/// <param name="Recycled">El original (.cbz rehecho en su sitio) quedó en la papelera.</param>
/// <param name="PdfOriginal">Páginas de un PDF escaneado que se sacaron con su foto original, sin volver a dibujarlas.</param>
/// <param name="Pages">Páginas del CBZ (las partes de una tira cortada cuentan cada una).</param>
/// <param name="Strips">Tiras de webtoon cortadas en partes para pasarlas a WebP.</param>
/// <param name="KeptNames">Era un capítulo con chapter.json: los nombres de página quedaron como estaban.</param>
public sealed record BuildResult(
    string Output, int Pages, long InputBytes, long OutputBytes, int Deflated, int PngOptimized, TimeSpan Elapsed, bool Skipped = false,
    int Webp = 0, bool Recycled = false, int PdfOriginal = 0, int Strips = 0, bool KeptNames = false)
{
    public double Saving => InputBytes > 0 ? 1 - (double)OutputBytes / InputBytes : 0;
}

/// <summary>
/// Lo que la tubería necesita del proceso: cómo se abren los orígenes y quién dibuja los PDF. Uno por proceso (el módulo,
/// el modo sin ventana o las pruebas).
/// </summary>
/// <param name="Helpers">Ayudantes <c>Koma.exe --pdf-render</c> (null: los PDF se dibujan en este proceso).</param>
/// <param name="UseDiskGate">Turnos de disco (<see cref="Koma.Core.IO.DiskGate"/>): de a uno en un disco mecánico, de a ocho en un SSD.</param>
public sealed record PipelineEnvironment(string? CacheDirectory = null, PdfHelperLauncher? Helpers = null, bool UseDiskGate = true)
{
    public static readonly PipelineEnvironment Default = new();

    /// <summary>
    /// Las páginas de PDF dibujadas van en WebP (o en JPEG de calidad alta si no se pidió WebP), con el codificador de
    /// Koma.Cbz; es el mismo que usa el ayudante <c>--pdf-render</c>.
    /// </summary>
    public static readonly PdfPageEncoder PdfEncoder = (p, q) => WebpEncoder.EncodeBgra(p.Width, p.Height, p.Stride, p.Bgra, q);

    /// <summary>
    /// Los orígenes no piden turno de disco por su cuenta: la tubería lo toma una vez para leer todo un CBZ en orden (en
    /// un disco mecánico, leer de a una página por turno haría saltar el cabezal entre varios CBZ).
    /// </summary>
    internal PageSourceOptions SourceOptions => new(CacheDirectory, PdfEncoder, UseDiskGate: false);
}
