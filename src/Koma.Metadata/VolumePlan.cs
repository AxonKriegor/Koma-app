using System.Globalization;
using Koma.Core.Naming;

namespace Koma.Metadata;

/// <summary>Un tomo armado por el usuario: un tramo de capítulos (desde–hasta) o una lista de números.</summary>
/// <param name="Number">Número del tomo (1, 2…): es el que va en el nombre y en el ComicInfo.xml del CBZ.</param>
/// <param name="Label">Nombre opcional («Arco de Namek»).</param>
/// <param name="Chapters">Si tiene números, el tomo es esa lista y no el tramo.</param>
public sealed record UserVolume(int Number, string? Label, ChapterNumber? From, ChapterNumber? To, IReadOnlyList<ChapterNumber>? Chapters = null)
{
    public bool IsList => Chapters is { Count: > 0 };

    public bool Contains(ChapterNumber n) =>
        IsList ? Chapters!.Any(c => c.Value == n.Value) : From is { } a && To is { } b && n >= a && n <= b;

    /// <summary>Primer capítulo del tomo (para ordenar).</summary>
    public ChapterNumber? First => IsList ? Chapters!.Min() : From;

    public string Title => string.IsNullOrWhiteSpace(Label) ? $"Tomo {Number}" : $"Tomo {Number} · {Label.Trim()}";
}

/// <summary>
/// Los tomos propios de una serie: los que armó el usuario o, si no, un tamaño fijo («cada 8 capítulos»). Lógica pura:
/// la usan el catálogo (vista por tomos), el estante y la creación de un CBZ por tomo.
/// </summary>
/// <remarks>
/// Prioridad al agrupar (en <see cref="ChapterCatalog"/>): tomos del usuario → tamaño fijo de la serie → tomos de la obra
/// (MangaDex) → bloques de 10.
/// </remarks>
public sealed record VolumePlan(IReadOnlyList<UserVolume> Volumes, int? ChaptersPerVolume = null)
{
    public const int MaxVolumes = 500;
    public const int MaxChaptersPerVolume = 500;

    public static VolumePlan Empty { get; } = new([]);

    public bool IsEmpty => Volumes.Count == 0 && ChaptersPerVolume is null;

    /// <summary>El tomo de un capítulo según el plan (null: el plan no lo dice).</summary>
    public int? VolumeOf(ChapterNumber n)
    {
        if (Volumes.Count > 0) return Volumes.FirstOrDefault(v => v.Contains(n))?.Number;
        return ChaptersPerVolume is { } size ? FixedVolume(n, size) : null;
    }

    /// <summary>Tomo de un capítulo con tamaño fijo: 1…N en el 1, N+1…2N en el 2; lo de antes del 1 (prólogo, 0.5) va en el 1.</summary>
    public static int FixedVolume(ChapterNumber n, int size)
    {
        size = Math.Max(1, size);
        return n.Value < 1 ? 1 : (int)Math.Floor((n.Value - 1) / size) + 1;
    }

    /// <summary>Qué tiene mal una lista de tomos (vacío si está bien): números repetidos, tramos al revés o que se pisan.</summary>
    public static IReadOnlyList<string> Problems(IReadOnlyList<UserVolume> volumes)
    {
        var problems = new List<string>();
        if (volumes.Count > MaxVolumes) problems.Add($"Son demasiados tomos (como mucho {MaxVolumes}).");
        foreach (var g in volumes.GroupBy(v => v.Number).Where(g => g.Count() > 1))
            problems.Add($"El tomo {g.Key} está repetido.");
        foreach (var v in volumes)
        {
            if (v.Number < 1) problems.Add("El número de tomo tiene que ser 1 o más.");
            else if (!v.IsList && (v.From is null || v.To is null)) problems.Add($"Al tomo {v.Number} le falta desde qué capítulo y hasta cuál.");
            else if (!v.IsList && v.From > v.To) problems.Add($"En el tomo {v.Number}, «desde» es mayor que «hasta».");
        }
        if (problems.Count > 0) return problems;
        for (var i = 0; i < volumes.Count; i++)
        {
            for (var j = i + 1; j < volumes.Count; j++)
            {
                if (Overlaps(volumes[i], volumes[j]) is { } shared)
                    problems.Add($"Los tomos {volumes[i].Number} y {volumes[j].Number} comparten el capítulo {shared.Text}.");
            }
        }
        return problems;
    }

    /// <summary>Un capítulo que está en los dos tomos, o null.</summary>
    private static ChapterNumber? Overlaps(UserVolume a, UserVolume b)
    {
        if (a.IsList) return a.Chapters!.Where(b.Contains).Cast<ChapterNumber?>().FirstOrDefault();
        if (b.IsList) return b.Chapters!.Where(a.Contains).Cast<ChapterNumber?>().FirstOrDefault();
        var from = a.From!.Value > b.From!.Value ? a.From.Value : b.From.Value;
        var to = a.To!.Value < b.To!.Value ? a.To.Value : b.To.Value;
        return from <= to ? from : null;
    }

    /// <summary>Los capítulos que no caen en ningún tomo (para avisar).</summary>
    public static IReadOnlyList<ChapterNumber> Uncovered(IReadOnlyList<UserVolume> volumes, IEnumerable<ChapterNumber> chapters) =>
        chapters.Where(c => !volumes.Any(v => v.Contains(c))).Distinct().Order().ToList();

    /// <summary>«Repartir cada N»: un tomo por cada N capítulos (por número, como <see cref="FixedVolume"/>), con su tramo real.</summary>
    public static List<UserVolume> Split(IEnumerable<ChapterNumber> chapters, int size) =>
        chapters.Distinct().GroupBy(c => FixedVolume(c, size)).OrderBy(g => g.Key)
            .Select(g => new UserVolume(g.Key, null, g.Min(), g.Max())).ToList();

    /// <summary>
    /// Los tomos de la obra (tomo → capítulos, de MangaDex o de los metadatos) como tramos editables. Los tomos que no son
    /// un número entero (o sin tomo) quedan fuera; si dos tomos se pisan, el segundo empieza después del primero.
    /// </summary>
    public static List<UserVolume> FromWork(IEnumerable<(ChapterNumber Number, string? Volume)> chapters)
    {
        var list = chapters.ToList();
        var ranges = list.Where(c => c.Volume is not null && int.TryParse(c.Volume, NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v > 0)
            .GroupBy(c => int.Parse(c.Volume!, CultureInfo.InvariantCulture))
            .Select(g => new UserVolume(g.Key, null, g.Min(c => c.Number), g.Max(c => c.Number)))
            .OrderBy(v => v.Number).ToList();
        // Un capítulo que la obra repite en dos tomos no rompe la validación: el tomo siguiente empieza después.
        for (var i = 1; i < ranges.Count; i++)
        {
            var prev = ranges[i - 1];
            if (ranges[i].From <= prev.To)
            {
                var later = list.Select(c => c.Number).Where(n => n > prev.To!.Value && n <= ranges[i].To!.Value).ToList();
                ranges[i] = ranges[i] with { From = later.Count > 0 ? later.Min() : null };
            }
        }
        return ranges.Where(r => r.From is not null && r.From <= r.To).ToList();
    }
}
