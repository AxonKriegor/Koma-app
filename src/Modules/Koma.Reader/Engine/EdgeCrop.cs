namespace Koma.Reader.Engine;

/// <summary>Píxeles que se quitan de cada lado de una página (recorte de bordes).</summary>
public readonly record struct CropBox(int Left, int Top, int Right, int Bottom)
{
    public static CropBox None => default;
    public bool IsEmpty => Left == 0 && Top == 0 && Right == 0 && Bottom == 0;
    public int WidthOf(int width) => Math.Max(1, width - Left - Right);
    public int HeightOf(int height) => Math.Max(1, height - Top - Bottom);
}

/// <summary>Qué bordes se recortan al decodificar.</summary>
public enum CropMode
{
    /// <summary>Ninguno: la página entera.</summary>
    None,
    /// <summary>Solo los lados (modos continuo y webtoon: arriba y abajo son la separación entre viñetas).</summary>
    Sides,
    /// <summary>Los cuatro.</summary>
    All,
}

/// <summary>
/// Recorte automático de bordes: busca, en cada lado de la página, las filas o columnas uniformes
/// de blanco o de negro (con tolerancia, para el papel amarillento y el polvo de los escaneos) y las quita al mostrarla.
/// Cada lado decide su color por la línea del borde (arriba blanco y abajo negro, por ejemplo). Nunca recorta más de
/// <see cref="MaxPerSide"/> de un lado ni deja la página en nada, y deja un pequeño margen para no pegar el dibujo al borde.
/// </summary>
public static class EdgeCrop
{
    /// <summary>Diferencia de luminosidad (0-255) con el blanco o el negro puros que aún cuenta como margen.</summary>
    public const int DefaultTolerance = 28;
    /// <summary>Parte de la línea que tiene que ser de margen (el resto puede ser polvo o ruido del escaneo).</summary>
    public const double BlankRatio = 0.985;
    /// <summary>Lo más que se recorta de un lado.</summary>
    public const double MaxPerSide = 0.35;
    /// <summary>Margen que se deja tras recortar (parte del lado).</summary>
    public const double Padding = 0.006;

    private enum Edge { None, White, Black }

    /// <summary>Recorte de una imagen BGRA (8 bits por canal, 4 bytes por píxel).</summary>
    /// <param name="stride">Bytes por fila (puede ser mayor que width × 4).</param>
    /// <param name="topAndBottom">
    /// Recortar también arriba y abajo. Sin ello (modo continuo, webtoon) solo se quitan los márgenes izquierdo y derecho:
    /// el espacio arriba y abajo de cada tira es parte de la separación entre viñetas.
    /// </param>
    public static CropBox Detect(ReadOnlySpan<byte> bgra, int width, int height, int stride, int tolerance = DefaultTolerance, bool topAndBottom = true)
    {
        if (width < 8 || height < 8 || bgra.Length < (long)stride * (height - 1) + width * 4) return CropBox.None;
        tolerance = Math.Clamp(tolerance, 0, 120);

        // Arriba y abajo: filas enteras. Si desde arriba todo es margen, la página está en blanco: no se toca.
        var maxY = (int)(height * MaxPerSide);
        var blankFromTop = Scan(bgra, width, height, stride, tolerance, horizontal: true, from: 0, step: 1, limit: height, 0, width);
        if (blankFromTop >= height) return CropBox.None;
        var top = Math.Min(blankFromTop, maxY);
        var bottom = Scan(bgra, width, height, stride, tolerance, horizontal: true, from: height - 1, step: -1, limit: maxY, 0, width);
        // Izquierda y derecha: columnas, solo entre lo que queda de alto.
        var maxX = (int)(width * MaxPerSide);
        var y0 = top;
        var y1 = height - bottom;
        if (y1 - y0 < 8) return CropBox.None; // la página entera es margen (en blanco): no se toca
        var left = Scan(bgra, width, height, stride, tolerance, horizontal: false, from: 0, step: 1, limit: maxX, y0, y1);
        var right = Scan(bgra, width, height, stride, tolerance, horizontal: false, from: width - 1, step: -1, limit: maxX, y0, y1);

        var padX = (int)Math.Round(width * Padding);
        var padY = (int)Math.Round(height * Padding);
        // Los márgenes de arriba y abajo se miden igual (para buscar los laterales solo entre el dibujo), pero se respetan.
        var box = topAndBottom
            ? new CropBox(Pad(left, padX), Pad(top, padY), Pad(right, padX), Pad(bottom, padY))
            : new CropBox(Pad(left, padX), 0, Pad(right, padX), 0);
        return box.WidthOf(width) < width / 4 || box.HeightOf(height) < height / 4 ? CropBox.None : box;
    }

    private static int Pad(int found, int pad) => found <= pad ? 0 : found - pad;

    /// <summary>Cuántas líneas desde el borde son margen del mismo color que la primera.</summary>
    private static int Scan(ReadOnlySpan<byte> px, int width, int height, int stride, int tol, bool horizontal, int from, int step, int limit,
        int start, int end)
    {
        var edge = Classify(px, width, stride, tol, horizontal, from, start, end);
        if (edge == Edge.None) return 0;
        var count = 1;
        var line = from + step;
        while (count < limit && line >= 0 && line < (horizontal ? height : width)
               && Classify(px, width, stride, tol, horizontal, line, start, end) == edge)
        {
            count++;
            line += step;
        }
        return count;
    }

    /// <summary>¿La línea (fila o columna) es margen blanco, margen negro o tiene dibujo?</summary>
    private static Edge Classify(ReadOnlySpan<byte> px, int width, int stride, int tol, bool horizontal, int line, int start, int end)
    {
        int white = 0, black = 0, total = end - start;
        if (total <= 0) return Edge.None;
        var allowed = total - (int)Math.Ceiling(total * BlankRatio); // píxeles que pueden no ser margen
        int misfitWhite = 0, misfitBlack = 0;
        for (var i = start; i < end; i++)
        {
            var o = horizontal ? line * stride + i * 4 : i * stride + line * 4;
            // Luminosidad (Rec. 601) de BGRA; lo transparente cuenta como margen de los dos colores.
            int luma;
            if (px[o + 3] < 128) luma = -1;
            else luma = (px[o + 2] * 299 + px[o + 1] * 587 + px[o] * 114) / 1000;
            var isWhite = luma < 0 || luma >= 255 - tol;
            var isBlack = luma < 0 || luma <= tol;
            if (isWhite) white++; else misfitWhite++;
            if (isBlack) black++; else misfitBlack++;
            // Ya no puede ser margen de ningún color: se deja de mirar.
            if (misfitWhite > allowed && misfitBlack > allowed) return Edge.None;
        }
        if (misfitWhite <= allowed && white >= black) return Edge.White;
        if (misfitBlack <= allowed) return Edge.Black;
        return misfitWhite <= allowed ? Edge.White : Edge.None;
    }
}
