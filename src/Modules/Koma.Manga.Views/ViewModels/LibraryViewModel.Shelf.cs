using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using Koma.UI.Controls;

namespace Koma.Manga.Views.ViewModels;

/// <summary>Un tomo (lomo) de la balda: un trozo de una serie con su número de tomo y sus medidas.</summary>
public sealed record SpineItem(SeriesCardViewModel Series, int Volume, double Width, double Height, double ArtHeight, Thickness Margin)
{
    public string Tip => $"{Series.Title} · tomo {Volume}";
}

/// <summary>
/// Una balda del mueble: laterales, hueco con la
/// luz LED, los lomos y la tabla. La primera lleva el copete y la última el zócalo.
/// </summary>
public sealed record BookshelfRow(IReadOnlyList<SpineItem> Spines, bool IsFirst, bool IsLast, BookcaseLook Look, double Scale)
{
    public double SideWidth => BookcaseLayout.SideWidth;
    public double InteriorHeight => BookcaseLayout.InteriorHeightFor(Scale);
    public double CrownHeight => Math.Round(18 * Scale);
    public double BoardHeight => Math.Round(14 * Scale);
    public double PlinthHeight => Math.Round(22 * Scale);
    public Thickness SpinesMargin => new(BookcaseLayout.InnerPadding, 0, BookcaseLayout.InnerPadding, 0);
    public bool Led => true;
}

public sealed partial class LibraryViewModel
{
    /// <summary>Capítulos por tomo cuando la serie no tiene tomos propios.</summary>
    public const int ChaptersPerVolume = 10;
    public const int MaxVolumesPerSeries = 30;

    public ObservableCollection<BookshelfRow> ShelfRows { get; } = [];

    /// <summary>Ancho útil del estante; lo pone la vista al cambiar de tamaño (el reparto en baldas depende de él).</summary>
    [ObservableProperty]
    public partial double ShelfWidth { get; set; } = 1100;

    /// <summary>Material del mueble («ebano», «nogal», «roble», «blanco»).</summary>
    [ObservableProperty]
    public partial string ShelfMaterial { get; set; } = "ebano";

    partial void OnShelfWidthChanged(double value)
    {
        if (ViewMode == "shelf") RebuildShelf();
    }

    partial void OnShelfMaterialChanged(string value)
    {
        if (ViewMode == "shelf") RebuildShelf();
    }

    /// <summary>
    /// Tomos de una serie en el estante: sus tomos (propios o de la obra) con algún capítulo en disco o, si no tiene tomos,
    /// uno por cada 10 capítulos en disco (al menos uno).
    /// </summary>
    public static int VolumesFor(SeriesCardViewModel card) =>
        Math.Clamp(card.Card.Volumes ?? (int)Math.Ceiling(card.Card.Downloaded / (double)ChaptersPerVolume), 1, MaxVolumesPerSeries);

    /// <summary>Reparte las tarjetas cargadas en baldas (<see cref="BookcaseLayout.Pack"/>).</summary>
    internal void RebuildShelf()
    {
        var scale = BookcaseLayout.ScaleFor(160);
        var look = BookcaseLook.For(ShelfMaterial);
        var byId = Cards.ToDictionary(c => c.Id);
        var inner = Math.Max(200, ShelfWidth - 2 * (BookcaseLayout.SideWidth + BookcaseLayout.InnerPadding));
        var series = Cards.Select(c => new ShelfSeries(c.Id, VolumesFor(c), BookcaseLayout.SpineWidthFor(c.Id, scale))).ToList();
        var packed = BookcaseLayout.Pack(series, inner);

        var rows = new List<BookshelfRow>(packed.Count);
        for (var r = 0; r < packed.Count; r++)
        {
            var spines = new List<SpineItem>();
            for (var s = 0; s < packed[r].Count; s++)
            {
                var segment = packed[r][s];
                var card = byId[segment.Key];
                var width = BookcaseLayout.SpineWidthFor(card.Id, scale);
                var height = BookcaseLayout.SpineHeightFor(card.Id, scale);
                for (var v = 0; v < segment.Count; v++)
                {
                    var left = v == 0 && s > 0 ? BookcaseLayout.SeriesGap : v == 0 ? 0 : BookcaseLayout.SpineGap;
                    spines.Add(new SpineItem(card, segment.FirstVolume + v + 1, width, height, BookcaseLayout.ArtHeightFor(height), new Thickness(left, 0, 0, 0)));
                }
            }
            rows.Add(new BookshelfRow(spines, r == 0, r == packed.Count - 1, look, scale));
        }
        ShelfRows.Clear();
        foreach (var row in rows) ShelfRows.Add(row);
    }
}
