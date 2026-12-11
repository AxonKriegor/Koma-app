using System.ComponentModel;
using System.Windows;
using Koma.Compressor.Views.ViewModels;

namespace Koma.Compressor.Views.Views;

/// <summary>Pantalla Comprimir. Lo de la vista: soltar carpetas y archivos encima y acomodar las columnas según el ancho.</summary>
public partial class CompressView
{
    private CompressViewModel? _vm;

    public CompressView()
    {
        InitializeComponent();
        // El ViewModel vive entre navegaciones y la vista no: se suelta al descargarla.
        DataContextChanged += (_, _) => Watch(DataContext as CompressViewModel);
        Loaded += (_, _) => Watch(DataContext as CompressViewModel);
        Unloaded += (_, _) => Watch(null);
        CompressGrid.SizeChanged += (_, _) => UpdateColumns();
    }

    private void Watch(CompressViewModel? vm)
    {
        if (_vm is not null) _vm.PropertyChanged -= OnViewModelChanged;
        _vm = vm;
        if (_vm is not null) _vm.PropertyChanged += OnViewModelChanged;
        UpdateColumns();
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Abierto a mano con el botón: se ve aunque haya poco ancho.
        if (e.PropertyName == nameof(CompressViewModel.LiveOpen)) _liveAsked = _vm?.LiveOpen == true;
        if (e.PropertyName is nameof(CompressViewModel.LiveOpen) or nameof(CompressViewModel.Busy)) UpdateColumns();
    }

    private bool _liveAsked;

    /// <summary>
    /// Columnas: lista, opciones y «En vivo». Si no entran las tres, el panel en vivo ocupa el lugar de las opciones solo
    /// mientras comprime (entonces no se pueden cambiar igual) o si se abrió con el botón; si no, se ven las opciones.
    /// </summary>
    private void UpdateColumns()
    {
        var narrow = CompressGrid.ActualWidth is > 0 and < 1180;
        var live = _vm?.LiveOpen == true && (!narrow || _vm.Busy || _liveAsked);
        LiveColumn.Width = new GridLength(live ? 360 : 0);
        LivePanel.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        var options = !(live && narrow);
        OptionsColumn.Width = new GridLength(options ? 300 : 0);
        OptionsPanel.Visibility = options ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>«En vivo»: si ya estaba abierto pero oculto por falta de ancho, se muestra; si no, se abre o se cierra.</summary>
    private void OnLiveButton(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        if (_vm.LiveOpen && LivePanel.Visibility != Visibility.Visible)
        {
            _liveAsked = true;
            UpdateColumns();
        }
        else
        {
            _vm.ToggleLiveCommand.Execute(null);
        }
    }

    /// <summary>«Revisar» lleva a su pantalla: al volver, la pestaña marcada es otra vez «Comprimir».</summary>
    private void OnReviewTab(object sender, RoutedEventArgs e) => CompressTab.IsChecked = true;

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (DataContext is not CompressViewModel vm || e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        e.Handled = true;
        await vm.AddPathsAsync(paths);
    }
}
