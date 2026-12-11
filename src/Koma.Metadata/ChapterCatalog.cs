using System.Globalization;
using Koma.Core.Naming;

namespace Koma.Metadata;

/// <summary>Proveedores del catálogo de capítulos (columna Provider de ChapterCatalog y ChapterCatalogSync).</summary>
public static class CatalogProvider
{
    /// <summary>La fuente de la serie (ZonaTMO, MangaDex como fuente…): lo que se puede descargar.</summary>
    public const string Source = "fuente";
    /// <summary>Agregado de MangaDex: tomos y números publicados.</summary>
    public const string MangaDex = "mangadex";
    /// <summary>MangaUpdates: último capítulo publicado.</summary>
    public const string MangaUpdates = "mangaupdates";
    /// <summary>AniList: total de capítulos (solo obras terminadas).</summary>
    public const string AniList = "anilist";
}

/// <summary>Estado de un capítulo en la biblioteca (D-10). Se calcula, no se guarda.</summary>
public enum ChapterState
{
    /// <summary>Leído.</summary>
    Read,
    /// <summary>En disco (sin leer).</summary>
    OnDisk,
    /// <summary>Disponible: existe en la fuente y no está en disco.</summary>
    Available,
    /// <summary>Publicado, no disponible: lo informan MangaDex, MangaUpdates o AniList, pero la fuente no lo tiene (va por detrás).</summary>
    PublishedNotAvailable,
    /// <summary>Hueco: falta en la fuente entre dos capítulos que sí tiene.</summary>
    Gap,
}

public static class ChapterStateText
{
    /// <summary>Texto para la interfaz (los de koma-demo.html).</summary>
    public static string Label(this ChapterState state) => state switch
    {
        ChapterState.Read => "Leído",
        ChapterState.OnDisk => "En disco",
        ChapterState.Available => "Disponible en la fuente",
        ChapterState.PublishedNotAvailable => "Publicado, no disponible en la fuente",
        ChapterState.Gap => "Hueco (la fuente no lo tiene)",
        _ => state.ToString(),
    };
}

/// <summary>Un capítulo según un proveedor (una fila de ChapterCatalog sin SeriesId ni SeenAt).</summary>
public sealed record CatalogEntry(ChapterNumber Number, string? Volume = null, DateTimeOffset? PublishedAt = null);

/// <summary>
/// Lo que informa un proveedor de una serie: la lista de capítulos (fuente, agregado de MangaDex) o solo el último
/// número (<paramref name="Latest"/>: MangaUpdates, total de AniList), del que se deducen los enteros 1…Latest.
/// En la fuente <paramref name="Latest"/> no deduce nada: solo cuenta su lista real.
/// </summary>
public sealed record ProviderReport(string Provider, IReadOnlyList<CatalogEntry> Chapters, ChapterNumber? Latest = null)
{
    /// <summary>El mayor número que informa (para ChapterCatalogSync.LatestNumber).</summary>
    public ChapterNumber? Highest
    {
        get
        {
            ChapterNumber? max = Latest;
            foreach (var c in Chapters)
            {
                if (max is null || c.Number > max.Value) max = c.Number;
            }
            return max;
        }
    }

    /// <summary>La fuente con su lista de números.</summary>
    public static ProviderReport FromSource(IEnumerable<ChapterNumber> numbers) =>
        new(CatalogProvider.Source, numbers.Select(n => new CatalogEntry(n)).ToList());

    /// <summary>Un proveedor que solo sabe el último número.</summary>
    public static ProviderReport FromLatest(string provider, ChapterNumber latest) => new(provider, [], latest);
}

/// <summary>Lo que se cruza para calcular el catálogo de una serie.</summary>
/// <param name="OnDisk">Capítulos en disco (LocalChapters).</param>
/// <param name="Read">Capítulos leídos (ReadingPositions terminadas).</param>
/// <param name="ReadThrough">Además, todo lo que sea ≤ este número cuenta como leído (marcar «leído hasta aquí»).</param>
/// <param name="Plan">Tomos propios de la serie (armados por el usuario o de tamaño fijo): mandan sobre los de la obra.</param>
public sealed record CatalogInput(
    IReadOnlyList<ProviderReport> Reports,
    IReadOnlyCollection<ChapterNumber>? OnDisk = null,
    IReadOnlyCollection<ChapterNumber>? Read = null,
    ChapterNumber? ReadThrough = null,
    VolumePlan? Plan = null);

/// <param name="BlockSize">Capítulos por grupo cuando no hay tomos de MangaDex.</param>
/// <param name="MaxImpliedChapter">
/// Tope de los enteros que se deducen de un «último número» (números absurdos como 20231001 no llenan la lista).
/// </param>
public sealed record CatalogOptions(int BlockSize = 10, int MaxImpliedChapter = 10_000)
{
    public static CatalogOptions Default { get; } = new();
}

/// <summary>Un capítulo del catálogo con su estado.</summary>
/// <param name="Providers">Proveedores que lo informan (incluidos los que lo deducen de su último número).</param>
public sealed record CatalogChapter(ChapterNumber Number, ChapterState State, string? Volume, bool IsOnDisk, bool IsRead, bool InSource,
    IReadOnlyList<string> Providers, DateTimeOffset? PublishedAt);

/// <summary>Un grupo de la vista por tomos: un tomo de MangaDex o un bloque de <see cref="CatalogOptions.BlockSize"/>.</summary>
/// <param name="Volume">Número del tomo; null en los bloques sin tomo.</param>
public sealed record CatalogGroup(string Label, string? Volume, ChapterNumber From, ChapterNumber To, IReadOnlyList<CatalogChapter> Chapters)
{
    public int Count(ChapterState state) => Chapters.Count(c => c.State == state);
}

/// <summary>El catálogo calculado de una serie.</summary>
/// <param name="Missing">Faltantes para completar la biblioteca: están en la fuente y no en disco.</param>
/// <param name="LatestPublished">El mayor número que informan los proveedores que no son la fuente.</param>
/// <param name="SourceBehindBy">Capítulos que la fuente lleva de retraso respecto de lo publicado (0 si va al día).</param>
public sealed record CatalogResult(
    IReadOnlyList<CatalogChapter> Chapters,
    IReadOnlyList<CatalogGroup> Groups,
    bool GroupedByVolume,
    IReadOnlyList<ChapterNumber> Gaps,
    IReadOnlyList<ChapterNumber> Missing,
    IReadOnlyList<ChapterNumber> PublishedNotAvailable,
    ChapterNumber? LatestInSource,
    ChapterNumber? LatestPublished,
    decimal SourceBehindBy)
{
    public bool SourceBehind => SourceBehindBy > 0;

    public int Count(ChapterState state) => Chapters.Count(c => c.State == state);

    public CatalogChapter? Find(ChapterNumber number) => Chapters.FirstOrDefault(c => c.Number == number);
}

/// <summary>
/// Catálogo de capítulos (D-10), lógica pura: junta lo que informa cada proveedor con lo que hay en disco y lo leído, y
/// calcula el estado de cada capítulo, la vista por tomos, los huecos y lo que falta.
/// <list type="bullet">
/// <item>Qué capítulos existen: los que nombra algún proveedor, más los enteros 1…N que se deducen del mayor número
/// conocido (de la fuente o de un «último publicado»). Los decimales (105.5) solo existen si alguien los nombra.</item>
/// <item>Estado, por prioridad: Leído → En disco → Disponible (en la fuente) → Hueco (no está en la fuente pero sí uno
/// anterior y uno posterior) → Publicado, no disponible (el resto: delante o detrás de lo que tiene la fuente).</item>
/// <item>Tomos: los que armó el usuario (los capítulos fuera de ellos van en «Sin tomo») o, si no, los de tamaño fijo de
/// la serie; si no, los del agregado de MangaDex: un capítulo sin tomo cae en el tomo cuyo tramo lo contiene o, si no, en
/// bloques de 10 («Capítulos 381–390»). Sin nada de eso, todo va en bloques.</item>
/// </list>
/// </summary>
public static class ChapterCatalog
{
    public static CatalogResult Compute(CatalogInput input, CatalogOptions? options = null)
    {
        options ??= CatalogOptions.Default;
        var blockSize = Math.Max(1, options.BlockSize);
        var onDisk = (input.OnDisk ?? []).ToHashSet();
        var read = (input.Read ?? []).ToHashSet();

        // Quién nombra cada número, el tomo (MangaDex manda) y la fecha (la de la fuente manda).
        var providers = new Dictionary<ChapterNumber, SortedSet<string>>();
        var volumes = new Dictionary<ChapterNumber, string>();
        var dates = new Dictionary<ChapterNumber, DateTimeOffset>();
        var source = new HashSet<ChapterNumber>();
        ChapterNumber? latestPublished = null;
        decimal impliedTop = 0;

        void Name(ChapterNumber n, string provider) => (providers.TryGetValue(n, out var set) ? set : providers[n] = new SortedSet<string>(StringComparer.Ordinal)).Add(provider);

        foreach (var report in input.Reports.OrderBy(r => r.Provider == CatalogProvider.Source ? 0 : 1))
        {
            var isSource = report.Provider == CatalogProvider.Source;
            foreach (var c in report.Chapters)
            {
                Name(c.Number, report.Provider);
                if (isSource) source.Add(c.Number);
                if (c.PublishedAt is { } at) dates.TryAdd(c.Number, at);
                if (report.Provider == CatalogProvider.MangaDex && c.Volume is { Length: > 0 } v) volumes.TryAdd(c.Number, v);
            }
            if (isSource) continue;
            if (report.Highest is { } high && (latestPublished is null || high > latestPublished.Value)) latestPublished = high;
            // Un «último publicado» deduce los enteros 1…N para ese proveedor.
            if (report.Latest is { } latest)
            {
                var top = Math.Min(Math.Floor(latest.Value), options.MaxImpliedChapter);
                for (var i = 1; i <= top; i++) Name(Integer(i), report.Provider);
                impliedTop = Math.Max(impliedTop, top);
            }
        }

        // Los enteros por debajo del mayor número conocido existen aunque nadie los nombre (así aparecen los huecos).
        var known = providers.Keys.Concat(onDisk).Concat(read).Where(n => n.Value <= options.MaxImpliedChapter).Select(n => n.Value).DefaultIfEmpty(0).Max();
        var fillTo = Math.Max(Math.Floor(known), impliedTop);
        var all = new SortedSet<ChapterNumber>(providers.Keys.Concat(onDisk).Concat(read));
        for (var i = 1; i <= fillTo; i++) all.Add(Integer(i));

        ChapterNumber? minSource = source.Count > 0 ? source.Min() : null;
        ChapterNumber? maxSource = source.Count > 0 ? source.Max() : null;

        var chapters = new List<CatalogChapter>(all.Count);
        foreach (var n in all)
        {
            var isRead = read.Contains(n) || (input.ReadThrough is { } through && n <= through);
            var isDisk = onDisk.Contains(n);
            var inSource = source.Contains(n);
            var state = isRead ? ChapterState.Read
                : isDisk ? ChapterState.OnDisk
                : inSource ? ChapterState.Available
                : minSource is { } lo && maxSource is { } hi && n > lo && n < hi ? ChapterState.Gap
                : ChapterState.PublishedNotAvailable;
            chapters.Add(new CatalogChapter(n, state, volumes.GetValueOrDefault(n), isDisk, isRead, inSource,
                providers.TryGetValue(n, out var p) ? [.. p] : [], dates.TryGetValue(n, out var d) ? d : null));
        }

        // Huecos y faltantes no dependen de lo leído: un capítulo leído que no está en la fuente sigue siendo un hueco.
        var gaps = chapters.Where(c => !c.InSource && !c.IsOnDisk && minSource is { } lo && maxSource is { } hi && c.Number > lo && c.Number < hi)
            .Select(c => c.Number).ToList();
        var missing = chapters.Where(c => c.InSource && !c.IsOnDisk).Select(c => c.Number).ToList();
        var published = chapters.Where(c => c.State == ChapterState.PublishedNotAvailable).Select(c => c.Number).ToList();

        var behind = latestPublished is { } lp ? Math.Max(0, lp.Value - (maxSource?.Value ?? 0)) : 0;
        var (groups, byVolume) = input.Plan is { IsEmpty: false } plan ? GroupByPlan(chapters, plan) : Group(chapters, volumes.Count > 0, blockSize);
        return new CatalogResult(chapters, groups, byVolume, gaps, missing, published, maxSource, latestPublished, behind);
    }

    private static ChapterNumber Integer(decimal i) => ChapterNumber.Parse(i.ToString("0", CultureInfo.InvariantCulture));

    /// <summary>Por los tomos propios de la serie: los del usuario (con «Sin tomo» al final) o los de tamaño fijo.</summary>
    private static (IReadOnlyList<CatalogGroup> Groups, bool ByVolume) GroupByPlan(List<CatalogChapter> chapters, VolumePlan plan)
    {
        var titles = plan.Volumes.ToDictionary(v => v.Number, v => v.Title);
        var groups = chapters.GroupBy(c => plan.VolumeOf(c.Number))
            .Select(g =>
            {
                var list = g.OrderBy(x => x.Number).ToList();
                var label = g.Key is { } v ? titles.GetValueOrDefault(v, "Tomo " + v.ToString(CultureInfo.InvariantCulture)) : "Sin tomo";
                return (Number: g.Key, Group: new CatalogGroup(label, g.Key?.ToString(CultureInfo.InvariantCulture), list[0].Number, list[^1].Number, list));
            })
            .OrderBy(x => x.Number is null ? 1 : 0).ThenBy(x => x.Number ?? 0)
            .Select(x => x.Group)
            .ToList();
        return (groups, true);
    }

    private static (IReadOnlyList<CatalogGroup> Groups, bool ByVolume) Group(List<CatalogChapter> chapters, bool hasVolumes, int blockSize)
    {
        // Tramo de cada tomo según los capítulos que MangaDex le asigna.
        var ranges = hasVolumes
            ? chapters.Where(c => c.Volume is not null).GroupBy(c => c.Volume!)
                .Select(g => (Volume: g.Key, From: g.Min(c => c.Number), To: g.Max(c => c.Number))).ToList()
            : [];
        var keyed = new List<(string Key, string Label, string? Volume, CatalogChapter Chapter)>();
        foreach (var c in chapters)
        {
            var volume = c.Volume ?? ranges.Where(r => c.Number >= r.From && c.Number <= r.To).Select(r => r.Volume).FirstOrDefault();
            if (volume is not null)
            {
                keyed.Add(("v:" + volume, "Tomo " + volume, volume, c));
                continue;
            }
            var block = c.Number.Value < 1 ? 0 : (int)Math.Floor((c.Number.Value - 1) / blockSize);
            var a = block * blockSize + 1;
            var b = (block + 1) * blockSize;
            keyed.Add(("b:" + block.ToString(CultureInfo.InvariantCulture), $"Capítulos {a}–{b}", null, c));
        }
        var groups = keyed.GroupBy(k => k.Key)
            .Select(g =>
            {
                var list = g.Select(x => x.Chapter).OrderBy(x => x.Number).ToList();
                return new CatalogGroup(g.First().Label, g.First().Volume, list[0].Number, list[^1].Number, list);
            })
            .OrderBy(g => g.From).ThenBy(g => g.Volume is null ? 1 : 0)
            .ToList();
        return (groups, ranges.Count > 0);
    }
}
