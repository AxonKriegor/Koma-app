using Koma.Formats;

namespace Koma.Compressor.Pipeline;

/// <summary>
/// Las páginas de un tomo armado con capítulos sueltos (carpetas o CBZ/ZIP/RAR, en el orden dado): cada capítulo con sus
/// páginas en su orden y dentro de su carpeta («Capítulo 001/001.jpg»), así el CBZ queda como un tomo de siempre. Los
/// capítulos solo se leen: nunca se tocan.
/// </summary>
/// <remarks>
/// No lleva ComicInfo.xml ni chapter.json de ningún capítulo: los datos del tomo los pone quien lo pide
/// (<see cref="CbzJob.Info"/>) y las páginas se numeran de nuevo dentro de cada carpeta.
/// </remarks>
internal sealed class VolumePageSource : IPageSource
{
    private readonly List<IPageSource> _sources;
    private readonly List<(int Source, int Index)> _map;

    private VolumePageSource(string title, List<IPageSource> sources, List<(int, int)> map, List<PageEntry> pages)
    {
        Title = title;
        _sources = sources;
        _map = map;
        Pages = pages;
    }

    public string Title { get; }
    public int Count => _map.Count;
    public IReadOnlyList<PageEntry> Pages { get; }
    public SourceMetadata? Metadata => null;

    public static async Task<VolumePageSource> OpenAsync(string title, IReadOnlyList<VolumePart> parts, PageSourceOptions options, CancellationToken ct)
    {
        if (parts.Count == 0) throw new InvalidOperationException("El tomo no tiene capítulos.");
        var sources = new List<IPageSource>();
        try
        {
            var map = new List<(int, int)>();
            var pages = new List<PageEntry>();
            var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in parts)
            {
                if (!File.Exists(part.Path) && !Directory.Exists(part.Path))
                    throw new FileNotFoundException("No se encuentra el capítulo: " + part.Path, part.Path);
                if (PageSource.KindOf(part.Path) == PageSourceKind.Pdf)
                    throw new InvalidOperationException("Un tomo no puede llevar un PDF: " + Path.GetFileName(part.Path));
                var source = await PageSource.OpenAsync(part.Path, options, ct);
                sources.Add(source);
                var folder = UniqueFolder(Clean(part.Folder), folders);
                for (var i = 0; i < source.Count; i++)
                {
                    // Sin las subcarpetas que traiga el capítulo: una carpeta por capítulo y nada más.
                    var p = source.Pages[i];
                    map.Add((sources.Count - 1, i));
                    pages.Add(p with { Name = folder + "/" + p.Name.Replace('/', '_') });
                }
            }
            return new VolumePageSource(title, sources, map, pages);
        }
        catch
        {
            foreach (var s in sources) await s.DisposeAsync();
            throw;
        }
    }

    /// <summary>El nombre de la carpeta sin caracteres que no valen en un nombre de archivo (ni «/»).</summary>
    private static string Clean(string folder)
    {
        var bad = Path.GetInvalidFileNameChars();
        var name = new string(folder.Select(c => bad.Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        return name.Length == 0 ? "Capítulo" : name;
    }

    private static string UniqueFolder(string name, HashSet<string> used)
    {
        var candidate = name;
        for (var n = 2; !used.Add(candidate); n++) candidate = $"{name} ({n})";
        return candidate;
    }

    public async ValueTask<PageInfo> InfoAsync(int index, CancellationToken ct = default)
    {
        var (s, i) = _map[index];
        var info = await _sources[s].InfoAsync(i, ct);
        return info with { Index = index, Name = Pages[index].Name };
    }

    public ValueTask<Stream> OpenAsync(int index, CancellationToken ct = default)
    {
        var (s, i) = _map[index];
        return _sources[s].OpenAsync(i, ct);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var s in _sources) await s.DisposeAsync();
    }
}
