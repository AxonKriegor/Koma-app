namespace Koma.Reader.Layout;

/// <summary>
/// Tamaño y aumento de la lupa, por pasos: de fábrica 350 × 175 px y 2
/// aumentos; agrandar suma 30 px al ancho y 15 al alto mientras no pase del 90 % del área de lectura, achicar los resta
/// mientras el ancho pase de 175 y el alto de 80; el aumento se mueve en pasos de 0,025 del «nivel» (la
/// parte de la página que se ve, la inversa del aumento), entre 0,2 y 0,9: de 5 a 1,11 aumentos.
/// </summary>
public static class LoupeMath
{
    public const double DefaultWidth = 350;
    public const double DefaultHeight = 175;
    public const double DefaultZoom = 2;
    public const double WidthStep = 30;
    public const double HeightStep = 15;
    /// <summary>Por debajo de esto ya no se achica (puede quedar un paso por debajo).</summary>
    public const double ShrinkWidthLimit = 175;
    public const double ShrinkHeightLimit = 80;
    /// <summary>No se agranda más allá de esta parte del área de lectura.</summary>
    public const double MaxRelative = 0.9;
    public const double MinLevel = 0.2;
    public const double MaxLevel = 0.9;
    public const double LevelStep = 0.025;

    /// <summary>Límites de lo que se guarda (los de los pasos, con margen).</summary>
    public const double MinStoredWidth = ShrinkWidthLimit - WidthStep;
    public const double MinStoredHeight = ShrinkHeightLimit - HeightStep;
    public const double MaxStoredSide = 4000;
    public const double MinZoom = 1 / MaxLevel;
    public const double MaxZoom = 1 / MinLevel;

    private static double Level(double zoom) => Math.Round(1 / Math.Clamp(zoom, MinZoom, MaxZoom), 3);

    private static double FromLevel(double level) => Math.Round(1 / Math.Clamp(level, MinLevel, MaxLevel), 3);

    /// <summary>Más aumento (tecla «*», o Mayús + rueda).</summary>
    public static double ZoomIn(double zoom)
    {
        var level = Level(zoom);
        return level > MinLevel + 0.0001 ? FromLevel(level - LevelStep) : FromLevel(level);
    }

    /// <summary>Menos aumento (tecla «_», o Mayús + rueda).</summary>
    public static double ZoomOut(double zoom)
    {
        var level = Level(zoom);
        return level < MaxLevel - 0.0001 ? FromLevel(level + LevelStep) : FromLevel(level);
    }

    public static double GrowWidth(double width, double areaWidth) => width >= areaWidth * MaxRelative ? width : width + WidthStep;

    public static double GrowHeight(double height, double areaHeight) => height >= areaHeight * MaxRelative ? height : height + HeightStep;

    public static double ShrinkWidth(double width) => width <= ShrinkWidthLimit ? width : width - WidthStep;

    public static double ShrinkHeight(double height) => height <= ShrinkHeightLimit ? height : height - HeightStep;
}
