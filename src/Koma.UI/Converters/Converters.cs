using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using Koma.UI.Imaging;

namespace Koma.UI.Converters;

/// <summary>Texto en mayúsculas para rótulos (las fuentes del tema no incluyen versalitas).</summary>
public sealed class UpperCaseConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        (value?.ToString() ?? "").ToUpper(CultureInfo.GetCultureInfo("es-ES"));

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Visible cuando el valor no es null ni una cadena vacía. Con parámetro "invert", al revés.</summary>
public sealed class NotNullToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var hasValue = value is not null && (value is not string s || s.Length > 0);
        if (parameter as string == "invert") hasValue = !hasValue;
        return hasValue ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Visible mientras el valor es null (p. ej. el indicador de carga de una imagen que aún no llegó).</summary>
public sealed class NullToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is null ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Visible si el booleano es falso.</summary>
public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Negación de un booleano (habilitar algo mientras otra cosa no está en marcha).</summary>
public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;
}

/// <summary>
/// Enlaza un RadioButton a un valor: IsChecked es true cuando el valor coincide con el parámetro.
/// Al marcarlo, devuelve el parámetro convertido al tipo de destino.
/// </summary>
public sealed class EqualsConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is not null && parameter is not null && string.Equals(value.ToString(), parameter.ToString(), StringComparison.Ordinal);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not true || parameter is null) return Binding.DoNothing;
        var type = Nullable.GetUnderlyingType(targetType) ?? targetType;
        return type.IsEnum ? Enum.Parse(type, parameter.ToString()!) : System.Convert.ChangeType(parameter, type, culture);
    }
}

/// <summary>Visible si el valor (como texto) es igual al parámetro: «scroll», «page»…</summary>
public sealed class EqualsToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        string.Equals(value?.ToString(), parameter as string, StringComparison.Ordinal) ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>true si todos los valores son iguales (para marcar la opción activa de una lista).</summary>
public sealed class AllEqualConverter : IMultiValueConverter
{
    public object Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture) =>
        values.Length > 1 && values.All(v => Equals(v, values[0]));

    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Devuelve el recurso (p. ej. un pincel) cuya clave es el valor enlazado.</summary>
public sealed class ResourceKeyToBrushConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string key ? Application.Current?.TryFindResource(key) : null;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// Color de un estado («good», «warn», «bad», «info», «accent», «mute»). Con parámetro «soft», el mismo color atenuado
/// para el fondo de una etiqueta.
/// </summary>
public sealed class KindToBrushConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var key = (value as string) switch
        {
            "good" => "GoodBrush", "warn" => "WarnBrush", "bad" => "BadBrush", "info" => "InfoBrush", "accent" => "AccentHiBrush", _ => "MutedBrush",
        };
        if (Application.Current?.TryFindResource(key) is not SolidColorBrush brush) return null;
        if (parameter as string != "soft") return brush;
        var c = brush.Color;
        var soft = new SolidColorBrush(Color.FromArgb(0x26, c.R, c.G, c.B));
        soft.Freeze();
        return soft;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Visible si el número es mayor que cero.</summary>
public sealed class PositiveToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is int n && n > 0 ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>true si el número es mayor que cero (habilitar un botón cuando hay algo marcado).</summary>
public sealed class PositiveToBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is int n && n > 0;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Alto de una portada 2:3 a partir de su ancho.</summary>
public sealed class CoverHeightConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is double w && w > 0 ? w * 1.5 : 240d;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// Imagen a partir de una ruta (la decodifica <see cref="ImageCache.Loader"/>), reducida para la pantalla. El parámetro
/// es el ancho de decodificación (360 por defecto). Comparte la caché con <see cref="Controls.AsyncImage"/>.
/// </summary>
public sealed class PathToImageConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string path || path.Length == 0) return null;
        var width = parameter is string w && int.TryParse(w, out var px) ? px : 360;
        if (ImageCache.TryGet(path, width) is { } cached) return cached;
        var image = ImageCache.Decode(path, width);
        if (image is not null) ImageCache.Add(path, width, image);
        return image;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
