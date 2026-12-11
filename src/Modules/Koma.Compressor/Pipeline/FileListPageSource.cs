using Koma.Cbz;
using Koma.Core.Imaging;
using Koma.Formats;

namespace Koma.Compressor.Pipeline;

/// <summary>
/// Las imágenes exactas que planificó <see cref="JobPlanner"/> (una carpeta, un tomo o imágenes sueltas elegidas): a
/// diferencia de <see cref="FolderPageSource"/>, no vuelve a recorrer la carpeta, así un capítulo («Un CBZ por capítulo») no
/// se lleva las imágenes de sus subcarpetas y las sueltas elegidas no arrastran a las demás. Un tomo lleva la ruta dentro de
/// la carpeta («Cap 1/001.jpg»); una carpeta simple, solo el nombre.
/// </summary>
internal sealed class FileListPageSource : IPageSource
{
    private readonly List<string> _files;

    private FileListPageSource(string title, List<(string File, PageEntry Entry)> pages, SourceMetadata? metadata)
    {
        Title = title;
        _files = pages.Select(p => p.File).ToList();
        Pages = pages.Select(p => p.Entry).ToList();
        Metadata = metadata;
    }

    public string Title { get; }
    public int Count => _files.Count;
    public IReadOnlyList<PageEntry> Pages { get; }
    public SourceMetadata? Metadata { get; }

    public static FileListPageSource Open(CbzJob job)
    {
        var pages = job.Files.Select(f =>
        {
            var fi = new FileInfo(f);
            var name = job.Tomo ? Path.GetRelativePath(job.Source, f).Replace('\\', '/') : Path.GetFileName(f);
            return (File: f, Entry: new PageEntry(name, fi.Length, fi.LastWriteTime));
        });
        SourceMetadata? metadata = null;
        if (job.Kind == SourceKind.Folder)
        {
            // El ComicInfo.xml y el chapter.json de la carpeta (las imágenes sueltas elegidas no los llevan).
            string? Read(string name) => File.Exists(Path.Combine(job.Source, name)) ? File.ReadAllText(Path.Combine(job.Source, name)) : null;
            var info = Read(ComicInfo.FileName);
            var chapter = Read(ChapterManifest.FileName);
            metadata = info is null && chapter is null ? null : new SourceMetadata(info, chapter);
        }
        return new FileListPageSource(job.Name, PageOrder.Sort(pages, p => p.Entry.Name).ToList(), metadata);
    }

    public async ValueTask<PageInfo> InfoAsync(int index, CancellationToken ct = default)
    {
        await using var fs = new FileStream(_files[index], FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.Asynchronous);
        var bytes = new byte[Math.Min(fs.Length, 64 * 1024)];
        var n = await fs.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, ct);
        return new PageInfo(index, Pages[index].Name, Pages[index].Bytes, ImageFormat.Detect(bytes.AsSpan(0, n)), 0, 0);
    }

    /// <summary>Sin búfer intermedio: se lee directo al arreglo y avisando al sistema de que es secuencial.</summary>
    public ValueTask<Stream> OpenAsync(int index, CancellationToken ct = default) =>
        new(Task.Run<Stream>(() =>
        {
            var bytes = Koma.Core.IO.DiskGate.ReadAll(_files[index]);
            return new MemoryStream(bytes, 0, bytes.Length, writable: false, publiclyVisible: true);
        }, ct));

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
