namespace Koma.Server.Epub;

/// <summary>Pantalla de un lector de tinta electrónica (resolución en vertical).</summary>
public sealed record EpubProfile(string Id, string Name, int Width, int Height)
{
    public override string ToString() => Width > 0 ? $"{Name} · {Width}×{Height}" : Name;

    public static readonly IReadOnlyList<EpubProfile> All =
    [
        new("paperwhite5", "Kindle Paperwhite (2021 o posterior)", 1236, 1648),
        new("paperwhite", "Kindle Paperwhite 3/4 · Kindle (2022)", 1072, 1448),
        new("kindle", "Kindle básico (hasta 2019)", 600, 800),
        new("oasis", "Kindle Oasis", 1264, 1680),
        new("scribe", "Kindle Scribe", 1860, 2480),
        new("clara", "Kobo Clara HD / 2E / BW / Colour", 1072, 1448),
        new("libra", "Kobo Libra H2O / 2 / Colour", 1264, 1680),
        new("sage", "Kobo Sage / Forma", 1440, 1920),
        new("elipsa", "Kobo Elipsa", 1404, 1872),
        new("custom", "Personalizado", 0, 0),
        new("original", "Tamaño original (sin redimensionar)", 0, 0),
    ];

    public static EpubProfile Find(string? id) => All.FirstOrDefault(p => p.Id == id) ?? All[0];
}

/// <summary>Opciones de la exportación para tinta electrónica.</summary>
/// <param name="Width">Ancho máximo de página (0: sin redimensionar).</param>
/// <param name="Height">Alto máximo de página (0: sin redimensionar).</param>
/// <param name="Grayscale">Escala de grises (JPEG de un canal: más pequeño y como lo mostrará la pantalla).</param>
/// <param name="Trim">Recorta los márgenes lisos (blancos o negros) de cada página.</param>
/// <param name="RightToLeft">Lectura de derecha a izquierda (manga).</param>
public sealed record EpubOptions(int Width, int Height, bool Grayscale, bool Trim, bool RightToLeft, int Quality = 85);
