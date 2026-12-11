using System.Globalization;
using System.Runtime.InteropServices;
using Koma.Compressor.Engine;
using Koma.Contracts.Compressor;
using Koma.Hosting;
using Serilog;

namespace Koma.Compressor;

/// <summary>
/// El compresor sin ventana (<c>Koma.exe --headless …</c>, para scripts): las mismas opciones y la misma tubería que la
/// pantalla Comprimir, en este mismo proceso (sin módulo ni IPC), con el progreso en la consola y en
/// <c>Logs\headless-*.log</c>, y un código de salida.
/// </summary>
/// <remarks>
/// <code>
/// Koma.exe --headless [--each | --chapters | --redo] [--webp no|75|80|85|90] [--webp-chapters]
///          [--dest beside|review|done | --out &lt;carpeta&gt;] [--existing keep|replace|skip] [--recycle]
///          [--store] [--no-renumber] [--no-split] [--no-guess] [--rename-series] [--list &lt;archivo&gt;] &lt;rutas…&gt;
/// </code>
/// Por defecto: cada carpeta un CBZ, WebP 80, junto al original, «crear otro con (2)». <c>--data-dir</c> y
/// <c>--compress</c> se aceptan y se ignoran (los usa Koma.exe). Ctrl+C cancela lo que falta.
/// </remarks>
public static class CompressorHeadless
{
    /// <summary>Todo listo (o saltado porque ya existía).</summary>
    public const int Ok = 0;

    /// <summary>Al menos un CBZ falló.</summary>
    public const int SomeFailed = 1;

    /// <summary>Argumentos inválidos (ver <see cref="Usage"/>).</summary>
    public const int BadArguments = 2;

    /// <summary>Ninguna de las rutas da un CBZ.</summary>
    public const int NothingToDo = 5;

    /// <summary>Cancelado (Ctrl+C).</summary>
    public const int Canceled = 130;

    public const string Usage =
        "Uso: Koma.exe --headless [--each|--chapters|--redo] [--webp no|75|80|85|90] [--webp-chapters] " +
        "[--dest beside|review|done | --out <carpeta>] [--existing keep|replace|skip] [--recycle] [--store] " +
        "[--no-renumber] [--no-split] [--no-guess] [--rename-series] [--list <archivo>] <rutas…>";

    /// <summary>
    /// Lo que llama <c>Program.Main</c>: consola del proceso que lo lanzó (si hay), registro propio y Ctrl+C para cancelar.
    /// </summary>
    public static int Run(IReadOnlyList<string> args, AppPaths paths)
    {
        var attached = AttachConsole(AttachParentProcess);
        paths.EnsureCreated();
        KomaLogging.Configure(paths, "headless");
        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        Console.CancelKeyPress += onCancel;
        try
        {
            CompressorModuleHost.LowerPriority();
            // Con la salida redirigida (a un archivo o a otro programa) no hace falta consola: el identificador ya se heredó.
            var output = attached || Console.IsOutputRedirected ? Console.Out : TextWriter.Null;
            return RunAsync(args, CompressorSettings.FromPaths(paths), output, cts.Token).GetAwaiter().GetResult();
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
            Log.CloseAndFlush();
        }
    }

    /// <summary>Comprime lo pedido y espera a que termine. Escribe el avance en <paramref name="output"/>.</summary>
    public static async Task<int> RunAsync(IReadOnlyList<string> args, CompressorSettings settings, TextWriter output, CancellationToken ct = default)
    {
        if (!TryParse(args, out var request, out var error))
        {
            await output.WriteLineAsync(error);
            await output.WriteLineAsync(Usage);
            Log.Warning("Compresor sin ventana: {Error}", error);
            return BadArguments;
        }
        await using var engine = new CompressorEngine(settings, logger: null);
        EnqueueResult queued;
        try
        {
            queued = engine.Enqueue(request!);
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            await output.WriteLineAsync(e.Message);
            return BadArguments;
        }
        if (queued.Jobs.Count == 0)
        {
            await output.WriteLineAsync("Nada que comprimir: ninguna ruta tiene imágenes, archivos comprimidos ni PDF.");
            Log.Warning("Compresor sin ventana: nada que comprimir ({Paths})", string.Join(" | ", request!.Paths));
            return NothingToDo;
        }
        await output.WriteLineAsync($"Koma · compresor: {queued.Jobs.Count} CBZ · WebP {(request!.Options.WebpQuality?.ToString(CultureInfo.InvariantCulture) ?? "no")}");
        Log.Information("Compresor sin ventana: {Count} CBZ ({Paths})", queued.Jobs.Count, string.Join(" | ", request.Paths));
        var reported = new HashSet<string>();
        using var stop = ct.Register(() => engine.Cancel(null));
        var last = DateTime.MinValue;
        while (true)
        {
            var idle = engine.Idle;
            var finished = await Task.WhenAny(idle, Task.Delay(500, CancellationToken.None)) == idle;
            foreach (var j in engine.Jobs().Where(j => j.IsFinished && reported.Add(j.Id))) await ReportAsync(output, j);
            if (finished) break;
            if (DateTime.UtcNow - last >= TimeSpan.FromSeconds(2))
            {
                last = DateTime.UtcNow;
                var (s, _, _) = engine.Live.Snapshot(long.MaxValue);
                await output.WriteLineAsync($"  {s.CbzDone}/{s.CbzTotal} CBZ · {s.Pages:N0} págs. · {s.PagesPerSecond:0}/s · " +
                                            $"{Format.Bytes((long)s.BytesPerSecond)}/s · {Format.Bytes(s.SavedBytes)} ahorrados");
            }
        }
        var jobs = engine.Jobs();
        var done = jobs.Where(j => j.State == CompressJobState.Done).ToList();
        long before = done.Sum(j => j.InputBytes), after = done.Sum(j => j.OutputBytes);
        var failed = jobs.Count(j => j.State == CompressJobState.Failed);
        var canceled = jobs.Count(j => j.State == CompressJobState.Canceled);
        var summary = $"Terminado: {done.Count} listos, {jobs.Count(j => j.State == CompressJobState.Skipped)} saltados, {failed} con error"
                      + (canceled > 0 ? $", {canceled} cancelados" : "")
                      + (before > 0 ? $" · {Format.Bytes(before)} → {Format.Bytes(after)} ({1 - (double)after / before:P1} menos)" : "");
        await output.WriteLineAsync(summary);
        Log.Information("Compresor sin ventana: {Summary}", summary);
        return ct.IsCancellationRequested || canceled > 0 ? Canceled : failed > 0 ? SomeFailed : Ok;
    }

    private static Task ReportAsync(TextWriter output, CompressJobDto j)
    {
        var line = j.State switch
        {
            CompressJobState.Done => $"[listo] {j.Name} → {j.Output} ({Format.Bytes(j.InputBytes)} → {Format.Bytes(j.OutputBytes)}, {Format.Percent(j.InputBytes, j.OutputBytes)}) · {j.Summary}",
            CompressJobState.Skipped => $"[saltado] {j.Name}: ya existía {j.Output}",
            CompressJobState.Canceled => $"[cancelado] {j.Name}",
            _ => $"[error] {j.Name}: {j.Error}",
        };
        if (j.State == CompressJobState.Failed) Log.Warning("{Line}", line);
        else Log.Information("{Line}", line);
        return output.WriteLineAsync(line);
    }

    /// <summary>Interpreta los argumentos (los de modo de Koma.exe se saltan).</summary>
    public static bool TryParse(IReadOnlyList<string> args, out CompressRequest? request, out string? error)
    {
        request = null;
        error = null;
        var o = new CompressOptions(Destination: CompressDestination.BesideOriginal);
        var paths = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            string Value()
            {
                if (i + 1 >= args.Count || args[i + 1].Length == 0) throw new FormatException($"Falta el valor de {a}.");
                return args[++i];
            }
            try
            {
                switch (a.ToLowerInvariant())
                {
                    case LaunchOptions.HeadlessArg:
                    case "--compress":
                        break;
                    case LaunchOptions.DataDirArg:
                    case LaunchOptions.IdleTimeoutArg:
                        Value();
                        break;
                    case "--each":
                        o = o with { Mode = CompressMode.EachFolder };
                        break;
                    case "--chapters":
                        o = o with { Mode = CompressMode.Chapters };
                        break;
                    case "--redo":
                        o = o with { Mode = CompressMode.Redo };
                        break;
                    case "--webp":
                        var w = Value();
                        if (w.Equals("no", StringComparison.OrdinalIgnoreCase)) o = o with { WebpQuality = null };
                        else if (int.TryParse(w, NumberStyles.None, CultureInfo.InvariantCulture, out var q) && CompressorModule.IsValidQuality(q)) o = o with { WebpQuality = q };
                        else throw new FormatException($"--webp espera no, 75, 80, 85 o 90: «{w}».");
                        break;
                    case "--webp-chapters":
                        o = o with { WebpForChapters = true };
                        break;
                    case "--dest":
                        var d = Value().ToLowerInvariant();
                        o = o with
                        {
                            Destination = d switch
                            {
                                "beside" or "junto" => CompressDestination.BesideOriginal,
                                "review" or "revisar" => CompressDestination.Review,
                                "done" or "listos" => CompressDestination.Done,
                                _ => throw new FormatException($"--dest espera beside, review o done: «{d}»."),
                            },
                        };
                        break;
                    case "--out":
                        var dir = Value();
                        if (!Path.IsPathFullyQualified(dir)) throw new FormatException($"--out necesita una ruta completa: «{dir}».");
                        o = o with { Destination = CompressDestination.Folder, OutputFolder = dir };
                        break;
                    case "--existing":
                        var e = Value().ToLowerInvariant();
                        o = o with
                        {
                            Existing = e switch
                            {
                                "keep" or "keepboth" => ExistingFileMode.KeepBoth,
                                "replace" => ExistingFileMode.Replace,
                                "skip" => ExistingFileMode.Skip,
                                _ => throw new FormatException($"--existing espera keep, replace o skip: «{e}»."),
                            },
                        };
                        break;
                    case "--recycle":
                        o = o with { RecycleOriginals = true };
                        break;
                    case "--store":
                        o = o with { Store = true };
                        break;
                    case "--no-renumber":
                        o = o with { Renumber = false };
                        break;
                    case "--no-split":
                        o = o with { SplitStrips = false };
                        break;
                    case "--no-guess":
                        o = o with { GuessInfo = false };
                        break;
                    case "--rename-series":
                        o = o with { RenameBySeries = true };
                        break;
                    case "--list":
                        // Muchísimas rutas (el menú del Explorador) van en un archivo, una por línea.
                        var list = Value();
                        if (!File.Exists(list)) throw new FormatException($"No existe la lista: «{list}».");
                        paths.AddRange(File.ReadAllLines(list).Select(l => l.Trim()).Where(l => l.Length > 0));
                        break;
                    default:
                        if (a.StartsWith('-')) throw new FormatException($"Argumento desconocido: «{a}».");
                        paths.Add(a);
                        break;
                }
            }
            catch (FormatException x)
            {
                error = x.Message;
                return false;
            }
        }
        var relative = paths.FirstOrDefault(p => !Path.IsPathFullyQualified(p));
        if (relative is not null)
        {
            error = $"Las rutas tienen que ser completas: «{relative}».";
            return false;
        }
        if (paths.Count == 0)
        {
            error = "Faltan las rutas que comprimir.";
            return false;
        }
        request = new CompressRequest(paths, o);
        return true;
    }

    private const int AttachParentProcess = -1;

    /// <summary>Koma.exe es una aplicación de ventana: para escribir en la consola de quien lo lanzó hay que pegarse a ella.</summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int processId);
}
