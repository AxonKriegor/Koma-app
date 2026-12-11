using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts;
using Koma.Formats;
using Koma.Reader.Engine;
using Koma.Reader.Input;
using Koma.Reader.Layout;
using Koma.Reader.Library;
using Koma.Reader.Rendering;
using Koma.Reader.Settings;

namespace Koma.Reader.ViewModels;

/// <summary>Lo que hay abierto: un archivo o carpeta y, si viene de la biblioteca, su capítulo.</summary>
public sealed record ReaderTarget(string Path, LibraryChapter? Chapter = null)
{
    public bool IsChapter => Chapter is not null;
}

/// <summary>A dónde llevar el desplazamiento de la vista tras pasar de página.</summary>
public enum ScrollTarget
{
    /// <summary>Arriba (y a la derecha en modo manga, a la izquierda si no): el principio de la vista.</summary>
    Start,
    /// <summary>Abajo: al retroceder con Espacio se llega al final de la vista anterior.</summary>
    End,
    /// <summary>Donde estaba (cambió el tamaño, no la vista).</summary>
    Keep,
}

/// <summary>
/// Lector de cómics (el lector de koma-demo.html) sobre un <see cref="IPageSource"/>:
/// páginas en streaming (<see cref="PageLoader{T}"/>, con caché en MB y precarga de las dos vistas siguientes), simple o
/// doble página con portada sola, páginas anchas solas y «desplazar el par», modo manga automático, ajustes W/H/P/O,
/// zoom y giro, y los modos continuo y webtoon. Las herramientas (marcadores, información,
/// Go to Flow, ajustes de imagen, atajos, fin de capítulo) van en ReaderViewModel.Tools.cs; la navegación y la columna
/// continua, en ReaderViewModel.Navigation.cs.
/// </summary>
public sealed partial class ReaderViewModel : ObservableObject, IAsyncDisposable
{
    /// <summary>Abre el origen de un archivo o carpeta (en la app, <see cref="PageSource.OpenAsync"/> con las opciones de Koma).</summary>
    public delegate Task<IPageSource> SourceOpener(string path, CancellationToken ct);

    /// <summary>Alto de las miniaturas de Go to Flow (px).</summary>
    public const int ThumbHeight = 240;

    private readonly IReaderSettingsStore _settingsStore;
    private readonly IReadingStore _store;
    private readonly IReaderLibrary _library;
    private readonly SourceOpener _open;
    private readonly DecodedPageCache<PageImage> _cache;
    private readonly DecodedPageCache<PageImage> _thumbCache = new(96L * 1024 * 1024);
    private readonly NextFilePrefetcher<PageImage> _prefetch;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _saveSettings;
    private readonly DispatcherTimer _saveProgress;
    private readonly DispatcherTimer _toastTimer;
    private ReaderSettings _settings;
    private PageLoader<PageImage>? _loader;
    private PageLoader<PageImage>? _thumbs;
    private IPageSource? _source;
    private CancellationTokenSource _session = new();
    /// <summary>Posición (sin las páginas quitadas) → índice en el origen.</summary>
    private int[] _map = [];
    /// <summary>Ancho / alto de cada página (0: aún no se sabe).</summary>
    private double[] _aspects = [];
    /// <summary>Alto original de cada página (0: aún no se sabe).</summary>
    private int[] _natural = [];
    private List<SpreadSlots> _spreads = [];
    private readonly SortedSet<int> _bookmarks = [];
    private string _key = "";
    private int _token;
    /// <summary>La página pedida (al abrir, «Ir a página»): si los pares cambian, sigue a la vista.</summary>
    private int _anchorPage;
    private bool _opening;

    public ReaderViewModel(IReaderSettingsStore settings, IReadingStore store, IReaderLibrary? library = null, SourceOpener? open = null)
    {
        _settingsStore = settings;
        _store = store;
        _library = library ?? NoReaderLibrary.Instance;
        _open = open ?? ((path, ct) => PageSource.OpenAsync(path, null, ct));
        _dispatcher = Dispatcher.CurrentDispatcher;
        _settings = settings.Load().Normalize();
        _cache = new DecodedPageCache<PageImage>((long)_settings.CacheMegabytes * 1024 * 1024);
        _prefetch = new NextFilePrefetcher<PageImage>((path, ct) => _open(path, ct), (source, path) => PageImage.Loader(source, path, _cache, workers: 1));
        _saveSettings = new DispatcherTimer(TimeSpan.FromMilliseconds(600), DispatcherPriority.Background, (_, _) => FlushSettings(), _dispatcher);
        _saveSettings.Stop();
        _saveProgress = new DispatcherTimer(TimeSpan.FromMilliseconds(800), DispatcherPriority.Background, (_, _) => _ = FlushProgressAsync(), _dispatcher);
        _saveProgress.Stop();
        _toastTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(1800), DispatcherPriority.Background, (_, _) =>
        {
            _toastTimer!.Stop();
            Toast = null;
        }, _dispatcher);
        _toastTimer.Stop();
        Shortcuts = ShortcutMap.FromOverrides(_settings.Shortcuts);
        Scroller = new AutoScroller(_settings.ScrollSpeed);
        ApplySettings(_settings);
        BuildHelp();
    }

    // ------------------------------------------------------------ estado

    public ReaderTarget? Target { get; private set; }
    public IPageSource? Source => _source;
    public ComicDetails Details { get; private set; } = ComicDetails.None;
    public string Kind { get; private set; } = "";
    /// <summary>Clave de progreso y marcadores (<see cref="ReadingKeys"/>).</summary>
    public string ReadingKey => _key;
    public ShortcutMap Shortcuts { get; private set; }
    public AutoScroller Scroller { get; }
    public DecodedPageCache<PageImage> Cache => _cache;
    public PageLoader<PageImage>? Loader => _loader;

    /// <summary>Tiempo desde que se pidió abrir hasta que se vio la primera página.</summary>
    public TimeSpan? FirstPageTime { get; private set; }

    /// <summary>Termina cuando se terminó de mostrar la vista actual (pruebas).</summary>
    public Task Shown { get; private set; } = Task.CompletedTask;

    /// <summary>Páginas del cómic (sin las quitadas a mano).</summary>
    public int PageCount => _map.Length;

    /// <summary>Vista actual (índice en <see cref="Spreads"/>).</summary>
    public int CurrentIndex { get; private set; }

    public IReadOnlyList<SpreadSlots> Spreads => _spreads;

    /// <summary>Primera página de la vista actual (desde 0).</summary>
    public int CurrentPage => _spreads.Count == 0 ? 0 : _spreads[Math.Clamp(CurrentIndex, 0, _spreads.Count - 1)].First;

    /// <summary>Proporción conocida de una página (0 si aún no se sabe).</summary>
    public double AspectOf(int position) => (uint)position < (uint)_aspects.Length ? _aspects[position] : 0;

    /// <summary>Las páginas de la vista actual (en el orden en que se pintan: en manga, la primera a la derecha).</summary>
    public ObservableCollection<PageView> Visible { get; } = [];

    [ObservableProperty] public partial string Title { get; private set; } = "Koma · Lector";
    [ObservableProperty] public partial string Subtitle { get; private set; } = "";
    [ObservableProperty] public partial bool IsLoading { get; private set; }
    [ObservableProperty] public partial string? Error { get; private set; }
    [ObservableProperty] public partial string Indicator { get; private set; } = "– / –";
    [ObservableProperty] public partial string? Toast { get; private set; }
    [ObservableProperty] public partial double BoxWidth { get; private set; }
    [ObservableProperty] public partial double BoxHeight { get; private set; }

    [ObservableProperty] public partial ReadingMode Mode { get; private set; }
    [ObservableProperty] public partial FitMode Fit { get; private set; } = FitMode.Page;
    [ObservableProperty] public partial double Zoom { get; private set; } = 1;
    [ObservableProperty] public partial int Rotation { get; private set; }
    [ObservableProperty] public partial bool IsDouble { get; private set; }
    [ObservableProperty] public partial bool CoverAlone { get; private set; } = true;
    [ObservableProperty] public partial bool IsManga { get; private set; }
    [ObservableProperty] public partial bool AutoCrop { get; private set; }
    [ObservableProperty] public partial bool HasPrevFile { get; private set; }
    [ObservableProperty] public partial bool HasNextFile { get; private set; }
    [ObservableProperty] public partial bool IsFullscreen { get; set; }

    public bool IsContinuous => Mode != ReadingMode.Page;
    public string ZoomText => $"{Math.Round(Zoom * 100)} %";
    public string FitText => Fit switch { FitMode.Width => "ancho", FitMode.Height => "alto", FitMode.Page => "página", _ => "1:1" };
    public string ModeText => Mode switch { ReadingMode.Continuous => "continuo", ReadingMode.Webtoon => "webtoon", _ => IsDouble ? "doble" : "simple" };

    /// <summary>Resumen de la barra de estado: «Ajuste: página · doble · manga (der.→izq.) · 90°».</summary>
    public string StatusText =>
        PageCount == 0 ? "" : $"Ajuste: {FitText} · {ModeText}{(IsManga ? " · manga (der.→izq.)" : "")}{(Rotation != 0 ? $" · {Rotation}°" : "")}" +
                              $"{(AutoCrop ? " · sin bordes" : "")}{(IsOffset && IsDouble ? " · par desplazado" : "")}";

    /// <summary>Páginas que empiezan una vista por «desplazar la doble página» (de este cómic: no se guardan).</summary>
    private readonly SortedSet<int> _starts = [];

    /// <summary>Se desplazó la doble página en este cómic.</summary>
    public bool IsOffset => _starts.Count > 0;

    /// <summary>Escala de la pantalla (la pone la vista) para decodificar a los píxeles reales.</summary>
    public double DpiScale { get; set; } = 1;

    public double ViewportWidth { get; private set; } = 1200;
    public double ViewportHeight { get; private set; } = 800;

    /// <summary>La vista avisa del tamaño del área de lectura.</summary>
    public void SetViewport(double width, double height)
    {
        if (width < 1 || height < 1 || Math.Abs(width - ViewportWidth) < 0.5 && Math.Abs(height - ViewportHeight) < 0.5) return;
        ViewportWidth = width;
        ViewportHeight = height;
        if (IsContinuous) ApplyColumn();
        else Layout();
    }

    /// <summary>Hay que llevar el desplazamiento de la vista (modo página) al principio o al final.</summary>
    public event Action<ScrollTarget>? ScrollRequested;

    /// <summary>Hay que llevar la columna continua a ese desplazamiento.</summary>
    public event Action<double>? StripScrollRequested;

    /// <summary>Se pide cerrar la ventana.</summary>
    public event Action? CloseRequested;

    /// <summary>Se pide entrar o salir de la pantalla completa.</summary>
    public event Action? FullscreenRequested;

    partial void OnModeChanged(ReadingMode value)
    {
        OnPropertyChanged(nameof(IsContinuous));
        OnPropertyChanged(nameof(ModeText));
        OnPropertyChanged(nameof(StatusText));
    }

    partial void OnFitChanged(FitMode value)
    {
        OnPropertyChanged(nameof(FitText));
        OnPropertyChanged(nameof(StatusText));
    }

    partial void OnZoomChanged(double value) => OnPropertyChanged(nameof(ZoomText));
    partial void OnRotationChanged(int value) => OnPropertyChanged(nameof(StatusText));
    partial void OnIsDoubleChanged(bool value) => OnPropertyChanged(nameof(ModeText));
    partial void OnIsMangaChanged(bool value) => OnPropertyChanged(nameof(StatusText));
    partial void OnAutoCropChanged(bool value) => OnPropertyChanged(nameof(StatusText));

    // ------------------------------------------------------------ abrir

    /// <summary>Abre un archivo o carpeta. <paramref name="page"/> desde 1 (null: donde se dejó).</summary>
    public Task<bool> OpenAsync(string path, int? page = null) => OpenTargetAsync(new ReaderTarget(Path.GetFullPath(path)), page, null);

    /// <summary>Abre un capítulo de la biblioteca (<c>--reader &lt;serie&gt;:&lt;cap&gt;[:&lt;pág&gt;]</c>).</summary>
    public async Task<bool> OpenChapterAsync(string seriesId, string chapter, int? page = null)
    {
        if (!_library.IsAvailable)
        {
            Fail("La biblioteca no está disponible: el lector solo puede abrir archivos por ahora.");
            return false;
        }
        LibraryChapter? found;
        try { found = await _library.ResolveAsync(seriesId, chapter, _session.Token); }
        catch (Exception e) when (e is IOException or InvalidOperationException or TimeoutException)
        {
            Fail("No se pudo consultar la biblioteca: " + e.Message);
            return false;
        }
        if (found is null)
        {
            Fail($"El capítulo {chapter} no está en el disco.");
            return false;
        }
        return await OpenTargetAsync(new ReaderTarget(found.Path, found), page ?? found.SavedPage, null);
    }

    /// <summary>Abre un origen ya abierto (las pruebas y la precarga del archivo siguiente). El lector lo cierra.</summary>
    public Task<bool> OpenSourceAsync(IPageSource source, string path, int? page = null, LibraryChapter? chapter = null) =>
        OpenTargetAsync(new ReaderTarget(path, chapter), page, source);

    private void Fail(string message)
    {
        Error = message;
        IsLoading = false;
        Title = "Koma · Lector";
    }

    private async Task<bool> OpenTargetAsync(ReaderTarget target, int? page, IPageSource? opened)
    {
        if (_opening)
        {
            if (opened is not null) await opened.DisposeAsync();
            return false;
        }
        _opening = true;
        var clock = Stopwatch.StartNew();
        await FlushProgressAsync();
        IsLoading = true;
        Error = null;
        CloseOverlays();
        ShowEnd = false;
        try
        {
            var source = opened ?? _prefetch.Take(target.Path);
            if (source is null)
            {
                _prefetch.Cancel();
                source = await _open(target.Path, _session.Token);
            }
            await CloseSourceAsync();
            _source = source;
            Target = target;
            _nextTarget = _prevTarget = null;
            Details = ComicDetails.From(source.Metadata);
            Kind = await Task.Run(() => ComicDetails.KindName(target.Path));

            // Las páginas quitadas a mano (chapter.json) ni se muestran ni cuentan.
            var hidden = Details.HiddenFiles();
            _map = Enumerable.Range(0, source.Count)
                .Where(i => hidden.Count == 0 || !hidden.Contains(Path.GetFileName(source.Pages[i].Name)))
                .ToArray();
            _aspects = new double[_map.Length];
            _natural = new int[_map.Length];
            _loader = PageImage.Loader(source, target.Path, _cache);
            _thumbs = PageImage.Loader(source, target.Path + "|mini", _thumbCache, workers: 1);
            Thumbs = _map.Select((_, i) => new ThumbItem(i)).ToList();

            _key = target.Chapter is { } c ? ReadingKeys.ForChapter(c.SeriesId, c.Chapter) : await Task.Run(() => ReadingKeys.For(target.Path, _map.Length));
            var record = await _store.GetAsync(_key);
            _bookmarks.Clear();
            foreach (var b in record?.Bookmarks ?? []) if (b >= 0 && b < _map.Length) _bookmarks.Add(b);
            RefreshBookmarks();

            IsManga = Details.RightToLeft(target.Chapter?.SeriesType);
            Rotation = 0;
            Zoom = 1;
            _starts.Clear();
            _lastWarned = _coverWarned = false;
            var title = target.Chapter is { } ch ? $"{ch.SeriesTitle} · {ch.Label}" : source.Title;
            Title = title;
            Subtitle = target.Chapter is not null ? Kind : $"{Kind} · {_map.Length} páginas";
            UpdateNeighbours();

            if (_map.Length == 0)
            {
                Fail("El archivo no tiene imágenes.");
                return false;
            }
            var start = page is { } p ? p - 1 : StartPage(record, _map.Length);
            start = Math.Clamp(start, 0, _map.Length - 1);
            BuildSpreads();
            CurrentIndex = BookSpreads.IndexOf(_spreads, start);
            _anchorPage = start;
            if (IsContinuous) BuildStrip();
            UpdateIndicator();
            var shown = Show(ScrollTarget.Start);
            await shown;
            FirstPageTime = clock.Elapsed;
            if (IsContinuous) RequestStripScroll(CurrentPage);
            if (page is null && start > 0) ShowToast($"Continuando en la página {start + 1}");
            _ = LearnAspectsAsync(_session.Token);
            return true;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException
                                      or FileNotFoundException or DirectoryNotFoundException or ArgumentException)
        {
            Fail("No se pudo abrir: " + e.Message);
            return false;
        }
        finally
        {
            IsLoading = false;
            _opening = false;
        }
    }

    /// <summary>Página con la que se abre: donde se dejó o, si se llegó al final, la primera.</summary>
    public static int StartPage(ReadingRecord? saved, int pageCount) =>
        saved is { } s && s.Page > 0 && s.Page < pageCount - 1 ? s.Page : 0;

    private void UpdateNeighbours()
    {
        if (Target is not { } t) return;
        if (t.Chapter is { } c)
        {
            // La biblioteca dice si hay anterior o siguiente al pedirlo; los botones quedan siempre.
            HasPrevFile = HasNextFile = _library.IsAvailable;
            return;
        }
        var list = FolderNavigator.Siblings(t.Path);
        var i = list.ToList().FindIndex(x => string.Equals(x, Path.GetFullPath(t.Path).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase));
        HasPrevFile = i > 0;
        HasNextFile = i >= 0 && i < list.Count - 1;
    }

    private async Task CloseSourceAsync()
    {
        _token++;
        _session.Cancel();
        _session.Dispose();
        _session = new CancellationTokenSource();
        StopAutoScroll();
        Visible.Clear();
        Strip.Clear();
        var (loader, thumbs, source) = (_loader, _thumbs, _source);
        _loader = _thumbs = null;
        _source = null;
        if (thumbs is not null) await thumbs.DisposeAsync(disposeSource: false);
        if (loader is not null) await loader.DisposeAsync(disposeSource: false);
        if (source is not null) await source.DisposeAsync();
    }

    // ------------------------------------------------------------ disposición

    private void BuildSpreads()
    {
        _spreads = IsDouble && !IsContinuous
            ? BookSpreads.Pair(_aspects.Select(Alone).ToList(), CoverAlone, starts: _starts)
            : BookSpreads.Single(_map.Length);
    }

    /// <summary>
    /// La página no va en pareja: no es vertical; girada de lado, al revés (dos páginas giradas van juntas si las dos
    /// quedan verticales). Las de proporción aún desconocida se emparejan.
    /// </summary>
    private bool Alone(double aspect) =>
        aspect > 0 && (PageFit.IsTurned(Rotation) ? aspect <= 1 : BookSpreads.IsWide(aspect));

    /// <summary>Rehace los pares manteniendo la página actual a la vista.</summary>
    private void Rebuild(bool show = true)
    {
        var page = _spreads.Count > 0 && _spreads[Math.Clamp(CurrentIndex, 0, _spreads.Count - 1)].Contains(_anchorPage) ? _anchorPage : CurrentPage;
        BuildSpreads();
        CurrentIndex = BookSpreads.IndexOf(_spreads, page);
        UpdateIndicator();
        if (show && !IsContinuous) _ = Show(ScrollTarget.Keep);
    }

    private void UpdateIndicator()
    {
        if (_spreads.Count == 0)
        {
            Indicator = "– / –";
            return;
        }
        var s = _spreads[Math.Clamp(CurrentIndex, 0, _spreads.Count - 1)];
        Indicator = s.Second is { } b ? $"{s.First + 1}-{b + 1} / {PageCount}" : $"{s.First + 1} / {PageCount}";
        UpdatePageInfo();
        IsBookmarked = _bookmarks.Contains(s.First) || s.Second is { } x && _bookmarks.Contains(x);
        FlowIndex = s.First;
        foreach (var t in Thumbs) t.IsCurrent = s.Contains(t.Position);
        if (ShowInfo) RefreshInfo();
        OnPropertyChanged(nameof(StatusText));
    }

    /// <summary>Aprende la proporción de una página (de su cabecera o al decodificarla). Devuelve si cambia los pares.</summary>
    private bool Learn(int position, double aspect, int naturalHeight)
    {
        if ((uint)position >= (uint)_aspects.Length || aspect <= 0) return false;
        var wasAlone = Alone(_aspects[position]);
        _aspects[position] = aspect;
        if (naturalHeight > 0) _natural[position] = naturalHeight;
        if (IsContinuous && position < Strip.Count) SizeStripItem(Strip[position]);
        return IsDouble && !IsContinuous && wasAlone != Alone(aspect);
    }

    /// <summary>
    /// En segundo plano, las proporciones de todas las páginas leyendo solo sus cabeceras: hacen falta para emparejar en
    /// doble página y para el alto de la columna continua (en simple, basta con la que se ve). Se aplican por tandas.
    /// </summary>
    private async Task LearnAspectsAsync(CancellationToken ct)
    {
        var source = _source;
        var map = _map;
        if (source is null) return;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!(IsDouble || IsContinuous))
                {
                    // En simple no hacen falta: se espera a que se active la doble página o el continuo.
                    await Task.Delay(400, ct);
                    continue;
                }
                var pending = Enumerable.Range(0, map.Length).Where(i => _aspects[i] <= 0).ToList();
                if (pending.Count == 0) return;
                var batch = await Task.Run(async () =>
                {
                    var found = new List<(int, double, int)>();
                    foreach (var i in pending.Take(24))
                    {
                        ct.ThrowIfCancellationRequested();
                        var info = await source.InfoAsync(map[i], ct).ConfigureAwait(false);
                        // Sin medidas en la cabecera (formato raro): se sabrá al decodificarla.
                        found.Add((i, info.Aspect > 0 ? info.Aspect : -1, info.Height));
                    }
                    return found;
                }, ct);
                if (ct.IsCancellationRequested || !ReferenceEquals(source, _source)) return;
                var changed = false;
                foreach (var (i, a, h) in batch)
                {
                    if (a < 0)
                    {
                        _aspects[i] = PageFit.DefaultAspect; // no se vuelve a pedir
                        continue;
                    }
                    if (_aspects[i] > 0) continue; // ya llegó al decodificarla
                    changed |= Learn(i, a, h);
                }
                if (changed) Rebuild();
                if (IsContinuous) RecomputeOffsets(keepAnchor: true);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or InvalidDataException or ObjectDisposedException
                                      or UnauthorizedAccessException or FileNotFoundException)
        {
            // se cerró o el archivo falla: las proporciones llegarán al decodificar cada página
        }
    }

    // ------------------------------------------------------------ guardar

    private void ScheduleProgress()
    {
        _saveProgress.Stop();
        _saveProgress.Start();
    }

    /// <summary>Guarda la posición ya (al cerrar, al cambiar de archivo).</summary>
    public async Task FlushProgressAsync(bool finished = false)
    {
        _saveProgress.Stop();
        if (Target is not { } t || _map.Length == 0 || _key.Length == 0) return;
        var page = CurrentPage;
        var last = _spreads.Count > 0 ? _spreads[Math.Clamp(CurrentIndex, 0, _spreads.Count - 1)].Last : page;
        var done = finished || last >= _map.Length - 1 && !IsContinuous || IsContinuous && AtEnd;
        try
        {
            if (t.Chapter is { } c)
                await _library.ReportProgressAsync(new LibraryProgress(c.SeriesId, c.Chapter, page + 1, _map.Length, done));
            else
                await _store.SaveProgressAsync(_key, page, _map.Length, done, t.Path, _source?.Title);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException)
        {
            // se guardará en el próximo cambio
        }
    }

    private void ScheduleSettings()
    {
        if (_applying) return;
        _saveSettings.Stop();
        _saveSettings.Start();
    }

    private void FlushSettings()
    {
        _saveSettings.Stop();
        _settings = CurrentSettings();
        _settingsStore.Save(_settings);
    }

    /// <summary>Cierra el cómic (guarda la posición y los ajustes). La ventana lo llama al cerrarse.</summary>
    public async ValueTask DisposeAsync()
    {
        _toastTimer.Stop();
        if (_saveSettings.IsEnabled) FlushSettings();
        await FlushProgressAsync();
        await _prefetch.DisposeAsync();
        await CloseSourceAsync();
        _cache.Clear();
        _thumbCache.Clear();
    }

    // ------------------------------------------------------------ avisos

    public void ShowToast(string message)
    {
        Toast = message;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    [RelayCommand] private void Close() => CloseRequested?.Invoke();

    /// <summary>
    /// Dentro de Koma (el panel): sigue el cómic en una ventana propia, en la página que se ve. Lo pone quien abre el
    /// lector en el panel; en la ventana propia queda en null y el botón no se muestra.
    /// </summary>
    public Func<ReadRequest, Task>? OpenSeparatelyHandler
    {
        get;
        set
        {
            field = value;
            OnPropertyChanged(nameof(CanOpenSeparately));
        }
    }

    public bool CanOpenSeparately => OpenSeparatelyHandler is not null;

    /// <summary>Lo que se está leyendo, en la página que se ve (para abrirlo en otro lado).</summary>
    public ReadRequest? CurrentRequest => Target is not { } t ? null
        : t.Chapter is { } c ? ReadRequest.ForChapter(c.SeriesId, c.Chapter, CurrentPage + 1)
        : ReadRequest.ForFile(t.Path, CurrentPage + 1);

    [RelayCommand]
    private async Task OpenSeparately()
    {
        if (OpenSeparatelyHandler is { } open && CurrentRequest is { } request) await open(request);
    }

    [RelayCommand] private void ToggleFullscreen() => FullscreenRequested?.Invoke();

    /// <summary>Efecto de los ajustes de imagen (null sin ajustes: no hace falta el sombreador).</summary>
    [ObservableProperty] public partial Effect? PageEffect { get; private set; }

    [ObservableProperty] public partial Brush StageBackground { get; private set; } = Brushes.Black;
}
