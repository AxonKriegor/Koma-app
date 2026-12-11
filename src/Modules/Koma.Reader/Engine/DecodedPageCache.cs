namespace Koma.Reader.Engine;

/// <summary>
/// Caché de decodificación del lector: las páginas ya decodificadas, las usadas más recientemente
/// hasta un tope de memoria configurable (Ajustes del lector, en MB). Volver a una página que se soltó al alejarse no la
/// decodifica otra vez, ni vuelve a buscar sus bordes. <typeparamref name="T"/> es la imagen que usa quien la pide (la
/// interfaz, ImageSource congelada; las pruebas, cualquier cosa).
/// </summary>
public sealed class DecodedPageCache<T>(long budgetBytes = 512L * 1024 * 1024) where T : class
{
    private readonly object _gate = new();
    private readonly LinkedList<(string Key, T Value, long Cost)> _recent = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, T Value, long Cost)>> _index = new(StringComparer.Ordinal);
    private long _used;

    /// <summary>Tope de memoria; al bajarlo se suelta lo que sobra.</summary>
    public long BudgetBytes
    {
        get;
        set
        {
            lock (_gate)
            {
                field = Math.Max(0, value);
                Trim();
            }
        }
    } = budgetBytes;

    /// <summary>
    /// Clave de una página: el origen (su ruta o huella), la página y el recorte. El tamaño no va en la clave: se guarda
    /// la mayor decodificada y quien la pide mira si le basta.
    /// </summary>
    public static string KeyOf(string source, int index, CropMode crop) => $"{source.ToLowerInvariant()}|{index}|{(int)crop}";

    public bool TryGet(string key, out T value)
    {
        lock (_gate)
        {
            if (_index.TryGetValue(key, out var node))
            {
                _recent.Remove(node);
                _recent.AddFirst(node);
                value = node.Value.Value;
                return true;
            }
        }
        value = null!;
        return false;
    }

    /// <param name="cost">Memoria que ocupa (bytes).</param>
    public void Add(string key, T value, long cost)
    {
        lock (_gate)
        {
            if (_index.Remove(key, out var old))
            {
                _recent.Remove(old);
                _used -= old.Value.Cost;
            }
            if (cost > BudgetBytes) return; // no cabe ni sola
            _index[key] = _recent.AddFirst((key, value, cost));
            _used += cost;
            Trim();
        }
    }

    public bool Remove(string key)
    {
        lock (_gate)
        {
            if (!_index.Remove(key, out var node)) return false;
            _recent.Remove(node);
            _used -= node.Value.Cost;
            return true;
        }
    }

    private void Trim()
    {
        while (_used > BudgetBytes && _recent.Last is { } last)
        {
            _recent.RemoveLast();
            _index.Remove(last.Value.Key);
            _used -= last.Value.Cost;
        }
    }

    public long UsedBytes
    {
        get
        {
            lock (_gate) return _used;
        }
    }

    public int Count
    {
        get
        {
            lock (_gate) return _index.Count;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _recent.Clear();
            _index.Clear();
            _used = 0;
        }
    }
}
