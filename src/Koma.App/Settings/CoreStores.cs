using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Koma.Data;
using Koma.Hosting.Paths;
using Koma.UI.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Koma.App.Settings;

/// <summary>JSON de los ajustes del shell en <c>core.db</c>: enumerados como texto (convención de las bases de Koma).</summary>
internal static class SettingsJson
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public static async Task<T?> GetAsync<T>(this ISettingsStore store, string key, JsonSerializerOptions options, CancellationToken ct = default)
    {
        var json = await store.GetJsonAsync(key, ct);
        if (json is null) return default;
        try { return JsonSerializer.Deserialize<T>(json, options); }
        catch (JsonException) { return default; } // valor dañado: los valores por defecto
    }

    public static Task SetAsync<T>(this ISettingsStore store, string key, T value, JsonSerializerOptions options, CancellationToken ct = default) =>
        store.SetJsonAsync(key, JsonSerializer.Serialize(value, options), ct);
}

/// <summary>Apariencia (tema, acento, densidad, portadas) en <c>core.db › Settings["appearance"]</c>.</summary>
internal sealed class CoreAppearanceStore(ISettingsStore settings) : IAppearanceStore
{
    public const string Key = "appearance";

    /// <summary>Se llama al arrancar, antes de mostrar la ventana (por eso es síncrono).</summary>
    public AppearanceSettings? Load()
    {
        // Fuera del hilo de la interfaz: SettingsStore espera sin ConfigureAwait y bloquearía el Dispatcher.
        var json = Task.Run(() => settings.GetJsonAsync(Key)).GetAwaiter().GetResult();
        return json is null ? null : JsonSerializer.Deserialize<AppearanceSettings>(json, SettingsJson.Options);
    }

    public Task SaveAsync(AppearanceSettings value) => settings.SetAsync(Key, value, SettingsJson.Options);
}

/// <summary>
/// Ajustes › Rutas en <c>core.db › Settings["paths"]</c> (D-11). La primera vez importa el <c>paths.json</c> de antes (si
/// existe). Después ese archivo queda como copia de solo lectura para los módulos (Series y el Compresor leen sus
/// carpetas de ahí, porque core.db solo la abre el shell): se reescribe en cada guardado y al arrancar si falta o quedó
/// distinto. La fuente de verdad es siempre core.db.
/// </summary>
internal sealed class CorePathSettingsStore(ISettingsStore settings, string mirrorFile, ILogger logger) : IPathSettingsStore
{
    public const string Key = "paths";

    public async Task<PathSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        var json = await settings.GetJsonAsync(Key, cancellationToken);
        if (json is not null)
        {
            var stored = Parse(json, logger);
            await RefreshMirrorAsync(stored, cancellationToken);
            return stored;
        }
        var legacyFile = mirrorFile;
        if (!File.Exists(legacyFile)) return new PathSettings();
        PathSettings imported;
        try
        {
            imported = await new JsonFilePathSettingsStore(legacyFile).LoadAsync(cancellationToken);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(e, "No se pudo importar {File}: se usan las rutas por defecto", legacyFile);
            return new PathSettings();
        }
        await SaveAsync(imported, cancellationToken);
        logger.LogInformation("Rutas importadas de {File} a core.db (el archivo queda como copia para los módulos)", legacyFile);
        return imported;
    }

    public async Task SaveAsync(PathSettings value, CancellationToken cancellationToken = default)
    {
        await settings.SetJsonAsync(Key, JsonSerializer.Serialize(value), cancellationToken);
        await RefreshMirrorAsync(value, cancellationToken);
    }

    /// <summary>La copia para los módulos (<c>AppPaths.PathSettingsFile</c>); si no se puede escribir, se avisa en el registro.</summary>
    private async Task RefreshMirrorAsync(PathSettings value, CancellationToken cancellationToken)
    {
        var mirror = new JsonFilePathSettingsStore(mirrorFile);
        try
        {
            if (File.Exists(mirrorFile))
            {
                var current = await mirror.LoadAsync(cancellationToken);
                if (JsonSerializer.Serialize(current) == JsonSerializer.Serialize(value)) return;
            }
            await mirror.SaveAsync(value, cancellationToken);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning(e, "No se pudo escribir la copia de las rutas para los módulos ({File})", mirrorFile);
        }
    }

    /// <summary>El JSON guardado, con los comparadores de siempre (los diccionarios deserializados no los traen).</summary>
    public static PathSettings Parse(string json, ILogger? logger = null)
    {
        try
        {
            var loaded = JsonSerializer.Deserialize<PathSettings>(json) ?? new PathSettings();
            return new PathSettings
            {
                Root = loaded.Root,
                Custom = new Dictionary<string, string>(loaded.Custom ?? new(), StringComparer.Ordinal),
                Extra = (loaded.Extra ?? new()).ToDictionary(kv => kv.Key, kv => kv.Value ?? [], StringComparer.Ordinal),
            };
        }
        catch (JsonException e)
        {
            logger?.LogWarning(e, "Las rutas guardadas están dañadas: se usan las de por defecto");
            return new PathSettings();
        }
    }

    /// <summary>
    /// Las rutas guardadas, leídas antes de abrir la base con EF (hace falta saber dónde van las copias para registrarla):
    /// directamente de <c>core.db</c> en solo lectura, o del <c>paths.json</c> antiguo. null si no hay nada.
    /// </summary>
    public static PathSettings? ReadBeforeStartup(string databasePath, string legacyFile)
    {
        if (File.Exists(databasePath))
        {
            try
            {
                using var c = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = databasePath,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false,
                }.ToString());
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "SELECT Value FROM Settings WHERE Key = $key";
                cmd.Parameters.AddWithValue("$key", Key);
                if (cmd.ExecuteScalar() is string json) return Parse(json);
            }
            catch (SqliteException)
            {
                // base nueva o sin la tabla todavía
            }
        }
        if (!File.Exists(legacyFile)) return null;
        try
        {
            return Parse(File.ReadAllText(legacyFile));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>Preferencias propias del shell (<c>core.db › Settings["shell"]</c>).</summary>
/// <param name="CloseToTray">Al cerrar la ventana, Koma sigue en la bandeja en vez de salir.</param>
internal sealed record ShellPreferences(bool CloseToTray = false)
{
    public const string Key = "shell";
}
