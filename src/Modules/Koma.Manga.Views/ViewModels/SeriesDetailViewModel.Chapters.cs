using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts.Manga;
using Koma.UI.Services;

namespace Koma.Manga.Views.ViewModels;

/// <summary>
/// Un chip de capítulo con uno de los cinco estados de D-10 (Leído, En disco, Disponible, Publicado no disponible, Hueco)
/// y la marca «en cola». Se actualiza en su sitio (estado, cola) sin recrear la cuadrícula.
/// </summary>
public sealed partial class ChapterChipViewModel(string number, decimal? value) : ObservableObject
{
    public string Number { get; } = number;
    public decimal? Value { get; } = value;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateKey), nameof(IsOnDisk), nameof(Tip), nameof(StateText), nameof(ActionText), nameof(CanEdit), nameof(CanImport), nameof(ReadPercent), nameof(ReadText),
        nameof(IsIncomplete))]
    public partial CatalogChapterState State { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Tip), nameof(StateText), nameof(ActionText), nameof(CanImport))]
    public partial bool IsQueued { get; set; }

    /// <summary>Capítulo de la ficha (versiones, archivo en disco, lectura), si la fuente lo tiene.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(HasTitle), nameof(Meta), nameof(ActionText), nameof(CanEdit), nameof(LocalChapterId), nameof(Progress), nameof(ShowProgress), nameof(ReadPercent), nameof(ReadText), nameof(Tip),
        nameof(IsIncomplete), nameof(StateText), nameof(StateKey))]
    public partial MangaChapterDto? Chapter { get; set; }

    // ----- Vista de lista: nombre, estado, páginas, lectura y la acción que toca -----

    /// <summary>El nombre del capítulo (de la fuente o puesto a mano), si tiene.</summary>
    public string? Title => string.IsNullOrWhiteSpace(Chapter?.Title) ? null : Chapter!.Title!.Trim();
    public bool HasTitle => Title is not null;

    /// <summary>Su archivo en disco (para leerlo, editarlo o mandarlo a la papelera).</summary>
    public int? LocalChapterId => Chapter?.LocalChapterId;

    public string StateText => IsQueued ? "En cola" : IsIncomplete ? "Incompleto" : MangaFormat.CatalogState(State);

    /// <summary>En disco, pero le faltan páginas (el sitio las entregó rotas o la descarga se cortó).</summary>
    public bool IsIncomplete => IsOnDisk && Chapter is { Status: MangaChapterStatus.Incomplete };

    /// <summary>«24 págs. · pág. 7 de 24», «24 págs. · leído», «ZonaTMO» (dónde se descarga)…</summary>
    public string Meta
    {
        get
        {
            var parts = new List<string>();
            if (IsOnDisk && Chapter?.Pages is { } pages and > 0)
                parts.Add(IsIncomplete && Chapter.MissingPages is { } missing and > 0 ? $"{pages - missing} de {pages} págs." : $"{pages} págs.");
            if (Chapter is { ReadFinished: false, ReadPage: { } p } c && p > 1) parts.Add(c.ReadPages is { } total ? $"pág. {p} de {total}" : $"pág. {p}");
            if (!IsOnDisk && Chapter?.Versions is { Count: > 0 } v)
                parts.Add(string.Join(", ", v.Select(x => x.Group).Where(g => !string.IsNullOrWhiteSpace(g)).Distinct().Take(2)) is { Length: > 0 } groups ? groups : "");
            if (!IsOnDisk && Chapter?.Versions.FirstOrDefault()?.PublishedAt is { } date) parts.Add(date.ToString("d MMM yyyy", System.Globalization.CultureInfo.CurrentCulture));
            return string.Join(" · ", parts.Where(x => x.Length > 0));
        }
    }

    /// <summary>Lo leído (0–100) si se dejó a medias.</summary>
    public double Progress => Chapter is { ReadFinished: false, ReadPage: { } p, ReadPages: { } t } && t > 0 ? 100.0 * p / t : 0;
    public bool ShowProgress => Progress is > 0 and < 100;

    /// <summary>La barra de la fila: 100 si está leído, lo leído si va a medias, 0 si no se empezó.</summary>
    public double ReadPercent => State == CatalogChapterState.Read ? 100 : Progress;

    /// <summary>«62 %» si va a medias; nada si está leído (ya lo dice su estado) o sin empezar.</summary>
    public string ReadText => State != CatalogChapterState.Read && ShowProgress ? $"{Progress:0} %" : "";

    /// <summary>El botón de la fila: leer, seguir, descargar o agregarlo desde el equipo.</summary>
    public string ActionText => IsOnDisk
        ? State == CatalogChapterState.Read ? "Releer" : ShowProgress ? "Seguir" : "Leer"
        : IsQueued ? "En cola" : State == CatalogChapterState.Available ? "Descargar" : "Agregar…";

    /// <summary>Se pueden editar sus páginas y su nombre: está en disco.</summary>
    public bool CanEdit => IsOnDisk && LocalChapterId is not null;

    /// <summary>Se puede agregar desde el equipo: no está en disco ni en cola.</summary>
    public bool CanImport => !IsOnDisk && !IsQueued;

    /// <summary>Tomo de MangaDex, si se sabe.</summary>
    public string? Volume { get; init; }

    /// <summary>Clave de estilo de la plantilla: «read», «disk», «partial» (incompleto), «avail», «pub» o «gap».</summary>
    public string StateKey => IsIncomplete ? "partial" : State switch
    {
        CatalogChapterState.Read => "read", CatalogChapterState.OnDisk => "disk", CatalogChapterState.Available => "avail",
        CatalogChapterState.PublishedNotAvailable => "pub", _ => "gap",
    };

    public bool IsOnDisk => State is CatalogChapterState.Read or CatalogChapterState.OnDisk;

    public string Tip => $"Cap. {Number}" + (Title is { } t ? $" · {t}" : "") + $" · {MangaFormat.CatalogState(State)}"
                         + (IsIncomplete ? Chapter!.MissingPages is { } m and > 0 ? $" · incompleto (faltan {m} págs.)" : " · incompleto" : "") + (IsQueued ? " · en cola" : "")
                         + (Chapter?.ReadPage is { } p && !Chapter.ReadFinished ? $" · pág. {p}" : "");
}

/// <summary>Un tomo (propio, de tamaño fijo o de la obra) o un bloque de 10 capítulos, con sus chips.</summary>
/// <param name="VolumeNumber">Número del tomo (para su CBZ); null en un bloque o en «Sin tomo».</param>
public sealed partial class ChapterGroupViewModel(string label, IReadOnlyList<ChapterChipViewModel> chips, int? volumeNumber = null) : ObservableObject
{
    public string Label { get; } = label;
    public IReadOnlyList<ChapterChipViewModel> Chips { get; } = chips;
    public int? VolumeNumber { get; } = volumeNumber;

    /// <summary>Abierto (se ven sus capítulos) o cerrado (solo la cabecera).</summary>
    [ObservableProperty]
    public partial bool IsExpanded { get; set; } = true;

    [RelayCommand]
    private void Toggle() => IsExpanded = !IsExpanded;

    /// <summary>Se puede hacer su CBZ: es un tomo y tiene algo en disco.</summary>
    public bool CanBuild => VolumeNumber is not null && Chips.Any(c => c.IsOnDisk);

    /// <summary>Cómo va su CBZ («Creando el CBZ… 40 %», «CBZ listo»); null si no se está haciendo.</summary>
    [ObservableProperty]
    public partial string? BuildStatus { get; set; }

    /// <summary>Los chips cambiaron de estado en su sitio: se recalculan el resumen y si se puede hacer su CBZ.</summary>
    public void Refresh()
    {
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(CanBuild));
    }

    public string Summary
    {
        get
        {
            var read = Chips.Count(c => c.State == CatalogChapterState.Read);
            var disk = Chips.Count(c => c.IsOnDisk);
            return $"{disk}/{Chips.Count} en disco" + (read > 0 ? $" · {read} leídos" : "");
        }
    }
}

public sealed partial class SeriesDetailViewModel
{
    /// <summary>Capítulos por bloque cuando la serie no tiene tomos (ni propios ni de la obra).</summary>
    public const int BlockSize = 10;

    private List<MangaChapterDto> _chapters = [];
    private int _markReadSeries;

    /// <summary>Todos los chips en orden de lectura (la línea de la historia usa los mismos objetos).</summary>
    public ObservableCollection<ChapterChipViewModel> Chips { get; } = [];

    public ObservableCollection<ChapterGroupViewModel> Groups { get; } = [];

    /// <summary>Scans de la serie para el desplegable «Scan preferido».</summary>
    public ObservableCollection<string> ScanGroups { get; } = [];

    [ObservableProperty]
    public partial string RangeFrom { get; set; } = "";

    [ObservableProperty]
    public partial string RangeTo { get; set; } = "";

    [ObservableProperty]
    public partial string? SelectedScan { get; set; }

    [ObservableProperty]
    public partial string MarkReadUntil { get; set; } = "";

    public int MissingCount => _chapters.Count(ChapterPicker.IsDownloadable);
    public bool HasMissing => MissingCount > 0;
    public string MissingLabel => $"Descargar faltantes ({MangaFormat.Number(MissingCount)})";

    /// <summary>Crea los chips: los del catálogo (D-10) cruzados con los capítulos de la ficha; sin catálogo, solo los de la ficha.</summary>
    private void BuildChips()
    {
        var byValue = new Dictionary<decimal, MangaChapterDto>();
        foreach (var c in _chapters)
            if (MangaFormat.ChapterValue(c.Number) is { } v) byValue.TryAdd(v, c);

        var chips = new List<ChapterChipViewModel>();
        if (Catalog is { } catalog && catalog.Chapters.Items.Count > 0)
        {
            foreach (var c in catalog.Chapters.Items)
            {
                var value = MangaFormat.ChapterValue(c.Number);
                var dto = value is { } v && byValue.TryGetValue(v, out var found) ? found : null;
                chips.Add(new ChapterChipViewModel(c.Number, value) { Volume = c.Volume, State = c.State, Chapter = dto, IsQueued = IsInQueue(dto) });
            }
        }
        else
        {
            foreach (var c in _chapters)
                chips.Add(new ChapterChipViewModel(c.Number, MangaFormat.ChapterValue(c.Number)) { State = StateOf(c), Chapter = c, IsQueued = IsInQueue(c) });
        }
        chips.Sort((a, b) => (a.Value ?? decimal.MaxValue).CompareTo(b.Value ?? decimal.MaxValue));

        Chips.Clear();
        foreach (var chip in chips) Chips.Add(chip);
        BuildGroups();
        OnPropertyChanged(nameof(CanBuildVolumes));

        ScanGroups.Clear();
        foreach (var g in ChapterPicker.Groups(_chapters)) ScanGroups.Add(g);
        SelectedScan = Detail?.Rules.PreferredGroup ?? Detail?.PreferredGroup ?? ScanGroups.FirstOrDefault();

        // Rango propuesto: desde el siguiente al último leído hasta el último de la fuente.
        var lastRead = Chips.LastOrDefault(c => c.State == CatalogChapterState.Read)?.Value;
        var firstToGet = Chips.FirstOrDefault(c => !c.IsOnDisk && c.State == CatalogChapterState.Available && (lastRead is null || c.Value > lastRead))?.Value;
        var lastAvailable = Chips.LastOrDefault(c => c.State is CatalogChapterState.Available or CatalogChapterState.OnDisk or CatalogChapterState.Read)?.Value;
        RangeFrom = firstToGet is { } f ? MangaFormat.ChapterText(f) : "";
        RangeTo = lastAvailable is { } t ? MangaFormat.ChapterText(t) : "";
        // «Leídos hasta el…» propone el último capítulo en disco sin leer (lo que normalmente se quiere marcar); la ficha
        // se reutiliza entre series, así que se vuelve a proponer al cambiar de serie.
        if (_markReadSeries != SeriesId || string.IsNullOrWhiteSpace(MarkReadUntil))
            MarkReadUntil = Chips.LastOrDefault(c => c.State == CatalogChapterState.OnDisk && c.Value is not null)?.Number ?? "";
        _markReadSeries = SeriesId;
        NotifyMissing();
    }

    /// <summary>Con más grupos que esto, la primera vez solo se abre el del capítulo que toca.</summary>
    public const int OpenGroupsUpTo = 3;

    private readonly Dictionary<string, bool> _groupOpen = new(StringComparer.Ordinal);
    private int _groupOpenSeries;

    private void BuildGroups()
    {
        // Lo que el usuario abrió o cerró en esta serie se conserva al rehacer los grupos.
        if (_groupOpenSeries != SeriesId) _groupOpen.Clear();
        else foreach (var g in Groups) _groupOpen[g.Label] = g.IsExpanded;
        _groupOpenSeries = SeriesId;
        FillGroups();
        var next = Chips.FirstOrDefault(c => c.IsOnDisk && c.State != CatalogChapterState.Read) ?? Chips.FirstOrDefault(c => !c.IsOnDisk);
        foreach (var g in Groups)
            g.IsExpanded = _groupOpen.TryGetValue(g.Label, out var open) ? open : Groups.Count <= OpenGroupsUpTo || (next is not null && g.Chips.Contains(next));
        if (Groups.Count > 0 && Groups.All(g => !g.IsExpanded) && _groupOpen.Count == 0) Groups[0].IsExpanded = true;
    }

    [RelayCommand]
    private void ExpandAllGroups()
    {
        foreach (var g in Groups) g.IsExpanded = true;
    }

    [RelayCommand]
    private void CollapseAllGroups()
    {
        foreach (var g in Groups) g.IsExpanded = false;
    }

    private void FillGroups()
    {
        Groups.Clear();
        var groups = Catalog?.Groups ?? [];
        if (groups.Count > 0)
        {
            var placed = new HashSet<ChapterChipViewModel>();
            foreach (var g in groups)
            {
                var from = MangaFormat.ChapterValue(g.From);
                var to = MangaFormat.ChapterValue(g.To);
                var chips = Chips.Where(c => c.Value is { } v && from is { } a && to is { } b && v >= a && v <= b && !placed.Contains(c)).ToList();
                if (chips.Count == 0) continue;
                placed.UnionWith(chips);
                Groups.Add(new ChapterGroupViewModel(g.Label, chips,
                    int.TryParse(g.Volume, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null));
            }
            var rest = Chips.Where(c => !placed.Contains(c)).ToList();
            if (rest.Count > 0) Groups.Add(new ChapterGroupViewModel("Otros capítulos", rest));
            return;
        }
        for (var i = 0; i < Chips.Count; i += BlockSize)
        {
            var block = Chips.Skip(i).Take(BlockSize).ToList();
            Groups.Add(new ChapterGroupViewModel($"Capítulos {block[0].Number}–{block[^1].Number}", block));
        }
    }

    private static bool IsInQueue(MangaChapterDto? c) => c?.Status is MangaChapterStatus.Queued or MangaChapterStatus.Downloading;

    /// <summary>Estado D-10 a partir de la ficha (cuando todavía no hay catálogo).</summary>
    private static CatalogChapterState StateOf(MangaChapterDto c) => c.Status switch
    {
        MangaChapterStatus.Downloaded => c.ReadFinished ? CatalogChapterState.Read : CatalogChapterState.OnDisk,
        _ when c.LocalChapterId is not null => c.ReadFinished ? CatalogChapterState.Read : CatalogChapterState.OnDisk,
        _ => c.Versions.Count > 0 ? CatalogChapterState.Available : CatalogChapterState.PublishedNotAvailable,
    };

    /// <summary>
    /// Relee capítulos y catálogo y actualiza los chips en su sitio (estado, cola, archivo). Solo se rehacen si cambió el
    /// conjunto de números (capítulos nuevos en la fuente).
    /// </summary>
    internal async Task RefreshChaptersAsync()
    {
        if (SeriesId <= 0) return;
        _chapters = await ChapterPicker.LoadAllAsync(Library, SeriesId);
        Catalog = await Library.GetCatalogAsync(SeriesId, 0, WhereNext.CatalogPage);
        var fresh = Catalog is { } cat && cat.Chapters.Items.Count > 0
            ? cat.Chapters.Items.Select(c => (c.Number, State: c.State)).ToList()
            : _chapters.Select(c => (c.Number, State: StateOf(c))).ToList();
        var byNumber = new Dictionary<string, ChapterChipViewModel>(StringComparer.Ordinal);
        foreach (var chip in Chips) byNumber.TryAdd(chip.Number, chip);
        if (fresh.Count != Chips.Count || fresh.Any(f => !byNumber.ContainsKey(f.Number)))
        {
            BuildChips();
        }
        else
        {
            var dtos = new Dictionary<decimal, MangaChapterDto>();
            foreach (var c in _chapters)
                if (MangaFormat.ChapterValue(c.Number) is { } v) dtos.TryAdd(v, c);
            foreach (var (number, state) in fresh)
            {
                var chip = byNumber[number];
                chip.State = state;
                chip.Chapter = chip.Value is { } v && dtos.TryGetValue(v, out var dto) ? dto : null;
                chip.IsQueued = IsInQueue(chip.Chapter);
            }
            foreach (var g in Groups) g.Refresh();
            OnPropertyChanged(nameof(CanBuildVolumes));
            NotifyMissing();
        }
        UpdateFacts();
        RefreshStory();
    }

    // ----- Incompletos: en disco, pero les faltan páginas -----

    public bool HasIncomplete => Chips.Any(c => c.IsIncomplete);

    /// <summary>«6 capítulos incompletos: 152, 153, 154, 155, 157 y 158» (con muchos, los primeros y cuántos más).</summary>
    public string IncompleteText
    {
        get
        {
            var numbers = Chips.Where(c => c.IsIncomplete).Select(c => c.Number).ToList();
            if (numbers.Count == 0) return "";
            const int Shown = 12;
            var list = numbers.Count <= Shown
                ? (numbers.Count == 1 ? numbers[0] : string.Join(", ", numbers.Take(numbers.Count - 1)) + " y " + numbers[^1])
                : string.Join(", ", numbers.Take(Shown)) + $" y {numbers.Count - Shown} más";
            return $"{MangaFormat.Plural(numbers.Count, "capítulo incompleto", "capítulos incompletos")}: {list}. Les faltan páginas.";
        }
    }

    /// <summary>Se pueden volver a bajar: la serie tiene fuente y esos capítulos, versiones en ella.</summary>
    public bool CanRetryIncomplete => !IsLocal && Chips.Any(c => c.IsIncomplete && c.Chapter?.Versions.Count > 0);

    /// <summary>Una serie de tu biblioteca no sabe de dónde bajarlos: primero hay que compararla con una fuente.</summary>
    public bool SuggestCompare => IsLocal && HasIncomplete;

    [RelayCommand]
    private async Task RetryIncompleteAsync()
    {
        MangaDiskJobResult? r = null;
        if (!await TryAsync(async () => r = await Tools.RetryIncompleteAsync([SeriesId]))) return;
        Toasts.Show(r!.Added > 0 ? $"{MangaFormat.Plural(r.Added, "capítulo incompleto", "capítulos incompletos")} otra vez en la cola de descargas."
            : "No había incompletos que se pudieran volver a bajar.", r.Added > 0 ? ToastKind.Success : ToastKind.Info);
        await TryAsync(RefreshChaptersAsync);
    }

    private void NotifyIncomplete()
    {
        OnPropertyChanged(nameof(HasIncomplete));
        OnPropertyChanged(nameof(IncompleteText));
        OnPropertyChanged(nameof(CanRetryIncomplete));
        OnPropertyChanged(nameof(SuggestCompare));
    }

    private void NotifyMissing()
    {
        OnPropertyChanged(nameof(MissingCount));
        OnPropertyChanged(nameof(HasMissing));
        OnPropertyChanged(nameof(MissingLabel));
    }

    /// <summary>Clic en un chip: leer si está en disco, descargar si está disponible; si no, se explica por qué no se puede.</summary>
    [RelayCommand]
    private async Task ChapterAsync(ChapterChipViewModel? chip)
    {
        if (chip is null || Detail is null) return;
        if (chip.IsOnDisk)
        {
            var page = chip.Chapter is { ReadFinished: false, ReadPage: { } p } ? p : (int?)null;
            await OpenChapterAsync(SeriesId, chip.Number, page);
        }
        else if (chip.IsQueued) Toasts.Show($"El cap. {chip.Number} ya está en la cola de descargas.", ToastKind.Info);
        else if (chip.Chapter is { } dto && ChapterPicker.IsDownloadable(dto) && ChapterPicker.PickVersion(dto, SelectedScan) is { } version)
        {
            MangaEnqueueResult? result = null;
            if (!await TryAsync(async () => result = await Downloads.EnqueueAsync(SeriesId, [version.Id]))) return;
            if (result!.Added > 0 || result.AlreadyQueued > 0) chip.IsQueued = true;
            ShowEnqueued(result, Title);
        }
        else if (chip.State == CatalogChapterState.PublishedNotAvailable)
            Toasts.Show($"El cap. {chip.Number} está publicado pero {Detail.SourceName} todavía no lo tiene. Koma avisará en Novedades cuando aparezca.", ToastKind.Warning);
        else
            Toasts.Show($"El cap. {chip.Number} falta en {Detail.SourceName}. Búscalo en otra fuente con «Fusionar fuentes de una serie».", ToastKind.Warning);
    }

    [RelayCommand]
    private async Task DownloadRangeAsync()
    {
        if (!MangaFormat.TryParseChapter(RangeFrom, out var from) || !MangaFormat.TryParseChapter(RangeTo, out var to))
        {
            Toasts.ShowError("Escribe el rango con números de capítulo («1» a «24»).");
            return;
        }
        var versions = ChapterPicker.PickRange(_chapters, from, to, SelectedScan).ToHashSet();
        if (await EnqueueRangeAsync(SeriesId, Title, from, to, SelectedScan, _chapters) is { } result && result.Added + result.AlreadyQueued > 0)
            MarkQueued(versions);
    }

    [RelayCommand]
    private async Task DownloadMissingAsync()
    {
        MangaEnqueueResult? result = null;
        if (!await TryAsync(async () => result = await Downloads.EnqueueMissingAsync(SeriesId))) return;
        ShowEnqueued(result!, Title);
        await TryAsync(RefreshChaptersAsync);
    }

    /// <summary>Marca en su sitio los chips cuyas versiones se pusieron en cola.</summary>
    private void MarkQueued(IReadOnlySet<int> versionIds)
    {
        foreach (var chip in Chips)
            if (chip.Chapter is { } dto && dto.Versions.Any(v => versionIds.Contains(v.Id))) chip.IsQueued = true;
    }

    /// <summary>«Marcar leídos hasta…»: los capítulos en disco hasta ese número; se puede deshacer desde el aviso.</summary>
    [RelayCommand]
    private async Task MarkReadUntilAsync()
    {
        if (!MangaFormat.TryParseChapter(MarkReadUntil, out var until))
        {
            Toasts.ShowError("Escribe hasta qué capítulo marcar como leído.");
            return;
        }
        var targets = Chips.Where(c => c.Value <= until && c.IsOnDisk && c.State != CatalogChapterState.Read && c.Chapter?.LocalChapterId is not null).ToList();
        if (targets.Count == 0)
        {
            Toasts.Show($"No hay capítulos en disco sin leer hasta el {MangaFormat.ChapterText(until)}.", ToastKind.Info);
            return;
        }
        if (!await Dialogs.ConfirmAsync("Marcar como leídos",
                $"Se marcarán como leídos {MangaFormat.Plural(targets.Count, "capítulo", "capítulos")} hasta el {MangaFormat.ChapterText(until)}.", "Marcar", danger: false)) return;
        var ids = targets.Select(c => c.Chapter!.LocalChapterId!.Value).ToList();
        if (!await TryAsync(() => Library.MarkReadAsync(ids, true))) return;
        // «Continuar» de la cabecera y la lectura de cada fila cambian: se releen en su sitio.
        await RefreshReadingAsync();
        Toasts.ShowWithAction($"{MangaFormat.Plural(targets.Count, "capítulo marcado", "capítulos marcados")} como leídos", "Deshacer", async () =>
        {
            await Library.MarkReadAsync(ids, false);
            await RefreshReadingAsync();
        });
    }
}
