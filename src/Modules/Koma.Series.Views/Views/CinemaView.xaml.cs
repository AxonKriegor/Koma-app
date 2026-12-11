using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using Koma.Series.Views.ViewModels;
using Koma.UI.Controls;
using Koma.UI.Imaging;

namespace Koma.Series.Views.Views;

/// <summary>
/// Modo cine. El foco lo decide <see cref="CinemaViewModel"/> (flechas, Enter, Esc): esta vista solo lo traslada al botón
/// que corresponde, anima las tarjetas y carga el fondo de la portada.
/// </summary>
public partial class CinemaView : UserControl
{
    private const double CardScale = 1.08;
    private CinemaViewModel? _vm;
    private bool _syncing;
    private string? _heroImagePath;

    /// <summary>La imagen de la portada, para las miniaturas de los episodios.</summary>
    public static readonly DependencyProperty TileImageProperty =
        DependencyProperty.Register(nameof(TileImage), typeof(ImageSource), typeof(CinemaView));

    public ImageSource? TileImage
    {
        get => (ImageSource?)GetValue(TileImageProperty);
        set => SetValue(TileImageProperty, value);
    }

    public CinemaView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Attach(DataContext as CinemaViewModel);
        PreviewKeyDown += OnKey;
        PreviewTextInput += OnText;
        SizeChanged += (_, _) => HeroArea.Height = Math.Max(400, ActualHeight * 0.64);
        Loaded += (_, _) => Dispatcher.BeginInvoke(ApplyFocus, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void Attach(CinemaViewModel? vm)
    {
        if (_vm is not null) _vm.PropertyChanged -= OnVmChanged;
        _vm = vm;
        if (vm is null) return;
        vm.PropertyChanged += OnVmChanged;
        UpdateHeroImage();
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(CinemaViewModel.FocusRow) or nameof(CinemaViewModel.FocusColumn):
                if (!_syncing) Dispatcher.BeginInvoke(ApplyFocus, System.Windows.Threading.DispatcherPriority.Input);
                break;
            case nameof(CinemaViewModel.Hero) or nameof(CinemaViewModel.HeroBackdropPath):
                UpdateHeroImage();
                break;
            case nameof(CinemaViewModel.FocusedEpisode):
                Dispatcher.BeginInvoke(ShowFocusedEpisode, System.Windows.Threading.DispatcherPriority.Loaded);
                break;
            // Al cerrar los episodios el foco vuelve a la portada.
            case nameof(CinemaViewModel.ShowingEpisodes) when _vm is { ShowingEpisodes: false }:
            case nameof(CinemaViewModel.IsBusy) when _vm is { IsBusy: false }:
            // De vuelta del vídeo al menú: el foco vuelve a donde estaba.
            case nameof(CinemaViewModel.IsWatching) when _vm is { IsWatching: false }:
                Dispatcher.BeginInvoke(ApplyFocus, System.Windows.Threading.DispatcherPriority.Loaded);
                break;
        }
    }

    // ===================== Teclado =====================

    private void OnKey(object sender, KeyEventArgs e)
    {
        // Mirando un vídeo, el teclado es del reproductor.
        if (_vm is not { } vm || vm.IsWatching) return;
        if (vm.ShowingEpisodes)
        {
            switch (e.Key)
            {
                case Key.Left: vm.MoveEpisode(-1, 0, EpisodeColumns); break;
                case Key.Right: vm.MoveEpisode(1, 0, EpisodeColumns); break;
                case Key.Up: vm.MoveEpisode(0, -1, EpisodeColumns); break;
                case Key.Down: vm.MoveEpisode(0, 1, EpisodeColumns); break;
                case Key.Enter or Key.Space: vm.PlayFocusedEpisodeCommand.Execute(null); break;
                case Key.Escape or Key.Back: vm.ExitCommand.Execute(null); break;
                default: return;
            }
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Back)
        {
            e.Handled = vm.Backspace();
            return;
        }
        // Buscando, el espacio separa palabras (no pulsa la tarjeta enfocada).
        if (e.Key == Key.Space && vm.IsSearching)
        {
            e.Handled = vm.Type(" ");
            return;
        }
        switch (e.Key)
        {
            case Key.Left: vm.Move(-1, 0); break;
            case Key.Right: vm.Move(1, 0); break;
            case Key.Up: vm.Move(0, -1); break;
            case Key.Down: vm.Move(0, 1); break;
            case Key.Enter or Key.Space: vm.ActivateCommand.Execute(null); break;
            case Key.Escape: vm.ExitCommand.Execute(null); break;
            default: return;
        }
        e.Handled = true;
    }

    /// <summary>Lo que se escribe en las filas va a la búsqueda (el espacio va por la tecla: sin búsqueda, es como Enter).</summary>
    private void OnText(object sender, TextCompositionEventArgs e)
    {
        if (e.Text == " ") return; // lo atiende la tecla (arriba)
        if (_vm is { } vm && vm.Type(e.Text)) e.Handled = true;
    }

    /// <summary>Lleva el foco de teclado al botón que marca el ViewModel (y desplaza la fila si hace falta).</summary>
    private void ApplyFocus()
    {
        if (_vm is not { } vm || !IsLoaded) return;
        _syncing = true;
        try
        {
            if (vm.FocusRow == CinemaViewModel.HeroRow)
            {
                (vm.FocusColumn switch
                {
                    CinemaViewModel.EpisodesButton => EpisodesButton,
                    CinemaViewModel.DetailButton => DetailButton,
                    _ => PlayButton,
                }).Focus();
                Page.ScrollToTop();
                return;
            }
            if (RowList.ItemContainerGenerator.ContainerFromIndex(vm.FocusRow) is not FrameworkElement row) return;
            if (FindChild<ItemsControl>(row, "Cards") is not { } cards) return;
            if (FindChild<VirtualizingStackPanel>(cards, null) is { } panel) panel.BringIndexIntoViewPublic(vm.FocusColumn);
            cards.UpdateLayout();
            if (cards.ItemContainerGenerator.ContainerFromIndex(vm.FocusColumn) is FrameworkElement container
                && FindChild<Button>(container, null) is { } card)
            {
                card.Focus();
                card.BringIntoView(new Rect(-8, -20, card.ActualWidth + 16, card.ActualHeight + 40));
            }
        }
        finally
        {
            _syncing = false;
        }
    }

    // ===================== Ratón =====================

    /// <summary>Foco de teclado o clic en una tarjeta: el ViewModel pasa a esa tarjeta (y la portada la sigue).</summary>
    private void OnCardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        var button = (Button)sender;
        Animate(button);
        if (_syncing || _vm is not { } vm || button.DataContext is not CinemaCard card) return;
        // La misma serie puede estar en varias filas: vale la fila en la que está este botón.
        for (var r = 0; r < vm.Rows.Count; r++)
        {
            var c = IndexOf(vm.Rows[r].Items, card);
            if (c < 0 || !IsInRow(button, vm.Rows[r])) continue;
            _syncing = true;
            try { vm.FocusAt(r, c); }
            finally { _syncing = false; }
            return;
        }
    }

    private void OnCardHover(object sender, RoutedEventArgs e) => Animate((Button)sender);

    /// <summary>Ancho de una tarjeta de episodio (más su margen: <see cref="EpisodeSlot"/>).</summary>
    public const double EpisodeWidth = 266;
    private const double EpisodeSlot = EpisodeWidth + 16;

    /// <summary>Episodios por fila de la cuadrícula, según el ancho de la pantalla.</summary>
    private int EpisodeColumns => Math.Max(1, (int)(EpisodeList.ActualWidth / EpisodeSlot));

    private void OnEpisodeHover(object sender, MouseEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is CinemaEpisode episode) _vm?.FocusEpisode(episode);
    }

    /// <summary>El episodio marcado con las flechas queda a la vista (sin saltar si ya se ve).</summary>
    private void ShowFocusedEpisode()
    {
        if (_vm?.FocusedEpisode is not { } episode || !_vm.ShowingEpisodes) return;
        EpisodeList.UpdateLayout();
        if (EpisodeList.ItemContainerGenerator.ContainerFromItem(episode) is FrameworkElement row)
            row.BringIntoView(new Rect(0, -16, row.ActualWidth, row.ActualHeight + 32));
    }

    private void OnHeroFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_syncing || _vm is not { } vm) return;
        _syncing = true;
        var column = sender == DetailButton ? CinemaViewModel.DetailButton
            : sender == EpisodesButton ? CinemaViewModel.EpisodesButton : CinemaViewModel.PlayButton;
        try { vm.FocusAt(CinemaViewModel.HeroRow, column); }
        finally { _syncing = false; }
    }

    private static void Animate(Button card)
    {
        if (card.RenderTransform is not ScaleTransform scale || scale.IsFrozen)
        {
            scale = new ScaleTransform();
            card.RenderTransform = scale;
        }
        var target = card.IsKeyboardFocused || card.IsMouseOver ? CardScale : 1.0;
        var animation = new DoubleAnimation(target, TimeSpan.FromMilliseconds(140)) { EasingFunction = new QuadraticEase() };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, animation);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, animation);
        Panel.SetZIndex(ItemsControl.ContainerFromElement(null, card) as UIElement ?? card, target > 1 ? 1 : 0);
    }

    /// <summary>La rueda desplaza la página; con Mayúsculas, la fila hacia el lado.</summary>
    private void OnRowWheel(object sender, MouseWheelEventArgs e)
    {
        var row = (ScrollViewer)sender;
        e.Handled = true;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) row.ScrollToHorizontalOffset(row.HorizontalOffset - e.Delta);
        else Page.ScrollToVerticalOffset(Page.VerticalOffset - e.Delta);
    }

    private void OnRowLeft(object sender, RoutedEventArgs e) => ScrollRow(sender, -1);

    private void OnRowRight(object sender, RoutedEventArgs e) => ScrollRow(sender, 1);

    private static void ScrollRow(object sender, int direction)
    {
        if (((FrameworkElement)sender).Parent is not Grid grid || FindChild<ScrollViewer>(grid, null) is not { } scroll) return;
        scroll.ScrollToHorizontalOffset(scroll.HorizontalOffset + direction * Math.Max(200, scroll.ViewportWidth * 0.85));
    }

    // ===================== Fondo de la portada =====================

    /// <summary>El fondo de la serie si lo hay; si no, su carátula ampliada y difuminada; si tampoco, su color.</summary>
    private async void UpdateHeroImage()
    {
        var hero = _vm?.Hero;
        var backdrop = _vm?.HeroBackdropPath;
        var path = backdrop ?? hero?.PosterPath;
        HeroTint.Fill = hero is null ? null : new RadialGradientBrush(Poster.AccentFor(hero.Title), Colors.Transparent)
        {
            Center = new Point(0.75, 0.35), GradientOrigin = new Point(0.75, 0.35), RadiusX = 0.7, RadiusY = 0.9,
        };
        if (path == _heroImagePath) return;
        _heroImagePath = path;
        if (path is null)
        {
            HeroImage.Source = TileImage = null;
            return;
        }
        var image = await ImageCache.LoadAsync(path, backdrop is not null ? 1600 : Poster.DecodeWidth);
        if (_heroImagePath != path) return; // mientras tanto se enfocó otra serie
        HeroImage.Source = TileImage = image;
        HeroImage.Effect = backdrop is null ? new BlurEffect { Radius = 46, KernelType = KernelType.Gaussian } : null;
        HeroImage.HorizontalAlignment = backdrop is null ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
        HeroImage.BeginAnimation(OpacityProperty, new DoubleAnimation(0, backdrop is null ? 0.5 : 0.92, TimeSpan.FromMilliseconds(260)));
    }

    // ===================== Árbol visual =====================

    private static bool IsInRow(DependencyObject element, CinemaRow row)
    {
        for (var d = element; d is not null; d = VisualTreeHelper.GetParent(d))
            if (d is ItemsControl { Name: "Cards" } cards) return ReferenceEquals(cards.ItemsSource, row.Items);
        return false;
    }

    private static int IndexOf(IReadOnlyList<CinemaCard> items, CinemaCard card)
    {
        for (var i = 0; i < items.Count; i++) if (ReferenceEquals(items[i], card)) return i;
        return -1;
    }

    private static T? FindChild<T>(DependencyObject parent, string? name) where T : FrameworkElement
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match && (name is null || match.Name == name)) return match;
            if (FindChild<T>(child, name) is { } found) return found;
        }
        return null;
    }
}
