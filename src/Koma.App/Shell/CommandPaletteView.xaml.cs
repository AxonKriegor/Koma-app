using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Koma.App.Shell;

public partial class CommandPaletteView : UserControl
{
    public CommandPaletteView() => InitializeComponent();

    private CommandPaletteViewModel? Vm => DataContext as CommandPaletteViewModel;

    // El foco va al cuadro de búsqueda en cuanto se ve la barra.
    private void OnLoaded(object sender, RoutedEventArgs e) =>
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => Keyboard.Focus(QueryBox));

    private void OnQueryKeyDown(object sender, KeyEventArgs e)
    {
        if (Vm is not { } vm) return;
        switch (e.Key)
        {
            case Key.Down:
                vm.Move(1);
                e.Handled = true;
                break;
            case Key.Up:
                vm.Move(-1);
                e.Handled = true;
                break;
            case Key.Enter:
                vm.RunCommand.Execute(null);
                e.Handled = true;
                break;
        }
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Results.SelectedItem is { } item) Results.ScrollIntoView(item);
    }

    private void OnResultClick(object sender, MouseButtonEventArgs e)
    {
        if (Vm is { } vm && (e.OriginalSource as FrameworkElement)?.DataContext is PaletteItem item) vm.RunCommand.Execute(item);
    }
}
