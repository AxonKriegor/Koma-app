using Koma.Cbz;

namespace Koma.Manga.Library;

/// <summary>
/// Capítulos leídos enteros a RAM (un CBZ de una sola lectura secuencial, lo más rápido en un disco mecánico), los usados
/// más recientemente hasta un tope de memoria. Si el archivo cambia en el disco (fecha o tamaño), se vuelve a leer.
/// En el módulo Manga solo la usan la revisión y la edición de páginas (el lector de Koma corre en su propio proceso y
/// tiene su caché); por eso el tope por defecto es pequeño.
/// </summary>
public sealed class ChapterCache(long budgetBytes = 256L * 1024 * 1024)
{
    /// <summary>Tope de memoria (Configuración › Rendimiento); al bajarlo se suelta lo que sobra con la siguiente lectura.</summary>
    public long BudgetBytes { get; set; } = budgetBytes;

    private readonly object _gate = new();
    private readonly LinkedList<LoadedChapter> _recent = new();
    private readonly Dictionary<string, Task<LoadedChapter>> _loading = new(StringComparer.OrdinalIgnoreCase);

    public async Task<LoadedChapter> GetAsync(string path)
    {
        var stamp = LoadedChapter.StampOf(path);
        Task<LoadedChapter> task;
        lock (_gate)
        {
            for (var node = _recent.First; node is not null; node = node.Next)
            {
                if (!string.Equals(node.Value.FilePath, path, StringComparison.OrdinalIgnoreCase)) continue;
                if (node.Value.Stamp == stamp)
                {
                    _recent.Remove(node);
                    _recent.AddFirst(node);
                    return node.Value;
                }
                _recent.Remove(node); // cambió en el disco
                break;
            }
            if (!_loading.TryGetValue(path, out task!))
            {
                task = Task.Run(() => LoadedChapter.Load(path));
                _loading[path] = task;
            }
        }
        try
        {
            var chapter = await task.ConfigureAwait(false);
            lock (_gate)
            {
                if (!_recent.Any(c => ReferenceEquals(c, chapter))) _recent.AddFirst(chapter);
                // Se suelta lo menos usado, pero siempre queda el último pedido.
                while (_recent.Count > 1 && _recent.Sum(c => c.MemoryBytes) > BudgetBytes) _recent.RemoveLast();
            }
            return chapter;
        }
        finally
        {
            lock (_gate)
            {
                if (_loading.TryGetValue(path, out var current) && ReferenceEquals(current, task)) _loading.Remove(path);
            }
        }
    }

    /// <summary>Lee un capítulo a RAM en segundo plano (si falla, no pasa nada: se intentará al abrirlo).</summary>
    public void Prefetch(string path) => _ = GetAsync(path).ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);

    /// <summary>Memoria que ocupa un capítulo ya leído (null si no está en la caché).</summary>
    public long? MemoryOf(string path)
    {
        lock (_gate)
        {
            foreach (var c in _recent)
                if (string.Equals(c.FilePath, path, StringComparison.OrdinalIgnoreCase)) return c.MemoryBytes;
            return null;
        }
    }

    /// <summary>Memoria que ocupan ahora todos los capítulos de la caché.</summary>
    public long UsedBytes
    {
        get
        {
            lock (_gate) return _recent.Sum(c => c.MemoryBytes);
        }
    }

    /// <summary>Olvida un capítulo (se reescribió o se movió).</summary>
    public void Invalidate(string path)
    {
        lock (_gate)
        {
            for (var node = _recent.First; node is not null; node = node.Next)
            {
                if (string.Equals(node.Value.FilePath, path, StringComparison.OrdinalIgnoreCase))
                {
                    _recent.Remove(node);
                    return;
                }
            }
        }
    }
}
