using System.Text.Json.Serialization;

namespace Koma.Hosting.Paths;

/// <summary>Categorías de rutas de contenido (D-11, tabla de datos.md). El ajuste es <c>paths.&lt;categoría&gt;</c>.</summary>
public static class PathCategory
{
    public const string Manga = "manga";
    public const string MangaReady = "mangaReady";
    public const string Work = "work";
    public const string Video = "video";
    public const string CompressorReview = "compressorReview";
    public const string CompressorDone = "compressorDone";
    public const string Exports = "exports";
    public const string Backups = "backups";
    public const string Cache = "cache";

    public static IReadOnlyList<string> All { get; } =
        [Manga, MangaReady, Work, Video, CompressorReview, CompressorDone, Exports, Backups, Cache];

    /// <summary>Las que admiten carpetas adicionales (la biblioteca actual en otro disco).</summary>
    public static IReadOnlyList<string> MultiFolder { get; } = [Manga, Video];

    public static bool IsKnown(string category) => All.Contains(category, StringComparer.Ordinal);

    public static bool AllowsExtra(string category) => MultiFolder.Contains(category, StringComparer.Ordinal);

    public static string SettingKey(string category) => "paths." + category;

    /// <summary>Nombre para mostrar (Ajustes › Rutas).</summary>
    public static string DisplayName(string category) => category switch
    {
        Manga => "Biblioteca de manga",
        MangaReady => "Listas (terminados)",
        Work => "Descargas en curso",
        Video => "Series / video",
        CompressorReview => "Compresor: Por revisar",
        CompressorDone => "Compresor: Listos",
        Exports => "Exportaciones",
        Backups => "Copias de seguridad",
        Cache => "Caché",
        _ => category,
    };
}

/// <summary>
/// Lo que eligió el usuario en Ajustes › Rutas. Solo guarda lo que difiere de los valores por defecto: una categoría
/// sin ruta propia hereda de la raíz (o de la carpeta de datos, para copias y caché), así que mover la raíz arrastra
/// todas las que no se tocaron. Se resuelve con <see cref="PathResolver"/> y se valida con <see cref="PathValidator"/>.
/// </summary>
public sealed class PathSettings
{
    /// <summary>Raíz propia; null = <c>%USERPROFILE%\Documents\Koma</c>.</summary>
    [JsonPropertyName("root")]
    public string? Root { get; set; }

    /// <summary>Rutas propias por categoría.</summary>
    [JsonPropertyName("custom")]
    public Dictionary<string, string> Custom { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Carpetas adicionales de <see cref="PathCategory.Manga"/> y <see cref="PathCategory.Video"/>; se agregan sin moverlas.</summary>
    [JsonPropertyName("extra")]
    public Dictionary<string, List<string>> Extra { get; set; } = new(StringComparer.Ordinal);

    public bool IsCustom(string category) => Custom.ContainsKey(category);

    public void SetCustom(string category, string path)
    {
        Require(category);
        Custom[category] = path;
    }

    /// <summary>«Restablecer»: vuelve a heredar.</summary>
    public void Reset(string category) => Custom.Remove(category);

    public IReadOnlyList<string> GetExtra(string category) =>
        Extra.TryGetValue(category, out var list) ? list : [];

    public void AddExtra(string category, string path)
    {
        Require(category);
        if (!PathCategory.AllowsExtra(category)) throw new ArgumentException($"«{category}» no admite carpetas adicionales.", nameof(category));
        if (!Extra.TryGetValue(category, out var list)) Extra[category] = list = [];
        if (!list.Contains(path, StringComparer.OrdinalIgnoreCase)) list.Add(path);
    }

    public bool RemoveExtra(string category, string path)
    {
        if (!Extra.TryGetValue(category, out var list)) return false;
        var removed = list.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase)) > 0;
        if (list.Count == 0) Extra.Remove(category);
        return removed;
    }

    public PathSettings Clone() => new()
    {
        Root = Root,
        Custom = new Dictionary<string, string>(Custom, StringComparer.Ordinal),
        Extra = Extra.ToDictionary(kv => kv.Key, kv => kv.Value.ToList(), StringComparer.Ordinal),
    };

    private static void Require(string category)
    {
        if (!PathCategory.IsKnown(category)) throw new ArgumentException($"Categoría de ruta desconocida: «{category}».", nameof(category));
    }
}

/// <summary>De dónde salen los valores por defecto: la raíz del usuario, la carpeta de datos y la de instalación.</summary>
public sealed record PathEnvironment(string DefaultRoot, string DataDirectory, string InstallDirectory)
{
    public static string DefaultUserRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Koma");

    public static PathEnvironment For(AppPaths paths) => new(DefaultUserRoot, paths.DataDirectory, AppPaths.InstallDirectory);
}

/// <summary>Rutas efectivas: lo que eligió el usuario, o el valor por defecto heredado.</summary>
public sealed class PathResolver(PathSettings settings, PathEnvironment environment)
{
    public PathSettings Settings { get; } = settings;
    public PathEnvironment Environment { get; } = environment;

    public string Root => Normalize(Settings.Root ?? Environment.DefaultRoot);

    public string Get(string category)
    {
        if (Settings.Custom.TryGetValue(category, out var own)) return Normalize(own);
        return Default(category);
    }

    /// <summary>La carpeta principal más las adicionales (en ese orden).</summary>
    public IReadOnlyList<string> GetAll(string category) =>
        [Get(category), .. Settings.GetExtra(category).Select(Normalize)];

    public bool IsInherited(string category) => !Settings.IsCustom(category);

    /// <summary>Valor por defecto de la tabla de D-11 (con la raíz actual).</summary>
    public string Default(string category) => category switch
    {
        PathCategory.Manga => Path.Combine(Root, "Manga"),
        PathCategory.MangaReady => Path.Combine(Root, "Listas"),
        PathCategory.Work => Path.Combine(Root, "Descargas", ".trabajo"),
        PathCategory.Video => Path.Combine(Root, "Series"),
        PathCategory.CompressorReview => Path.Combine(Root, "Compresor", "Por revisar"),
        PathCategory.CompressorDone => Path.Combine(Root, "Compresor", "Listos"),
        PathCategory.Exports => Path.Combine(Root, "Exportaciones"),
        PathCategory.Backups => Path.Combine(Normalize(Environment.DataDirectory), "Backups"),
        PathCategory.Cache => Path.Combine(Normalize(Environment.DataDirectory), "Cache"),
        _ => throw new ArgumentException($"Categoría de ruta desconocida: «{category}».", nameof(category)),
    };

    /// <summary>Ruta completa y sin separador final; una relativa se deja tal cual para que la validación la rechace.</summary>
    internal static string Normalize(string path)
    {
        var expanded = System.Environment.ExpandEnvironmentVariables(path.Trim());
        if (!Path.IsPathFullyQualified(expanded)) return expanded;
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(expanded));
    }
}
