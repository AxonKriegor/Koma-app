using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Koma.Compressor.Views.ViewModels;

namespace Koma.Compressor.Views.Views;

/// <summary>
/// Editor de CBZ. La vista solo sincroniza la selección de las dos listas (tira y cuadrícula) con el ViewModel, y aplica
/// los nombres escritos con Intro.
/// </summary>
public partial class EditorView
{
    private EditorViewModel? _vm;
    private bool _restoring;

    public EditorView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) =>
        {
            if (_vm is not null) _vm.SelectionRestored -= Restore;
            _vm = e.NewValue as EditorViewModel;
            if (_vm is not null) _vm.SelectionRestored += Restore;
        };
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_restoring || _vm is null || sender is not ListBox list) return;
        var current = e.AddedItems.Count > 0 ? e.AddedItems[e.AddedItems.Count - 1] as EntryItem : list.SelectedItem as EntryItem;
        _vm.SetSelection(list.SelectedItems.OfType<EntryItem>(), current);
    }

    /// <summary>Lo visto cambió de orden: vuelve a marcar lo que estaba elegido (en las dos listas).</summary>
    private void Restore(IReadOnlyList<EntryItem> items)
    {
        _restoring = true;
        try
        {
            foreach (var list in new[] { Strip, PageGrid })
            {
                list.SelectedItems.Clear();
                foreach (var i in items) list.SelectedItems.Add(i);
                if (items.Count > 0) list.ScrollIntoView(items[^1]);
            }
        }
        finally
        {
            _restoring = false;
        }
        _vm?.SetSelection(items, items.Count > 0 ? items[^1] : null);
    }

    private void OnGridDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (PageGrid.SelectedItem is EntryItem item) _vm?.OpenEntryCommand.Execute(item);
    }

    private void OnRenameKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || _vm is null) return;
        e.Handled = true;
        _vm.RenameCommand.Execute(null);
    }

    private async void OnChapterKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || _vm is null || sender is not TextBox { Tag: ChapterItem chapter } box) return;
        e.Handled = true;
        if (!await _vm.RenameChapterAsync(chapter, box.Text)) box.Text = chapter.Name;
    }

    private void OnChapterLostFocus(object sender, RoutedEventArgs e)
    {
        // Sin Intro no se cambia nada: vuelve el nombre que tiene.
        if (sender is TextBox { Tag: ChapterItem chapter } box) box.Text = chapter.Name;
    }
}
