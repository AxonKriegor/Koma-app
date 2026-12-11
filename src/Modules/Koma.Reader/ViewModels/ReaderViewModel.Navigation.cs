using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Reader.Engine;
using Koma.Reader.Layout;
using Koma.Reader.Library;
using Koma.Reader.Rendering;
using Koma.Reader.Settings;

namespace Koma.Reader.ViewModels;

/// <summary>Mostrar la vista actual, pasar de página y la columna de los modos continuo y webtoon.</summary>
public sealed partial class ReaderViewModel
{
    /// <summary>Separación entre páginas en el modo continuo (en webtoon, ninguna).</summary>
    public const double StripGap = 12;

    /// <summary>Las páginas de la columna (modos continuo y webtoon).</summary>
    public ObservableCollection<StripItem> Strip { get; } = [];

    /// <summary>Se llegó al final (la última vista o el fondo de la columna).</summary>
    [ObservableProperty] public partial bool AtEnd { get; private set; }

    /// <summary>Ancho de la columna continua en pantalla.</summary>
    [ObservableProperty] public partial double StripWidth { get; private set; } = 900;

    /// <summary>Alto total de la columna (para la prueba y la barra).</summary>
    public double StripHeight => _offsets.Length > 0 ? _offsets[^1] : 0;

    private double[] _offsets = [0];
    private double _stripTop;
    private double _stripViewport = 800;
    private bool _relayoutQueued;

    private PageLoader<PageImage>.Request Req(int position, int height, CropMode crop) => new(_map[position], height, crop);

    private CropMode Crop => !AutoCrop ? CropMode.None : IsContinuous ? CropMode.Sides : CropMode.All;

    /// <summary>Alto de decodificación para la vista: el alto en pantalla por la escala, en pasos de 128 px (0 = original).</summary>
    private int DecodeHeight(IReadOnlyList<int> positions)
    {
        if (Fit == FitMode.Original) return 0;
        var r = PageFit.Compute(Fit, ViewportWidth, ViewportHeight, positions.Select(p => new FitPage(_aspects[p], _natural[p])).ToList(), Rotation, Zoom, EnlargeImages);
        return Bucket(r.PageHeight * DpiScale);
    }

    internal static int Bucket(double pixels) => Math.Max(256, (int)Math.Ceiling(pixels / 128) * 128);

    // ------------------------------------------------------------ modo página

    /// <summary>Muestra la vista actual (y precarga las dos siguientes).</summary>
    private Task Show(ScrollTarget scroll)
    {
        if (IsContinuous)
        {
            LoadStrip();
            return Task.CompletedTask;
        }
        var task = ShowAsync(scroll, ++_token);
        Shown = task;
        return task;
    }

    private async Task ShowAsync(ScrollTarget scroll, int token)
    {
        var loader = _loader;
        if (loader is null || _spreads.Count == 0) return;
        // Lo que se precargaba para la vista anterior ya no corre prisa: primero lo que se va a ver.
        loader.CancelPending(LoadPriority.Prefetch);
        var spread = _spreads[Math.Clamp(CurrentIndex, 0, _spreads.Count - 1)];
        var (left, right) = BookSpreads.Sides(spread, IsManga);
        int[] order = right is { } r ? [left, r] : [left];
        var height = DecodeHeight(order);
        var crop = Crop;
        var images = new PageImage?[order.Length];
        string? error = null;
        for (var k = 0; k < order.Length; k++)
        {
            try { images[k] = await loader.GetAsync(Req(order[k], height, crop), LoadPriority.Visible); }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ObjectDisposedException)
            {
                error = e.Message;
            }
        }
        if (token != _token) return; // ya se pasó a otra vista

        // Al decodificarla se supo que una página es apaisada (o no): se rehacen los pares sin perder la página.
        var changed = false;
        for (var k = 0; k < order.Length; k++)
            if (images[k] is { } img) changed |= Learn(order[k], img.Aspect, img.NaturalHeight);
        if (changed)
        {
            // Se mantiene la página pedida (al abrir o con «Ir a página»), no solo la primera del par que se suponía.
            var page = spread.Contains(_anchorPage) ? _anchorPage : spread.First;
            BuildSpreads();
            CurrentIndex = BookSpreads.IndexOf(_spreads, page);
            UpdateIndicator();
            await ShowAsync(scroll, ++_token);
            return;
        }

        Visible.Clear();
        for (var k = 0; k < order.Length; k++)
        {
            Visible.Add(new PageView(order[k])
            {
                Image = images[k]?.Source,
                DecodedHeight = images[k]?.PixelHeight ?? 0,
                FullResolution = images[k]?.FullResolution ?? false,
                Error = images[k] is null ? "No se pudo leer la página" + (error is null ? "." : ": " + error) : null,
            });
        }
        Layout();
        if (scroll != ScrollTarget.Keep) ScrollRequested?.Invoke(scroll);
        ScheduleProgress();
        AtEnd = CurrentIndex >= _spreads.Count - 1;
        PrefetchAround(height, crop);
        MaybePrefetchNext();
    }

    /// <summary>Las vistas N+1 y N+2 (y la anterior) quedan decodificadas.</summary>
    private void PrefetchAround(int height, CropMode crop)
    {
        if (_loader is not { } loader) return;
        foreach (var i in new[] { CurrentIndex + 1, CurrentIndex + 2, CurrentIndex - 1 })
        {
            if (i < 0 || i >= _spreads.Count) continue;
            var s = _spreads[i];
            loader.Prefetch(Req(s.First, height, crop));
            if (s.Second is { } b) loader.Prefetch(Req(b, height, crop));
        }
    }

    /// <summary>Tamaño de la vista actual según el ajuste, el zoom y el giro.</summary>
    private void Layout()
    {
        if (IsContinuous || Visible.Count == 0) return;
        var pages = Visible.Select(v => new FitPage(_aspects[v.Position], _natural[v.Position])).ToList();
        var r = PageFit.Compute(Fit, ViewportWidth, ViewportHeight, pages, Rotation, Zoom, EnlargeImages);
        BoxWidth = r.BoxWidth;
        BoxHeight = r.BoxHeight;
        for (var k = 0; k < Visible.Count; k++)
        {
            Visible[k].Width = r.PageWidths[k];
            Visible[k].Height = r.PageHeight;
        }
        Refine(r.PageHeight);
    }

    /// <summary>Al ampliar, lo que se ve se vuelve a decodificar más grande (si no es ya la imagen original).</summary>
    private void Refine(double pageHeight)
    {
        if (_loader is not { } loader) return;
        var need = Fit == FitMode.Original ? 0 : Bucket(pageHeight * DpiScale);
        var crop = Crop;
        var token = _token;
        foreach (var v in Visible.ToList())
        {
            if (v.FullResolution || v.Image is null || need > 0 && v.DecodedHeight >= need * 0.95) continue;
            _ = RefineAsync(loader, v, need, crop, token);
        }
    }

    private async Task RefineAsync(PageLoader<PageImage> loader, PageView v, int need, CropMode crop, int token)
    {
        try
        {
            var img = await loader.GetAsync(Req(v.Position, need, crop), LoadPriority.Visible);
            if (img is null || token != _token || !Visible.Contains(v)) return;
            v.Image = img.Source;
            v.DecodedHeight = img.PixelHeight;
            v.FullResolution = img.FullResolution;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or ObjectDisposedException)
        {
            // se queda la que ya se ve
        }
    }

    // ------------------------------------------------------------ pasar de página

    /// <summary>Lleva a una vista (en continuo, desplaza la columna hasta su página).</summary>
    public void GoToIndex(int index, ScrollTarget scroll = ScrollTarget.Start)
    {
        if (_spreads.Count == 0) return;
        index = Math.Clamp(index, 0, _spreads.Count - 1);
        ShowEnd = false;
        if (IsContinuous)
        {
            CurrentIndex = index;
            UpdateIndicator();
            RequestStripScroll(CurrentPage);
            return;
        }
        if (index == CurrentIndex && Visible.Count > 0) return;
        _lastWarned = _coverWarned = false;
        CurrentIndex = index;
        _anchorPage = _spreads[index].First;
        AtEnd = false;
        UpdateIndicator();
        _ = Show(scroll);
    }

    /// <summary>Lleva a una página (desde 0).</summary>
    public void GoToPage(int page)
    {
        if (_spreads.Count == 0) return;
        page = Math.Clamp(page, 0, PageCount - 1);
        GoToIndex(BookSpreads.IndexOf(_spreads, page));
        _anchorPage = page;
    }

    /// <summary>
    /// Se avisó de que es la última página (o la portada): la primera vez
    /// solo se avisa y la siguiente pulsación abre el cómic siguiente (o el anterior). Pasar a otra página lo olvida.
    /// </summary>
    private bool _lastWarned;
    private bool _coverWarned;

    [RelayCommand]
    private void Next()
    {
        if (_spreads.Count == 0) return;
        if (IsContinuous)
        {
            if (CurrentPage < PageCount - 1 && !AtEnd) RequestStripScroll(CurrentPage + 1);
            else AtLastPage();
            return;
        }
        if (CurrentIndex >= _spreads.Count - 1)
        {
            AtLastPage();
            return;
        }
        GoToIndex(CurrentIndex + 1);
    }

    /// <summary>Pasar de la última: la primera vez se avisa; la segunda, se abre el siguiente (o el aviso de fin).</summary>
    private void AtLastPage()
    {
        _coverWarned = false;
        if (!_lastWarned)
        {
            _lastWarned = true;
            AtEnd = true;
            ShowToast("Última página · otra vez para el cómic siguiente");
            return;
        }
        _lastWarned = false;
        _ = EndOfFileAsync();
    }

    /// <summary>← o la rueda: la página anterior se ve desde abajo (se viene leyendo hacia atrás).</summary>
    [RelayCommand]
    private void Prev() => Previous(ScrollTarget.End);

    /// <summary>Retroceder con la rueda o con B: se llega al final de la vista anterior.</summary>
    public void PrevToEnd() => Previous(ScrollTarget.End);

    private void Previous(ScrollTarget scroll)
    {
        if (_spreads.Count == 0) return;
        if (ShowEnd)
        {
            ShowEnd = false;
            return;
        }
        if (CurrentIndex <= 0 && (!IsContinuous || _stripTop <= 1))
        {
            _lastWarned = false;
            if (IsContinuous) RequestStripScroll(0);
            if (!_coverWarned)
            {
                _coverWarned = true;
                ShowToast(HasPrevFile ? "Portada · otra vez para el cómic anterior" : "Portada");
                return;
            }
            _coverWarned = false;
            if (HasPrevFile) _ = OpenNeighbourAsync(-1);
            else ShowToast("No hay un cómic anterior");
            return;
        }
        if (IsContinuous)
        {
            RequestStripScroll(Math.Max(0, CurrentPage - (_stripTop > _offsets[CurrentPage] + 1 ? 0 : 1)));
            return;
        }
        GoToIndex(CurrentIndex - 1, scroll);
    }

    /// <summary>→: en modo manga es la anterior (se lee hacia la izquierda).</summary>
    [RelayCommand] private void TurnRight() { if (IsManga) Prev(); else Next(); }

    [RelayCommand] private void TurnLeft() { if (IsManga) Next(); else Prev(); }

    [RelayCommand] private void First() => GoToIndex(0);

    [RelayCommand] private void Last() => GoToIndex(_spreads.Count - 1);

    // ------------------------------------------------------------ modos continuo y webtoon

    /// <summary>Ancho de la columna: al ancho de la ventana con «Ancho», o el ajustado (como mucho la ventana), por el zoom.</summary>
    private double ColumnWidth()
    {
        var max = Math.Max(200, ViewportWidth - 40);
        var w = Fit == FitMode.Width ? max : Math.Min(_settings.ColumnWidth, max);
        return Math.Round(w * Zoom);
    }

    private void BuildStrip()
    {
        Strip.Clear();
        StripWidth = ColumnWidth();
        for (var i = 0; i < _map.Length; i++)
        {
            var item = new StripItem(i);
            SizeStripItem(item);
            Strip.Add(item);
        }
        _offsets = [0];
        RecomputeOffsets(keepAnchor: false);
    }

    private void SizeStripItem(StripItem item)
    {
        var a = _aspects[item.Position] > 0 ? _aspects[item.Position] : PageFit.DefaultAspect;
        item.Width = StripWidth;
        // En píxeles enteros: con decimales, las tiras seguidas dejan rayas entre ellas.
        item.Height = Math.Max(1, Math.Round(StripWidth / a));
        item.Gap = Mode == ReadingMode.Webtoon ? 0 : StripGap;
        if (!_relayoutQueued && Strip.Count == _map.Length)
        {
            // Varias páginas cambian de alto seguidas: se recoloca una sola vez.
            _relayoutQueued = true;
            _dispatcher.BeginInvoke(() =>
            {
                _relayoutQueued = false;
                RecomputeOffsets(keepAnchor: true);
            }, System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }

    /// <summary>El ancho de la ventana o el zoom cambiaron: la columna se rehace sin mover lo que se ve.</summary>
    private void ApplyColumn()
    {
        if (!IsContinuous || Strip.Count == 0) return;
        StripWidth = ColumnWidth();
        foreach (var item in Strip) SizeStripItem(item);
    }

    /// <summary>Recalcula dónde empieza cada página; con <paramref name="keepAnchor"/>, deja a la vista lo mismo que había.</summary>
    private void RecomputeOffsets(bool keepAnchor)
    {
        var old = _offsets;
        int anchor = 0;
        var into = 0.0;
        if (keepAnchor && old.Length == Strip.Count + 1 && old.Length > 1)
        {
            anchor = FindPage(old, _stripTop);
            var slot = old[anchor + 1] - old[anchor];
            into = slot > 0 ? (_stripTop - old[anchor]) / slot : 0;
        }
        var offsets = new double[Strip.Count + 1];
        for (var i = 0; i < Strip.Count; i++) offsets[i + 1] = offsets[i] + Strip[i].Slot;
        _offsets = offsets;
        OnPropertyChanged(nameof(StripHeight));
        if (keepAnchor && _stripTop > 0 && anchor < Strip.Count)
        {
            var target = offsets[anchor] + into * (offsets[anchor + 1] - offsets[anchor]);
            if (Math.Abs(target - _stripTop) > 0.5) StripScrollRequested?.Invoke(target);
        }
    }

    private static int FindPage(double[] offsets, double y)
    {
        var i = Array.BinarySearch(offsets, y);
        if (i < 0) i = ~i - 1;
        return Math.Clamp(i, 0, Math.Max(0, offsets.Length - 2));
    }

    /// <summary>Página en la que empieza la columna (para la prueba).</summary>
    public double OffsetOf(int position) => position >= 0 && position < _offsets.Length ? _offsets[position] : 0;

    private void RequestStripScroll(int position)
    {
        if (Strip.Count == 0) return;
        position = Math.Clamp(position, 0, Strip.Count - 1);
        StripScrollRequested?.Invoke(_offsets[position]);
    }

    /// <summary>La vista avisa de dónde está la columna: se cargan las páginas que se ven y las de alrededor.</summary>
    public void OnStripScrolled(double top, double viewport)
    {
        if (!IsContinuous || Strip.Count == 0) return;
        _stripTop = top;
        _stripViewport = Math.Max(1, viewport);
        var current = FindPage(_offsets, top + _stripViewport * 0.3);
        AtEnd = top + _stripViewport >= StripHeight - 4;
        if (AtEnd) current = Strip.Count - 1;
        if (current != CurrentIndex)
        {
            CurrentIndex = current;
            _lastWarned = _coverWarned = false;
            UpdateIndicator();
        }
        ScheduleProgress();
        LoadStrip();
        MaybePrefetchNext();
    }

    private void LoadStrip()
    {
        if (_loader is not { } loader || Strip.Count == 0) return;
        var first = FindPage(_offsets, _stripTop);
        var last = FindPage(_offsets, _stripTop + _stripViewport);
        var crop = Crop;
        var token = _token;
        for (var i = Math.Max(0, first - 1); i <= Math.Min(Strip.Count - 1, last + 2); i++)
        {
            var item = Strip[i];
            var need = Bucket(item.Height * DpiScale);
            if (item.Image is not null && (item.FullResolution || item.DecodedHeight >= need * 0.95)) continue;
            _ = LoadStripItemAsync(loader, item, need, crop, i >= first && i <= last ? LoadPriority.Visible : LoadPriority.Prefetch, token);
        }
        // Lejos de lo que se ve, se suelta la imagen (sigue en la caché de decodificación).
        foreach (var item in Strip)
            if ((item.Position < first - 6 || item.Position > last + 8) && item.Image is not null)
            {
                item.Image = null;
                item.DecodedHeight = 0;
                item.FullResolution = false;
            }
    }

    private async Task LoadStripItemAsync(PageLoader<PageImage> loader, StripItem item, int need, CropMode crop, LoadPriority priority, int token)
    {
        try
        {
            var img = await loader.GetAsync(Req(item.Position, need, crop), priority);
            if (img is null || token != _token || !IsContinuous) return;
            item.Image = img.Source;
            item.DecodedHeight = img.PixelHeight;
            item.FullResolution = img.FullResolution;
            if (Math.Abs(_aspects[item.Position] - img.Aspect) > 0.001) Learn(item.Position, img.Aspect, img.NaturalHeight);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or ObjectDisposedException or UnauthorizedAccessException)
        {
            // la página falla: queda el hueco de su tamaño
        }
    }

    [RelayCommand]
    private void CycleMode() => SetMode(Mode switch
    {
        ReadingMode.Page => ReadingMode.Continuous,
        ReadingMode.Continuous => ReadingMode.Webtoon,
        _ => ReadingMode.Page,
    });

    [RelayCommand]
    public void SetMode(ReadingMode mode)
    {
        if (Mode == mode) return;
        var page = CurrentPage;
        var wasContinuous = IsContinuous;
        Mode = mode;
        StopAutoScroll();
        _token++;
        Visible.Clear();
        BuildSpreads();
        CurrentIndex = BookSpreads.IndexOf(_spreads, page);
        if (IsContinuous)
        {
            if (!wasContinuous || Strip.Count != _map.Length) BuildStrip();
            else ApplyColumn();
            foreach (var item in Strip) item.Gap = mode == ReadingMode.Webtoon ? 0 : StripGap;
            RecomputeOffsets(keepAnchor: false);
            _dispatcher.BeginInvoke(() => RequestStripScroll(page), System.Windows.Threading.DispatcherPriority.Loaded);
        }
        else
        {
            Strip.Clear();
            _ = Show(ScrollTarget.Start);
        }
        UpdateIndicator();
        ShowToast(mode switch { ReadingMode.Continuous => "Modo continuo", ReadingMode.Webtoon => "Modo webtoon", _ => "Página a página" });
        ScheduleSettings();
    }

    // ------------------------------------------------------------ archivo siguiente

    private Task<ReaderTarget?>? _nextTarget;
    private Task<ReaderTarget?>? _prevTarget;

    /// <summary>El archivo (o capítulo) anterior o siguiente, o null.</summary>
    private Task<ReaderTarget?> NeighbourAsync(int step)
    {
        if (Target is not { } t) return Task.FromResult<ReaderTarget?>(null);
        ref var slot = ref step > 0 ? ref _nextTarget : ref _prevTarget;
        if (slot is { } cached && !cached.IsFaulted) return cached;
        slot = Find();
        return slot;

        async Task<ReaderTarget?> Find()
        {
            if (t.Chapter is { } c)
            {
                var n = await _library.NeighbourAsync(c.SeriesId, c.Chapter, step);
                return n is null ? null : new ReaderTarget(n.Path, n);
            }
            var path = await Task.Run(() => FolderNavigator.Neighbour(t.Path, step));
            return path is null ? null : new ReaderTarget(path);
        }
    }

    /// <summary>Pasado el 70 % se abre el siguiente en segundo plano y se decodifican sus primeras páginas.</summary>
    private void MaybePrefetchNext()
    {
        if (_opening || PageCount == 0 || Target is null) return;
        var last = IsContinuous ? CurrentPage : _spreads[Math.Clamp(CurrentIndex, 0, _spreads.Count - 1)].Last;
        var progress = (last + 1.0) / PageCount;
        if (!NextFilePrefetcher<PageImage>.ShouldStart(progress, HasNextFile)) return;
        var height = Bucket(ViewportHeight * DpiScale);
        var crop = Crop;
        _ = PrefetchNextAsync(height, crop);
    }

    private async Task PrefetchNextAsync(int height, CropMode crop)
    {
        try
        {
            if (await NeighbourAsync(+1) is { } next) _prefetch.Request(next.Path, i => new PageLoader<PageImage>.Request(i, height, crop));
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or TimeoutException)
        {
            // se abrirá al pasar a él
        }
    }

    /// <summary>El archivo o capítulo siguiente (N) o el anterior (Mayús+N).</summary>
    [RelayCommand]
    private Task NextFile() => OpenNeighbourAsync(+1);

    [RelayCommand]
    private Task PrevFile() => OpenNeighbourAsync(-1);

    private async Task OpenNeighbourAsync(int step)
    {
        ReaderTarget? target;
        try { target = await NeighbourAsync(step); }
        catch (Exception e) when (e is IOException or InvalidOperationException or TimeoutException)
        {
            ShowToast("No se pudo consultar la biblioteca: " + e.Message);
            return;
        }
        if (target is null)
        {
            ShowToast(step > 0 ? "No hay un archivo siguiente" : "No hay un archivo anterior");
            return;
        }
        if (step > 0) await FlushProgressAsync(finished: true);
        _nextTarget = _prevTarget = null;
        ShowToast(target.Chapter?.Label ?? Path.GetFileName(target.Path));
        await OpenTargetAsync(target, target.Chapter?.SavedPage, null);
    }
}
