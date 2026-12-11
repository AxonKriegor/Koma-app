using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Koma.Server.Views;

namespace Koma.App.Shell;

public partial class ShareScreenView : UserControl
{
    public ShareScreenView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    /// <summary>El PIN no se enlaza (un PasswordBox no lo permite, y así no queda en ninguna propiedad a la vista).</summary>
    private void OnPinChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is ShareScreen screen) screen.Vm.Pin = Pin.Password;
    }

    /// <summary>
    /// El interruptor (con el ratón, el teclado o la accesibilidad): si lo que muestra ya no coincide con el estado del
    /// servidor, se enciende o se apaga. Cuando es el estado el que cambia, el enlace lo pone igual y no se hace nada.
    /// </summary>
    private void OnSwitchChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is not ShareScreen screen || sender is not CheckBox box) return;
        if (box.IsChecked == screen.Vm.IsRunning || !screen.Vm.ToggleCommand.CanExecute(null)) return;
        screen.Vm.ToggleCommand.Execute(null);
    }

    /// <summary>Tras guardarlo, el ViewModel vacía el PIN: se vacía también la caja.</summary>
    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is ShareScreen old) old.Vm.PropertyChanged -= OnVmChanged;
        if (e.NewValue is ShareScreen now) now.Vm.PropertyChanged += OnVmChanged;
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShareScreenViewModel.Pin) && sender is ShareScreenViewModel { Pin.Length: 0 } && Pin.Password.Length > 0)
            Pin.Password = "";
    }
}
