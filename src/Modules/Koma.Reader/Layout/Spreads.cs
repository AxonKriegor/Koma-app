namespace Koma.Reader.Layout;

/// <summary>Una o dos páginas (posiciones en el archivo, desde 0) que se ven juntas.</summary>
public readonly record struct SpreadSlots(int First, int? Second)
{
    public bool IsSingle => Second is null;

    public bool Contains(int page) => First == page || Second == page;

    /// <summary>La última página de la vista (la que cuenta como «leída hasta aquí»).</summary>
    public int Last => Second ?? First;
}

/// <summary>
/// Disposición de las páginas. Simple: una página por vista. Doble: con «portada
/// sola», la página 1 va sola; dos páginas van juntas solo si las dos son verticales (más altas que anchas): una apaisada o cuadrada (una doble página escaneada entera) va
/// sola, y la que queda sola antes de ella también; tras cada una el emparejamiento vuelve a empezar. «Desplazar la doble
/// página» (Ctrl+Mayús+← / →) hace empezar un par en otra página (<paramref name="starts"/>), para cuadrar los tomos
/// desalineados. El modo manga no cambia los pares: solo en qué lado se pinta cada página (<see cref="Sides"/>).
/// </summary>
public static class BookSpreads
{
    /// <summary>Página que no va en pareja: no es más alta que ancha (las de tamaño desconocido sí se emparejan).</summary>
    public static bool IsWide(int width, int height) => width > 0 && height > 0 && width >= height;

    /// <summary>Lo mismo según su proporción ancho / alto (0 = desconocida).</summary>
    public static bool IsWide(double aspect) => aspect >= 1;

    /// <param name="wide">Para cada página, si no va en pareja (apaisada o cuadrada; girada de lado, al revés).</param>
    /// <param name="coverAlone">La primera página va sola (portada). Sin ella, las páginas se emparejan desde la primera.</param>
    /// <param name="shift">Desplazar el par: una página sola más al principio (tras la portada, si va sola).</param>
    /// <param name="starts">Páginas que empiezan una vista (no se emparejan con la anterior): las de «desplazar».</param>
    public static List<SpreadSlots> Pair(IReadOnlyList<bool> wide, bool coverAlone = true, bool shift = false, IReadOnlySet<int>? starts = null)
    {
        var spreads = new List<SpreadSlots>(wide.Count / 2 + 2);
        var alone = (coverAlone ? 1 : 0) + (shift ? 1 : 0);
        var i = 0;
        while (i < Math.Min(alone, wide.Count)) spreads.Add(new SpreadSlots(i++, null));
        while (i < wide.Count)
        {
            if (wide[i] || i + 1 >= wide.Count || wide[i + 1] || starts is not null && starts.Contains(i + 1))
            {
                spreads.Add(new SpreadSlots(i, null));
                i++;
            }
            else
            {
                spreads.Add(new SpreadSlots(i, i + 1));
                i += 2;
            }
        }
        return spreads;
    }

    /// <summary>Una página por vista.</summary>
    public static List<SpreadSlots> Single(int count) => Enumerable.Range(0, count).Select(i => new SpreadSlots(i, null)).ToList();

    /// <summary>
    /// Qué página va en cada lado: de derecha a izquierda (manga) la primera del par va a la derecha; de izquierda a
    /// derecha, a la izquierda. Una página sola va en el centro (Left, sin Right).
    /// </summary>
    public static (int Left, int? Right) Sides(SpreadSlots spread, bool rightToLeft) =>
        spread.Second is not { } second ? (spread.First, null)
        : rightToLeft ? (second, spread.First) : (spread.First, second);

    /// <summary>La vista que contiene la página (la primera si no está en ninguna).</summary>
    public static int IndexOf(IReadOnlyList<SpreadSlots> spreads, int page)
    {
        // Las vistas van en orden: búsqueda binaria por la primera página.
        int lo = 0, hi = spreads.Count - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            var s = spreads[mid];
            if (s.Contains(page)) return mid;
            if (page < s.First) hi = mid - 1; else lo = mid + 1;
        }
        return 0;
    }
}
