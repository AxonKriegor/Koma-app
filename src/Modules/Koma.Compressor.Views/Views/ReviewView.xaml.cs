using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Koma.Compressor.Views.ViewModels;

namespace Koma.Compressor.Views.Views;

/// <summary>
/// Revisar. Elegir otro CBZ pasa por el ViewModel (que pregunta si el abierto tiene cambios): si el usuario se queda, la
/// lista vuelve a marcar el que estaba. La lista va en carpetas desplegables (carpeta de primer nivel y subcarpeta); las
/// que el usuario cierra quedan anotadas en <see cref="ReviewViewModel.CollapsedFolders"/> y siguen cerradas al releer, y
/// la carpeta del CBZ elegido se abre sola.
/// </summary>
public partial class ReviewView
{
    private bool _reverting;
    private ReviewViewModel? _vm;
    private readonly List<Expander> _folders = [];

    public ReviewView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (_vm is not null) _vm.PropertyChanged -= OnVmChanged;
            _vm = e.NewValue as ReviewViewModel;
            if (_vm is not null) _vm.PropertyChanged += OnVmChanged;
        };
    }

    /// <summary>La carpeta de un desplegable («Naruto» o «Prison School\Volumen 27»), sacada de un CBZ que contiene.</summary>
    private static string? KeyOf(Expander e)
    {
        if (e.DataContext is not CollectionViewGroup group || FirstFile(group) is not { } file) return null;
        // El primer nivel contiene subgrupos (uno sin nombre para los CBZ que están directo en él); la subcarpeta, los CBZ.
        return group.Items.FirstOrDefault() is CollectionViewGroup ? file.TopFolder : file.Folder;
    }

    private static ReviewFile? FirstFile(CollectionViewGroup group) =>
        group.Items.FirstOrDefault() switch
        {
            ReviewFile f => f,
            CollectionViewGroup sub => FirstFile(sub),
            _ => null,
        };

    private void OnFolderLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Expander expander) return;
        if (!_folders.Contains(expander)) _folders.Add(expander);
        if (_vm is not null && KeyOf(expander) is { } key) expander.IsExpanded = !_vm.CollapsedFolders.Contains(key) || Holds(key, _vm.Selected);
    }

    private void OnFolderUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is Expander expander) _folders.Remove(expander);
    }

    private void OnFolderToggled(object sender, RoutedEventArgs e)
    {
        if (sender is not Expander expander || !expander.IsLoaded || _vm is null || KeyOf(expander) is not { } key) return;
        if (expander.IsExpanded) _vm.CollapsedFolders.Remove(key);
        else _vm.CollapsedFolders.Add(key);
        e.Handled = true;
    }

    private static bool Holds(string key, ReviewFile? file) =>
        file is not null && (string.Equals(file.Folder, key, StringComparison.OrdinalIgnoreCase) || string.Equals(file.TopFolder, key, StringComparison.OrdinalIgnoreCase));

    private void OnExpandAll(object sender, RoutedEventArgs e) => SetAll(true);

    private void OnCollapseAll(object sender, RoutedEventArgs e) => SetAll(false);

    private void SetAll(bool expanded)
    {
        foreach (var f in _folders.ToList()) f.IsExpanded = expanded;
        if (_vm is null) return;
        _vm.CollapsedFolders.Clear();
        if (!expanded)
            foreach (var file in _vm.Files.Where(f => f.Folder.Length > 0))
            {
                _vm.CollapsedFolders.Add(file.TopFolder);
                if (file.SubFolder.Length > 0) _vm.CollapsedFolders.Add(file.Folder);
            }
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ReviewViewModel.Selected) || _vm is null || ReferenceEquals(List.SelectedItem, _vm.Selected)) return;
        if (_vm.Selected is { } selected)
        {
            // Anterior y Siguiente pueden entrar en una carpeta cerrada: se abre.
            _vm.CollapsedFolders.Remove(selected.TopFolder);
            _vm.CollapsedFolders.Remove(selected.Folder);
            foreach (var f in _folders.Where(f => KeyOf(f) is { } key && Holds(key, selected))) f.IsExpanded = true;
        }
        _reverting = true;
        List.SelectedItem = _vm.Selected;
        _reverting = false;
        if (_vm.Selected is not null) List.ScrollIntoView(_vm.Selected);
    }

    private async void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_reverting || _vm is null || List.SelectedItem is not ReviewFile file || ReferenceEquals(file, _vm.Selected)) return;
        if (await _vm.SelectAsync(file)) return;
        _reverting = true;
        List.SelectedItem = _vm.Selected; // se quedó en el que tenía cambios
        _reverting = false;
    }

    private void OnNameKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || _vm is null) return;
        e.Handled = true;
        _vm.RenameCbzCommand.Execute(null);
    }
}

/// <summary>«12 CBZ»: los CBZ de una carpeta de la lista, también los de sus subcarpetas.</summary>
public sealed class FolderCountConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object? parameter, CultureInfo culture) =>
        values.FirstOrDefault() is CollectionViewGroup group ? Count(group) + " CBZ" : "";

    private static int Count(CollectionViewGroup group) => group.Items.Sum(i => i is CollectionViewGroup sub ? Count(sub) : 1);

    public object[] ConvertBack(object value, Type[] targetTypes, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
