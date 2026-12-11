using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts;
using Koma.Contracts.Manga;
using Koma.UI.Services;

namespace Koma.Manga.Views.ViewModels;

/// <summary>Un capítulo del detalle de una cola.</summary>
public sealed record QueueItemRow(string Label, string State, string Kind, string Pages, string? Error);

/// <summary>
/// Una cola en Descargas. El progreso en vivo llega por <see cref="Apply(MangaLiveProgress)"/> o por la notificación y
/// cambia solo sus propiedades: la fila es siempre el mismo objeto, así la lista no se recrea y no se pierden clics.
/// </summary>
public sealed partial class QueueCardViewModel(MangaQueueDto row) : ObservableObject
{
    public int Id { get; } = row.Id;

    [ObservableProperty]
    public partial MangaQueueDto Row { get; private set; } = row;

    [ObservableProperty]
    public partial string? CurrentLabel { get; private set; }

    [ObservableProperty]
    public partial int PagesDone { get; private set; }

    [ObservableProperty]
    public partial int PagesTotal { get; private set; }

    [ObservableProperty]
    public partial long Speed { get; private set; }

    [ObservableProperty]
    public partial bool IsExpanded { get; set; }

    /// <summary>Los capítulos del detalle: se actualizan en su sitio (con cientos de capítulos no se redibuja la lista entera).</summary>
    public ObservableCollection<QueueItemRow> Items { get; } = [];

    /// <summary>El registro del detalle, lo último arriba.</summary>
    public ObservableCollection<string> Log { get; } = [];

    /// <summary>Cuándo se leyó el detalle por última vez (para volver a leerlo mientras está abierto).</summary>
    internal DateTime DetailAt { get; private set; }

    /// <summary>«Limpiar terminadas»: los capítulos listos dejan de verse en el detalle (siguen contando en «X de N»).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HiddenText), nameof(HasHidden))]
    public partial bool HideDone { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HiddenText), nameof(HasHidden))]
    public partial int HiddenCount { get; private set; }

    public bool HasHidden => HideDone && HiddenCount > 0;
    public string HiddenText => MangaFormat.Plural(HiddenCount, "capítulo listo oculto", "capítulos listos ocultos");

    private IReadOnlyList<QueueItemRow> _allItems = [];

    /// <summary>Pone al día el detalle con lo que dice el módulo: solo cambian las filas distintas.</summary>
    public void ApplyDetail(IReadOnlyList<QueueItemRow> items, IReadOnlyList<string> log, int done, DateTime now)
    {
        _allItems = items;
        ShowItems();
        Sync(Log, log);
        DetailAt = now;
        // El contador «X de N capítulos» avanza con cada capítulo terminado, sin esperar a que cambie la cola.
        if (done > Row.Done) Row = Row with { Done = done };
        ShowLivePages();
        Refresh();
    }

    partial void OnHideDoneChanged(bool value) => ShowItems();

    /// <summary>Los capítulos del detalle, sin los listos si se pidió ocultarlos.</summary>
    private void ShowItems()
    {
        var shown = HideDone ? _allItems.Where(i => i.Kind != "good").ToList() : _allItems;
        HiddenCount = _allItems.Count - shown.Count;
        Sync(Items, shown);
    }

    private static void Sync<T>(ObservableCollection<T> target, IReadOnlyList<T> source)
    {
        for (var i = 0; i < source.Count; i++)
        {
            if (i < target.Count)
            {
                if (!EqualityComparer<T>.Default.Equals(target[i], source[i])) target[i] = source[i];
            }
            else target.Add(source[i]);
        }
        while (target.Count > source.Count) target.RemoveAt(target.Count - 1);
    }

    /// <summary>La fila del capítulo en curso muestra la página por la que va, al momento (entre lectura y lectura del detalle).</summary>
    private void ShowLivePages()
    {
        if (CurrentLabel is null || PagesTotal <= 0 || Items.Count == 0) return;
        for (var i = 0; i < Items.Count; i++)
        {
            var row = Items[i];
            if (row.Label != CurrentLabel || row.Kind is "good" or "bad" or "warn") continue;
            var live = row with { State = "Descargando", Kind = "accent", Pages = $"{PagesDone}/{PagesTotal}" };
            if (live != row) Items[i] = live;
            return;
        }
    }

    public bool IsDisk => Row.Lane == MangaQueueLane.Disk;
    public bool IsAdult => Row.IsAdult;
    public int? SeriesId => Row.SeriesId;

    public string Title => Row.Kind switch
    {
        MangaQueueKind.MoveToReady => $"{Row.Title} → Listas",
        MangaQueueKind.ReturnFromReady => $"{Row.Title} → Biblioteca",
        MangaQueueKind.Export => $"{Row.Title} · exportar a CBZ",
        MangaQueueKind.Convert => $"{Row.Title} · carpetas a CBZ",
        MangaQueueKind.Optimize => $"{Row.Title} · optimizar imágenes",
        _ => Row.Title,
    };

    public string StateLabel => MangaFormat.QueueState(Row.State, IsDisk);
    public string StateKind => MangaFormat.QueueStateKind(Row.State);

    public string Subtitle => Row.State switch
    {
        MangaQueueState.Running when IsDisk && CurrentLabel is not null => $"{CurrentLabel} · {PagesDone} de {PagesTotal} capítulos",
        MangaQueueState.Running when CurrentLabel is not null => PagesTotal > 0 ? $"{CurrentLabel} · página {PagesDone} de {PagesTotal}" : $"{CurrentLabel} · analizando…",
        MangaQueueState.Running => "Empezando…",
        MangaQueueState.Waiting when IsDisk => "Empieza cuando termine el trabajo de disco anterior",
        MangaQueueState.Waiting => "Empieza cuando haya un hueco libre",
        MangaQueueState.Paused => IsDisk ? "En pausa: lo ya hecho se conserva" : "En pausa: las páginas completas se conservan",
        MangaQueueState.Failed => Row.LastError ?? "Con problemas",
        MangaQueueState.Done => Row.Problems > 0 ? $"Terminada con {MangaFormat.Plural(Row.Problems, "problema", "problemas")}" : $"Terminada {MangaFormat.Date(Row.FinishedAt)}",
        _ => "Detenida por el usuario",
    };

    public string Counts => $"{Row.Done} de {MangaFormat.Plural(Row.Total, "capítulo", "capítulos")}";

    /// <summary>Progreso de la cola (0–100) contando la parte del capítulo en curso.</summary>
    public double Percent => Row.Total == 0 ? 0 : IsDisk
        ? Row.Done * 100.0 / Row.Total
        : Math.Min(100, (Row.Done + (Row.State == MangaQueueState.Running && PagesTotal > 0 ? (double)PagesDone / PagesTotal : 0)) * 100.0 / Row.Total);

    public string SpeedText => Row.State == MangaQueueState.Running && Speed > 0 ? MangaFormat.Speed(Speed) : "";

    public bool CanPause => Row.State is MangaQueueState.Running or MangaQueueState.Waiting;
    public bool CanResume => Row.State is MangaQueueState.Paused or MangaQueueState.Failed or MangaQueueState.Cancelled;
    public bool CanReorder => Row.State == MangaQueueState.Waiting;
    public bool CanStop => Row.State is MangaQueueState.Running or MangaQueueState.Waiting or MangaQueueState.Paused;
    public bool CanRemove => !CanStop;
    public string ResumeLabel => Row.State == MangaQueueState.Paused ? "Continuar" : "Reintentar";

    public void Update(MangaQueueDto row)
    {
        Row = row;
        if (row.State != MangaQueueState.Running)
        {
            CurrentLabel = null;
            Speed = 0;
        }
        Refresh();
    }

    public void Apply(MangaLiveProgress p)
    {
        CurrentLabel = p.CurrentLabel;
        PagesDone = p.PagesDone;
        PagesTotal = p.PagesTotal;
        Speed = p.SpeedBps;
        Refresh();
    }

    /// <summary>Avance por notificación («descarga»): Done/Total = páginas, Message = «Capítulo 012 · 1,2 MB/s».</summary>
    public void Apply(ProgressNotification n)
    {
        PagesDone = (int)n.Done;
        PagesTotal = (int)n.Total;
        if (n.Message is { } message)
        {
            var dot = message.LastIndexOf(" · ", StringComparison.Ordinal);
            CurrentLabel = dot > 0 ? message[..dot] : message;
        }
        if (Row.State == MangaQueueState.Waiting) Row = Row with { State = MangaQueueState.Running };
        if (IsExpanded) ShowLivePages();
        Refresh();
    }

    private void Refresh()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(Percent));
        OnPropertyChanged(nameof(SpeedText));
        OnPropertyChanged(nameof(Counts));
        OnPropertyChanged(nameof(StateLabel));
        OnPropertyChanged(nameof(StateKind));
        OnPropertyChanged(nameof(CanPause));
        OnPropertyChanged(nameof(CanResume));
        OnPropertyChanged(nameof(CanReorder));
        OnPropertyChanged(nameof(CanStop));
        OnPropertyChanged(nameof(CanRemove));
        OnPropertyChanged(nameof(ResumeLabel));
    }
}

/// <summary>
/// Descargas: dos carriles (descargas y disco) con el progreso en vivo, sin sondeo. Al
/// cambiar la composición de las colas se relee y se combinan las filas por id: las que siguen se actualizan en su sitio
/// y la lista no se recrea.
/// </summary>
public sealed partial class DownloadsViewModel(MangaViewsContext context) : MangaPageViewModel(context)
{
    public const int SpeedSamples = 60;

    private readonly Dictionary<int, QueueCardViewModel> _cards = [];

    public ObservableCollection<QueueCardViewModel> DownloadLane { get; } = [];
    public ObservableCollection<QueueCardViewModel> DiskLane { get; } = [];
    public ObservableCollection<double> SpeedHistory { get; } = [];

    [ObservableProperty]
    public partial string? HoldReason { get; private set; }

    /// <summary>Esperan por el horario: se ofrece «Descargar ahora de todos modos».</summary>
    [ObservableProperty]
    public partial bool HoldBySchedule { get; private set; }

    [ObservableProperty]
    public partial string SpeedText { get; private set; } = "0 KB/s";

    [ObservableProperty]
    public partial string Summary { get; private set; } = "";

    [ObservableProperty]
    public partial bool AllPaused { get; private set; }

    [ObservableProperty]
    public partial MangaDownloadSettings? Settings { get; private set; }

    public IReadOnlyList<int> ParallelOptions { get; } = [1, 2, 3, 4, 5, 6];

    public IReadOnlyList<FilterOption<int>> SpeedLimitOptions { get; } =
        [new("Sin límite", 0), new("1 MB/s", 1024), new("2 MB/s", 2048), new("5 MB/s", 5120), new("10 MB/s", 10240)];

    [ObservableProperty]
    public partial int MaxParallel { get; set; } = 2;

    [ObservableProperty]
    public partial int SpeedLimit { get; set; }

    private bool _loadingSettings;

    public bool IsEmpty => DownloadLane.Count == 0 && DiskLane.Count == 0;
    public bool HasDisk => DiskLane.Count > 0;

    protected override async Task OnLoadAsync(object? parameter)
    {
        await ReloadAsync();
        var settings = await Downloads.GetDownloadSettingsAsync();
        _loadingSettings = true;
        try
        {
            Settings = settings;
            MaxParallel = settings.MaxParallelQueues;
            SpeedLimit = settings.SpeedLimitKBps;
        }
        finally { _loadingSettings = false; }
    }

    /// <summary>Relee las colas y combina por id: mismas filas, datos nuevos; añade y quita lo justo.</summary>
    public async Task ReloadAsync()
    {
        var state = await Downloads.GetQueuesAsync();
        var seen = new HashSet<int>();
        foreach (var q in state.Queues)
        {
            seen.Add(q.Id);
            if (_cards.TryGetValue(q.Id, out var card)) card.Update(q);
            else _cards[q.Id] = new QueueCardViewModel(q) { HideDone = _hideDone };
        }
        foreach (var gone in _cards.Keys.Where(id => !seen.Contains(id)).ToList()) _cards.Remove(gone);
        foreach (var live in state.Live)
            if (_cards.TryGetValue(live.QueueId, out var card)) card.Apply(live);

        CollectionSync.Sync(DownloadLane, Ordered(state.Queues, MangaQueueLane.Download));
        CollectionSync.Sync(DiskLane, Ordered(state.Queues, MangaQueueLane.Disk));

        HoldReason = state.Hold?.Reason;
        HoldBySchedule = state.Hold?.Schedule == true && !state.IgnoringSchedule;
        PushSpeed(state.SpeedBps);
        var running = state.Queues.Count(q => q.State == MangaQueueState.Running);
        var waiting = state.Queues.Count(q => q.State == MangaQueueState.Waiting);
        var paused = state.Queues.Count(q => q.State == MangaQueueState.Paused);
        AllPaused = paused > 0 && running + waiting == 0;
        Summary = $"{running} en marcha · {waiting} en espera · {paused} en pausa"
                  + (state.SpeedLimitBps > 0 ? $" · límite {MangaFormat.Speed(state.SpeedLimitBps)}" : "");
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(HasDisk));
    }

    private List<QueueCardViewModel> Ordered(IEnumerable<MangaQueueDto> queues, MangaQueueLane lane) => queues
        .Where(q => q.Lane == lane)
        .OrderBy(q => q.State switch { MangaQueueState.Running => 0, MangaQueueState.Waiting => 1, MangaQueueState.Paused => 2, MangaQueueState.Failed => 3, _ => 4 })
        .ThenBy(q => q.Position)
        .Select(q => _cards[q.Id])
        .ToList();

    private void PushSpeed(long bps)
    {
        SpeedHistory.Add(bps / 1024.0);
        while (SpeedHistory.Count > SpeedSamples) SpeedHistory.RemoveAt(0);
        SpeedText = MangaFormat.Speed(bps);
    }

    /// <summary>Notificaciones del módulo: el avance actualiza la fila en su sitio; los cambios de composición releen.</summary>
    protected override void OnProgress(ProgressNotification n)
    {
        switch (n.Operation)
        {
            case MangaOperations.Download when int.TryParse(n.Key, out var id):
                if (_cards.TryGetValue(id, out var card))
                {
                    var before = card.CurrentLabel;
                    card.Apply(n);
                    if (n.Message is { } message && message.LastIndexOf(" · ", StringComparison.Ordinal) is var dot and > 0) SpeedText = message[(dot + 3)..];
                    // Detalle abierto: se vuelve a leer al empezar otro capítulo y, mientras tanto, cada pocos segundos (registro).
                    if (card.IsExpanded && (before != card.CurrentLabel || Context.Now() - card.DetailAt > DetailEvery)) ScheduleRefresh(queues: false);
                }
                break;
            case MangaOperations.ChapterFinished:
                // Terminó un capítulo: suben los contadores de su cola y cambia su fila en el detalle.
                if (IsVisible) ScheduleRefresh(queues: true);
                break;
            case MangaOperations.QueuesChanged or MangaOperations.QueueFinished:
                if (!IsVisible) break;
                _ = TryAsync(ReloadAsync);
                if (_cards.Values.Any(c => c.IsExpanded)) ScheduleRefresh(queues: false);
                break;
            case MangaOperations.Hold:
                HoldReason = n.Message;
                HoldBySchedule = n.Message is not null && n.Total == 1;
                break;
        }
    }

    // ===================== Acciones de una cola =====================

    [RelayCommand]
    private Task PauseAsync(QueueCardViewModel? card) => card is null ? Task.CompletedTask : Act(() => Downloads.PauseQueueAsync(card.Id));

    [RelayCommand]
    private Task ResumeAsync(QueueCardViewModel? card) => card is null ? Task.CompletedTask : Act(() => Downloads.ResumeQueueAsync(card.Id));

    [RelayCommand]
    private Task MoveFirstAsync(QueueCardViewModel? card) => card is null ? Task.CompletedTask : Act(() => Downloads.MoveQueueAsync(card.Id, first: true));

    [RelayCommand]
    private Task MoveLastAsync(QueueCardViewModel? card) => card is null ? Task.CompletedTask : Act(() => Downloads.MoveQueueAsync(card.Id, first: false));

    [RelayCommand]
    private async Task CancelAsync(QueueCardViewModel? card)
    {
        if (card is null) return;
        if (!await Dialogs.ConfirmAsync("Detener la cola", $"Se detiene «{card.Title}». Lo ya descargado se conserva y se puede reintentar luego.", "Detener"))
            return;
        await Act(() => Downloads.CancelQueueAsync(card.Id));
    }

    [RelayCommand]
    private Task RemoveAsync(QueueCardViewModel? card) => card is null ? Task.CompletedTask : Act(() => Downloads.RemoveQueueAsync(card.Id));

    [RelayCommand]
    private void OpenSeriesOf(QueueCardViewModel? card)
    {
        if (card?.SeriesId is { } id) OpenSeries(id);
    }

    [RelayCommand]
    private async Task ToggleDetailAsync(QueueCardViewModel? card)
    {
        if (card is null) return;
        card.IsExpanded = !card.IsExpanded;
        if (card.IsExpanded) await LoadDetailAsync(card);
    }

    /// <summary>Cada cuánto se vuelve a leer un detalle abierto mientras su cola descarga (el registro cambia en cada página).</summary>
    internal static readonly TimeSpan DetailEvery = TimeSpan.FromSeconds(3);

    /// <summary>Espera antes de releer: varios avisos seguidos (fin de un capítulo y comienzo del siguiente) se juntan en una lectura.</summary>
    public TimeSpan RefreshDelay { get; init; } = TimeSpan.FromMilliseconds(600);

    private bool _refreshPending;
    private bool _queuesDirty;

    /// <summary>Relee pronto (una sola vez aunque lleguen varios avisos): las colas si cambiaron y los detalles abiertos.</summary>
    private void ScheduleRefresh(bool queues)
    {
        _queuesDirty |= queues;
        if (_refreshPending) return;
        _refreshPending = true;
        _ = RefreshSoonAsync();
    }

    /// <summary>La lectura que juntó <see cref="ScheduleRefresh"/> (las pruebas la esperan).</summary>
    public Task Refreshing { get; private set; } = Task.CompletedTask;

    private Task RefreshSoonAsync() => Refreshing = RefreshCoreAsync();

    private async Task RefreshCoreAsync()
    {
        try
        {
            if (RefreshDelay > TimeSpan.Zero) await Task.Delay(RefreshDelay);
        }
        finally { _refreshPending = false; }
        if (_queuesDirty)
        {
            _queuesDirty = false;
            await TryAsync(ReloadAsync);
        }
        foreach (var card in _cards.Values.Where(c => c.IsExpanded).ToList()) await LoadDetailAsync(card);
    }

    private async Task LoadDetailAsync(QueueCardViewModel card)
    {
        MangaQueueDetail? detail = null;
        if (!await TryAsync(async () => detail = await Downloads.GetQueueDetailAsync(card.Id)) || detail is null) return;
        var items = detail.Items.Select(i => new QueueItemRow(i.Label, ItemState(i.State), ItemKind(i.State),
            i.PagesTotal > 0 ? $"{i.PagesDone}/{i.PagesTotal}" : "", i.Error)).ToList();
        // El módulo lo manda con lo más nuevo primero: las 30 primeras son las últimas novedades (arriba).
        var log = detail.Log.Take(30).Select(l => $"{l.At.ToLocalTime():HH:mm:ss}  {l.Message}").ToList();
        var done = detail.Items.Count(i => i.State is MangaQueueItemState.Done or MangaQueueItemState.AlreadyDone);
        card.ApplyDetail(items, log, done, Context.Now());
    }

    private static string ItemState(MangaQueueItemState s) => s switch
    {
        MangaQueueItemState.Waiting => "En espera", MangaQueueItemState.Running => "Descargando", MangaQueueItemState.Done => "Listo",
        MangaQueueItemState.AlreadyDone => "Ya estaba", MangaQueueItemState.Partial => "Incompleto", MangaQueueItemState.Failed => "Falló", _ => "Detenido",
    };

    private static string ItemKind(MangaQueueItemState s) => s switch
    {
        MangaQueueItemState.Done or MangaQueueItemState.AlreadyDone => "good", MangaQueueItemState.Running => "accent", MangaQueueItemState.Partial => "warn",
        MangaQueueItemState.Failed => "bad", MangaQueueItemState.Waiting => "info", _ => "mute",
    };

    // ===================== Acciones generales =====================

    [RelayCommand]
    private Task TogglePauseAllAsync() => Act(() => AllPaused ? Downloads.ResumeAllQueuesAsync() : Downloads.PauseAllQueuesAsync());

    /// <summary>
    /// Desde «Limpiar terminadas», los capítulos listos no se ven en el detalle de cada cola (tampoco los que vayan
    /// terminando). Dura mientras Koma está abierto; «Mostrar los listos» en el detalle los vuelve a mostrar.
    /// </summary>
    private bool _hideDone;

    [RelayCommand]
    private async Task CleanFinishedAsync()
    {
        var removed = 0;
        if (!await TryAsync(async () => removed = await Downloads.CleanFinishedQueuesAsync())) return;
        await TryAsync(ReloadAsync);
        _hideDone = true;
        var hidden = 0;
        foreach (var card in _cards.Values)
        {
            card.HideDone = true;
            hidden += card.HiddenCount;
        }
        var parts = new List<string>();
        if (removed > 0) parts.Add(MangaFormat.Plural(removed, "cola quitada", "colas quitadas"));
        if (hidden > 0) parts.Add(MangaFormat.Plural(hidden, "capítulo listo quitado del listado", "capítulos listos quitados del listado"));
        Toasts.Show(parts.Count == 0 ? "No hay colas ni capítulos terminados." : string.Join(" · ", parts));
    }

    /// <summary>«Mostrar los listos» en el detalle de una cola.</summary>
    [RelayCommand]
    private void ShowDone(QueueCardViewModel? card)
    {
        if (card is not null) card.HideDone = false;
    }

    [RelayCommand]
    private Task RunNowAsync() => Act(() => Downloads.RunNowAnywayAsync());

    partial void OnMaxParallelChanged(int value) => SaveQuickSettings();

    partial void OnSpeedLimitChanged(int value) => SaveQuickSettings();

    private void SaveQuickSettings()
    {
        if (_loadingSettings || Settings is null) return;
        var updated = Settings with { MaxParallelQueues = MaxParallel, SpeedLimitKBps = SpeedLimit };
        _ = TryAsync(async () =>
        {
            var result = await Downloads.SaveDownloadSettingsAsync(updated);
            if (result.Ok) Settings = updated;
            else Toasts.ShowError(string.Join(" ", result.Errors));
        });
    }

    /// <summary>Una acción sobre las colas y, después, releer (la notificación también llega, pero así se ve al momento).</summary>
    private async Task Act(Func<Task> action)
    {
        if (await TryAsync(action)) await TryAsync(ReloadAsync);
    }
}
