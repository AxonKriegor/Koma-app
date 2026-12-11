using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts.Manga;
using Koma.UI.Services;

namespace Koma.Manga.Views.ViewModels;

/// <summary>Un tramo del anime en la línea de la historia: dónde empieza y cuánto ocupa (0–1 del total de capítulos).</summary>
public sealed record AdaptSegment(string Label, double Start, double Length, string Tip);

/// <summary>Un tramo de adaptación editable (pestaña Anime): entrada, desde y hasta.</summary>
public sealed partial class AdaptRangeRow : ObservableObject
{
    [ObservableProperty]
    public partial string Entry { get; set; } = "";

    [ObservableProperty]
    public partial string From { get; set; } = "";

    [ObservableProperty]
    public partial string To { get; set; } = "";
}

/// <summary>Un proveedor del catálogo en la tabla de la pestaña Catálogo.</summary>
public sealed record CatalogProviderRow(string Name, string Latest, string Contribution, string Checked, string Kind);

public sealed partial class SeriesDetailViewModel
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    // ===================== Anime y línea de la historia =====================

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAnime))]
    public partial MangaAnimeLink? AnimeLink { get; private set; }

    [ObservableProperty]
    public partial WhereNextInfo? Where { get; private set; }

    public bool HasAnime => AnimeLink is not null;

    public ObservableCollection<AdaptSegment> AdaptSegments { get; } = [];
    public ObservableCollection<AdaptRangeRow> Ranges { get; } = [];

    /// <summary>Hasta dónde leyó el usuario (el último capítulo leído).</summary>
    public string ReadToText => Chips.LastOrDefault(c => c.State == CatalogChapterState.Read)?.Number ?? "—";

    /// <summary>«Por el anime ya conoces la historia hasta el ≈N»: lo visto va por delante de lo leído.</summary>
    public bool AnimeAhead => AnimeLink?.WatchedToChapter is { } w && w > (Chips.LastOrDefault(c => c.State == CatalogChapterState.Read)?.Value ?? 0);

    public string AddRangeLabel => $"+ Tramo (desde el {MangaFormat.ChapterText(NextRangeStart())})";

    private async Task LoadAnimeAsync(MangaSeriesDetail detail)
    {
        AnimeLink = await Context.Anime.GetLinkAsync(detail.Id, detail.AniListId);
        Where = AnimeLink is { } link && link.AdaptedTo is { } adapted && link.NextChapter is { } next
            ? WhereNext.FromCatalog(link, adapted, next, Catalog, detail.SourceName) : null;
        Ranges.Clear();
        foreach (var r in AnimeLink?.Ranges ?? [])
            Ranges.Add(new AdaptRangeRow { Entry = r.Entry, From = MangaFormat.ChapterText(r.FromChapter), To = MangaFormat.ChapterText(r.ToChapter) });
        OnPropertyChanged(nameof(AddRangeLabel));
        if (SelectedTab == SeriesDetailTab.Anime && AnimeLink is null) SelectedTab = SeriesDetailTab.Chapters;
        RefreshStory();
    }

    /// <summary>Recalcula los tramos sobre la línea (proporción del total de capítulos) y las cifras.</summary>
    private void RefreshStory()
    {
        AdaptSegments.Clear();
        var max = Chips.Count > 0 ? Chips.Max(c => c.Value ?? 0) : 0;
        if (AnimeLink is { } link && max > 0)
            foreach (var r in link.Ranges.OrderBy(r => r.FromChapter))
            {
                var start = (double)Math.Clamp((r.FromChapter - 1) / max, 0, 1);
                var length = (double)Math.Clamp((r.ToChapter - r.FromChapter + 1) / max, 0, 1 - (decimal)start);
                var label = $"{r.Entry} · {MangaFormat.ChapterText(r.FromChapter)}–{MangaFormat.ChapterText(r.ToChapter)}";
                AdaptSegments.Add(new AdaptSegment(label, start, length, $"{r.Entry}: caps. {MangaFormat.ChapterText(r.FromChapter)}–{MangaFormat.ChapterText(r.ToChapter)}"));
            }
        OnPropertyChanged(nameof(ReadToText));
        OnPropertyChanged(nameof(AnimeAhead));
    }

    private decimal NextRangeStart()
    {
        decimal last = 0;
        foreach (var row in Ranges)
            if (MangaFormat.TryParseChapter(row.To, out var to) && to > last) last = to;
        return Math.Floor(last) + 1;
    }

    /// <summary>Botón de «¿Dónde sigue el anime?» en la ficha: leer o descargar desde ahí.</summary>
    [RelayCommand]
    private async Task WhereActionAsync()
    {
        if (Where is not { } where) return;
        if (where.Action == WhereNextAction.Read) await OpenChapterAsync(SeriesId, where.NextText);
        else if (where.Action == WhereNextAction.Download)
        {
            var to = MangaFormat.ChapterValue(where.LatestInSource) ?? where.Next;
            var versions = ChapterPicker.PickRange(_chapters, where.Next, to, SelectedScan).ToHashSet();
            if (await EnqueueRangeAsync(SeriesId, Title, where.Next, to, SelectedScan, _chapters) is not null) MarkQueued(versions);
        }
    }

    /// <summary>«Empezar en el N»: saltar lo que ya contó el anime.</summary>
    [RelayCommand]
    private Task ReadFromNextAsync() => Where is { } where ? OpenChapterAsync(SeriesId, where.NextText) : Task.CompletedTask;

    [RelayCommand]
    private void OpenAnime()
    {
        if (AnimeLink is { } link) Context.Anime.OpenAnime(link);
    }

    [RelayCommand]
    private void AddRange()
    {
        var start = NextRangeStart();
        Ranges.Add(new AdaptRangeRow { Entry = $"T{Ranges.Count + 1}", From = MangaFormat.ChapterText(start), To = MangaFormat.ChapterText(start) });
        OnPropertyChanged(nameof(AddRangeLabel));
    }

    [RelayCommand]
    private void RemoveRange(AdaptRangeRow? row)
    {
        if (row is not null && Ranges.Remove(row)) OnPropertyChanged(nameof(AddRangeLabel));
    }

    /// <summary>Los tramos escritos, validados (desde ≤ hasta, números); null y un aviso si hay alguno mal.</summary>
    internal IReadOnlyList<AdaptationRange>? ReadRanges()
    {
        var list = new List<AdaptationRange>();
        foreach (var row in Ranges)
        {
            if (string.IsNullOrWhiteSpace(row.Entry) || !MangaFormat.TryParseChapter(row.From, out var from) || !MangaFormat.TryParseChapter(row.To, out var to) || from > to || from <= 0)
            {
                Toasts.ShowError($"El tramo «{row.Entry}» no es válido: hace falta un nombre y «desde» no puede ser mayor que «hasta».");
                return null;
            }
            list.Add(new AdaptationRange(row.Entry.Trim(), from, to));
        }
        return list;
    }

    [RelayCommand]
    private async Task SaveRangesAsync()
    {
        if (AnimeLink is not { } link || ReadRanges() is not { } ranges) return;
        if (!await TryAsync(() => Context.Anime.SaveRangesAsync(link.AnimeExternalId, ranges))) return;
        Toasts.Show("Tramos guardados");
        if (Detail is not null) await TryAsync(() => LoadAnimeAsync(Detail));
    }

    [RelayCommand]
    private async Task ExportRangesAsync()
    {
        if (AnimeLink is not { } link || ReadRanges() is not { } ranges) return;
        var path = Dialogs.PickSaveFile("Exportar tramos", "JSON|*.json", $"tramos-{link.AnimeExternalId}.json");
        if (path is null) return;
        if (await TryAsync(() => File.WriteAllTextAsync(path, JsonSerializer.Serialize(ranges, JsonOptions))))
            Toasts.Show($"{MangaFormat.Plural(ranges.Count, "tramo exportado", "tramos exportados")}");
    }

    [RelayCommand]
    private async Task ImportRangesAsync()
    {
        if (AnimeLink is null) return;
        var path = Dialogs.PickFile("Importar tramos", "JSON|*.json");
        if (path is null) return;
        List<AdaptationRange>? ranges = null;
        try { ranges = JsonSerializer.Deserialize<List<AdaptationRange>>(await File.ReadAllTextAsync(path)); }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            Toasts.ShowError($"No se pudo leer el archivo de tramos: {e.Message}");
            return;
        }
        if (ranges is null || ranges.Count == 0)
        {
            Toasts.ShowError("El archivo no tiene tramos.");
            return;
        }
        Ranges.Clear();
        foreach (var r in ranges)
            Ranges.Add(new AdaptRangeRow { Entry = r.Entry, From = MangaFormat.ChapterText(r.FromChapter), To = MangaFormat.ChapterText(r.ToChapter) });
        OnPropertyChanged(nameof(AddRangeLabel));
        await SaveRangesAsync();
    }

    // ===================== Catálogo de capítulos =====================

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CatalogProviders), nameof(GapsText), nameof(PublishedNotAvailableText), nameof(SourceBehindText), nameof(HasGaps))]
    public partial MangaCatalogDto? Catalog { get; private set; }

    [ObservableProperty]
    public partial bool IsSyncing { get; private set; }

    /// <summary>Avance de la consulta (notificación «catalogo»).</summary>
    [ObservableProperty]
    public partial string? CatalogProgress { get; private set; }

    public IReadOnlyList<CatalogProviderRow> CatalogProviders => Catalog?.Providers.Select(p => new CatalogProviderRow(
        p.Provider, p.LatestNumber ?? "—", ProviderContribution(p.Provider),
        p.Status switch
        {
            CatalogProviderStatus.Ok => MangaFormat.Ago(p.LastSyncAt, Context.Now()),
            CatalogProviderStatus.NotFound => "sin entrada",
            CatalogProviderStatus.Skipped => "no se consultó",
            _ => p.Detail ?? "error",
        },
        p.Status switch { CatalogProviderStatus.Ok => "good", CatalogProviderStatus.Error => "bad", CatalogProviderStatus.NotFound => "warn", _ => "mute" })).ToList() ?? [];

    public bool HasGaps => Catalog?.Gaps.Count > 0;
    public string GapsText => Catalog is { Gaps.Count: > 0 } c ? string.Join(", ", c.Gaps) : "ninguno";
    public string PublishedNotAvailableText => Catalog is { PublishedNotAvailable.Count: > 0 } c ? string.Join(", ", c.PublishedNotAvailable) : "ninguno";

    public string? SourceBehindText => Catalog is { SourceBehind: true } c
        ? $"La fuente va {MangaFormat.ChapterText(c.SourceBehindBy)} capítulo(s) por detrás de la publicación. Koma avisará cuando aparezcan (Novedades)."
        : null;

    private static string ProviderContribution(string provider) => provider.ToLowerInvariant() switch
    {
        var p when p.Contains("mangadex", StringComparison.Ordinal) => "Tomos y números publicados",
        var p when p.Contains("mangaupdates", StringComparison.Ordinal) => "Último capítulo publicado y grupos de traducción",
        var p when p.Contains("anilist", StringComparison.Ordinal) => "Total (si la obra terminó) y relaciones con el anime",
        _ => "Capítulos que se pueden descargar, con scans y uploads",
    };

    [RelayCommand]
    private async Task SyncCatalogAsync()
    {
        if (IsSyncing) return;
        IsSyncing = true;
        CatalogProgress = "Consultando la fuente, MangaDex, MangaUpdates y AniList…";
        try
        {
            if (await TryAsync(async () => Catalog = await Library.SyncCatalogAsync(SeriesId)))
            {
                BuildChips();
                UpdateFacts();
                if (Detail is not null) await TryAsync(() => LoadAnimeAsync(Detail));
                Toasts.Show("Catálogo actualizado");
            }
        }
        finally
        {
            IsSyncing = false;
            CatalogProgress = null;
        }
    }
}
