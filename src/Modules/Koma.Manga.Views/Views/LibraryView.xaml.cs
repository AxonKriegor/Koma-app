using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Koma.Manga.Views.ViewModels;
using Koma.UI.Controls;

namespace Koma.Manga.Views.Views;

/// <summary>
/// Mi Biblioteca y Listas. El código de la vista solo pasa al ViewModel el ancho del estante (el reparto en baldas depende
/// de él), abre la serie de un lomo (evento <see cref="BookSpine.OpenRequested"/>), el menú «Más acciones» y lo que se
/// suelta encima (carpetas y cómics, que se copian a la biblioteca).
/// </summary>
public partial class LibraryView : UserControl
{
    public LibraryView()
    {
        InitializeComponent();
        ShelfScroller.SizeChanged += (_, e) =>
        {
            if (DataContext is LibraryViewModel vm && e.NewSize.Width > 0 && Math.Abs(vm.ShelfWidth - e.NewSize.Width) > 24) vm.ShelfWidth = e.NewSize.Width - 24;
        };
    }

    private void OnMoreClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { ContextMenu: { } menu } button)
        {
            menu.PlacementTarget = button;
            menu.Placement = PlacementMode.Bottom;
            menu.DataContext = button.DataContext;
            menu.IsOpen = true;
        }
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) && DataContext is LibraryViewModel { IsReady: false } ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (DataContext is LibraryViewModel { IsReady: false } vm && e.Data.GetData(DataFormats.FileDrop) is string[] paths) _ = vm.AddPathsAsync(paths);
    }

    private void OnSpineOpen(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is BookSpine { DataContext: SpineItem spine } && DataContext is LibraryViewModel vm)
        {
            vm.OpenCommand.Execute(spine.Series);
            e.Handled = true;
        }
    }
}
