using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Koma.Contracts.Series;
using Koma.Player.Engine;
using Koma.Series.Views;
using Microsoft.Extensions.Logging;

namespace Koma.App.Player;

/// <summary>
/// <see cref="IEpisodeThumbnails"/> con LibVLC, en Cache\Miniaturas. El nombre sale de la ruta, el tamaño y la fecha del vídeo:
/// si el archivo cambia, se genera otra. Dos a la vez como mucho; las que fallan no se reintentan hasta reiniciar Koma.
/// </summary>
internal sealed class EpisodeThumbnails(string directory, ILogger log) : IEpisodeThumbnails, IDisposable
{
    public const int Width = 400;

    private readonly SemaphoreSlim _gate = new(2);
    private readonly ConcurrentDictionary<string, Task<string?>> _running = new();
    private readonly ConcurrentDictionary<string, bool> _failed = new();
    private readonly Lazy<VlcThumbnailer> _vlc = new(() => new VlcThumbnailer());

    public Task<string?> GetAsync(EpisodeFileInfo file, CancellationToken cancellationToken = default)
    {
        var info = new FileInfo(file.FullPath);
        if (!info.Exists) return Task.FromResult<string?>(null);
        var output = Path.Combine(directory, Key(info) + ".jpg");
        if (File.Exists(output)) return Task.FromResult<string?>(output);
        if (_failed.ContainsKey(output)) return Task.FromResult<string?>(null);
        var task = _running.GetOrAdd(output, _ => CreateAsync(info.FullName, output, cancellationToken));
        return task;
    }

    private async Task<string?> CreateAsync(string video, string output, CancellationToken ct)
    {
        try
        {
            await _gate.WaitAsync(ct);
            try
            {
                if (await Task.Run(() => _vlc.Value.SaveAsync(video, output, Width, ct), ct)) return output;
                _failed[output] = true;
                return null;
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            return null; // se pidió otra temporada: se generará cuando vuelva a hacer falta
        }
        catch (Exception e)
        {
            _failed[output] = true;
            log.LogWarning("No se pudo sacar la miniatura de {Video}: {Error}", video, e.Message);
            return null;
        }
        finally
        {
            _running.TryRemove(output, out _);
        }
    }

    private static string Key(FileInfo video)
    {
        var text = $"{video.FullName.ToUpperInvariant()}|{video.Length}|{video.LastWriteTimeUtc.Ticks}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..24].ToLowerInvariant();
    }

    public void Dispose()
    {
        if (_vlc.IsValueCreated) _vlc.Value.Dispose();
        _gate.Dispose();
    }
}
