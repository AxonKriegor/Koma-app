using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Koma.Data;
using Koma.App.Settings;
using Koma.Hosting;
using Microsoft.Extensions.Logging;

namespace Koma.App.Updates;

/// <summary>
/// Busca la última versión publicada, descarga su instalador, comprueba que sea íntegro y esté firmado por quien firmó
/// esta copia de Koma, y lo lanza en modo silencioso (el instalador vuelve a abrir Koma al terminar).
/// </summary>
internal sealed class UpdateService(ISettingsStore settings, AppPaths paths, ILoggerFactory logs)
{
    /// <summary>Sujeto del certificado propio con que se firmaron las versiones hasta la 0.15 (D-07).</summary>
    public const string OwnCertificate = "CN=Koma";

    /// <summary>Argumentos del instalador al actualizar desde Koma: sin preguntas y, al final, Koma abierto otra vez.</summary>
    public const string InstallerArguments = "/SILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /KOMAUPDATE=1";

    private static readonly HttpClient Http = CreateClient();
    private readonly ILogger _log = logs.CreateLogger("Koma.Updates");

    public string DownloadDirectory => Path.Combine(paths.DataDirectory, "Actualizaciones");

    public async Task<UpdateSettings> LoadSettingsAsync(CancellationToken ct = default) =>
        await settings.GetAsync<UpdateSettings>(UpdateSettings.Key, SettingsJson.Options, ct) ?? new UpdateSettings();

    public Task SaveSettingsAsync(UpdateSettings value, CancellationToken ct = default) =>
        settings.SetAsync(UpdateSettings.Key, value, SettingsJson.Options, ct);

    /// <summary>La última versión publicada, o null si no hay ninguna (todavía) o no es posterior a esta.</summary>
    /// <exception cref="HttpRequestException">Sin conexión o GitHub no respondió bien.</exception>
    public async Task<UpdateRelease?> CheckAsync(CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, UpdateFeed.LatestApi);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        using var response = await Http.SendAsync(request, ct);
        var saved = await LoadSettingsAsync(ct);
        await SaveSettingsAsync(saved with { LastCheck = DateTimeOffset.UtcNow }, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null; // repositorio sin versiones publicadas
        response.EnsureSuccessStatusCode();
        var release = UpdateFeed.Parse(await response.Content.ReadAsStringAsync(ct));
        _log.LogInformation("Actualizaciones: última publicada {Version}, esta {Current}", release?.Version ?? "ninguna", KomaVersion.Current);
        return release is not null && UpdateFeed.IsNewer(release.Version, KomaVersion.Current) ? release : null;
    }

    /// <summary>Descarga el instalador y lo comprueba. Devuelve su ruta.</summary>
    /// <exception cref="UpdateException">El archivo no es el que se publicó o no está firmado como corresponde.</exception>
    public async Task<string> DownloadAsync(UpdateRelease release, IProgress<double>? progress, CancellationToken ct = default)
    {
        Directory.CreateDirectory(DownloadDirectory);
        foreach (var old in Directory.EnumerateFiles(DownloadDirectory))
        {
            try { File.Delete(old); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        var target = Path.Combine(DownloadDirectory, release.FileName);
        var partial = target + ".descarga";
        using (var response = await Http.GetAsync(release.Download, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? release.Size;
            await using var input = await response.Content.ReadAsStreamAsync(ct);
            await using var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
            var buffer = new byte[1 << 16];
            long done = 0;
            int read;
            while ((read = await input.ReadAsync(buffer, ct)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), ct);
                done += read;
                if (total > 0) progress?.Report(Math.Min(1, (double)done / total));
            }
        }
        File.Move(partial, target, overwrite: true);

        var problem = Check(target, release, Environment.ProcessPath is { } exe ? Authenticode.Signer(exe) : null, Authenticode.IsTrusted, Authenticode.Signer);
        if (problem is not null)
        {
            _log.LogWarning("Actualizaciones: {File} rechazado: {Problem}", target, problem);
            try { File.Delete(target); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw new UpdateException(problem);
        }
        _log.LogInformation("Actualizaciones: {File} descargado y comprobado", target);
        return target;
    }

    /// <summary>
    /// Lo que se exige al instalador descargado; null si está bien. Firmado por el mismo que firmó esta copia de Koma (o,
    /// viniendo de una versión con el certificado propio, por un certificado que Windows acepte).
    /// </summary>
    public static string? Check(string file, UpdateRelease release, string? runningSigner, Func<string, bool> trusted, Func<string, string?> signerOf)
    {
        var info = new FileInfo(file);
        if (release.Size > 0 && info.Length != release.Size) return "El archivo descargado no tiene el tamaño publicado.";
        if (release.Sha256 is { } expected)
        {
            using var stream = info.OpenRead();
            if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(stream)), expected, StringComparison.OrdinalIgnoreCase))
                return "El archivo descargado no coincide con el publicado.";
        }
        if (runningSigner is null) return "Esta copia de Koma no está firmada, así que no se puede comprobar el instalador. Descárgalo desde la página de versiones.";
        var signer = signerOf(file);
        if (signer is null) return "El instalador descargado no está firmado.";
        if (!trusted(file)) return "Windows no acepta la firma del instalador descargado.";
        if (!string.Equals(signer, runningSigner, StringComparison.Ordinal) && !string.Equals(runningSigner, OwnCertificate, StringComparison.Ordinal))
            return $"El instalador está firmado por otro autor ({signer}).";
        return null;
    }

    /// <summary>Lanza el instalador (sin permisos de administrador: Koma se instala para el usuario). Quien llama cierra Koma.</summary>
    public void Launch(string installer)
    {
        _log.LogInformation("Actualizaciones: se lanza {Installer} {Arguments}", installer, InstallerArguments);
        using var _ = Process.Start(new ProcessStartInfo(installer, InstallerArguments) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(installer)! });
    }

    private static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Koma", KomaVersion.Current));
        return http;
    }
}

/// <summary>El instalador descargado no pasó las comprobaciones; el mensaje es para el usuario.</summary>
internal sealed class UpdateException(string message) : Exception(message);
