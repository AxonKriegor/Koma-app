using System.IO.Compression;
using System.Text;
using Koma.Core.Imaging;

namespace Koma.Cbz;

/// <summary>Una entrada del ZIP vista desde su índice (sin descomprimir nada).</summary>
/// <param name="Deflated">Comprimida (método 8); false: guardada tal cual.</param>
public sealed record CbzEntry(string Name, long Length, long CompressedLength, DateTime Modified, bool Deflated)
{
    public bool IsImage => ImageFormat.IsImageName(Name);
}

/// <summary>
/// Lectura de un CBZ por streaming: solo se lee el índice del ZIP al abrirlo y cada entrada se descomprime cuando se
/// pide, directamente del archivo. Es lo nuevo frente a <c>CbzArchive.Read</c> del Compresor, que lee todo a memoria
/// (sigue estando, para editar). Un lector abierto no admite dos lecturas a la vez (una sola posición en el archivo):
/// para eso, uno por hilo o <c>ZipPageSource</c> de Koma.Formats.
/// </summary>
public sealed class CbzReader : IDisposable
{
    private readonly ZipArchive _zip;
    private readonly Dictionary<string, (ZipArchiveEntry Zip, CbzEntry Info)> _byName = new(StringComparer.Ordinal);

    private CbzReader(string path, ZipArchive zip)
    {
        Path = path;
        _zip = zip;
        var entries = new List<CbzEntry>(zip.Entries.Count);
        foreach (var e in zip.Entries)
        {
            if (e.FullName.EndsWith('/')) continue; // carpetas
            var info = new CbzEntry(e.FullName, e.Length, e.CompressedLength, e.LastWriteTime.DateTime, e.CompressedLength < e.Length);
            if (_byName.TryAdd(e.FullName, (e, info))) entries.Add(info); // un nombre repetido: vale el primero
        }
        Entries = entries;
        Pages = PageOrder.Sort(entries.Where(e => e.IsImage && !e.Name.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase)), e => e.Name).ToList();
    }

    public string Path { get; }

    /// <summary>Las entradas en el orden del ZIP.</summary>
    public IReadOnlyList<CbzEntry> Entries { get; }

    /// <summary>Las imágenes en orden de páginas (<see cref="PageOrder"/>): la primera es la portada.</summary>
    public IReadOnlyList<CbzEntry> Pages { get; }

    /// <summary>Abre el CBZ (deja que otros lo lean y que se renombre o borre mientras).</summary>
    /// <exception cref="InvalidDataException">No es un ZIP o está dañado.</exception>
    public static CbzReader Open(string path)
    {
        var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.RandomAccess);
        try
        {
            return new CbzReader(path, new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false));
        }
        catch
        {
            fs.Dispose();
            throw;
        }
    }

    public CbzEntry? Find(string name) =>
        _byName.TryGetValue(name, out var e) ? e.Info : Entries.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>El flujo de una entrada, descomprimido al leerlo (quien lo recibe lo cierra).</summary>
    public Stream OpenEntry(CbzEntry entry) => Entry(entry.Name).Open();

    public Stream OpenEntry(string name) => OpenEntry(Find(name) ?? throw new FileNotFoundException("No está en el CBZ: " + name));

    /// <summary>Una entrada entera (una página, el chapter.json…).</summary>
    public byte[] ReadEntry(CbzEntry entry)
    {
        using var s = OpenEntry(entry);
        var bytes = new byte[entry.Length];
        s.ReadExactly(bytes);
        return bytes;
    }

    public string ReadText(CbzEntry entry) => Encoding.UTF8.GetString(ReadEntry(entry)).TrimStart('﻿');

    /// <summary>El ComicInfo.xml tal cual, o null si no tiene.</summary>
    public string? ComicInfoXml() => Find(ComicInfo.FileName) is { } e ? ReadText(e) : null;

    /// <summary>Los datos del ComicInfo.xml (vacíos si no tiene).</summary>
    public ComicMetadata ReadMetadata() => ComicInfo.Read(ComicInfoXml());

    /// <summary>El chapter.json (si es un capítulo descargado), o null.</summary>
    public ChapterManifest? ReadManifest()
    {
        if (!_byName.TryGetValue(ChapterManifest.FileName, out var e)) return null;
        using var s = e.Zip.Open();
        return ChapterManifest.Parse(s);
    }

    private ZipArchiveEntry Entry(string name) => _byName.TryGetValue(name, out var e) ? e.Zip : throw new FileNotFoundException("No está en el CBZ: " + name);

    public void Dispose() => _zip.Dispose();
}
