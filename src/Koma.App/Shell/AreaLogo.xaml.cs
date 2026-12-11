using System.Windows;

namespace Koma.App.Shell;

/// <summary>El símbolo de Koma en el color de un área del menú (Leer, Ver o Taller).</summary>
public partial class AreaLogo
{
    public static readonly DependencyProperty AreaProperty = DependencyProperty.Register(nameof(Area), typeof(string), typeof(AreaLogo),
        new PropertyMetadata(null, (d, _) => ((AreaLogo)d).Light()));

    public AreaLogo()
    {
        InitializeComponent();
        Light();
    }

    /// <summary>«Leer», «Ver» o «Taller».</summary>
    public string? Area
    {
        get => (string?)GetValue(AreaProperty);
        set => SetValue(AreaProperty, value);
    }

    // Solo la viñeta del área va encendida.
    private void Light()
    {
        Ver.Opacity = Area == "Ver" ? 1 : 0.25;
        Leer.Opacity = Area == "Leer" ? 1 : 0.25;
        Taller.Opacity = Area == "Taller" ? 1 : 0.25;
    }
}
