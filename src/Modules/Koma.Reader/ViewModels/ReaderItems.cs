using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Koma.Reader.ViewModels;

/// <summary>Una página de la vista actual (modo página): su imagen y el tamaño con que se pinta (sin girar).</summary>
public sealed partial class PageView(int position) : ObservableObject
{
    /// <summary>Posición en el cómic (desde 0, ya sin las páginas quitadas).</summary>
    public int Position { get; } = position;

    [ObservableProperty] public partial ImageSource? Image { get; set; }
    [ObservableProperty] public partial double Width { get; set; }
    [ObservableProperty] public partial double Height { get; set; }
    /// <summary>Alto con que se decodificó (para saber si hay que decodificarla más grande al ampliar).</summary>
    public int DecodedHeight { get; set; }
    public bool FullResolution { get; set; }
    [ObservableProperty] public partial string? Error { get; set; }

    public string Label => $"Página {Position + 1}";
}

/// <summary>Una página de la columna de los modos continuo y webtoon. La imagen se carga solo cerca de lo que se ve.</summary>
public sealed partial class StripItem(int position) : ObservableObject
{
    public int Position { get; } = position;

    [ObservableProperty] public partial ImageSource? Image { get; set; }
    [ObservableProperty] public partial double Width { get; set; } = 800;
    [ObservableProperty] public partial double Height { get; set; } = 1140;
    /// <summary>Separación bajo la página (0 en webtoon).</summary>
    [ObservableProperty] public partial double Gap { get; set; }
    public int DecodedHeight { get; set; }
    public bool FullResolution { get; set; }

    /// <summary>Lo que ocupa en la columna (página más separación).</summary>
    public double Slot => Height + Gap;

    partial void OnHeightChanged(double value) => OnPropertyChanged(nameof(Slot));

    partial void OnGapChanged(double value) => OnPropertyChanged(nameof(Slot));

    public string Label => $"Página {Position + 1}";
}

/// <summary>Una miniatura del carrusel de páginas.</summary>
public sealed partial class ThumbItem(int position) : ObservableObject
{
    public int Position { get; } = position;
    public string Label => (Position + 1).ToString(System.Globalization.CultureInfo.CurrentCulture);

    [ObservableProperty] public partial ImageSource? Image { get; set; }
    [ObservableProperty] public partial bool IsCurrent { get; set; }
    [ObservableProperty] public partial bool IsBookmarked { get; set; }
    public bool Requested { get; set; }
}

/// <summary>Un marcador en la ventana de información.</summary>
public sealed record BookmarkItem(int Page)
{
    public string Label => $"Página {Page + 1}";
}

/// <summary>Una acción en la ayuda de atajos, con sus teclas.</summary>
public sealed partial class ShortcutRow(string id, string label, string group) : ObservableObject
{
    public string Id { get; } = id;
    public string Label { get; } = label;
    public string Group { get; } = group;
    [ObservableProperty] public partial string Keys { get; set; } = "";
    [ObservableProperty] public partial bool Capturing { get; set; }
}
