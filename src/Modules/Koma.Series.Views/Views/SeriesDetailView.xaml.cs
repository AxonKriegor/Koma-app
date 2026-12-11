using System.Windows;
using System.Windows.Controls;
using Koma.Series.Views.ViewModels;

namespace Koma.Series.Views.Views;

/// <summary>Ficha de una serie. Todo el comportamiento está en <see cref="ViewModels.SeriesDetailViewModel"/>; aquí solo se recibe la imagen soltada sobre la carátula.</summary>
public partial class SeriesDetailView : UserControl
{
    public SeriesDetailView() => InitializeComponent();

    private static string? DroppedImage(DragEventArgs e) =>
        e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } files
        && SeriesDetailViewModel.PosterExtensions.Contains(System.IO.Path.GetExtension(files[0])) ? files[0] : null;

    private void OnPosterDrag(object sender, DragEventArgs e)
    {
        e.Effects = DroppedImage(e) is not null ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnPosterDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (DroppedImage(e) is { } file && DataContext is SeriesDetailViewModel vm) await vm.SetPosterFromFileAsync(file);
    }
}
