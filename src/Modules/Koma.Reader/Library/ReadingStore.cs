using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Koma.Reader.Library;

/// <summary>Lo que se recuerda de un cómic: dónde se dejó y sus marcadores (páginas desde 0).</summary>
/// <param name="Page">Primera página de la vista donde se dejó (desde 0).</param>
/// <param name="Path">Última ruta conocida (para «Recientes»; la huella sigue valiendo si se mueve o se renombra).</param>
public sealed record ReadingRecord(int Page, int PageCount, bool Finished, IReadOnlyList<int> Bookmarks, DateTime UpdatedAt, string? Path = null,
    string? Title = null)
{
    public static ReadingRecord Empty { get; } = new(0, 0, false, [], DateTime.MinValue);
}

/// <summary>
/// Progreso y marcadores de lo que se lee. Hoy se guardan en un archivo local (<see cref="JsonReadingStore"/>); más
/// adelante irán a core.db por IPC del shell, que es su único escritor.
/// </summary>
public interface IReadingStore
{
    /// <summary>Lo guardado para <paramref name="key"/> (una huella de <see cref="ReadingKeys"/>), o null.</summary>
    Task<ReadingRecord?> GetAsync(string key, CancellationToken ct = default);

    /// <summary>Guarda dónde se dejó (sin tocar los marcadores). «Terminado» se conserva aunque se relea desde el principio.</summary>
    Task SaveProgressAsync(string key, int page, int pageCount, bool finished, string? path, string? title, CancellationToken ct = default);

    /// <summary>Pone o quita un marcador; devuelve los marcadores que quedan, en orden.</summary>
    Task<IReadOnlyList<int>> SetBookmarkAsync(string key, int page, bool on, CancellationToken ct = default);
}

/// <summary>
/// Claves de <see cref="IReadingStore"/>. Un archivo externo se reconoce por su huella (peso y principio del archivo):
/// moverlo o renombrarlo no hace perder la posición. Una carpeta, por su ruta y su número de páginas; un capítulo de la
/// biblioteca, por la serie y el capítulo.
/// </summary>
public static class ReadingKeys
{
    /// <summary>Bytes del principio del archivo que entran en la huella.</summary>
    public const int HeadBytes = 64 * 1024;

    public static string ForFile(string path)
    {
        var info = new FileInfo(path);
        var head = new byte[(int)Math.Min(HeadBytes, info.Length)];
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1))
        {
            fs.ReadExactly(head);
        }
        return ForBytes(info.Length, head);
    }

    /// <summary>Huella a partir del peso y el principio del archivo.</summary>
    public static string ForBytes(long length, ReadOnlySpan<byte> head)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(head, hash);
        return $"f:{length}:{Convert.ToHexStringLower(hash[..12])}";
    }

    public static string ForFolder(string path, int pages) =>
        "d:" + Path.GetFullPath(path).TrimEnd('\\', '/').ToLowerInvariant() + "|" + pages;

    public static string ForChapter(string seriesId, string chapter) => $"c:{seriesId}:{chapter}";

    /// <summary>La que corresponde a un archivo o una carpeta (por la ruta, si no está en el disco: un origen en memoria).</summary>
    public static string For(string path, int pages) =>
        Directory.Exists(path) ? ForFolder(path, pages)
        : File.Exists(path) ? ForFile(path)
        : "p:" + Path.GetFullPath(path).ToLowerInvariant();
}

/// <summary>
/// <see cref="IReadingStore"/> en un JSON (<c>&lt;datos&gt;\Reader\reading.json</c>). Puede haber varios lectores abiertos
/// (un proceso por ventana): cada cambio relee el archivo, cambia lo suyo y lo reescribe de forma atómica, dentro de un
/// mutex con nombre. Se recuerdan los <see cref="MaxRecords"/> más recientes.
/// </summary>
public sealed class JsonReadingStore(string file) : IReadingStore
{
    public const int MaxRecords = 5000;
    private const string MutexName = "Koma.Reader.ReadingStore";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public string FilePath { get; } = file;

    public Task<ReadingRecord?> GetAsync(string key, CancellationToken ct = default) =>
        Task.Run(() => Locked(() => Load().GetValueOrDefault(key)), ct);

    public Task SaveProgressAsync(string key, int page, int pageCount, bool finished, string? path, string? title, CancellationToken ct = default) =>
        Task.Run(() => Locked(() =>
        {
            var all = Load();
            var old = all.GetValueOrDefault(key) ?? ReadingRecord.Empty;
            all[key] = old with
            {
                Page = Math.Max(0, page),
                PageCount = Math.Max(0, pageCount),
                Finished = old.Finished || finished,
                UpdatedAt = DateTime.UtcNow,
                Path = path ?? old.Path,
                Title = title ?? old.Title,
            };
            Save(all);
            return true;
        }), ct);

    public Task<IReadOnlyList<int>> SetBookmarkAsync(string key, int page, bool on, CancellationToken ct = default) =>
        Task.Run(() => Locked<IReadOnlyList<int>>(() =>
        {
            var all = Load();
            var old = all.GetValueOrDefault(key) ?? (ReadingRecord.Empty with { UpdatedAt = DateTime.UtcNow });
            var marks = old.Bookmarks.Where(b => b != page).ToList();
            if (on) marks.Add(page);
            marks.Sort();
            all[key] = old with { Bookmarks = marks };
            Save(all);
            return marks;
        }), ct);

    private T Locked<T>(Func<T> body)
    {
        using var mutex = new Mutex(false, MutexName);
        try
        {
            try { mutex.WaitOne(TimeSpan.FromSeconds(5)); }
            catch (AbandonedMutexException) { } // otro lector se cerró a la fuerza: el mutex es nuestro igual
            return body();
        }
        finally
        {
            try { mutex.ReleaseMutex(); }
            catch (ApplicationException) { } // no se llegó a tener (tiempo agotado)
        }
    }

    private Dictionary<string, ReadingRecord> Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new(StringComparer.Ordinal);
            using var fs = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<Dictionary<string, ReadingRecord>>(fs, Json) is { } d
                ? new Dictionary<string, ReadingRecord>(d, StringComparer.Ordinal)
                : new(StringComparer.Ordinal);
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return new(StringComparer.Ordinal); // dañado: se empieza de nuevo (la siguiente escritura lo rehace)
        }
    }

    private void Save(Dictionary<string, ReadingRecord> all)
    {
        var keep = all.Count <= MaxRecords ? all : all.OrderByDescending(kv => kv.Value.UpdatedAt).Take(MaxRecords).ToDictionary();
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var tmp = FilePath + "." + Environment.ProcessId + ".tmp";
        File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(keep, Json));
        File.Move(tmp, FilePath, overwrite: true);
    }
}

/// <summary>Sin guardar nada (pruebas y ventanas de prueba).</summary>
public sealed class MemoryReadingStore : IReadingStore
{
    private readonly Dictionary<string, ReadingRecord> _all = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public Task<ReadingRecord?> GetAsync(string key, CancellationToken ct = default)
    {
        lock (_gate) return Task.FromResult(_all.GetValueOrDefault(key));
    }

    public Task SaveProgressAsync(string key, int page, int pageCount, bool finished, string? path, string? title, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var old = _all.GetValueOrDefault(key) ?? ReadingRecord.Empty;
            _all[key] = old with { Page = page, PageCount = pageCount, Finished = old.Finished || finished, UpdatedAt = DateTime.UtcNow, Path = path ?? old.Path, Title = title ?? old.Title };
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<int>> SetBookmarkAsync(string key, int page, bool on, CancellationToken ct = default)
    {
        lock (_gate)
        {
            var old = _all.GetValueOrDefault(key) ?? ReadingRecord.Empty;
            var marks = old.Bookmarks.Where(b => b != page).ToList();
            if (on) marks.Add(page);
            marks.Sort();
            _all[key] = old with { Bookmarks = marks };
            return Task.FromResult<IReadOnlyList<int>>(marks);
        }
    }
}
