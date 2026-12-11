using System.Text.Json;
using Koma.Contracts.Server;

namespace Koma.Server;

/// <summary>
/// Compartir: servidor en la red local y preferencias de la exportación a EPUB. El módulo no tiene base propia: se guarda en
/// <c>share.json</c> de la carpeta de datos (lo escribe solo este proceso). El PIN no se guarda: solo su huella PBKDF2 con su
/// sal.
/// </summary>
public sealed record ShareSettings
{
    public const string FileName = "share.json";
    public const int DefaultPort = ServerModule.DefaultPort;

    /// <summary>Apagado por defecto: el servidor solo arranca si el usuario lo enciende (y tiene PIN).</summary>
    public bool Enabled { get; init; }
    public int Port { get; init; } = DefaultPort;
    /// <summary>«auto»: todas las IP privadas del equipo; o una IP privada concreta (una sola red). Nunca 0.0.0.0.</summary>
    public string Address { get; init; } = "auto";
    public string? PinHash { get; init; }
    public string? PinSalt { get; init; }
    /// <summary>Clave con la que se firman las sesiones del lector web. Cambia con el PIN: las sesiones abiertas caducan.</summary>
    public string? SessionKey { get; init; }
    /// <summary>Las apps OPDS no envían el progreso: se guarda al pedir cada página por streaming (OPDS-PSE).</summary>
    public bool OpdsProgress { get; init; } = true;

    // ---------- Exportar a EPUB ----------
    public string EpubProfile { get; init; } = "paperwhite5";
    public int EpubWidth { get; init; } = 1236;
    public int EpubHeight { get; init; } = 1648;
    public bool EpubGrayscale { get; init; } = true;
    public bool EpubTrim { get; init; } = true;
    /// <summary>auto (la de la serie o, si no, según el tipo: manga de derecha a izquierda), rtl o ltr.</summary>
    public string EpubDirection { get; init; } = "auto";
    /// <summary>Capítulos por tomo al agrupar una serie (el contrato de Manga no expone el estilo de los estantes).</summary>
    public int EpubChaptersPerVolume { get; init; } = 10;
    /// <summary>Carpeta propia de exportaciones; null = la de Ajustes › Rutas (<c>paths.exports</c>, D-11).</summary>
    public string? ExportDirectory { get; init; }

    public bool HasPin => !string.IsNullOrEmpty(PinHash) && !string.IsNullOrEmpty(PinSalt);

    public IReadOnlyList<string> Validate()
    {
        var e = new List<string>();
        if (Port is < 1024 or > 65535) e.Add("El puerto debe estar entre 1024 y 65535.");
        if (Address != "auto" && !(System.Net.IPAddress.TryParse(Address, out var ip) && ShareNetwork.IsPrivate(ip)))
            e.Add("La dirección debe ser una IP privada de la red local (192.168.x.x, 10.x.x.x o 172.16–31.x.x).");
        if (EpubWidth is < 0 or > 4000 || EpubHeight is < 0 or > 4000 || EpubWidth is > 0 and < 300 || EpubHeight is > 0 and < 300)
            e.Add("El tamaño de pantalla del EPUB debe estar entre 300 y 4000 píxeles (o 0 para no redimensionar).");
        if (EpubDirection is not ("auto" or "rtl" or "ltr")) e.Add("Dirección de lectura desconocida.");
        if (EpubChaptersPerVolume is < 1 or > 500) e.Add("Los capítulos por tomo deben estar entre 1 y 500.");
        if (ExportDirectory is { } dir && !Path.IsPathFullyQualified(dir)) e.Add("La carpeta de exportaciones debe ser una ruta completa.");
        return e;
    }

    public ShareSettingsDto ToDto() => new(Port, Address, OpdsProgress, EpubProfile, EpubWidth, EpubHeight, EpubGrayscale, EpubTrim, EpubDirection,
        EpubChaptersPerVolume, ExportDirectory);

    /// <summary>Los ajustes de la pantalla sobre estos (sin tocar el PIN ni si está encendido).</summary>
    public ShareSettings With(ShareSettingsDto d) => this with
    {
        Port = d.Port, Address = string.IsNullOrWhiteSpace(d.Address) ? "auto" : d.Address.Trim(), OpdsProgress = d.OpdsProgress,
        EpubProfile = d.EpubProfile, EpubWidth = d.EpubWidth, EpubHeight = d.EpubHeight, EpubGrayscale = d.EpubGrayscale, EpubTrim = d.EpubTrim,
        EpubDirection = d.EpubDirection, EpubChaptersPerVolume = d.EpubChaptersPerVolume,
        ExportDirectory = string.IsNullOrWhiteSpace(d.ExportDirectory) ? null : d.ExportDirectory.Trim(),
    };
}

/// <summary>Dónde se guardan los ajustes de Compartir.</summary>
public interface IShareSettingsStore
{
    ShareSettings? Load();

    Task SaveAsync(ShareSettings settings, CancellationToken ct = default);
}

/// <summary>Los ajustes en un JSON. Se escribe a un temporal y se reemplaza: un corte no deja el archivo a medias.</summary>
public sealed class JsonShareSettingsStore(string filePath) : IShareSettingsStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public string FilePath { get; } = filePath;

    public ShareSettings? Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            return JsonSerializer.Deserialize<ShareSettings>(File.ReadAllBytes(FilePath), Json);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return null; // dañado o ilegible: se empieza de cero (apagado y sin PIN, que es lo seguro)
        }
    }

    public async Task SaveAsync(ShareSettings settings, CancellationToken ct = default)
    {
        var dir = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = FilePath + ".tmp";
        await File.WriteAllBytesAsync(tmp, JsonSerializer.SerializeToUtf8Bytes(settings, Json), ct);
        File.Move(tmp, FilePath, overwrite: true);
    }

    /// <summary>
    /// ¿Lo dejó encendido el usuario? Lo usa el shell al arrancar para decidir si lanza el módulo (sin abrirlo para
    /// escribir).
    /// </summary>
    public static bool IsEnabled(string filePath) => new JsonShareSettingsStore(filePath).Load() is { Enabled: true, HasPin: true };
}

/// <summary>Solo en memoria (pruebas).</summary>
public sealed class MemoryShareSettingsStore(ShareSettings? initial = null) : IShareSettingsStore
{
    public ShareSettings? Saved { get; private set; } = initial;

    public ShareSettings? Load() => Saved;

    public Task SaveAsync(ShareSettings settings, CancellationToken ct = default)
    {
        Saved = settings;
        return Task.CompletedTask;
    }
}

/// <summary>Carga, valida y guarda <see cref="ShareSettings"/>; avisa al cambiar.</summary>
public sealed class ShareSettingsService(IShareSettingsStore store)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ShareSettings Current { get; private set; } = store.Load() ?? new ShareSettings();

    public event Action<ShareSettings>? Changed;

    public async Task<IReadOnlyList<string>> SaveAsync(ShareSettings value, CancellationToken ct = default)
    {
        var errors = value.Validate();
        if (errors.Count > 0) return errors;
        await _gate.WaitAsync(ct);
        try
        {
            await store.SaveAsync(value, ct);
            Current = value;
        }
        finally { _gate.Release(); }
        Changed?.Invoke(value);
        return [];
    }

    /// <summary>Cambia el PIN (de 4 a 64 caracteres): huella nueva y clave de sesión nueva (cierra las sesiones abiertas).</summary>
    public async Task<string?> SetPinAsync(string pin, CancellationToken ct = default)
    {
        pin = (pin ?? "").Trim();
        if (pin.Length < 4) return "El PIN o la contraseña debe tener al menos 4 caracteres.";
        if (pin.Length > 64) return "El PIN o la contraseña puede tener como mucho 64 caracteres.";
        var (hash, salt) = ShareAuth.HashPin(pin);
        var errors = await SaveAsync(Current with { PinHash = hash, PinSalt = salt, SessionKey = ShareAuth.NewSessionKey() }, ct);
        return errors.Count > 0 ? errors[0] : null;
    }
}
