namespace Koma.Library;

/// <summary>Una entrada de un listado de carpeta, con los datos que ya trae el propio listado (sin abrir el archivo).</summary>
internal readonly record struct FsEntry(string Name, string FullPath, FileAttributes Attributes, long Length, DateTime LastWriteUtc)
{
    public bool IsDirectory => (Attributes & FileAttributes.Directory) != 0;
}

/// <summary>
/// Lectura de carpetas que usa <see cref="FolderEnumerator"/>. Existe para poder probar los puntos de reanálisis
/// (uniones, enlaces simbólicos) sin crearlos de verdad, que en Windows a veces pide privilegios.
/// </summary>
internal interface IDirectoryReader
{
    bool DirectoryExists(string path);

    /// <summary>El contenido de una carpeta, sin entrar en subcarpetas. Lanza si no se puede leer.</summary>
    IReadOnlyList<FsEntry> List(string path);

    DateTime GetLastWriteUtc(string path);
}

internal sealed class PhysicalDirectoryReader : IDirectoryReader
{
    public static readonly PhysicalDirectoryReader Instance = new();

    // Nada se salta aquí: el recorrido decide con los atributos (y así puede contar los puntos de reanálisis que evita).
    private static readonly EnumerationOptions Options = new() { RecurseSubdirectories = false, IgnoreInaccessible = false, AttributesToSkip = 0 };

    public bool DirectoryExists(string path) => Directory.Exists(path);

    public IReadOnlyList<FsEntry> List(string path)
    {
        var list = new List<FsEntry>();
        foreach (var info in new DirectoryInfo(path).EnumerateFileSystemInfos("*", Options))
        {
            list.Add(new FsEntry(info.Name, info.FullName, info.Attributes, info is FileInfo f ? f.Length : 0, info.LastWriteTimeUtc));
        }
        return list;
    }

    public DateTime GetLastWriteUtc(string path) => Directory.GetLastWriteTimeUtc(path);
}
