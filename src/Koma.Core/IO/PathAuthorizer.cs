namespace Koma.Core.IO;

/// <summary>
/// Reglas de rutas de la biblioteca: solo carpetas concretas de unidades locales, en forma canónica,
/// sin solaparse entre sí, y ningún archivo fuera de ellas.
/// </summary>
public static class PathAuthorizer
{
    /// <summary>Devuelve la ruta absoluta canónica (sin «..», sin barra final) o lanza un error explicativo.</summary>
    /// <exception cref="ValidationException">La ruta no se puede autorizar; el mensaje se puede mostrar tal cual.</exception>
    public static string Canonicalize(string? input)
    {
        var path = (input ?? "").Trim().Trim('"').Replace('/', '\\');
        if (path.Length == 0)
            throw new ValidationException("Indica una carpeta.");
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new ValidationException("Las carpetas de red (\\\\servidor\\…) no se admiten en esta versión. Usa una unidad local o conectada con letra.");
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\')
            throw new ValidationException(@"Indica una ruta completa con letra de unidad, por ejemplo D:\Series.");
        if (path.AsSpan(2).IndexOfAny(Path.GetInvalidPathChars()) >= 0 || path.AsSpan(2).IndexOfAny("*?\"<>|") >= 0)
            throw new ValidationException("La ruta contiene caracteres no válidos en Windows.");

        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ValidationException("La ruta no es válida.");
        }

        full = full.TrimEnd('\\');
        if (full.Length <= 2)
            throw new ValidationException("No se puede autorizar una unidad completa. Elige una carpeta concreta, por ejemplo D:\\Series.");
        return char.ToUpperInvariant(full[0]) + full[1..];
    }

    /// <summary>
    /// true si <paramref name="path"/> está dentro de la carpeta <paramref name="root"/> (sin salir con «..»). La raíz
    /// misma no cuenta. Es la única comprobación de este tipo en Koma.
    /// </summary>
    public static bool IsInside(string root, string path)
    {
        string full, prefix;
        try
        {
            full = Path.GetFullPath(path);
            prefix = Path.GetFullPath(root).TrimEnd('\\', '/') + "\\";
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        return full.Length > prefix.Length && full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Mensaje de error si la carpeta coincide con otra autorizada, está dentro de ella o la contiene.</summary>
    public static string? FindOverlap(string candidate, IEnumerable<string> existing)
    {
        foreach (var other in existing)
        {
            if (string.Equals(candidate, other, StringComparison.OrdinalIgnoreCase))
                return "Esa carpeta ya está autorizada.";
            if (IsInside(other, candidate))
                return $"Ya está incluida dentro de {other}.";
            if (IsInside(candidate, other))
                return $"Contiene una carpeta ya autorizada ({other}). Quítala primero para no escanear dos veces los mismos archivos.";
        }
        return null;
    }
}
