using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts;
using Koma.Contracts.Compressor;
using Koma.UI.Services;

namespace Koma.Compressor.Views.ViewModels;

/// <summary>Un CBZ de la lista: lo que se va a hacer (planificado) o cómo va en la cola del módulo.</summary>
public sealed partial class JobItemViewModel : ObservableObject
{
    public JobItemViewModel(PlannedJobDto planned)
    {
        Name = planned.Name;
        Kind = planned.Kind;
        Source = planned.Source;
        Output = planned.Output;
        Pill = "Pendiente";
        Tone = "pending";
        Status = planned.InPlace ? "Se rehace en su sitio" : "→ " + planned.Output;
    }

    public JobItemViewModel(CompressJobDto job)
    {
        Name = job.Name;
        Kind = job.Kind;
        Source = job.Source;
        Update(job);
    }

    /// <summary>El id en la cola (null mientras solo está planificado).</summary>
    public string? Id { get; private set; }
    public string Name { get; }
    public CompressSourceKind Kind { get; }
    public string Source { get; }

    public string KindText => Kind switch
    {
        CompressSourceKind.Tomo => "Tomo",
        CompressSourceKind.Archive => "Archivo",
        CompressSourceKind.Pdf => "PDF",
        CompressSourceKind.Images => "Imágenes",
        CompressSourceKind.Redo => "Rehacer",
        _ => "Carpeta",
    };

    [ObservableProperty] public partial string Output { get; private set; } = "";
    [ObservableProperty] public partial CompressJobState State { get; private set; }
    [ObservableProperty] public partial string Status { get; private set; } = "";
    /// <summary>Etiqueta corta del estado.</summary>
    [ObservableProperty] public partial string Pill { get; private set; } = "";
    /// <summary>pending, running, done, error, skipped o canceled (decide el color).</summary>
    [ObservableProperty] public partial string Tone { get; private set; } = "";
    [ObservableProperty] public partial double Progress { get; private set; }
    [ObservableProperty] public partial string Pages { get; private set; } = "";
    [ObservableProperty] public partial string Sizes { get; private set; } = "";
    [ObservableProperty] public partial string Saving { get; private set; } = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanCancel))] public partial bool IsQueued { get; private set; }

    /// <summary>Lo que pesaba lo que entró y lo que pesa el CBZ (0 mientras no está listo).</summary>
    public long InputBytes { get; private set; }
    public long OutputBytes { get; private set; }

    /// <summary>El CBZ ya está hecho: se puede ver y editar.</summary>
    public bool CanEdit => State == CompressJobState.Done;

    public bool CanCancel => IsQueued && State is CompressJobState.Pending or CompressJobState.Running;

    public void Update(CompressJobDto job)
    {
        Id = job.Id;
        IsQueued = true;
        Output = job.Output;
        State = job.State;
        Pill = job.State switch
        {
            CompressJobState.Running => "En curso",
            CompressJobState.Done => "Listo",
            CompressJobState.Failed => "Error",
            CompressJobState.Skipped => "Saltado",
            CompressJobState.Canceled => "Cancelado",
            _ => "En cola",
        };
        Tone = job.State switch
        {
            CompressJobState.Running => "running",
            CompressJobState.Done => "done",
            CompressJobState.Failed => "error",
            CompressJobState.Skipped => "skipped",
            CompressJobState.Canceled => "canceled",
            _ => "pending",
        };
        Status = job.State switch
        {
            CompressJobState.Running when job.PagesTotal > 0 && job.Stage == "Comprimiendo…" => $"Comprimiendo {job.PagesDone}/{job.PagesTotal}",
            CompressJobState.Running or CompressJobState.Pending => job.Stage,
            _ => job.Summary ?? job.Stage,
        };
        Progress = job.IsFinished ? (job.State == CompressJobState.Done ? 1 : 0) : job.PagesTotal > 0 ? (double)job.PagesDone / job.PagesTotal : 0;
        Pages = job.PagesTotal > 0 ? $"{job.PagesDone}/{job.PagesTotal}" : "";
        (InputBytes, OutputBytes) = job.State == CompressJobState.Done ? (job.InputBytes, job.OutputBytes) : (0, 0);
        Sizes = job.State == CompressJobState.Done ? $"{Format.Bytes(job.InputBytes)} → {Format.Bytes(job.OutputBytes)}" : "";
        Saving = job.State == CompressJobState.Done ? job.Saving >= 0.0005 ? $"−{job.Saving:P1}" : job.Saving <= -0.0005 ? $"+{-job.Saving:P1}" : "igual" : "";
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(CanCancel));
    }
}

/// <summary>
/// Pantalla Comprimir: se sueltan o eligen carpetas, archivos comprimidos, PDF o imágenes sueltas; cada uno da un CBZ con la
/// primera imagen de portada. «Comprimir» manda la tanda al módulo (que usa todos los núcleos con prioridad baja) y el panel
/// «En vivo» la sigue página por página. Los diálogos van por
/// <see cref="IDialogService"/>, el trabajo por <see cref="ICompressorService"/> y las opciones las recuerda el shell.
/// </summary>
public sealed partial class CompressViewModel : ObservableObject, INavigationAware
{
    private readonly CompressorContext _context;
    private readonly IDialogService _dialogs;
    private readonly IToastService? _toasts;
    private DispatcherTimer? _timer;
    private bool _visible;
    private bool _wasActive;
    private int _planVersion;
    private bool _polling;

    public CompressViewModel(CompressorContext context, IDialogService dialogs, IToastService? toasts = null)
    {
        _context = context;
        _dialogs = dialogs;
        _toasts = toasts;
        Mode = Modes[0];
        Webp = WebpChoices[2];
        Destination = Destinations[0];
        Existing = ExistingChoices[0];
    }

    private ICompressorService Service => _context.Service;

    /// <summary>Las rutas soltadas o elegidas, todavía sin encolar.</summary>
    public ObservableCollection<string> Inputs { get; } = [];

    /// <summary>Lo planificado de <see cref="Inputs"/> y, debajo, los trabajos de la cola del módulo.</summary>
    public ObservableCollection<JobItemViewModel> Items { get; } = [];

    public LiveViewModel Live { get; } = new();

    /// <summary>Abre el editor de un CBZ (lo pone el registro de pantallas).</summary>
    public Action<string>? OpenEditor { get; set; }

    /// <summary>Lleva a Revisar (lo pone el registro de pantallas).</summary>
    public Action? OpenReview { get; set; }

    // ------------------------------------------------------------ opciones

    public IReadOnlyList<Choice<CompressMode>> Modes { get; } =
    [
        new(CompressMode.EachFolder, "Cada carpeta un CBZ (tomo si tiene subcarpetas)"),
        new(CompressMode.Chapters, "Un CBZ por capítulo (cada subcarpeta)"),
        new(CompressMode.Redo, "Rehacer los CBZ en su sitio"),
    ];

    /// <summary>Medido con CBZ de JPG reales: 75 → ~55 % del peso, 80 → ~65 %, 85 → ~75 %, 90 → ~85 %.</summary>
    public IReadOnlyList<Choice<int?>> WebpChoices { get; } =
    [
        new(null, "No (Deflate y PNG sin pérdida)"), new(75, "75 · lo más liviano"), new(80, "80 · recomendada"), new(85, "85 · más fiel"),
        new(90, "90 · casi igual"),
    ];

    public IReadOnlyList<Choice<CompressDestination>> Destinations { get; } =
    [
        new(CompressDestination.Review, "Por revisar"), new(CompressDestination.BesideOriginal, "Junto al original"),
        new(CompressDestination.Done, "Listos"), new(CompressDestination.Folder, "Otra carpeta…"),
    ];

    public IReadOnlyList<Choice<ExistingFileMode>> ExistingChoices { get; } =
    [
        new(ExistingFileMode.KeepBoth, "Crear otro con (2)"), new(ExistingFileMode.Replace, "Reemplazarlo"), new(ExistingFileMode.Skip, "Saltarlo"),
    ];

    [ObservableProperty] public partial Choice<CompressMode> Mode { get; set; }
    [ObservableProperty] public partial Choice<int?> Webp { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DestinationText), nameof(IsFolderDestination))] public partial Choice<CompressDestination> Destination { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DestinationText))] public partial string OutputFolder { get; set; } = "";
    [ObservableProperty] public partial Choice<ExistingFileMode> Existing { get; set; }
    [ObservableProperty] public partial bool RecycleOriginals { get; set; }
    [ObservableProperty] public partial bool WebpForChapters { get; set; }
    [ObservableProperty] public partial bool RenameBySeries { get; set; }
    [ObservableProperty] public partial bool SplitStrips { get; set; } = true;
    [ObservableProperty] public partial bool GuessInfo { get; set; } = true;
    [ObservableProperty] public partial bool Store { get; set; }
    [ObservableProperty] public partial bool OptimizePng { get; set; } = true;
    [ObservableProperty] public partial bool Renumber { get; set; } = true;

    /// <summary>Desde el menú del Explorador, antes de empezar se pregunta cómo comprimir (con estas mismas opciones).</summary>
    [ObservableProperty] public partial bool AskBeforeStart { get; set; } = true;

    /// <summary>Panel «En vivo» abierto a la derecha (con poco ancho ocupa el lugar de las opciones).</summary>
    [ObservableProperty] public partial bool LiveOpen { get; set; } = true;

    [RelayCommand]
    private void ToggleLive() => LiveOpen = !LiveOpen;

    // Las opciones como las muestra la pantalla (casillas y opciones de tarjeta) sobre Store, Mode, Webp y Destination.
    // Cada opción de tarjeta tiene su propiedad y solo reacciona al marcarse: enlazar dos al mismo bool (una invertida)
    // hace que al desmarcarse una lo vuelva a cambiar, sin fin.

    public bool MaxCompression
    {
        get => !Store;
        set
        {
            if (value) Store = false;
        }
    }

    public bool NoCompression
    {
        get => Store;
        set
        {
            if (value) Store = true;
        }
    }

    partial void OnStoreChanged(bool value)
    {
        OnPropertyChanged(nameof(MaxCompression));
        OnPropertyChanged(nameof(NoCompression));
    }

    /// <summary>«Cada carpeta, un CBZ» (si no, uno por capítulo). «Rehacer» (del menú del Explorador) cuenta como cada carpeta.</summary>
    public bool EachFolder
    {
        get => Mode.Value != CompressMode.Chapters;
        set
        {
            if (value != EachFolder) Mode = Modes.First(m => m.Value == (value ? CompressMode.EachFolder : CompressMode.Chapters));
        }
    }

    public bool EachFolderOption
    {
        get => EachFolder;
        set
        {
            if (value) EachFolder = true;
        }
    }

    public bool ChaptersOption
    {
        get => !EachFolder;
        set
        {
            if (value) EachFolder = false;
        }
    }

    /// <summary>Las calidades de WebP (sin el «No»).</summary>
    public IReadOnlyList<Choice<int?>> WebpQualities => [.. WebpChoices.Where(c => c.Value is not null)];

    private Choice<int?>? _lastWebp;

    public bool UseWebp
    {
        get => Webp.Value is not null;
        set
        {
            if (value != UseWebp) Webp = value ? _lastWebp ?? WebpChoices.First(c => c.Value == 80) : WebpChoices[0];
        }
    }

    /// <summary>La calidad elegida (con WebP apagado, la que vuelve al encenderlo).</summary>
    public Choice<int?> WebpQuality
    {
        get => Webp.Value is not null ? Webp : _lastWebp ?? WebpChoices.First(c => c.Value == 80);
        set
        {
            if (value?.Value is null) return;
            _lastWebp = value;
            if (UseWebp) Webp = value;
            else OnPropertyChanged();
        }
    }

    partial void OnWebpChanged(Choice<int?> value)
    {
        if (value.Value is not null) _lastWebp = value;
        OnPropertyChanged(nameof(UseWebp));
        OnPropertyChanged(nameof(WebpQuality));
    }

    public bool ToBeside
    {
        get => Destination.Value == CompressDestination.BesideOriginal;
        set => SetDestination(value, CompressDestination.BesideOriginal);
    }

    public bool ToReview
    {
        get => Destination.Value == CompressDestination.Review;
        set => SetDestination(value, CompressDestination.Review);
    }

    public bool ToDone
    {
        get => Destination.Value == CompressDestination.Done;
        set => SetDestination(value, CompressDestination.Done);
    }

    public bool ToFolder
    {
        get => Destination.Value == CompressDestination.Folder;
        set => SetDestination(value, CompressDestination.Folder);
    }

    private void SetDestination(bool on, CompressDestination destination)
    {
        if (on && Destination.Value != destination) Destination = Destinations.First(d => d.Value == destination);
    }

    /// <summary>Las carpetas «Por revisar» y «Listos» (las de Ajustes › Rutas).</summary>
    public string ReviewFolder => _folders?.Review ?? "";
    public string DoneFolder => _folders?.Done ?? "";

    public bool IsFolderDestination => Destination.Value == CompressDestination.Folder;

    /// <summary>«Sale en: …» (la carpeta, o «junto a cada original»).</summary>
    public string DestinationText => Destination.Value switch
    {
        CompressDestination.BesideOriginal => "Sale junto a cada original",
        CompressDestination.Review => "Sale en: " + (_folders?.Review ?? "«Por revisar»"),
        CompressDestination.Done => "Sale en: " + (_folders?.Done ?? "«Listos»"),
        _ => OutputFolder.Length > 0 ? "Sale en: " + OutputFolder : "Elige la carpeta de salida",
    };

    private CompressorFolders? _folders;

    public CompressOptions Options => new(Mode.Value, Webp.Value, Destination.Value, OutputFolder.Length > 0 ? OutputFolder : null, Existing.Value,
        RecycleOriginals, Store, OptimizePng, Renumber, SplitStrips, GuessInfo, RenameBySeries, WebpForChapters);

    partial void OnModeChanged(Choice<CompressMode> value)
    {
        OnPropertyChanged(nameof(EachFolder));
        OnPropertyChanged(nameof(EachFolderOption));
        OnPropertyChanged(nameof(ChaptersOption));
        _ = ReplanAsync();
    }

    partial void OnDestinationChanged(Choice<CompressDestination> value)
    {
        OnPropertyChanged(nameof(ToBeside));
        OnPropertyChanged(nameof(ToReview));
        OnPropertyChanged(nameof(ToDone));
        OnPropertyChanged(nameof(ToFolder));
        if (value.Value == CompressDestination.Folder && OutputFolder.Length == 0) ChooseOutput();
        _ = ReplanAsync();
    }
    partial void OnOutputFolderChanged(string value) => _ = ReplanAsync();
    partial void OnRenameBySeriesChanged(bool value) => _ = ReplanAsync();

    // ------------------------------------------------------------ estado

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Idle))] public partial bool Busy { get; private set; }
    [ObservableProperty] public partial double Overall { get; private set; }
    [ObservableProperty] public partial string Summary { get; private set; } = Empty;
    [ObservableProperty] public partial bool IsEmpty { get; private set; } = true;
    [ObservableProperty] public partial string Message { get; private set; } = "";

    /// <summary>Al pie, con algún CBZ listo: «Pesaban 1,2 GB · ahora 640 MB · 47 % menos». Null si todavía no hay ninguno.</summary>
    [ObservableProperty] public partial string? SizesText { get; private set; }

    public bool Idle => !Busy;

    public string Threads { get; } = $"{Environment.ProcessorCount} hilos";

    private const string Empty = "Arrastra aquí carpetas con imágenes, archivos .zip / .rar / .7z / .cbz / .pdf o imágenes sueltas.";

    // ------------------------------------------------------------ agregar

    /// <summary>
    /// Carpetas, archivos o imágenes (soltados, elegidos o del menú del Explorador). Con <paramref name="start"/>, se
    /// comprimen solas; antes se pregunta cómo (<see cref="AskBeforeStart"/>). Si se cancela, quedan en la lista.
    /// </summary>
    public async Task AddPathsAsync(IEnumerable<string> paths, CompressMode? mode = null, bool start = false)
    {
        if (mode is { } m) Mode = Modes.First(x => x.Value == m);
        foreach (var p in paths.Where(p => !string.IsNullOrWhiteSpace(p)))
        {
            if (!Inputs.Contains(p, StringComparer.OrdinalIgnoreCase)) Inputs.Add(p);
        }
        await ReplanAsync();
        if (!start) return;
        if (AskBeforeStart && await _dialogs.ShowAsync<bool>(new CompressOptionsDialogViewModel(this)) != true) return;
        await StartAsync();
    }

    /// <summary>Cuántos CBZ salen de lo agregado (para el diálogo «Cómo comprimir»).</summary>
    public int PlannedCount => Items.Count(i => !i.IsQueued);

    [RelayCommand]
    private async Task AddFolders()
    {
        if (_dialogs.PickFolder("Carpeta con imágenes (cada una, o cada subcarpeta con imágenes, da un CBZ)") is { } dir) await AddPathsAsync([dir]);
    }

    [RelayCommand]
    private async Task AddFiles()
    {
        var files = _dialogs.PickFiles("CBZ, PDF, archivos comprimidos o imágenes",
            "CBZ, PDF, comprimidos e imágenes|*.zip;*.cbz;*.rar;*.cbr;*.7z;*.cb7;*.tar;*.cbt;*.pdf;*.jpg;*.jpeg;*.png;*.webp;*.gif;*.avif;*.bmp|Todos|*.*");
        if (files.Count > 0) await AddPathsAsync(files);
    }

    /// <summary>«Abrir CBZ…»: cualquier CBZ al editor.</summary>
    [RelayCommand]
    private void OpenCbz()
    {
        var files = _dialogs.PickFiles("CBZ para ver y editar", "CBZ|*.cbz;*.zip|Todos|*.*");
        if (files.Count > 0) OpenEditor?.Invoke(files[0]);
    }

    /// <summary>La pestaña «Revisar» de la cabecera.</summary>
    [RelayCommand]
    private void ShowReview() => OpenReview?.Invoke();

    [RelayCommand]
    private void ChooseOutput()
    {
        if (_dialogs.PickFolder("Carpeta donde guardar los CBZ", OutputFolder.Length > 0 ? OutputFolder : null) is { } dir)
        {
            OutputFolder = dir;
        }
        else if (OutputFolder.Length == 0 && Destination.Value == CompressDestination.Folder)
        {
            Destination = Destinations[0]; // sin carpeta: vuelve a «Por revisar»
        }
    }

    [RelayCommand]
    private async Task RemoveInput(JobItemViewModel? item)
    {
        if (item is null || item.IsQueued) return;
        var removed = Inputs.FirstOrDefault(i => string.Equals(Path.GetFullPath(i).TrimEnd('\\'), item.Source, StringComparison.OrdinalIgnoreCase));
        if (removed is not null) Inputs.Remove(removed);
        else _removed.Add(item.Source); // uno de los que salen de una carpeta soltada: se quita solo ese
        await ReplanAsync();
    }

    [RelayCommand]
    private async Task ClearInputs()
    {
        Inputs.Clear();
        _removed.Clear();
        await ReplanAsync();
    }

    // Entradas planificadas que el usuario quitó de la lista (salen de una carpeta soltada, no se soltaron solas).
    private readonly HashSet<string> _removed = new(StringComparer.OrdinalIgnoreCase);

    private CompressRequest Request() => new([.. Inputs], Options, _context.CurrentFolders, _removed.Count > 0 ? [.. _removed] : null);

    /// <summary>Rehace la lista con lo soltado y las opciones de salida actuales (no toca nada en disco).</summary>
    public async Task ReplanAsync()
    {
        var version = ++_planVersion;
        IReadOnlyList<PlannedJobDto> planned = [];
        Message = "";
        if (Inputs.Count > 0 && !(Destination.Value == CompressDestination.Folder && OutputFolder.Length == 0))
        {
            try
            {
                planned = await Service.PlanAsync(Request());
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Message = Format.Error(e);
            }
        }
        if (version != _planVersion) return; // llegó otro cambio mientras tanto
        foreach (var old in Items.Where(i => !i.IsQueued).ToList()) Items.Remove(old);
        var at = 0;
        foreach (var p in planned) Items.Insert(at++, new JobItemViewModel(p));
        UpdateSummary();
    }

    // ------------------------------------------------------------ comprimir

    [RelayCommand]
    public async Task StartAsync()
    {
        if (Inputs.Count == 0) return;
        if (Destination.Value == CompressDestination.Folder && OutputFolder.Length == 0)
        {
            Message = "Elige la carpeta de salida.";
            return;
        }
        try
        {
            var result = await Service.EnqueueAsync(Request());
            Inputs.Clear();
            _removed.Clear();
            foreach (var old in Items.Where(i => !i.IsQueued).ToList()) Items.Remove(old);
            if (result.Jobs.Count == 0) Message = "Nada que comprimir: no hay imágenes, archivos comprimidos ni PDF (o ya están en la cola).";
            Merge(result.Jobs, removeMissing: false);
            Busy = result.Jobs.Count > 0 || Busy;
            _wasActive |= result.Jobs.Count > 0;
            EnsurePolling();
            await PollAsync();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            await _dialogs.MessageAsync("Compresor", Format.Error(e), DialogKind.Error);
        }
    }

    [RelayCommand]
    private async Task Cancel()
    {
        try
        {
            await Service.CancelAsync(null);
            await PollAsync();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Message = Format.Error(e);
        }
    }

    [RelayCommand]
    private async Task CancelJob(JobItemViewModel? item)
    {
        if (item?.Id is not { } id) return;
        try
        {
            await Service.CancelAsync(id);
            await PollAsync();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Message = Format.Error(e);
        }
    }

    [RelayCommand]
    private async Task ClearDone()
    {
        try
        {
            await Service.ClearFinishedAsync();
            foreach (var i in Items.Where(i => i.IsQueued && i.State is not (CompressJobState.Pending or CompressJobState.Running)).ToList()) Items.Remove(i);
            UpdateSummary();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Message = Format.Error(e);
        }
    }

    [RelayCommand]
    private void EditItem(JobItemViewModel? item)
    {
        if (item is { CanEdit: true }) OpenEditor?.Invoke(item.Output);
    }

    [RelayCommand]
    private void OpenOutput(JobItemViewModel? item)
    {
        if (item?.Output is { Length: > 0 } path && item.CanEdit) _context.Show(path);
        else if (Destination.Value switch
                 {
                     CompressDestination.Review => _folders?.Review,
                     CompressDestination.Done => _folders?.Done,
                     CompressDestination.Folder => OutputFolder,
                     _ => null,
                 } is { Length: > 0 } dir)
        {
            _context.Show(dir);
        }
    }

    // ------------------------------------------------------------ en vivo

    /// <summary>Pide la foto al módulo y la pinta (cifras, registro y cola).</summary>
    public async Task PollAsync()
    {
        if (_polling) return;
        _polling = true;
        try
        {
            var snapshot = await Service.GetLiveAsync(Live.LastSequence);
            Live.Apply(snapshot);
            Merge(snapshot.Jobs, removeMissing: true);
            var running = snapshot.Jobs.Any(j => !j.IsFinished);
            Busy = running;
            if (_wasActive && !running && !snapshot.Stats.Active)
            {
                _wasActive = false;
                var done = snapshot.Jobs.Count(j => j.State == CompressJobState.Done);
                if (done > 0 && Destination.Value == CompressDestination.Review)
                    _toasts?.ShowWithAction($"Compresor: {done} CBZ listos para revisar.", "Revisar", () => { OpenReview?.Invoke(); return Task.CompletedTask; });
                else if (done > 0)
                    _toasts?.Show($"Compresor: {done} CBZ listos.");
            }
            _wasActive |= running;
            if (!running) _timer?.Stop();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Message = "Sin conexión con el Compresor: " + Format.Error(e);
            _timer?.Stop();
        }
        finally
        {
            _polling = false;
        }
    }

    /// <summary>Notificación del módulo (la reenvía el shell): si es del Compresor, se vuelve a mirar enseguida.</summary>
    public void OnProgress(ProgressNotification n)
    {
        if (n.ModuleId != ModuleIds.Compressor) return;
        if (n.Operation == CompressorOperations.QueueFinished || n.Operation == CompressorOperations.JobFinished) _ = PollAsync();
        else EnsurePolling();
    }

    private void EnsurePolling()
    {
        if (!_visible) return;
        _timer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) => _ = PollAsync(), Dispatcher.CurrentDispatcher);
        if (!_timer.IsEnabled) _timer.Start();
    }

    /// <summary>Pone al día la lista con los trabajos de la cola (los nuevos van al final, en el orden del módulo).</summary>
    private void Merge(IReadOnlyList<CompressJobDto> jobs, bool removeMissing)
    {
        var byId = Items.Where(i => i.Id is not null).ToDictionary(i => i.Id!);
        foreach (var j in jobs)
        {
            if (byId.Remove(j.Id, out var item)) item.Update(j);
            else Items.Add(new JobItemViewModel(j));
        }
        if (removeMissing)
        {
            foreach (var gone in byId.Values) Items.Remove(gone); // los quitó otro cliente («Quitar terminados»)
        }
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        IsEmpty = Items.Count == 0;
        if (Items.Count == 0)
        {
            Summary = Empty;
            SizesText = null;
            Overall = 0;
            return;
        }
        var queued = Items.Where(i => i.IsQueued).ToList();
        SizesText = Sizes(queued.Where(i => i.State == CompressJobState.Done).ToList());
        var planned = Items.Count - queued.Count;
        var done = queued.Count(i => i.State == CompressJobState.Done);
        var errors = queued.Count(i => i.State == CompressJobState.Failed);
        var pending = queued.Count(i => i.State is CompressJobState.Pending or CompressJobState.Running);
        var parts = new List<string>();
        if (planned > 0) parts.Add($"{planned} CBZ por comprimir");
        if (pending > 0) parts.Add($"{pending} en la cola");
        if (done > 0) parts.Add($"{done} listos");
        if (errors > 0) parts.Add($"{errors} con error");
        Summary = parts.Count > 0 ? string.Join(" · ", parts) : $"{queued.Count} CBZ terminados";
        Overall = queued.Count == 0 ? 0 : queued.Sum(i => i.IsQueued && i.State is not (CompressJobState.Pending or CompressJobState.Running) ? 1 : i.Progress) / queued.Count;
    }

    /// <summary>Lo que pesaban los originales de los CBZ listos y lo que pesan ahora.</summary>
    internal static string? Sizes(IReadOnlyList<JobItemViewModel> done)
    {
        long before = done.Sum(i => i.InputBytes), after = done.Sum(i => i.OutputBytes);
        if (done.Count == 0 || before <= 0) return null;
        var saving = 1 - (double)after / before;
        var change = saving >= 0.0005 ? $"{saving:P1} menos" : saving <= -0.0005 ? $"{-saving:P1} más" : "lo mismo";
        return $"Pesaban {Format.Bytes(before)} · ahora pesan {Format.Bytes(after)} · {change}";
    }

    public async void OnNavigatedTo(object? parameter)
    {
        _visible = true;
        try
        {
            _folders = await Service.GetFoldersAsync();
            if (_context.CurrentFolders is { } f) _folders = new CompressorFolders(f.Review ?? _folders.Review, f.Done ?? _folders.Done);
            OnPropertyChanged(nameof(DestinationText));
            OnPropertyChanged(nameof(ReviewFolder));
            OnPropertyChanged(nameof(DoneFolder));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Message = "Sin conexión con el Compresor: " + Format.Error(e);
        }
        if (parameter is IEnumerable<string> paths) await AddPathsAsync(paths);
        await PollAsync();
        if (Busy) EnsurePolling();
    }

    public void OnNavigatedFrom()
    {
        _visible = false;
        _timer?.Stop();
    }
}
