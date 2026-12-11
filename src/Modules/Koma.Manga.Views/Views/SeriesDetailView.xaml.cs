using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Koma.Manga.Views.Views;

/// <summary>Ficha de la serie. El código de la vista solo abre el menú «⋯» con un clic normal.</summary>
public partial class SeriesDetailView : UserControl
{
    public SeriesDetailView() => InitializeComponent();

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
}
