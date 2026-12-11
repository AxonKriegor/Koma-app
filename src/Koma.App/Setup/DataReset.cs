using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using Koma.Hosting;

namespace Koma.App.Setup;

/// <summary>
/// «Empezar de cero»: borra todo lo que hay en la carpeta de datos de Koma (bases, ajustes, claves, copias, caché y
/// registros) para que vuelva a abrirse como recién instalado, con la primera configuración. Nunca toca las carpetas de
/// la biblioteca (mangas, series, CBZ), que están fuera.
/// </summary>
/// <remarks>
/// Los archivos están abiertos mientras Koma corre, así que lo hace otro proceso: el shell lanza
/// <c>Koma.exe [--data-dir …] --setup reset-data &lt;pid del shell&gt; [&lt;copia.zip&gt;]</c> y se cierra; ese proceso espera a que
/// el shell (y con él sus módulos, que van en su Job Object) termine, guarda la copia si se pidió, borra y vuelve a abrir
/// Koma. Si algo sale mal deja <see cref="NoticeFile"/> en la carpeta de datos y el shell lo muestra al abrir.
/// </remarks>
internal static class DataReset
{
    public const string Action = "reset-data";

    /// <summary>Aviso para el próximo arranque del shell (si no se pudo hacer la copia o quedó algo sin borrar).</summary>
    public const string NoticeFile = "empezar-de-cero.txt";

    /// <summary>Lo que no va en la copia: se rehace solo.</summary>
    private static readonly string[] NotInBackup = ["Logs", "Cache", "Work"];

    /// <summary>Lanza el proceso que borra (el shell tiene que cerrarse justo después).</summary>
    public static void Start(int shellProcessId, string? backupZip, string? dataDirectoryArgument)
    {
        var psi = new ProcessStartInfo(Environment.ProcessPath ?? throw new InvalidOperationException("No se sabe la ruta del exe.")) { UseShellExecute = false };
        if (dataDirectoryArgument is not null)
        {
            psi.ArgumentList.Add(LaunchOptions.DataDirArg);
            psi.ArgumentList.Add(dataDirectoryArgument);
        }
        psi.ArgumentList.Add(LaunchOptions.SetupArg);
        psi.ArgumentList.Add(Action);
        psi.ArgumentList.Add(shellProcessId.ToString(CultureInfo.InvariantCulture));
        if (backupZip is not null) psi.ArgumentList.Add(backupZip);
        Process.Start(psi)?.Dispose();
    }

    /// <summary><c>--setup reset-data &lt;pid&gt; [&lt;zip&gt;]</c>. Su registro va a %TEMP% (la carpeta de datos se borra).</summary>
    public static int Run(IReadOnlyList<string> args, LaunchOptions options, AppPaths paths)
    {
        var logFile = Path.Combine(Path.GetTempPath(), "Koma-empezar-de-cero.log");
        void Note(string message)
        {
            try { File.AppendAllText(logFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }

        if (args.Count < 2 || !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var pid)) return ExitCodes.BadArguments;
        var zip = args.Count > 2 ? args[2] : null;
        Note($"Empezar de cero en {paths.DataDirectory} (shell {pid}{(zip is null ? "" : ", copia en " + zip)})");
        WaitForExit(pid, TimeSpan.FromSeconds(60), Note);

        var result = Wipe(paths.DataDirectory, zip, TimeSpan.FromSeconds(30), Note);
        if (result.Notice is { } notice)
        {
            try
            {
                Directory.CreateDirectory(paths.DataDirectory);
                File.WriteAllText(Path.Combine(paths.DataDirectory, NoticeFile), notice);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Note("No se pudo dejar el aviso: " + e.Message); }
        }
        Note(result.Notice ?? "Hecho: la carpeta de datos quedó vacía.");

        // Koma otra vez, como recién instalado (o como estaba, si no se pudo hacer la copia).
        try
        {
            var psi = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
            if (options.DataDirectory is not null)
            {
                psi.ArgumentList.Add(LaunchOptions.DataDirArg);
                psi.ArgumentList.Add(options.DataDirectory);
            }
            Process.Start(psi)?.Dispose();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { Note("No se pudo volver a abrir Koma: " + e.Message); }
        return result.Notice is null ? ExitCodes.Ok : ExitCodes.Error;
    }

    /// <param name="Notice">null si salió todo bien; si no, qué pasó (para el usuario).</param>
    internal sealed record WipeResult(string? Notice, IReadOnlyList<string> Left);

    /// <summary>
    /// Guarda la copia (si se pidió; si falla, no se borra nada) y vacía <paramref name="dataDirectory"/> (la carpeta en sí
    /// queda). Reintenta lo que siga abierto hasta <paramref name="patience"/>.
    /// </summary>
    internal static WipeResult Wipe(string dataDirectory, string? backupZip, TimeSpan patience, Action<string>? note = null)
    {
        note ??= _ => { };
        if (!Directory.Exists(dataDirectory)) return new(null, []);
        if (!LooksLikeKomaData(dataDirectory))
            return new($"No se borró nada: «{dataDirectory}» no parece la carpeta de datos de Koma.", []);

        if (backupZip is not null)
        {
            try
            {
                Backup(dataDirectory, backupZip);
                note($"Copia guardada: {backupZip}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                note("La copia falló: " + e);
                return new($"No se empezó de cero: no se pudo guardar la copia en «{backupZip}» ({e.Message}). Tus datos siguen como estaban.", []);
            }
        }

        var deadline = DateTime.UtcNow + patience;
        List<string> left;
        while (true)
        {
            left = [];
            foreach (var entry in Directory.EnumerateFileSystemEntries(dataDirectory).ToList())
            {
                try
                {
                    if (Directory.Exists(entry))
                    {
                        foreach (var file in Directory.EnumerateFiles(entry, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
                        Directory.Delete(entry, recursive: true);
                    }
                    else
                    {
                        File.SetAttributes(entry, FileAttributes.Normal);
                        File.Delete(entry);
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    left.Add(Path.GetFileName(entry));
                }
            }
            if (left.Count == 0 || DateTime.UtcNow >= deadline) break;
            Thread.Sleep(500);
        }
        if (left.Count == 0) return new(null, []);
        note("Quedó sin borrar: " + string.Join(", ", left));
        return new($"Koma empezó de cero, pero no pudo borrar lo siguiente (¿estaba abierto en otro programa?): {string.Join(", ", left)}. " +
                   $"Está en {dataDirectory}.", left);
    }

    /// <summary>La carpeta de datos de Koma tiene su core.db: así nunca se vacía otra carpeta por un --data-dir equivocado.</summary>
    private static bool LooksLikeKomaData(string directory)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (Path.GetPathRoot(full) is { } root && string.Equals(Path.TrimEndingDirectorySeparator(root), full, StringComparison.OrdinalIgnoreCase)) return false;
        return File.Exists(Path.Combine(full, "core.db"));
    }

    /// <summary>Un .zip con todo menos registros, caché y temporales; se escribe a un .part y se renombra al terminar.</summary>
    internal static void Backup(string dataDirectory, string zipPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(zipPath))!);
        var part = zipPath + ".part";
        using (var zip = ZipFile.Open(part, ZipArchiveMode.Create))
        {
            foreach (var file in Directory.EnumerateFiles(dataDirectory, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(dataDirectory, file);
                var top = relative.Split(Path.DirectorySeparatorChar, 2)[0];
                if (relative.Contains(Path.DirectorySeparatorChar) && NotInBackup.Contains(top, StringComparer.OrdinalIgnoreCase)) continue;
                if (string.Equals(Path.GetFullPath(file), Path.GetFullPath(part), StringComparison.OrdinalIgnoreCase)) continue;
                zip.CreateEntryFromFile(file, relative.Replace('\\', '/'), CompressionLevel.Fastest);
            }
        }
        File.Move(part, zipPath, overwrite: true);
    }

    private static void WaitForExit(int processId, TimeSpan timeout, Action<string> note)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            if (!process.WaitForExit(timeout)) note($"El shell {processId} no se cerró a tiempo: se sigue igual.");
        }
        catch (ArgumentException)
        {
            // ya se había cerrado
        }
    }
}
