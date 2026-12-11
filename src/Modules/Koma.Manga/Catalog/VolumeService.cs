using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Koma.Core.Naming;
using Koma.Manga.Domain;
using Koma.Manga.Library;
using Koma.Manga.Persistence;
using Koma.Manga.Services;
using Koma.Metadata;
using Microsoft.EntityFrameworkCore;

namespace Koma.Manga.Catalog;

/// <summary>
/// <c>Series.UserVolumes</c>: los tomos armados a mano en JSON
/// (<c>[{"n":1,"l":"Arco 1","f":"1","t":"8"},{"n":2,"c":["9","10","12.5"]}]</c>). Se guarda el texto del número tal como
/// lo dejó el usuario (12.5, no 12.50).
/// </summary>
public static class VolumePlanStore
{
    private sealed record Row(
        [property: JsonPropertyName("n")] int Number,
        [property: JsonPropertyName("l"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Label,
        [property: JsonPropertyName("f"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? From,
        [property: JsonPropertyName("t"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? To,
        [property: JsonPropertyName("c"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<string>? Chapters);

    /// <summary>El plan de una serie (vacío si no tiene tomos propios o el JSON está dañado).</summary>
    public static VolumePlan Read(string? json, int? chaptersPerVolume)
    {
        var size = chaptersPerVolume is >= 1 ? chaptersPerVolume : null;
        if (string.IsNullOrWhiteSpace(json)) return new VolumePlan([], size);
        try
        {
            var rows = JsonSerializer.Deserialize<List<Row>>(json) ?? [];
            return new VolumePlan(rows.Select(ToVolume).OrderBy(v => v.Number).ToList(), size);
        }
        catch (JsonException)
        {
            return new VolumePlan([], size);
        }
    }

    public static string? Write(IReadOnlyList<UserVolume> volumes) =>
        volumes.Count == 0 ? null : JsonSerializer.Serialize(volumes.OrderBy(v => v.Number).Select(v => new Row(v.Number,
            string.IsNullOrWhiteSpace(v.Label) ? null : v.Label.Trim(), v.IsList ? null : v.From?.Text, v.IsList ? null : v.To?.Text,
            v.IsList ? v.Chapters!.Select(c => c.Text).ToList() : null)).ToList());

    private static UserVolume ToVolume(Row r) => new(r.Number, r.Label, Parse(r.From), Parse(r.To),
        r.Chapters?.Select(Parse).Where(c => c is not null).Select(c => c!.Value).ToList());

    private static ChapterNumber? Parse(string? text) => ChapterNumber.TryParse(text, out var n) ? n : null;
}

/// <summary>Un tomo con sus capítulos en disco (en orden) y los que faltan, para hacer su CBZ.</summary>
public sealed record VolumeFiles(int Number, string Title, string? Label, IReadOnlyList<(ChapterNumber Number, string Path)> OnDisk,
    IReadOnlyList<ChapterNumber> Missing);

/// <summary>Lo necesario para crear los CBZ de los tomos de una serie.</summary>
public sealed record VolumeBuild(int SeriesId, string SeriesTitle, string? DefaultFolder, IReadOnlyList<VolumeFiles> Volumes, string? Writer,
    string? Genre, bool RightToLeft);

/// <summary>Resultado de comprobar unos tomos: problemas (no se guardan) y capítulos sin tomo (solo aviso).</summary>
public sealed record VolumeCheck(bool Saved, IReadOnlyList<string> Problems, IReadOnlyList<ChapterNumber> Uncovered);

/// <summary>
/// Tomos propios de las series: leerlos, comprobarlos y guardarlos, los de la obra para copiarlos, los capítulos en disco
/// de cada tomo (para su CBZ) y cuántos lomos ocupa una serie en el estante.
/// </summary>
public sealed class VolumeService(IDbContextFactory<MangaDbContext> contextFactory, ChapterCatalogService catalog, LibraryPaths library)
{
    /// <summary>Los tomos propios, los de la obra y los capítulos que conoce Koma; null si la serie no existe.</summary>
    public async Task<(VolumePlan Plan, IReadOnlyList<UserVolume> Work, IReadOnlyList<ChapterNumber> Chapters)?> GetAsync(int seriesId,
        CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var series = await db.Series.AsNoTracking().Where(s => s.Id == seriesId)
            .Select(s => new { s.UserVolumes, s.ChaptersPerVolume, s.VolumeMap }).FirstOrDefaultAsync(ct);
        if (series is null) return null;
        var computed = await catalog.GetAsync(seriesId, ct);
        var chapters = computed?.Result.Chapters.Select(c => c.Number).ToList() ?? [];
        return (VolumePlanStore.Read(series.UserVolumes, series.ChaptersPerVolume), WorkVolumes(computed, series.VolumeMap), chapters);
    }

    /// <summary>
    /// Los tomos de la obra como tramos: los de MangaDex que guarda el catálogo o, si no hay, los de los metadatos
    /// (<c>Series.VolumeMap</c>).
    /// </summary>
    internal static IReadOnlyList<UserVolume> WorkVolumes(SeriesCatalog? computed, string? volumeMap)
    {
        var fromCatalog = computed?.Result.Chapters.Where(c => c.Volume is not null).Select(c => (c.Number, c.Volume)).ToList() ?? [];
        if (fromCatalog.Count > 0) return VolumePlan.FromWork(fromCatalog);
        var map = VolumeMapJson.Parse(volumeMap).Where(e => !e.IsNone)
            .SelectMany(e => e.Chapters.Where(c => ChapterNumber.TryParse(c, out _)).Select(c => (ChapterNumber.Parse(c), (string?)e.Volume)));
        return VolumePlan.FromWork(map);
    }

    /// <summary>Comprueba y, si está bien y se pide, guarda. Los capítulos sin tomo se avisan pero no impiden guardar.</summary>
    public async Task<VolumeCheck?> SaveAsync(int seriesId, IReadOnlyList<UserVolume> volumes, int? chaptersPerVolume, bool save, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var series = await db.Series.FirstOrDefaultAsync(s => s.Id == seriesId, ct);
        if (series is null) return null;
        var problems = new List<string>(VolumePlan.Problems(volumes));
        if (chaptersPerVolume is { } size && size is < 1 or > VolumePlan.MaxChaptersPerVolume)
            problems.Add($"Los capítulos por tomo van de 1 a {VolumePlan.MaxChaptersPerVolume}.");
        IReadOnlyList<ChapterNumber> uncovered = [];
        if (volumes.Count > 0)
        {
            var computed = await catalog.GetAsync(seriesId, ct);
            uncovered = VolumePlan.Uncovered(volumes, computed?.Result.Chapters.Select(c => c.Number) ?? []);
        }
        var json = VolumePlanStore.Write(volumes);
        if (json is { Length: > 20000 }) problems.Add("Son demasiados tomos para guardarlos.");
        if (problems.Count > 0 || !save) return new VolumeCheck(false, problems, uncovered);
        series.UserVolumes = json;
        series.ChaptersPerVolume = chaptersPerVolume;
        await db.SaveChangesAsync(ct);
        return new VolumeCheck(true, [], uncovered);
    }

    /// <summary>
    /// Los tomos de la serie (los del catálogo con número entero: propios, de tamaño fijo o de la obra) con sus capítulos
    /// en disco en orden y los que faltan; solo <paramref name="volume"/> si se da. null si la serie no existe.
    /// </summary>
    public async Task<VolumeBuild?> FilesAsync(int seriesId, int? volume = null, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var series = await db.Series.AsNoTracking().Include(s => s.Genres).ThenInclude(g => g.Genre)
            .FirstOrDefaultAsync(s => s.Id == seriesId, ct);
        if (series is null) return null;
        var computed = await catalog.GetAsync(seriesId, ct);
        var plan = VolumePlanStore.Read(series.UserVolumes, series.ChaptersPerVolume);
        var labels = plan.Volumes.ToDictionary(v => v.Number, v => v.Label);

        // Un archivo por número: el de la serie (no el de una que se le fusionó) y, entre iguales, el completo.
        var group = await db.Series.Where(s => s.UnifiedIntoId == seriesId).Select(s => s.Id).ToListAsync(ct);
        group.Add(seriesId);
        var local = (await db.LocalChapters.AsNoTracking()
                .Where(c => c.SeriesId != null && group.Contains(c.SeriesId.Value) && c.ChapterNumber != null)
                .Select(c => new { c.SeriesId, c.Root, c.RelativePath, c.ChapterNumber, c.State }).ToListAsync(ct))
            .Where(c => ChapterNumber.TryParse(c.ChapterNumber, out _))
            .GroupBy(c => ChapterNumber.Parse(c.ChapterNumber!).Value)
            .ToDictionary(g => g.Key, g => g.OrderBy(c => c.SeriesId == seriesId ? 0 : 1).ThenBy(c => c.State).First());

        var volumes = new List<VolumeFiles>();
        foreach (var g in computed?.Result.Groups ?? [])
        {
            if (g.Volume is null || !int.TryParse(g.Volume, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 1) continue;
            if (volume is { } only && only != number) continue;
            var onDisk = new List<(ChapterNumber, string)>();
            var missing = new List<ChapterNumber>();
            foreach (var c in g.Chapters.OrderBy(c => c.Number))
            {
                if (local.TryGetValue(c.Number.Value, out var file)) onDisk.Add((c.Number, library.FullPath(file.Root, file.RelativePath)));
                else missing.Add(c.Number);
            }
            var label = labels.GetValueOrDefault(number);
            volumes.Add(new VolumeFiles(number, string.IsNullOrWhiteSpace(label) ? $"Tomo {number}" : label.Trim(), label, onDisk, missing));
        }
        var folder = series.FolderName is { Length: > 0 } name ? Path.Combine(library.SeriesRoot(series.Root, name), name, "Tomos") : null;
        var genres = series.Genres.Where(g => g.Genre is not null).Select(g => g.Genre!.Name).ToList();
        return new VolumeBuild(seriesId, series.Title, folder, volumes, series.Authors,
            genres.Count > 0 ? string.Join(", ", genres) : null, series.Type == MangaType.Manga);
    }

    /// <summary>
    /// Cuántos lomos ocupa cada serie en el estante: los tomos (propios, de tamaño fijo o de la obra) con algún capítulo en
    /// disco. Las series sin tomos de ningún tipo no aparecen (el estante usa entonces su cuenta de siempre).
    /// </summary>
    public async Task<IReadOnlyDictionary<int, int>> DiskVolumesAsync(IReadOnlyCollection<int> seriesIds, CancellationToken ct = default)
    {
        if (seriesIds.Count == 0) return new Dictionary<int, int>();
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var series = await db.Series.AsNoTracking()
            .Where(s => seriesIds.Contains(s.Id) && (s.UserVolumes != null || s.ChaptersPerVolume != null || s.VolumeMap != null))
            .Select(s => new { s.Id, s.UserVolumes, s.ChaptersPerVolume, s.VolumeMap }).ToListAsync(ct);
        if (series.Count == 0) return new Dictionary<int, int>();
        var ids = series.Select(s => s.Id).ToList();
        var numbers = (await db.LocalChapters.AsNoTracking().Where(c => c.SeriesId != null && ids.Contains(c.SeriesId.Value) && c.ChapterNumber != null)
                .Select(c => new { c.SeriesId, c.ChapterNumber }).ToListAsync(ct))
            .Where(c => ChapterNumber.TryParse(c.ChapterNumber, out _))
            .ToLookup(c => c.SeriesId!.Value, c => ChapterNumber.Parse(c.ChapterNumber!));
        var result = new Dictionary<int, int>();
        foreach (var s in series)
        {
            var plan = VolumePlanStore.Read(s.UserVolumes, s.ChaptersPerVolume);
            if (plan.IsEmpty) plan = new VolumePlan(WorkVolumes(null, s.VolumeMap));
            if (plan.IsEmpty) continue;
            result[s.Id] = numbers[s.Id].Select(plan.VolumeOf).Where(v => v is not null).Distinct().Count();
        }
        return result;
    }
}
