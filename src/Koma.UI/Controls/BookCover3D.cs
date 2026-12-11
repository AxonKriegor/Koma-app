using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Koma.UI.Controls;

/// <summary>
/// Portada de la serie como un tomo físico sobre un pedestal: la cara de la portada, el lomo a la izquierda (con el color
/// de la portada, el título en vertical y el número de tomo, como <see cref="BookSpine"/>) y una sombra. Al pasar el
/// ratón (o con el foco en sus botones) el tomo se eleva un poco y aparecen «Cambiar portada» y «Restaurar». El aspecto
/// está en Themes/Library.xaml; el pedestal y el tomo son objetos «físicos» y no cambian con el tema.
/// </summary>
public class BookCover3D : Control
{
    public static readonly DependencyProperty CoverPathProperty = DependencyProperty.Register(nameof(CoverPath), typeof(string), typeof(BookCover3D),
        new PropertyMetadata(null, (d, _) => ((BookCover3D)d).UpdateColors()));
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(nameof(Title), typeof(string), typeof(BookCover3D),
        new PropertyMetadata("", (d, _) => ((BookCover3D)d).SetValue(DisplayTitlePropertyKey, ((string?)d.GetValue(TitleProperty) ?? "").ToUpper(CultureInfo.GetCultureInfo("es-ES")))));
    public static readonly DependencyProperty VolumeProperty = DependencyProperty.Register(nameof(Volume), typeof(int), typeof(BookCover3D), new PropertyMetadata(1));
    public static readonly DependencyProperty SeriesIdProperty = DependencyProperty.Register(nameof(SeriesId), typeof(int), typeof(BookCover3D),
        new PropertyMetadata(0, (d, _) => ((BookCover3D)d).UpdateColors()));
    public static readonly DependencyProperty IsAdultProperty = DependencyProperty.Register(nameof(IsAdult), typeof(bool), typeof(BookCover3D), new PropertyMetadata(false));
    public static readonly DependencyProperty ChangeCommandProperty = DependencyProperty.Register(nameof(ChangeCommand), typeof(ICommand), typeof(BookCover3D));
    public static readonly DependencyProperty ResetCommandProperty = DependencyProperty.Register(nameof(ResetCommand), typeof(ICommand), typeof(BookCover3D));
    public static readonly DependencyProperty CanResetProperty = DependencyProperty.Register(nameof(CanReset), typeof(bool), typeof(BookCover3D), new PropertyMetadata(false));

    private static readonly DependencyPropertyKey DisplayTitlePropertyKey = DependencyProperty.RegisterReadOnly(nameof(DisplayTitle), typeof(string), typeof(BookCover3D),
        new PropertyMetadata(""));
    public static readonly DependencyProperty DisplayTitleProperty = DisplayTitlePropertyKey.DependencyProperty;
    private static readonly DependencyPropertyKey SpineBrushPropertyKey = DependencyProperty.RegisterReadOnly(nameof(SpineBrush), typeof(Brush), typeof(BookCover3D),
        new PropertyMetadata(null));
    public static readonly DependencyProperty SpineBrushProperty = SpineBrushPropertyKey.DependencyProperty;
    private static readonly DependencyPropertyKey SpineTextBrushPropertyKey = DependencyProperty.RegisterReadOnly(nameof(SpineTextBrush), typeof(Brush), typeof(BookCover3D),
        new PropertyMetadata(Brushes.White));
    public static readonly DependencyProperty SpineTextBrushProperty = SpineTextBrushPropertyKey.DependencyProperty;

    /// <summary>Portada en el disco (también da el color del lomo).</summary>
    public string? CoverPath { get => (string?)GetValue(CoverPathProperty); set => SetValue(CoverPathProperty, value); }
    public string Title { get => (string)GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public int Volume { get => (int)GetValue(VolumeProperty); set => SetValue(VolumeProperty, value); }
    /// <summary>Para el color neutro mientras no hay portada.</summary>
    public int SeriesId { get => (int)GetValue(SeriesIdProperty); set => SetValue(SeriesIdProperty, value); }
    /// <summary>+18: la portada se difumina (recurso AdultCoverEffect).</summary>
    public bool IsAdult { get => (bool)GetValue(IsAdultProperty); set => SetValue(IsAdultProperty, value); }
    public ICommand? ChangeCommand { get => (ICommand?)GetValue(ChangeCommandProperty); set => SetValue(ChangeCommandProperty, value); }
    public ICommand? ResetCommand { get => (ICommand?)GetValue(ResetCommandProperty); set => SetValue(ResetCommandProperty, value); }
    /// <summary>La serie tiene una portada elegida por el usuario: se puede restaurar la original.</summary>
    public bool CanReset { get => (bool)GetValue(CanResetProperty); set => SetValue(CanResetProperty, value); }

    public string DisplayTitle => (string)GetValue(DisplayTitleProperty);
    public Brush? SpineBrush => (Brush?)GetValue(SpineBrushProperty);
    public Brush SpineTextBrush => (Brush)GetValue(SpineTextBrushProperty);

    private readonly TranslateTransform _lift = new();
    private readonly ScaleTransform _contactScale = new();
    private UIElement? _contact;
    private bool _lifted;

    public BookCover3D() => UpdateColors();

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_Book") is UIElement book) book.RenderTransform = _lift;
        _contact = GetTemplateChild("PART_Contact") as UIElement;
        if (_contact is not null)
        {
            _contact.RenderTransformOrigin = new Point(0.5, 0.5);
            _contact.RenderTransform = _contactScale;
        }
    }

    private void UpdateColors()
    {
        var path = CoverPath;
        Apply(string.IsNullOrEmpty(path) ? null : SpineArt.TryGet(path));
        if (!string.IsNullOrEmpty(path) && SpineArt.TryGet(path) is null) _ = LoadAsync(path);
    }

    private async Task LoadAsync(string path)
    {
        var info = await SpineArt.GetAsync(path);
        if (CoverPath == path) Apply(info);
    }

    private void Apply(SpineArtInfo? info)
    {
        var colors = info?.Colors ?? BookcaseLayout.Readable(BookcaseLayout.NeutralFor(SeriesId));
        SetValue(SpineBrushPropertyKey, Frozen(new SolidColorBrush(colors.Background)));
        SetValue(SpineTextBrushPropertyKey, Frozen(new SolidColorBrush(colors.Title)));
    }

    private static Brush Frozen(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }

    // ===== Elevar el tomo (ratón o foco en sus botones). Solo transformaciones de render.

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        Lift(true);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (!IsKeyboardFocusWithin) Lift(false);
    }

    protected override void OnIsKeyboardFocusWithinChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnIsKeyboardFocusWithinChanged(e);
        Lift(IsKeyboardFocusWithin || IsMouseOver);
    }

    private void Lift(bool up)
    {
        if (up == _lifted) return;
        _lifted = up;
        var duration = TimeSpan.FromMilliseconds(up ? 200 : 260);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        _lift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(up ? -10 : 0, duration) { EasingFunction = ease }, HandoffBehavior.SnapshotAndReplace);
        _contactScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(up ? 0.86 : 1, duration) { EasingFunction = ease }, HandoffBehavior.SnapshotAndReplace);
        _contact?.BeginAnimation(OpacityProperty, new DoubleAnimation(up ? 0.6 : 1, duration) { EasingFunction = ease }, HandoffBehavior.SnapshotAndReplace);
    }
}
