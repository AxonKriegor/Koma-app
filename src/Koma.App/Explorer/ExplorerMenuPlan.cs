using System.IO;
using System.Text;
using Koma.Core.Imaging;

namespace Koma.App.Explorer;

/// <summary>Una opción del submenú «Koma» del Explorador.</summary>
/// <param name="Flag">Argumento de Koma.exe: <c>--open</c>, <c>--compress</c>, <c>--chapters</c> o <c>--edit</c>.</param>
public sealed record ExplorerMenuCommand(string Id, string Title, string Flag);

/// <summary>
/// Qué opciones del menú contextual se muestran según lo elegido en el Explorador y con qué argumentos se lanza Koma.exe.
/// Sin nada de COM ni de interfaz: lo usan el menú de Windows 11 (<see cref="KomaRootCommand"/>) y las pruebas. Incluye
/// .tar y .cbt.
/// </summary>
public static class ExplorerMenuPlan
{
    public static readonly ExplorerMenuCommand Open = new("abrir", "Abrir con el lector", "--open");
    public static readonly ExplorerMenuCommand Compress = new("comprimir", "Comprimir a CBZ", "--compress");
    public static readonly ExplorerMenuCommand Chapters = new("capitulos", "Un CBZ por capítulo", "--chapters");
    public static readonly ExplorerMenuCommand Edit = new("editar", "Editar CBZ", "--edit");

    /// <summary>Todas, en el orden del submenú (cada una se muestra u oculta según lo elegido).</summary>
    public static readonly IReadOnlyList<ExplorerMenuCommand> All = [Open, Compress, Chapters, Edit];

    /// <summary>Lo que abre el lector y convierte el compresor.</summary>
    public static readonly HashSet<string> ArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cbz", ".cbr", ".cb7", ".cbt", ".zip", ".rar", ".7z", ".tar", ".pdf",
    };

    /// <summary>Más que esto a la vez no se abre en el lector (sería una ventana por cada uno).</summary>
    public const int MaxOpen = 10;

    /// <summary>Más largo que esto, las rutas se reparten en varias llamadas (el límite de Windows es 32 767 caracteres).</summary>
    public const int MaxCommandLine = 30000;

    /// <summary>Opciones que sirven para todo lo elegido (vacío: el menú no aparece).</summary>
    /// <param name="isDirectory">Para las pruebas; por defecto, <see cref="Directory.Exists(string)"/>.</param>
    /// <param name="hasImages">Si una carpeta tiene imágenes sueltas (se abre en el lector como un capítulo).</param>
    public static IReadOnlyList<ExplorerMenuCommand> For(IReadOnlyList<string> paths, Func<string, bool>? isDirectory = null, Func<string, bool>? hasImages = null)
    {
        isDirectory ??= Directory.Exists;
        hasImages ??= FolderHasImages;
        if (paths.Count == 0) return [];
        int dirs = 0, cbz = 0, archives = 0, images = 0;
        var readable = 0; // lo que el lector abre: comprimidos, PDF y carpetas con imágenes
        foreach (var p in paths)
        {
            if (isDirectory(p))
            {
                dirs++;
                if (paths.Count <= MaxOpen && hasImages(p)) readable++;
            }
            else if (Path.GetExtension(p).Equals(".cbz", StringComparison.OrdinalIgnoreCase))
            {
                cbz++;
                readable++;
            }
            else if (ArchiveExtensions.Contains(Path.GetExtension(p)))
            {
                archives++;
                readable++;
            }
            else if (ImageFormat.IsImageName(p))
            {
                images++;
            }
            else
            {
                return []; // algo que no es para Koma
            }
        }

        var n = paths.Count;
        var list = new List<ExplorerMenuCommand>();
        if (readable == n && n <= MaxOpen) list.Add(Open);
        // Comprimir: carpetas, imágenes sueltas y comprimidos que no son CBZ (un CBZ ya lo es: para eso está «Editar»).
        if (cbz == 0) list.Add(Compress);
        if (dirs == n) list.Add(Chapters);
        if (cbz == 1 && n == 1) list.Add(Edit);
        return list;
    }

    /// <summary>
    /// Argumentos de Koma.exe para una opción, en una o más tandas que caben cada una en una línea de comandos. Con
    /// <c>--open</c> cada ruta lleva su propio <c>--open</c>; con <c>--edit</c> solo va la primera.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<string>> Batches(ExplorerMenuCommand command, IReadOnlyList<string> paths)
    {
        var batches = new List<IReadOnlyList<string>>();
        if (paths.Count == 0) return batches;
        if (command == Edit) return [[Edit.Flag, paths[0]]];

        var current = new List<string>();
        var length = 0;
        foreach (var p in paths)
        {
            string[] tokens = command == Open ? [Open.Flag, p] : [p];
            var extra = tokens.Sum(t => Quote(t).Length + 1);
            var flagLength = command == Open ? 0 : command.Flag.Length;
            if (current.Count > 0 && flagLength + length + extra > MaxCommandLine)
            {
                batches.Add(Finish(command, current));
                current = [];
                length = 0;
            }
            current.AddRange(tokens);
            length += extra;
        }
        batches.Add(Finish(command, current));
        return batches;
    }

    /// <summary>Una línea de comandos con cada argumento entre comillas cuando hace falta.</summary>
    public static string CommandLine(IReadOnlyList<string> args)
    {
        var sb = new StringBuilder();
        foreach (var a in args)
        {
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(a.StartsWith("--", StringComparison.Ordinal) ? a : Quote(a));
        }
        return sb.ToString();
    }

    /// <summary>Entre comillas; una barra final se duplica para que no escape la comilla («D:\» → "D:\\").</summary>
    public static string Quote(string path) => "\"" + (path.EndsWith('\\') ? path + "\\" : path) + "\"";

    private static List<string> Finish(ExplorerMenuCommand command, List<string> tokens) =>
        command == Open ? tokens : [command.Flag, .. tokens];

    /// <summary>Una carpeta con alguna imagen directamente dentro (sin bajar a subcarpetas: es rápido).</summary>
    private static bool FolderHasImages(string folder)
    {
        try
        {
            return Directory.EnumerateFiles(folder).Take(500).Any(ImageFormat.IsImageName);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
