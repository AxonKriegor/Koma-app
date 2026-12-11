using System.Globalization;
using Koma.Contracts;

namespace Koma.Hosting;

/// <summary>Para qué arrancó este <c>Koma.exe</c> (D-13): lo decide el primer argumento de modo que aparezca.</summary>
public enum LaunchMode
{
    /// <summary>Sin argumento de modo: la ventana principal, con su supervisor.</summary>
    Shell,
    Module,
    Reader,
    PdfRender,
    MenuServer,
    Headless,
    SelfTest,
    /// <summary>Pasos del instalador (certificado, cortafuegos, menú de Windows 11) sin ventana ni consola.</summary>
    Setup,
    /// <summary>El reproductor de Koma con un episodio de Series (<c>--player &lt;episodio&gt;</c>), una ventana por proceso.</summary>
    Player,
}

/// <summary>
/// Argumentos de <c>Koma.exe</c> (tabla «Argumentos» de arquitectura.md). Los modos internos (<c>--module</c>,
/// <c>--reader</c>, <c>--pdf-render</c>, <c>--menu-server</c>/<c>-Embedding</c>) no abren el shell; el resto de
/// argumentos que no se reconocen se conservan en <see cref="Extra"/> para pasárselos al shell ya abierto.
/// </summary>
public sealed class LaunchOptions
{
    public const string ModuleArg = "--module";
    public const string ReaderArg = "--reader";
    public const string PlayerArg = "--player";
    public const string PdfRenderArg = "--pdf-render";
    public const string MenuServerArg = "--menu-server";
    public const string HeadlessArg = "--headless";
    public const string SelfTestArg = "--selftest";
    public const string SetupArg = "--setup";
    public const string DataDirArg = "--data-dir";
    public const string PageArg = "--page";
    public const string MinimizedArg = "--minimized";
    public const string OpenArg = "--open";
    public const string IdleTimeoutArg = "--idle-timeout";

    private LaunchOptions(IReadOnlyList<string> raw) => Raw = raw;

    public LaunchMode Mode { get; private set; } = LaunchMode.Shell;
    public IReadOnlyList<string> Raw { get; }

    /// <summary>Con <see cref="LaunchMode.Module"/>: «manga», «series», «compressor», «server» o «echo».</summary>
    public string? ModuleId { get; private set; }

    /// <summary>Con <see cref="LaunchMode.Reader"/>: qué abrir.</summary>
    public ReadRequest? Reader { get; private set; }

    /// <summary>Con <see cref="LaunchMode.Player"/>: el id del episodio de Series.</summary>
    public int? PlayerEpisodeId { get; private set; }

    /// <summary>Con <see cref="LaunchMode.PdfRender"/>, <see cref="LaunchMode.MenuServer"/> o <see cref="LaunchMode.Setup"/>: todo lo que va detrás, tal cual.</summary>
    public IReadOnlyList<string> HelperArgs { get; private set; } = [];

    public string? DataDirectory { get; private set; }

    /// <summary><c>--page &lt;Pantalla&gt;[:id]</c>: pantalla y parámetro opcional.</summary>
    public string? Page { get; private set; }
    public string? PageParameter { get; private set; }

    public bool Minimized { get; private set; }

    /// <summary>Con <see cref="LaunchMode.Module"/>: segundos sin trabajo ni clientes antes de cerrarse solo.</summary>
    public TimeSpan? IdleTimeout { get; private set; }

    /// <summary>Archivos para el lector (<c>--open</c> o rutas sueltas).</summary>
    public IReadOnlyList<string> OpenFiles => _open;

    /// <summary>Argumentos que este parser no interpreta (<c>--compress</c>, <c>--each</c>…); los recibe el shell.</summary>
    public IReadOnlyList<string> Extra => _extra;

    private readonly List<string> _open = [];
    private readonly List<string> _extra = [];

    /// <summary>Interpreta los argumentos. Lanza <see cref="LaunchArgumentException"/> si un argumento le falta su valor o es inválido.</summary>
    public static LaunchOptions Parse(IReadOnlyList<string> args)
    {
        var o = new LaunchOptions([.. args]);
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            switch (a.ToLowerInvariant())
            {
                case PdfRenderArg:
                    // El ayudante de PDF se lleva todo lo que sigue (ruta, calidad, páginas).
                    o.SetMode(LaunchMode.PdfRender, a);
                    o.HelperArgs = [.. args.Skip(i + 1)];
                    return o;
                case SetupArg:
                    // El instalador: se lleva todo lo que sigue (acciones y sus valores).
                    o.SetMode(LaunchMode.Setup, a);
                    o.HelperArgs = [.. args.Skip(i + 1)];
                    return o;
                case MenuServerArg:
                case "-embedding":
                case "/embedding":
                    o.SetMode(LaunchMode.MenuServer, a);
                    // «--menu-server {clsid} segundos» (pruebas): se pasan tal cual.
                    o.HelperArgs = [.. args.Skip(i + 1)];
                    return o;
                case ModuleArg:
                    o.SetMode(LaunchMode.Module, a);
                    var id = Value(args, ref i, a).ToLowerInvariant();
                    if (!ModuleIds.IsKnown(id)) throw new LaunchArgumentException($"Módulo desconocido: «{id}».");
                    o.ModuleId = id;
                    break;
                case ReaderArg:
                    o.SetMode(LaunchMode.Reader, a);
                    o.Reader = ReaderArgument.Parse(Value(args, ref i, a));
                    break;
                case PlayerArg:
                    o.SetMode(LaunchMode.Player, a);
                    var episode = Value(args, ref i, a);
                    if (!int.TryParse(episode, NumberStyles.None, CultureInfo.InvariantCulture, out var episodeId) || episodeId < 1)
                        throw new LaunchArgumentException($"--player espera el id de un episodio: «{episode}».");
                    o.PlayerEpisodeId = episodeId;
                    break;
                case HeadlessArg:
                    o.SetMode(LaunchMode.Headless, a);
                    break;
                case SelfTestArg:
                    o.SetMode(LaunchMode.SelfTest, a);
                    break;
                case DataDirArg:
                    var dir = Value(args, ref i, a);
                    if (!Path.IsPathFullyQualified(dir)) throw new LaunchArgumentException($"--data-dir necesita una ruta completa: «{dir}».");
                    o.DataDirectory = Path.GetFullPath(dir);
                    break;
                case PageArg:
                    var page = Value(args, ref i, a).Split(':', 2);
                    o.Page = page[0];
                    o.PageParameter = page.Length > 1 && page[1].Length > 0 ? page[1] : null;
                    break;
                case MinimizedArg:
                    o.Minimized = true;
                    break;
                case IdleTimeoutArg:
                    var s = Value(args, ref i, a);
                    if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) || seconds <= 0)
                        throw new LaunchArgumentException($"--idle-timeout espera segundos: «{s}».");
                    o.IdleTimeout = TimeSpan.FromSeconds(seconds);
                    break;
                case OpenArg:
                    o._open.Add(Value(args, ref i, a));
                    break;
                default:
                    // Una ruta suelta (doble clic en un .cbz asociado) se abre en el lector; lo demás, para el shell.
                    if (!a.StartsWith('-') && Path.IsPathFullyQualified(a)) o._open.Add(a);
                    else o._extra.Add(a);
                    break;
            }
        }
        return o;
    }

    /// <summary>Como <see cref="Parse"/>, sin excepción.</summary>
    public static bool TryParse(IReadOnlyList<string> args, out LaunchOptions? options, out string? error)
    {
        try
        {
            options = Parse(args);
            error = null;
            return true;
        }
        catch (LaunchArgumentException e)
        {
            options = null;
            error = e.Message;
            return false;
        }
    }

    /// <summary>Argumentos para lanzar un proceso de módulo con la misma carpeta de datos.</summary>
    public static IReadOnlyList<string> ForModule(string moduleId, string? dataDirectory, TimeSpan? idleTimeout = null)
    {
        var list = new List<string> { ModuleArg, moduleId };
        if (dataDirectory is not null) list.AddRange([DataDirArg, dataDirectory]);
        if (idleTimeout is { } t) list.AddRange([IdleTimeoutArg, t.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)]);
        return list;
    }

    private void SetMode(LaunchMode mode, string arg)
    {
        if (Mode != LaunchMode.Shell && Mode != mode) throw new LaunchArgumentException($"«{arg}» no se puede combinar con el modo {Mode}.");
        Mode = mode;
    }

    private static string Value(IReadOnlyList<string> args, ref int i, string name)
    {
        if (i + 1 >= args.Count || args[i + 1].Length == 0) throw new LaunchArgumentException($"Falta el valor de {name}.");
        return args[++i];
    }
}

public sealed class LaunchArgumentException(string message) : Exception(message);

/// <summary>
/// Formato de <c>--reader</c>: una ruta completa (<c>D:\Manga\x.cbz</c>) o <c>&lt;serie&gt;:&lt;cap&gt;[:&lt;pág&gt;]</c>.
/// Una ruta lleva «:\» o barras, así que no se confunde con el segundo.
/// </summary>
public static class ReaderArgument
{
    public static ReadRequest Parse(string value)
    {
        if (Path.IsPathFullyQualified(value) || value.Contains('\\') || value.Contains('/'))
            return ReadRequest.ForFile(value);
        var parts = value.Split(':');
        if (parts.Length is < 2 or > 3 || parts[0].Length == 0 || parts[1].Length == 0)
            throw new LaunchArgumentException($"--reader espera una ruta o <serie>:<cap>[:<pág>]: «{value}».");
        int? page = null;
        if (parts.Length == 3)
        {
            if (!int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var p) || p < 1)
                throw new LaunchArgumentException($"Página inválida en --reader: «{parts[2]}».");
            page = p;
        }
        return ReadRequest.ForChapter(parts[0], parts[1], page);
    }

    public static string Format(ReadRequest request)
    {
        if (request.FilePath is { } file) return file;
        if (request.SeriesId is null || request.Chapter is null) throw new ArgumentException("La petición no tiene ni archivo ni capítulo.", nameof(request));
        return request.Page is { } p
            ? string.Create(CultureInfo.InvariantCulture, $"{request.SeriesId}:{request.Chapter}:{p}")
            : $"{request.SeriesId}:{request.Chapter}";
    }
}
