using System.Diagnostics;
using Koma.Cbz;
using Koma.Compressor.Pipeline;
using Koma.Contracts;
using Koma.Contracts.Compressor;
using Koma.Formats.Pdf;
using Koma.Hosting.Modules;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Koma.Compressor.Engine;

/// <summary>
/// La cola del Compresor: planifica lo soltado, comprime varios CBZ a la vez y lleva el estado de cada uno, fuera
/// de la ventana: <see cref="Parallel.ForEachAsync"/> con varios
/// CBZ en marcha, alternando los discos de origen (con carpetas en D: y F:, trabajan los dos), cada disco leído en orden
/// (<c>DiskGate</c>) y todos los núcleos comprimiendo (un semáforo de CPU compartido por todos los CBZ).
/// </summary>
/// <remarks>
/// Lo que llega mientras la cola trabaja entra en la misma tanda: el recorrido pide el siguiente trabajo cada vez que se
/// libera un lugar. Cada trabajo se cancela por separado; cancelar en curso deja el destino como estaba (el .part se borra).
/// </remarks>
public sealed class CompressorEngine : IAsyncDisposable
{
    private readonly CompressorSettings _settings;
    private readonly ModuleWorkTracker? _work;
    private readonly ILogger _log;
    private readonly Lock _lock = new();
    private readonly List<Entry> _jobs = [];
    private readonly SemaphoreSlim _cpu = new(Environment.ProcessorCount);
    private readonly PdfHelperLauncher? _helpers;
    private readonly PipelineEnvironment _env;
    private Task _runner = Task.CompletedTask;
    private bool _running;
    private string? _lastDisk;
    private int _nextId;

    public CompressorEngine(CompressorSettings settings, ModuleWorkTracker? work = null, ILogger? logger = null)
    {
        _settings = settings;
        _work = work;
        _log = logger ?? NullLogger.Instance;
        _helpers = settings.PdfHelperExe is { } exe ? new PdfHelperLauncher(exe) : null;
        _env = new PipelineEnvironment(settings.CacheDirectory, _helpers, settings.UseDiskGate);
    }

    public CompressorSettings Settings => _settings;

    public LiveMonitor Live { get; } = new();

    /// <summary>Progreso para los clientes (el host lo manda como notificación).</summary>
    public event Action<ProgressNotification>? Notified;

    /// <summary>Termina cuando la cola se vacía (enseguida si no trabaja).</summary>
    public Task Idle
    {
        get { lock (_lock) return _runner; }
    }

    public bool IsRunning
    {
        get { lock (_lock) return _running; }
    }

    // ------------------------------------------------------------ planificar y encolar

    /// <summary>Carpeta de salida de unas opciones (null = junto a cada original).</summary>
    /// <exception cref="InvalidOperationException">La carpeta pedida no está configurada.</exception>
    public string? OutputFolder(CompressOptions o, CompressorFolders? folders)
    {
        var f = Resolve(folders);
        return o.Destination switch
        {
            CompressDestination.BesideOriginal => null,
            CompressDestination.Review => Required(f.Review, "«Por revisar»"),
            CompressDestination.Done => Required(f.Done, "«Listos»"),
            _ => Required(o.OutputFolder, "de salida"),
        };

        static string Required(string? dir, string what) => !string.IsNullOrWhiteSpace(dir) && Path.IsPathFullyQualified(dir)
            ? Path.GetFullPath(dir)
            : throw new InvalidOperationException($"Falta elegir la carpeta {what}.");
    }

    /// <summary>Las carpetas del pedido, completadas con las del host.</summary>
    public CompressorFolders Resolve(CompressorFolders? folders) => new(
        string.IsNullOrWhiteSpace(folders?.Review) ? _settings.Folders.Review : folders.Review,
        string.IsNullOrWhiteSpace(folders?.Done) ? _settings.Folders.Done : folders.Done);

    /// <summary>Qué CBZ salen (las carpetas según el modo; con «Rehacer», los .cbz soltados se rehacen en su sitio).</summary>
    public List<CbzJob> Plan(CompressRequest request)
    {
        var o = request.Options;
        if (!CompressorModule.IsValidQuality(o.WebpQuality))
            throw new ArgumentException($"Calidad WebP no válida: {o.WebpQuality} (75, 80, 85, 90 o sin WebP).", nameof(request));
        var mode = o.Mode == CompressMode.Chapters ? FolderMode.Chapters : FolderMode.EachFolder;
        var paths = request.Paths.Where(p => !string.IsNullOrWhiteSpace(p) && Path.IsPathFullyQualified(p)).Distinct(StringComparer.OrdinalIgnoreCase);
        var jobs = JobPlanner.Plan(paths.Select(p => (p, mode)), OutputFolder(o, request.Folders), redo: o.Mode == CompressMode.Redo);
        if (request.Exclude is { Count: > 0 } exclude)
        {
            var skip = new HashSet<string>(exclude, StringComparer.OrdinalIgnoreCase);
            jobs = jobs.Where(j => !skip.Contains(j.Source)).ToList();
        }
        return o.RenameBySeries ? JobPlanner.RenameBySeries(jobs) : jobs;
    }

    public static PlannedJobDto ToPlanned(CbzJob j) => new(j.Name, KindOf(j), j.Source, j.Output, j.Files.Count, j.InPlace);

    public EnqueueResult Enqueue(CompressRequest request) => Enqueue(Plan(request), request.Options);

    /// <summary>
    /// El CBZ de un tomo armado con capítulos sueltos: un solo trabajo, con los datos de ComicInfo.xml que se piden. Nunca
    /// manda nada a la papelera (los capítulos siguen siendo de la biblioteca).
    /// </summary>
    public EnqueueResult EnqueueVolume(VolumeBuildRequest request)
    {
        if (!CompressorModule.IsValidQuality(request.WebpQuality))
            throw new ArgumentException($"Calidad WebP no válida: {request.WebpQuality} (75, 80, 85, 90 o sin WebP).", nameof(request));
        if (string.IsNullOrWhiteSpace(request.Output) || !Path.IsPathFullyQualified(request.Output)
            || !request.Output.EndsWith(".cbz", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("El destino tiene que ser la ruta completa de un .cbz.", nameof(request));
        if (request.Parts.Count == 0) throw new ArgumentException("El tomo no tiene capítulos en disco.", nameof(request));
        if (request.Parts.FirstOrDefault(p => !File.Exists(p.Path) && !Directory.Exists(p.Path)) is { } missing)
            throw new ArgumentException("No se encuentra el capítulo: " + missing.Path, nameof(request));
        if (request.Info.Problem() is { } problem) throw new ArgumentException(problem, nameof(request));
        Directory.CreateDirectory(Path.GetDirectoryName(request.Output)!);
        var job = new CbzJob(Path.GetFileNameWithoutExtension(request.Output), SourceKind.Volume, request.Parts[0].Path, [], request.Output,
            Parts: request.Parts.Select(p => new VolumePart(p.Path, p.Folder)).ToList(), Info: Editor.EditorService.Apply(new ComicMetadata(), request.Info));
        var options = new CompressOptions(WebpQuality: request.WebpQuality, Existing: request.Existing, GuessInfo: false, RecycleOriginals: false);
        return Enqueue([job], options);
    }

    private EnqueueResult Enqueue(List<CbzJob> planned, CompressOptions options)
    {
        var batch = Guid.NewGuid().ToString("N")[..8];
        List<CompressJobDto> added;
        lock (_lock)
        {
            // Lo mismo, con el mismo destino, ya pendiente o en curso: no se repite.
            var busy = _jobs.Where(e => !e.IsFinished).Select(e => (e.Job.Source, e.Job.Output)).ToHashSet();
            var entries = planned.Where(j => !busy.Contains((j.Source, j.Output)))
                .Select(j => new Entry($"{batch}-{++_nextId}", batch, j, options)).ToList();
            _jobs.AddRange(entries);
            added = entries.Select(e => e.ToDto()).ToList();
            if (entries.Count > 0)
            {
                if (_running)
                {
                    Live.AddTotal(entries.Count);
                }
                else
                {
                    _running = true;
                    Live.Begin(entries.Count);
                    var o = options;
                    Live.Info($"Inicio: {entries.Count} trabajos · WebP {(o.WebpQuality is { } q ? q.ToString() : "no")} · {_settings.ParallelJobs} CBZ a la vez");
                    _runner = Task.Run(RunAsync);
                }
            }
        }
        _log.LogInformation("Encolados {Count} CBZ (tanda {Batch})", added.Count, batch);
        return new EnqueueResult(batch, added);
    }

    // ------------------------------------------------------------ cola

    public CompressorQueueDto Queue()
    {
        lock (_lock) return new CompressorQueueDto(_running, _jobs.Select(e => e.ToDto()).ToList());
    }

    public IReadOnlyList<CompressJobDto> Jobs()
    {
        lock (_lock) return _jobs.Select(e => e.ToDto()).ToList();
    }

    /// <summary>Cancela uno (o todos con null); los pendientes quedan cancelados enseguida.</summary>
    public int Cancel(string? jobId)
    {
        var count = 0;
        lock (_lock)
        {
            foreach (var e in _jobs.Where(e => !e.IsFinished && (jobId is null || e.Id == jobId)))
            {
                e.Cts.Cancel();
                if (e.State == CompressJobState.Pending)
                {
                    e.State = CompressJobState.Canceled;
                    e.Stage = "Cancelado";
                }
                count++;
            }
        }
        return count;
    }

    public int ClearFinished()
    {
        lock (_lock) return _jobs.RemoveAll(e => e.IsFinished);
    }

    private async Task RunAsync()
    {
        using var work = _work?.BeginWork("comprimiendo");
        var started = Stopwatch.StartNew();
        try
        {
            while (true)
            {
                await Parallel.ForEachAsync(NextJobs(), new ParallelOptions { MaxDegreeOfParallelism = _settings.ParallelJobs },
                    async (e, _) => await RunJobAsync(e));
                lock (_lock)
                {
                    if (_jobs.Any(e => e.State == CompressJobState.Pending)) continue; // llegaron más justo al final
                    _running = false;
                    break;
                }
            }
        }
        catch (Exception e)
        {
            _log.LogError(e, "La cola del Compresor se cortó");
            lock (_lock)
            {
                // Lo que quedó a medias no se queda «en curso» para siempre.
                foreach (var x in _jobs.Where(x => !x.IsFinished))
                {
                    x.State = CompressJobState.Failed;
                    x.Stage = "Error";
                    x.Error = e.Message;
                    x.Summary = "Error: " + e.Message;
                }
                _running = false;
            }
            Live.Info("La cola se cortó: " + e);
        }
        Live.End();
        var (stats, _, _) = Live.Snapshot(long.MaxValue);
        var text = $"Terminado: {stats.CbzDone} de {stats.CbzTotal} CBZ en {started.Elapsed.TotalSeconds:0.0} s"
                   + (stats.InputBytes > 0 ? $" · {Format.Bytes(stats.SavedBytes)} ahorrados ({stats.Saving:P1})" : "");
        Live.Info(text);
        _log.LogInformation("{Summary}", text);
        Notify(new ProgressNotification(ModuleIds.Compressor, CompressorOperations.QueueFinished, null, stats.CbzDone, stats.CbzTotal, text));
    }

    /// <summary>El siguiente pendiente, alternando el disco de origen (uno de cada disco por vez, en el orden de la lista).</summary>
    private async IAsyncEnumerable<Entry> NextJobs()
    {
        while (true)
        {
            Entry? next;
            lock (_lock)
            {
                var pending = _jobs.Where(e => e.State == CompressJobState.Pending).ToList();
                next = pending.FirstOrDefault(e => !string.Equals(e.Disk, _lastDisk, StringComparison.OrdinalIgnoreCase)) ?? pending.FirstOrDefault();
                if (next is null) yield break;
                _lastDisk = next.Disk;
                // Tomado: ya no lo elige otro hilo (y si se cancela antes de empezar, se ve como cancelado).
                next.State = CompressJobState.Running;
                next.Stage = "Esperando turno…";
            }
            yield return next;
            await Task.Yield();
        }
    }

    private async Task RunJobAsync(Entry e)
    {
        Live.CbzStarted();
        var o = e.Options;
        var options = new BuildOptions(o.Store ? CompressionMode.Store : CompressionMode.Best, o.OptimizePng, o.Renumber, o.Existing, o.WebpQuality,
            _settings.Recycle, Live.OnPage, o.SplitStrips, o.GuessInfo, o.WebpForChapters);
        var progress = new SyncProgress<BuildProgress>(p =>
        {
            lock (_lock)
            {
                e.Stage = p.Stage;
                if (p.Total > 0)
                {
                    e.PagesDone = p.Done;
                    e.PagesTotal = p.Total;
                }
            }
            Notify(new ProgressNotification(ModuleIds.Compressor, CompressorOperations.Job, e.Id, p.Done, p.Total, p.Stage));
        });
        try
        {
            e.Cts.Token.ThrowIfCancellationRequested();
            var r = await CbzBuilder.BuildAsync(e.Job, options, _cpu, _env, progress, e.Cts.Token);
            string? warning = null;
            if (!r.Skipped && o.RecycleOriginals) warning = await Task.Run(() => RecycleSource(e.Job));
            lock (_lock) e.Finish(r, warning);
        }
        catch (OperationCanceledException) when (e.Cts.IsCancellationRequested)
        {
            lock (_lock)
            {
                e.State = CompressJobState.Canceled;
                e.Stage = "Cancelado";
                e.Summary = "Cancelado";
            }
        }
        // Cualquier otro error (un PDF o un RAR raro) queda en ese CBZ: la cola sigue con los demás.
        catch (Exception x) when (x is not OutOfMemoryException)
        {
            lock (_lock)
            {
                e.State = CompressJobState.Failed;
                e.Stage = "Error";
                e.Error = x.Message;
                e.Summary = "Error: " + x.Message;
            }
            _log.LogWarning(x, "No se pudo hacer {Name} ({Source})", e.Job.Name, e.Job.Source);
        }
        CompressJobDto dto;
        lock (_lock) dto = e.ToDto();
        Live.CbzFinished(dto);
        Notify(new ProgressNotification(ModuleIds.Compressor, CompressorOperations.JobFinished, e.Id, dto.PagesDone, dto.PagesTotal, dto.Summary));
    }

    /// <summary>
    /// Manda a la papelera lo que se convirtió: el archivo comprimido, o las imágenes usadas (y la carpeta si queda vacía).
    /// Nunca un .cbz rehecho en su sitio, ni archivos que no formaron parte del CBZ.
    /// </summary>
    private string? RecycleSource(CbzJob job)
    {
        try
        {
            switch (job.Kind)
            {
                case SourceKind.Archive when !job.InPlace:
                    _settings.Recycle(job.Source);
                    break;
                case SourceKind.Folder or SourceKind.Files:
                    var used = new HashSet<string>(job.Files, StringComparer.OrdinalIgnoreCase);
                    var dir = job.Source;
                    var others = Directory.EnumerateFileSystemEntries(dir)
                        .Where(f => !used.Contains(f) && !Path.GetFileName(f).Equals(ComicInfo.FileName, StringComparison.OrdinalIgnoreCase)
                            && !Path.GetFileName(f).Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    if (job.Kind == SourceKind.Folder && others.Count == 0)
                    {
                        _settings.Recycle(dir); // la carpeta solo tenía las páginas
                    }
                    else
                    {
                        foreach (var f in job.Files) _settings.Recycle(f);
                    }
                    break;
            }
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            _log.LogWarning(e, "No se pudo mandar a la papelera {Source}", job.Source);
            return "no se pudo mandar el original a la papelera";
        }
    }

    private void Notify(ProgressNotification n)
    {
        try
        {
            Notified?.Invoke(n);
        }
        catch (Exception e) when (e is ObjectDisposedException or InvalidOperationException or IOException)
        {
            // un cliente que se fue no frena la cola
        }
    }

    internal static CompressSourceKind KindOf(CbzJob j) => j.Kind switch
    {
        SourceKind.Files => CompressSourceKind.Images,
        SourceKind.Folder => j.Tomo ? CompressSourceKind.Tomo : CompressSourceKind.Folder,
        SourceKind.Volume => CompressSourceKind.Tomo,
        _ when j.InPlace => CompressSourceKind.Redo,
        _ when j.Source.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) => CompressSourceKind.Pdf,
        _ => CompressSourceKind.Archive,
    };

    /// <summary>Cancela todo y espera a que la cola se detenga.</summary>
    public async Task StopAsync(CancellationToken ct)
    {
        Cancel(null);
        try { await Idle.WaitAsync(ct); }
        catch (OperationCanceledException) { }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None);
        Live.Dispose();
        _helpers?.Dispose();
        _cpu.Dispose();
    }

    /// <summary>Un trabajo de la cola (se modifica siempre con el candado de la cola).</summary>
    private sealed class Entry(string id, string batch, CbzJob job, CompressOptions options)
    {
        public string Id { get; } = id;
        public string BatchId { get; } = batch;
        public CbzJob Job { get; } = job;
        public CompressOptions Options { get; } = options;
        public CancellationTokenSource Cts { get; } = new();
        public string Disk { get; } = Path.GetPathRoot(Path.GetFullPath(job.Source)) ?? "";
        public CompressJobState State { get; set; } = CompressJobState.Pending;
        public string Stage { get; set; } = "Pendiente";
        public int PagesDone { get; set; }
        public int PagesTotal { get; set; }
        public BuildResult? Result { get; private set; }
        public string? Summary { get; set; }
        public string? Error { get; set; }

        public bool IsFinished => State is CompressJobState.Done or CompressJobState.Skipped or CompressJobState.Failed or CompressJobState.Canceled;

        public void Finish(BuildResult r, string? warning)
        {
            Result = r;
            PagesDone = PagesTotal = r.Pages;
            if (r.Skipped)
            {
                State = CompressJobState.Skipped;
                Stage = Summary = "Saltado: ya existía";
                return;
            }
            State = CompressJobState.Done;
            Stage = "Listo";
            var detail = new List<string> { $"{r.Pages} págs." };
            if (r.PdfOriginal > 0) detail.Add($"{r.PdfOriginal} con su imagen original del PDF");
            if (r.Webp > 0) detail.Add($"{r.Webp} a WebP");
            if (r.Strips > 0) detail.Add(r.Strips == 1 ? "1 tira de webtoon cortada en partes" : $"{r.Strips} tiras de webtoon cortadas en partes");
            if (r.PngOptimized > 0) detail.Add($"{r.PngOptimized} PNG optimizados");
            if (r.KeptNames) detail.Add("capítulo con chapter.json: mismos nombres");
            if (r.Recycled) detail.Add("el original quedó en la papelera");
            Summary = $"Listo · {string.Join(" · ", detail)} · {r.Elapsed.TotalSeconds:0.0} s" + (warning is null ? "" : " · " + warning);
        }

        public CompressJobDto ToDto() => new(Id, BatchId, Job.Name, KindOf(Job), Job.Source, Result?.Output ?? Job.Output, State, Stage, PagesDone, PagesTotal,
            Result?.InputBytes ?? 0, Result?.OutputBytes ?? 0, Result?.Webp ?? 0, Result?.PngOptimized ?? 0, Result?.Strips ?? 0, Result?.PdfOriginal ?? 0,
            Result?.Recycled ?? false, Result?.Elapsed.TotalSeconds ?? 0, Summary, Error);
    }

    /// <summary>Progreso que avisa en el mismo hilo (sin contexto de sincronización: el orden no se pierde).</summary>
    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
