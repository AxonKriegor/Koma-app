using Koma.Core.Imaging;

namespace Koma.Formats;

/// <summary>
/// Una carpeta de imágenes: las de la carpeta y, si es un tomo, las de cada subcarpeta (capítulo), en orden de páginas
/// (<see cref="PageOrder"/>: primero las sueltas, luego cada carpeta en orden natural). El ComicInfo.xml y el chapter.json
/// de la carpeta van en <see cref="Metadata"/>.
/// </summary>
public sealed class FolderPageSource : IPageSource
{
    private readonly string _root;
    private readonly List<string> _files;
    private readonly PageSourceOptions _options;

    private FolderPageSource(string root, List<string> files, SourceMetadata? metadata, PageSourceOptions options)
    {
        _root = root;
        _files = files;
        _options = options;
        Metadata = metadata;
        Title = Path.GetFileName(root.TrimEnd('\\', '/'));
        Pages = files.Select(f =>
        {
            var fi = new FileInfo(f);
            return new PageEntry(Path.GetRelativePath(root, f).Replace('\\', '/'), fi.Length, fi.LastWriteTime);
        }).ToList();
    }

    public string Title { get; }
    public int Count => _files.Count;
    public IReadOnlyList<PageEntry> Pages { get; }
    public SourceMetadata? Metadata { get; }

    /// <param name="subfolders">También las imágenes de las subcarpetas (un tomo con una carpeta por capítulo).</param>
    public static FolderPageSource Open(string folder, bool subfolders = true, PageSourceOptions? options = null)
    {
        var root = Path.GetFullPath(folder);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("No existe la carpeta: " + folder);
        var files = Directory.EnumerateFiles(root, "*", subfolders ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly)
            .Where(f => ImageFormat.IsImageName(f) && EntryNames.Clean(Path.GetRelativePath(root, f)) is not null);
        string? Read(string name) => File.Exists(Path.Combine(root, name)) ? File.ReadAllText(Path.Combine(root, name)) : null;
        var info = Read(EntryNames.ComicInfo);
        var chapter = Read(EntryNames.Chapter);
        return new FolderPageSource(root, PageOrder.OfFiles(root, files), info is null && chapter is null ? null : new SourceMetadata(info, chapter),
            options ?? PageSourceOptions.Default);
    }

    public async ValueTask<PageInfo> InfoAsync(int index, CancellationToken ct = default)
    {
        using var gate = await _options.GateAsync(_root, ct);
        await using var fs = new FileStream(_files[index], FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.Asynchronous);
        var (format, w, h) = await ImageHeader.ReadAsync(fs, ct);
        return new PageInfo(index, Pages[index].Name, Pages[index].Bytes, format, w, h);
    }

    public async ValueTask<Stream> OpenAsync(int index, CancellationToken ct = default)
    {
        using var gate = await _options.GateAsync(_root, ct);
        return new MemoryStream(await File.ReadAllBytesAsync(_files[index], ct), writable: false);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
