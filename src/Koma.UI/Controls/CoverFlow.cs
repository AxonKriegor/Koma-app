using System.Collections;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;

namespace Koma.UI.Controls;

/// <summary>
/// Carrusel de portadas en 3D simulado (cover flow): la central grande y de frente; las laterales más pequeñas,
/// inclinadas y oscurecidas hacia fuera, con reflejo y sombra. Solo materializa las portadas cercanas a la central
/// (2·<see cref="Radius"/> + 1 como mucho) y las reutiliza; la animación cambia transformaciones de render, sin
/// recalcular el diseño. Se maneja con las flechas, Inicio/Fin, Re Pág/Av Pág, la rueda y el clic; Intro o doble
/// clic sobre la central ejecuta <see cref="ActivateCommand"/>.
/// </summary>
public sealed class CoverFlow : Panel
{
    public static readonly DependencyProperty ItemsSourceProperty =
        DependencyProperty.Register(nameof(ItemsSource), typeof(IList), typeof(CoverFlow),
            new FrameworkPropertyMetadata(null, (d, _) => ((CoverFlow)d).OnItemsSourceChanged()));

    public static readonly DependencyProperty ItemTemplateProperty =
        DependencyProperty.Register(nameof(ItemTemplate), typeof(DataTemplate), typeof(CoverFlow),
            new FrameworkPropertyMetadata(null, (d, _) => ((CoverFlow)d).OnItemTemplateChanged()));

    public static readonly DependencyProperty SelectedIndexProperty =
        DependencyProperty.Register(nameof(SelectedIndex), typeof(int), typeof(CoverFlow),
            new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, (d, _) => ((CoverFlow)d).OnSelectedIndexChanged()));

    public static readonly DependencyProperty ActivateCommandProperty =
        DependencyProperty.Register(nameof(ActivateCommand), typeof(ICommand), typeof(CoverFlow));

    /// <summary>La rueda cambia de portada (vista Carrusel). En el Estante el carrusel va dentro de la lista: la rueda la desplaza.</summary>
    public static readonly DependencyProperty WheelNavigatesProperty =
        DependencyProperty.Register(nameof(WheelNavigates), typeof(bool), typeof(CoverFlow), new FrameworkPropertyMetadata(true));

    public bool WheelNavigates
    {
        get => (bool)GetValue(WheelNavigatesProperty);
        set => SetValue(WheelNavigatesProperty, value);
    }

    public static readonly DependencyProperty RadiusProperty =
        DependencyProperty.Register(nameof(Radius), typeof(int), typeof(CoverFlow),
            new FrameworkPropertyMetadata(5, (d, _) => ((CoverFlow)d).Refresh()));

    public static readonly DependencyProperty CornerRadiusProperty =
        DependencyProperty.Register(nameof(CornerRadius), typeof(double), typeof(CoverFlow),
            new FrameworkPropertyMetadata(10d, FrameworkPropertyMetadataOptions.AffectsMeasure));

    /// <summary>Alto del reflejo, en proporción al de la portada.</summary>
    private const double ReflectionRatio = 0.26;
    private const double ReflectionGap = 3;
    /// <summary>En saltos largos (Inicio, Fin, otra búsqueda) la animación recorre como mucho estas portadas.</summary>
    private const int MaxTravel = 7;

    private static readonly Brush ShadeLeft = Frozen(new LinearGradientBrush(Color.FromArgb(0xB0, 0, 0, 0), Color.FromArgb(0x10, 0, 0, 0), 0));
    private static readonly Brush ShadeRight = Frozen(new LinearGradientBrush(Color.FromArgb(0x10, 0, 0, 0), Color.FromArgb(0xB0, 0, 0, 0), 0));
    private static readonly Brush ReflectionMask = Frozen(new LinearGradientBrush(Color.FromArgb(0x70, 0, 0, 0), Color.FromArgb(0x00, 0, 0, 0), 90));
    private static readonly Effect CoverShadow = Frozen(new DropShadowEffect { BlurRadius = 26, ShadowDepth = 10, Direction = 270, Opacity = 0.42, Color = Colors.Black });

    private readonly Dictionary<int, CoverSlot> _realized = [];
    private readonly Stack<CoverSlot> _pool = new();
    private double _position;
    private bool _animating;
    private TimeSpan _lastFrame;
    private int _wheel;
    private Size _cover = new(160, 240);

    static CoverFlow()
    {
        FocusableProperty.OverrideMetadata(typeof(CoverFlow), new FrameworkPropertyMetadata(true));
        BackgroundProperty.OverrideMetadata(typeof(CoverFlow), new FrameworkPropertyMetadata(Brushes.Transparent));
        ClipToBoundsProperty.OverrideMetadata(typeof(CoverFlow), new FrameworkPropertyMetadata(true));
        // El foco se marca con un aro de acento alrededor de la portada central (no alrededor de todo el carrusel).
        FocusVisualStyleProperty.OverrideMetadata(typeof(CoverFlow), new FrameworkPropertyMetadata(null));
    }

    public CoverFlow()
    {
        Unloaded += (_, _) => StopAnimation();
        IsVisibleChanged += (_, _) => { if (!IsVisible) StopAnimation(); else Refresh(); };
        IsKeyboardFocusedChanged += (_, _) => UpdateSlots();
    }

    /// <summary>Lista de elementos. Se sustituye entera al filtrar u ordenar (no se siguen los cambios de la colección).</summary>
    public IList? ItemsSource
    {
        get => (IList?)GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    /// <summary>Plantilla de cada portada (solo la portada: el reflejo, la sombra y el oscurecido los pone el carrusel).</summary>
    public DataTemplate? ItemTemplate
    {
        get => (DataTemplate?)GetValue(ItemTemplateProperty);
        set => SetValue(ItemTemplateProperty, value);
    }

    public int SelectedIndex
    {
        get => (int)GetValue(SelectedIndexProperty);
        set => SetValue(SelectedIndexProperty, value);
    }

    /// <summary>Intro o doble clic sobre la portada central; recibe el elemento.</summary>
    public ICommand? ActivateCommand
    {
        get => (ICommand?)GetValue(ActivateCommandProperty);
        set => SetValue(ActivateCommandProperty, value);
    }

    /// <summary>Portadas visibles a cada lado de la central.</summary>
    public int Radius
    {
        get => (int)GetValue(RadiusProperty);
        set => SetValue(RadiusProperty, value);
    }

    public double CornerRadius
    {
        get => (double)GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    private int Count => ItemsSource?.Count ?? 0;

    /// <summary>Índice central de destino, dentro de los límites de la lista.</summary>
    private int Target => Count == 0 ? 0 : Math.Clamp(SelectedIndex, 0, Count - 1);

    // ===== Navegación

    private void Select(int index)
    {
        if (Count == 0) return;
        SetCurrentValue(SelectedIndexProperty, Math.Clamp(index, 0, Count - 1));
    }

    private void Activate()
    {
        if (Count == 0) return;
        var item = ItemsSource![Target];
        if (ActivateCommand is { } command && command.CanExecute(item)) command.Execute(item);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || Count == 0) return;
        var handled = true;
        switch (e.Key)
        {
            case Key.Left: Select(Target - 1); break;
            case Key.Right: Select(Target + 1); break;
            case Key.PageUp: Select(Target - 5); break;
            case Key.PageDown: Select(Target + 5); break;
            case Key.Home: Select(0); break;
            case Key.End: Select(Count - 1); break;
            case Key.Enter: Activate(); break;
            default: handled = false; break;
        }
        e.Handled = handled;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (e.Handled || Count == 0 || !WheelNavigates) return;
        // Las ruedas de precisión mandan pasos pequeños: se acumulan hasta una muesca.
        _wheel += e.Delta;
        var steps = _wheel / Mouse.MouseWheelDeltaForOneLine;
        if (steps != 0)
        {
            _wheel -= steps * Mouse.MouseWheelDeltaForOneLine;
            Select(Target - steps);
        }
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        var slot = SlotOf(e.OriginalSource as DependencyObject);
        if (slot is null) return;
        if (slot.Index != Target) Select(slot.Index);
        else if (e.ClickCount == 2) Activate();
        e.Handled = true;
    }

    private CoverSlot? SlotOf(DependencyObject? element)
    {
        while (element is not null && element != this)
        {
            if (element is CoverSlot slot) return slot;
            element = element is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);
        }
        return null;
    }

    // ===== Cambios de propiedades

    private void OnItemsSourceChanged()
    {
        // Lista nueva (otro filtro u orden, o una recarga): sin animación; la central es la que diga SelectedIndex.
        // Las portadas que siguen a la vista conservan su elemento: no se vuelve a leer la imagen.
        var byItem = new Dictionary<object, CoverSlot>(ReferenceEqualityComparer.Instance);
        foreach (var slot in _realized.Values)
            if (slot.Cover.Content is not { } item || !byItem.TryAdd(item, slot)) Recycle(slot);
        _realized.Clear();
        _position = Target;
        var (first, last) = CoverFlowLayout.Window(_position, Count, Radius);
        for (var i = first; i <= last; i++)
            if (ItemsSource![i] is { } item && byItem.Remove(item, out var kept))
            {
                kept.Index = i;
                _realized[i] = kept;
            }
        foreach (var slot in byItem.Values) Recycle(slot);
        UpdateAutomationStatus();
        Refresh();
    }

    private void OnItemTemplateChanged()
    {
        foreach (var slot in _realized.Values.Concat(_pool)) slot.Cover.ContentTemplate = ItemTemplate;
    }

    private void OnSelectedIndexChanged()
    {
        var target = Target;
        if (Math.Abs(target - _position) > MaxTravel) _position = target - Math.Sign(target - _position) * MaxTravel;
        UpdateAutomationStatus();
        StartAnimation();
    }

    private void UpdateAutomationStatus()
    {
        var item = Count > 0 ? ItemsSource![Target] : null;
        var title = item?.GetType().GetProperty("Title")?.GetValue(item) as string;
        AutomationProperties.SetItemStatus(this, title is null ? "" : $"{title} ({Target + 1} de {Count})");
    }

    // ===== Animación (por fotograma, solo mientras hay movimiento)

    private void StartAnimation()
    {
        if (!IsLoaded || !IsVisible)
        {
            _position = Target;
            Refresh();
            return;
        }
        if (_animating) return;
        _animating = true;
        _lastFrame = TimeSpan.Zero;
        CompositionTarget.Rendering += OnRendering;
    }

    private void StopAnimation()
    {
        if (!_animating) return;
        _animating = false;
        CompositionTarget.Rendering -= OnRendering;
        PerfLog.Flush();
    }

    /// <summary>
    /// Medición opcional de la animación (variable de entorno KOMA_PERF_LOG = archivo): fotogramas, intervalo medio y
    /// máximo entre fotogramas. Sin la variable no hace nada.
    /// </summary>
    private static class PerfLog
    {
        private static readonly string? File = Environment.GetEnvironmentVariable("KOMA_PERF_LOG");
        private static readonly List<double> Intervals = [];
        private static double _work;
        private static readonly System.Diagnostics.Stopwatch Clock = new();

        public static bool On => File is not null;
        public static void Frame(double ms) { if (On && ms > 0) Intervals.Add(ms); }
        public static void BeginWork() { if (On) Clock.Restart(); }
        public static void EndWork() { if (On) _work += Clock.Elapsed.TotalMilliseconds; }

        public static void Flush()
        {
            if (!On || Intervals.Count == 0) return;
            var sorted = Intervals.Order().ToList();
            var line = $"{DateTime.Now:HH:mm:ss.fff} fotogramas={Intervals.Count} medio={Intervals.Average():0.0}ms p95={sorted[(int)(sorted.Count * 0.95)]:0.0}ms max={sorted[^1]:0.0}ms " +
                       $"trabajo={_work / Intervals.Count:0.00}ms/fotograma";
            try { System.IO.File.AppendAllText(File!, line + Environment.NewLine); } catch (System.IO.IOException) { }
            Intervals.Clear();
            _work = 0;
        }
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        var now = e is RenderingEventArgs r ? r.RenderingTime : TimeSpan.Zero;
        if (now == _lastFrame && _lastFrame != TimeSpan.Zero) return; // mismo fotograma notificado dos veces
        // El primer fotograma avanza como uno de 60 Hz; después, el tiempo real, como mucho 50 ms (si la ventana estuvo ocupada).
        if (_lastFrame != TimeSpan.Zero) PerfLog.Frame((now - _lastFrame).TotalMilliseconds);
        var seconds = _lastFrame == TimeSpan.Zero ? 1 / 60d : Math.Min(0.05, (now - _lastFrame).TotalSeconds);
        _lastFrame = now;
        _position = CoverFlowLayout.Approach(_position, Target, seconds);
        PerfLog.BeginWork();
        Refresh();
        PerfLog.EndWork();
        if (_position == Target) StopAnimation();
    }

    // ===== Materialización de las portadas cercanas

    private void Refresh()
    {
        var (first, last) = CoverFlowLayout.Window(_position, Count, Radius);
        foreach (var (index, slot) in _realized.Where(p => p.Key < first || p.Key > last).ToList())
        {
            _realized.Remove(index);
            Recycle(slot);
        }
        var added = false;
        for (var i = first; i <= last; i++)
        {
            if (_realized.ContainsKey(i)) continue;
            var slot = _pool.Count > 0 ? _pool.Pop() : CreateSlot();
            slot.Index = i;
            slot.Cover.Content = ItemsSource![i];
            slot.Visibility = Visibility.Visible;
            _realized[i] = slot;
            added = true;
        }
        if (added) InvalidateMeasure();
        UpdateSlots();
    }

    private CoverSlot CreateSlot()
    {
        var slot = new CoverSlot(ItemTemplate);
        slot.Resize(_cover, CornerRadius);
        Children.Add(slot);
        return slot;
    }

    private void Recycle(CoverSlot slot)
    {
        // Se conserva el contenido: al reutilizarla con otro elemento la plantilla no se vuelve a crear.
        slot.Visibility = Visibility.Collapsed;
        slot.Index = -1;
        _pool.Push(slot);
    }

    /// <summary>Coloca cada portada materializada según su distancia (fraccionaria) a la posición actual.</summary>
    private void UpdateSlots()
    {
        var radius = Radius;
        var cx = _cover.Width / 2;
        var cy = _cover.Height / 2;
        var focused = IsKeyboardFocused;
        foreach (var (index, slot) in _realized)
        {
            var offset = index - _position;
            var s = CoverFlowLayout.For(offset, radius);
            var m = Matrix.Identity;
            m.Translate(-cx, -cy);
            m.Scale(s.ScaleX, s.Scale);
            m.Skew(0, s.SkewY);
            m.Translate(cx + s.X * _cover.Width, cy);
            slot.Transform.Matrix = m;
            slot.Opacity = s.Opacity;
            slot.IsHitTestVisible = s.Opacity > 0.05;
            slot.Shade.Opacity = s.Shade;
            slot.Shade.Fill = offset < 0 ? ShadeLeft : ShadeRight;
            slot.Ring.Visibility = focused && index == Target && Math.Abs(offset) < 0.5 ? Visibility.Visible : Visibility.Collapsed;
            if (GetZIndex(slot) != s.ZIndex) SetZIndex(slot, s.ZIndex);
        }
    }

    // ===== Diseño: todas las portadas en el hueco central; las transformaciones las desplazan

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? 900 : availableSize.Width;
        var height = double.IsInfinity(availableSize.Height) ? 380 : availableSize.Height;
        var coverWidth = Math.Round(CoverFlowLayout.CoverWidth(width, height, ReflectionRatio));
        var cover = new Size(coverWidth, Math.Round(coverWidth * 1.5));
        if (cover != _cover)
        {
            _cover = cover;
            foreach (var slot in _realized.Values.Concat(_pool)) slot.Resize(_cover, CornerRadius);
        }
        var slotSize = SlotSize;
        foreach (UIElement child in InternalChildren) child.Measure(slotSize);
        return new Size(width, double.IsInfinity(availableSize.Height) ? slotSize.Height + 8 : height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var slotSize = SlotSize;
        var origin = new Point(Math.Round((finalSize.Width - slotSize.Width) / 2), Math.Max(4, Math.Round((finalSize.Height - slotSize.Height) / 2)));
        foreach (UIElement child in InternalChildren) child.Arrange(new Rect(origin, slotSize));
        UpdateSlots();
        return finalSize;
    }

    private Size SlotSize => new(_cover.Width, _cover.Height * (1 + ReflectionRatio) + ReflectionGap);

    private static T Frozen<T>(T value) where T : Freezable
    {
        value.Freeze();
        return value;
    }

    /// <summary>Una portada del carrusel: sombra, portada, oscurecido lateral, aro de foco y reflejo.</summary>
    private sealed class CoverSlot : Canvas
    {
        public int Index = -1;
        public readonly ContentPresenter Cover = new();
        public readonly Rectangle Shade = new() { IsHitTestVisible = false };
        public readonly Rectangle Ring = new() { StrokeThickness = 3, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
        public readonly MatrixTransform Transform = new();
        private readonly Border _shadow = new() { Effect = CoverShadow, IsHitTestVisible = false };
        private readonly Rectangle _reflection = new() { IsHitTestVisible = false, OpacityMask = ReflectionMask, Opacity = 0.55 };

        /// <summary>
        /// Sombra, reflejo y portada se dibujan una vez en un mapa de bits (en la tarjeta gráfica) y la animación solo lo
        /// transforma: ni la sombra difuminada ni el reflejo se recalculan en cada fotograma. Se rehace solo cuando cambia
        /// la portada. El oscurecido y el aro, que sí cambian al moverse, van fuera.
        /// </summary>
        private readonly Canvas _body = new() { CacheMode = new BitmapCache { EnableClearType = false, SnapsToDevicePixels = false } };

        public CoverSlot(DataTemplate? template)
        {
            Cover.ContentTemplate = template;
            _shadow.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
            Ring.SetResourceReference(Shape.StrokeProperty, "AccentHiBrush");
            // Reflejo: la parte de abajo de la portada, volteada y desvaneciéndose hacia abajo.
            _reflection.Fill = new VisualBrush(Cover)
            {
                Stretch = Stretch.Fill,
                ViewboxUnits = BrushMappingMode.RelativeToBoundingBox,
                Viewbox = new Rect(0, 1 - ReflectionRatio, 1, ReflectionRatio),
                RelativeTransform = new ScaleTransform(1, -1, 0.5, 0.5),
            };
            RenderTransform = Transform;
            _body.Children.Add(_shadow);
            _body.Children.Add(_reflection);
            _body.Children.Add(Cover);
            Children.Add(_body);
            Children.Add(Shade);
            Children.Add(Ring);
        }

        public void Resize(Size cover, double radius)
        {
            Width = cover.Width;
            Height = cover.Height * (1 + ReflectionRatio) + ReflectionGap;
            _body.Width = Width;
            _body.Height = Height;
            foreach (var element in new FrameworkElement[] { _shadow, Cover, Shade })
            {
                element.Width = cover.Width;
                element.Height = cover.Height;
            }
            _shadow.CornerRadius = new CornerRadius(radius);
            Cover.Clip = new RectangleGeometry(new Rect(cover), radius, radius);
            Shade.RadiusX = Shade.RadiusY = radius;
            Ring.Width = cover.Width + 8;
            Ring.Height = cover.Height + 8;
            Ring.RadiusX = Ring.RadiusY = radius + 3;
            SetLeft(Ring, -4);
            SetTop(Ring, -4);
            _reflection.Width = cover.Width;
            _reflection.Height = cover.Height * ReflectionRatio;
            SetTop(_reflection, cover.Height + ReflectionGap);
        }
    }
}
