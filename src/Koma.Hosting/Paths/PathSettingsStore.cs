using System.Text.Json;

namespace Koma.Hosting.Paths;

/// <summary>Dónde se guardan las rutas: la tabla Settings de <c>core.db</c> en el shell (clave <c>paths</c>); el JSON queda para pruebas y la importación.</summary>
public interface IPathSettingsStore
{
    /// <summary>Lo guardado, o ajustes vacíos (todo por defecto) si no hay nada.</summary>
    Task<PathSettings> LoadAsync(CancellationToken cancellationToken = default);

    Task SaveAsync(PathSettings settings, CancellationToken cancellationToken = default);
}

/// <summary>Las rutas en un archivo JSON. Se escribe a un temporal y se reemplaza, así un corte no deja el archivo a medias.</summary>
public sealed class JsonFilePathSettingsStore(string filePath) : IPathSettingsStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public string FilePath { get; } = filePath;

    public async Task<PathSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(FilePath)) return new PathSettings();
        await using var stream = File.OpenRead(FilePath);
        var loaded = await JsonSerializer.DeserializeAsync<PathSettings>(stream, Json, cancellationToken) ?? new PathSettings();
        // Los diccionarios deserializados no traen el comparador: se rehacen con el de siempre.
        return new PathSettings
        {
            Root = loaded.Root,
            Custom = new Dictionary<string, string>(loaded.Custom ?? new(), StringComparer.Ordinal),
            Extra = (loaded.Extra ?? new()).ToDictionary(kv => kv.Key, kv => kv.Value ?? [], StringComparer.Ordinal),
        };
    }

    public async Task SaveAsync(PathSettings settings, CancellationToken cancellationToken = default)
    {
        var dir = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var temp = FilePath + ".tmp";
        await using (var stream = File.Create(temp))
            await JsonSerializer.SerializeAsync(stream, settings, Json, cancellationToken);
        File.Move(temp, FilePath, overwrite: true);
    }
}

/// <summary>Ajustes › Rutas: carga, resuelve y guarda solo si la validación no encuentra errores.</summary>
public sealed class PathSettingsService(IPathSettingsStore store, PathEnvironment environment)
{
    private PathSettings _current = new();

    public PathEnvironment Environment { get; } = environment;

    /// <summary>Rutas efectivas de lo último cargado o guardado.</summary>
    public PathResolver Current => new(_current, Environment);

    public async Task<PathResolver> LoadAsync(CancellationToken cancellationToken = default)
    {
        _current = await store.LoadAsync(cancellationToken);
        return Current;
    }

    public PathValidationResult Validate(PathSettings settings, bool checkAccess = true) =>
        PathValidator.Validate(settings, Environment, checkAccess);

    /// <summary>Valida y, si no hay errores, guarda. Los avisos (poco espacio) no impiden guardar.</summary>
    public async Task<PathValidationResult> SaveAsync(PathSettings settings, CancellationToken cancellationToken = default)
    {
        var result = Validate(settings);
        if (!result.IsValid) return result;
        await store.SaveAsync(settings, cancellationToken);
        _current = settings.Clone();
        return result;
    }
}
