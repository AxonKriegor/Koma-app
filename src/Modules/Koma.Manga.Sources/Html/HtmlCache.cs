using System.Collections.Concurrent;

namespace Koma.Manga.Sources.Html;

/// <summary>
/// HTML de páginas recién analizadas, en memoria y por poco tiempo: la cola que descarga un capítulo justo después de
/// analizarlo en Añadir no lo vuelve a pedir. Con tope de entradas; nunca se guarda en disco.
/// </summary>
public sealed class HtmlCache(int maxEntries = 32)
{
    private readonly ConcurrentDictionary<string, (DateTime At, string Html)> _items = new(StringComparer.Ordinal);

    public int Count => _items.Count;

    public long Bytes => _items.Values.Sum(v => (long)v.Html.Length * 2);

    public bool TryGet(string url, TimeSpan ttl, out string html)
    {
        html = "";
        if (ttl <= TimeSpan.Zero || !_items.TryGetValue(url, out var e)) return false;
        if (DateTime.UtcNow - e.At > ttl)
        {
            _items.TryRemove(url, out _);
            return false;
        }
        html = e.Html;
        return true;
    }

    public void Set(string url, string html, TimeSpan ttl)
    {
        if (ttl <= TimeSpan.Zero) return;
        _items[url] = (DateTime.UtcNow, html);
        if (_items.Count <= maxEntries) return;
        foreach (var old in _items.OrderBy(kv => kv.Value.At).Take(_items.Count - maxEntries).Select(kv => kv.Key).ToList())
            _items.TryRemove(old, out _);
    }

    public void Remove(string url) => _items.TryRemove(url, out _);
}