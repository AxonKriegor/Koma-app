using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Koma.Data.Secrets;

/// <summary>Secretos de la aplicación (claves de TMDB, AniList…).</summary>
public interface ISecretStore
{
    string? Get(string name);

    /// <summary>Guarda el secreto; vacío o null lo quita.</summary>
    void Set(string name, string? value);

    /// <summary>Nombres de los secretos guardados (nunca los valores).</summary>
    IReadOnlyCollection<string> Names { get; }
}

/// <summary>Nombres de los secretos conocidos.</summary>
public static class SecretNames
{
    /// <summary>Clave de TMDB (nombre fijo: las claves ya guardadas lo usan).</summary>
    public const string Tmdb = "tmdb.key";
    /// <summary>Token de AniList (nuevo en Koma).</summary>
    public const string AniList = "anilist.token";
}

/// <summary>
/// Guarda los secretos cifrados con DPAPI (ámbito del usuario de Windows) en <c>secrets.bin</c>, en la carpeta de datos
/// (la ruta la da quien lo crea). No van en la base de datos, así que tampoco viajan en las copias de seguridad, y solo se
/// pueden descifrar con la misma cuenta de Windows en este equipo. El contenido es un JSON nombre → valor.
/// </summary>
public sealed class DpapiSecretStore : ISecretStore
{
    /// <summary>Entropía de Koma: otra aplicación del mismo usuario no puede descifrar el archivo sin conocerla.</summary>
    public static ReadOnlySpan<byte> KomaEntropy => "Koma.Secrets.v1"u8;

    private readonly byte[] _entropy;
    private readonly Lock _gate = new();

    public DpapiSecretStore(string filePath) : this(filePath, KomaEntropy) { }

    internal DpapiSecretStore(string filePath, ReadOnlySpan<byte> entropy)
    {
        FilePath = Path.GetFullPath(filePath);
        _entropy = entropy.ToArray();
        MutexName = MutexNameFor(FilePath);
    }

    public string FilePath { get; }

    /// <summary>
    /// Mutex con nombre que comparten todos los procesos de Koma que usan este archivo (R-19: el shell y el módulo Series
    /// pueden escribir a la vez). Leer y escribir se hace siempre con él tomado, así nunca se pierde una clave por dos
    /// «leer, cambiar, escribir» cruzados ni se lee el archivo mientras otro lo reemplaza.
    /// </summary>
    public string MutexName { get; }

    /// <summary><c>Local\Koma.Secrets.&lt;hash de la ruta&gt;</c>: uno por archivo y sesión de Windows.</summary>
    internal static string MutexNameFor(string fullPath)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(fullPath.ToUpperInvariant()));
        return @"Local\Koma.Secrets." + Convert.ToHexString(hash, 0, 12);
    }

    public string? Get(string name) => Locked(() => Load().GetValueOrDefault(name));

    public IReadOnlyCollection<string> Names => Locked<IReadOnlyCollection<string>>(() => Load().Keys.ToList());

    public void Set(string name, string? value) => SetMany([new(name, value)]);

    /// <summary>Con el candado del proceso y el mutex entre procesos tomados.</summary>
    private T Locked<T>(Func<T> action)
    {
        lock (_gate)
        {
            using var mutex = new Mutex(false, MutexName);
            try
            {
                if (!mutex.WaitOne(TimeSpan.FromSeconds(30)))
                    throw new TimeoutException($"Otro proceso de Koma tiene ocupado {Path.GetFileName(FilePath)} desde hace más de 30 s.");
            }
            catch (AbandonedMutexException)
            {
                // El que lo tenía se cerró de golpe: el archivo se escribe con temporal + renombrado, así que sigue entero.
            }
            try
            {
                return action();
            }
            finally
            {
                mutex.ReleaseMutex();
            }
        }
    }

    /// <summary>Guarda varios a la vez (una sola escritura del archivo).</summary>
    internal void SetMany(IEnumerable<KeyValuePair<string, string?>> values) => Locked(() =>
    {
        var all = Load();
        foreach (var (name, value) in values)
        {
            if (string.IsNullOrEmpty(value)) all.Remove(name);
            else all[name] = value;
        }

        if (all.Count == 0)
        {
            if (File.Exists(FilePath)) File.Delete(FilePath);
            return true;
        }
        Write(FilePath, all, _entropy);
        return true;
    });

    private Dictionary<string, string> Load() => TryRead(FilePath, _entropy) ?? [];

    /// <summary>
    /// Lee un archivo de secretos con la entropía dada. Null si no existe o no se puede descifrar (de otro usuario, de otro
    /// equipo o dañado): se trata como si no hubiera claves; se pueden volver a introducir. Nunca escribe en el archivo.
    /// </summary>
    internal static Dictionary<string, string>? TryRead(string path, ReadOnlySpan<byte> entropy)
    {
        if (!File.Exists(path)) return null;
        try
        {
            byte[] cipher;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var memory = new MemoryStream())
            {
                stream.CopyTo(memory);
                cipher = memory.ToArray();
            }
            var plain = ProtectedData.Unprotect(cipher, entropy.ToArray(), DataProtectionScope.CurrentUser);
            try
            {
                return JsonSerializer.Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(plain)) ?? [];
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Cifra y escribe (primero en un temporal, después se renombra: el archivo nunca queda a medias).</summary>
    internal static void Write(string path, Dictionary<string, string> values, ReadOnlySpan<byte> entropy)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(values);
        byte[] cipher;
        try { cipher = ProtectedData.Protect(plain, entropy.ToArray(), DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(plain); }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Temporal propio de este proceso: aunque alguien escribiera sin el mutex, no se pisarían los temporales.
        var temp = $"{path}.{Environment.ProcessId}.tmp";
        File.WriteAllBytes(temp, cipher);
        File.Move(temp, path, overwrite: true);
    }
}
