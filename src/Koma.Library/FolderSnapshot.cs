namespace Koma.Library;

/// <summary>Qué carpetas de serie hay que releer y cuáles ya no están.</summary>
public sealed record FolderDiff(IReadOnlyList<string> Changed, IReadOnlyList<string> Removed)
{
    public static readonly FolderDiff None = new([], []);
}

/// <summary>
/// La relectura incremental de la biblioteca: el módulo guarda la fecha de cada carpeta de primer
/// nivel (una serie) y al arrancar solo se releen las que cambiaron. Una raíz sin conexión no quita nada.
/// </summary>
public static class FolderSnapshot
{
    /// <param name="known">Lo guardado: nombre de carpeta → fecha de la última lectura.</param>
    /// <param name="onDisk">Lo de <see cref="FolderEnumerator.ListTopFoldersAsync"/>; null si la raíz no está.</param>
    /// <param name="full">Releer todas las que existen.</param>
    public static FolderDiff Compare(IReadOnlyDictionary<string, DateTime> known, IReadOnlyDictionary<string, DateTime>? onDisk, bool full = false)
    {
        if (onDisk is null) return FolderDiff.None; // disco desconectado o carpeta aún sin crear: no se toca nada
        var byName = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, date) in known) byName.TryAdd(name, date);
        var onDiskNames = new HashSet<string>(onDisk.Keys, StringComparer.OrdinalIgnoreCase);
        var removed = byName.Keys.Where(n => !onDiskNames.Contains(n)).Order(StringComparer.OrdinalIgnoreCase).ToList();
        var changed = onDisk.Where(kv => full || !byName.TryGetValue(kv.Key, out var d) || d != kv.Value).Select(kv => kv.Key)
            .Order(StringComparer.OrdinalIgnoreCase).ToList();
        return new FolderDiff(changed, removed);
    }
}
