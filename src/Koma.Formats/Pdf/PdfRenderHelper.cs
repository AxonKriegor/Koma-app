using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Koma.Formats.Pdf;

/// <summary>
/// El proceso ayudante que dibuja páginas de PDF (<c>Koma.exe --pdf-render</c>). PDFium dibuja de a una página por
/// proceso: con muchas páginas, la app las reparte entre varios ayudantes (<see cref="PdfHelperLauncher"/>), cada uno con
/// su PDFium, y así usa todos los núcleos.
/// </summary>
/// <remarks>
/// Pedido, por la entrada estándar (UTF-8, una línea cada cosa; así la ruta no pasa por la línea de órdenes): la ruta del
/// PDF, la calidad WebP (0 = sin WebP) y las páginas («0,3,6»). Respuesta, por la salida estándar: cada página como
/// [índice int32][largo int32][bytes], con largo −1 si esa no se pudo (la dibuja la app).
/// </remarks>
public static class PdfRenderHelper
{
    /// <summary>El argumento con el que Koma.exe arranca en modo ayudante.</summary>
    public const string Argument = "--pdf-render";

    /// <returns>0 bien; 1 no se pudo leer el PDF o la app ya no está; 2 pedido mal formado.</returns>
    public static int Run(Stream stdin, Stream stdout, PdfPageEncoder? encoder = null)
    {
        encoder ??= PngWriter.Encoder;
        string? path, quality, list;
        using (var r = new StreamReader(stdin, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true, leaveOpen: true))
        {
            path = r.ReadLine();
            quality = r.ReadLine();
            list = r.ReadLine();
        }
        if (string.IsNullOrEmpty(path) || !int.TryParse(quality, CultureInfo.InvariantCulture, out var q) || list is null) return 2;
        var pages = new List<int>();
        foreach (var s in list.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(s, CultureInfo.InvariantCulture, out var i)) return 2;
            pages.Add(i);
        }
        try
        {
            using var output = new BufferedStream(stdout, 1 << 16);
            using var doc = new PdfDocument(Koma.Core.IO.DiskGate.ReadAll(path));
            var header = new byte[8];
            foreach (var i in pages)
            {
                byte[]? data = null;
                try
                {
                    data = encoder(doc.Render(i), q > 0 ? q : null);
                }
                catch (Exception e) when (e is InvalidDataException or ArgumentException)
                {
                    // esa página la dibuja la app
                }
                BinaryPrimitives.WriteInt32LittleEndian(header, i);
                BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), data?.Length ?? -1);
                output.Write(header);
                if (data is not null) output.Write(data);
                output.Flush();
            }
            return 0;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
        {
            return 1; // la app ya no está, o no se pudo leer el PDF: la app dibuja lo que falte
        }
    }
}

/// <summary>
/// Arranca ayudantes <c>--pdf-render</c> y recibe sus páginas. El programa ayudante se recibe por parámetro (en Koma, la
/// ruta de Koma.exe), así esta biblioteca no sabe nada de cómo se llama la app.
/// </summary>
/// <param name="helperExe">El ejecutable que hace de ayudante (null: no hay; todo en este proceso).</param>
/// <param name="maxHelpers">Ayudantes a la vez entre todos los PDF (cada uno usa más o menos un núcleo); 0: ¾ de los núcleos.</param>
public sealed class PdfHelperLauncher(string? helperExe, int maxHelpers = 0) : IDisposable
{
    /// <summary>Con menos páginas para dibujar no vale la pena arrancar procesos.</summary>
    public const int MinPagesForHelpers = 6;

    public int MaxHelpers { get; } = maxHelpers > 0 ? maxHelpers : Math.Clamp(Environment.ProcessorCount * 3 / 4, 2, 24);

    private readonly SemaphoreSlim _slots = new(maxHelpers > 0 ? maxHelpers : Math.Clamp(Environment.ProcessorCount * 3 / 4, 2, 24));
    private int _started;

    /// <summary>Procesos ayudantes arrancados.</summary>
    public int HelpersStarted => Volatile.Read(ref _started);

    /// <summary>
    /// Dibuja <paramref name="pages"/> en procesos ayudantes y entrega cada una ya codificada (con el codificador que use
    /// el ayudante). Devuelve las que no llegaron (un ayudante que no arrancó o falló): esas se dibujan aquí.
    /// </summary>
    public async Task<List<int>> RenderAsync(string pdfPath, IReadOnlyList<int> pages, int? webpQuality, Func<int, byte[], ValueTask> deliver,
        CancellationToken ct)
    {
        if (helperExe is null || pages.Count == 0) return [.. pages];
        // Los lugares libres, al menos uno y unas 3 páginas por ayudante (arrancar uno cuesta un momento).
        var want = Math.Min(MaxHelpers, Math.Max(1, pages.Count / 3));
        await _slots.WaitAsync(ct);
        var got = 1;
        while (got < want && _slots.Wait(0)) got++;
        try
        {
            // Intercaladas: todos avanzan desde el principio del PDF.
            var parts = Enumerable.Range(0, got).Select(k => pages.Where((_, i) => i % got == k).ToList()).ToList();
            var missing = await Task.WhenAll(parts.Select(part => RunHelperAsync(pdfPath, part, webpQuality, deliver, ct)));
            return [.. missing.SelectMany(x => x).Order()];
        }
        finally
        {
            _slots.Release(got);
        }
    }

    private async Task<List<int>> RunHelperAsync(string pdfPath, List<int> pages, int? webpQuality, Func<int, byte[], ValueTask> deliver,
        CancellationToken ct)
    {
        var missing = new HashSet<int>(pages);
        Process? p = null;
        try
        {
            var psi = new ProcessStartInfo(helperExe!)
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true,
                StandardInputEncoding = new UTF8Encoding(false),
            };
            psi.ArgumentList.Add(PdfRenderHelper.Argument);
            psi.Environment["DOTNET_gcServer"] = "0"; // un núcleo cada uno: sin la memoria del recolector de servidor
            p = Process.Start(psi);
            if (p is null) return [.. missing];
            Interlocked.Increment(ref _started);
            var helper = p;
            using var stop = ct.Register(() => Kill(helper));
            await p.StandardInput.WriteLineAsync(pdfPath.AsMemory(), ct);
            await p.StandardInput.WriteLineAsync((webpQuality ?? 0).ToString(CultureInfo.InvariantCulture).AsMemory(), ct);
            await p.StandardInput.WriteLineAsync(string.Join(',', pages).AsMemory(), ct);
            p.StandardInput.Close();
            var output = p.StandardOutput.BaseStream;
            var header = new byte[8];
            while (await output.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct) == header.Length)
            {
                var index = BinaryPrimitives.ReadInt32LittleEndian(header);
                var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
                if (length < 0) continue; // esa falló allá: se dibuja aquí
                if (!missing.Contains(index) || length > 1 << 30) break; // no es lo pedido
                var data = new byte[length];
                if (await output.ReadAtLeastAsync(data, length, throwOnEndOfStream: false, ct) != length) break;
                missing.Remove(index);
                await deliver(index, data);
            }
            ct.ThrowIfCancellationRequested();
        }
        catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException)
        {
            ct.ThrowIfCancellationRequested(); // cortado por cancelar: no es un error
            // no arrancó o se cortó: lo que falta se dibuja aquí
        }
        finally
        {
            if (p is not null)
            {
                Kill(p);
                p.Dispose();
            }
        }
        return [.. missing.Order()];
    }

    private static void Kill(Process p)
    {
        try
        {
            if (!p.HasExited) p.Kill();
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // ya terminó
        }
    }

    public void Dispose() => _slots.Dispose();
}
