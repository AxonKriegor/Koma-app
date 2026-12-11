using System.ComponentModel;
using Koma.Contracts.Series;
using Koma.Core;
using Koma.Core.IO;
using Koma.Hosting.Modules;
using Koma.Series.Catalog;
using Koma.Series.Domain;
using Koma.Series.Persistence;
using Koma.Series.Playback;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Koma.Series.Services;

/// <summary>Error de reproducción con un mensaje que se puede mostrar al usuario.</summary>
public sealed class PlaybackException(PlaybackError error, string message, Exception? inner = null) : Exception(message, inner)
{
    public PlaybackError Error { get; } = error;
}

public sealed record PlaybackStarted(long SessionId, string PlayerName, string FilePath);

/// <summary>
/// Abre episodios en el reproductor externo (D-04) y registra la sesión. Nunca marca un episodio como
/// visto: abrir no equivale a ver. El cierre del reproductor se anota, pero no se considera tiempo visto. Mientras el
/// reproductor está abierto el módulo cuenta como ocupado (si no, podría cerrarse por inactividad sin anotar el cierre).
/// </summary>
public sealed class PlaybackService(
    IDbContextFactory<SeriesDbContext> contextFactory,
    SeriesSettings settings,
    PlayerLocator locator,
    IProcessLauncher launcher,
    IClock clock,
    ILogger<PlaybackService> logger,
    ModuleWorkTracker? work = null)
{
    /// <summary>Reproductores compatibles encontrados en el equipo, en orden de preferencia.</summary>
    public IReadOnlyList<DetectedPlayer> Detect() =>
        new[] { PlayerKind.Vlc, PlayerKind.MpcHc }
            .Select(k => (Kind: k, Path: locator.Find(k)))
            .Where(x => x.Path is not null)
            .Select(x => new DetectedPlayer(x.Kind, x.Path!, PlayerRules.DefaultArguments(x.Kind)))
            .ToList();

    /// <summary>Reproductor configurado; si no hay ninguno, el primero detectado.</summary>
    public async Task<PlayerSettings?> GetEffectivePlayerAsync(CancellationToken ct = default)
    {
        var stored = await settings.GetPlayerSettingsAsync(ct);
        if (stored is not null) return stored with { Arguments = stored.Arguments ?? [] };
        return Detect().Select(d => new PlayerSettings(d.Kind, d.ExecutablePath, d.DefaultArguments)).FirstOrDefault();
    }

    public async Task<PlaybackStarted> PlayEpisodeAsync(int episodeId, CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var (file, path) = await ResolveFileAsync(db, episodeId, ct);

        var player = await GetEffectivePlayerAsync(ct)
                     ?? throw new PlaybackException(PlaybackError.PlayerNotConfigured, "No hay ningún reproductor configurado y no se ha encontrado un reproductor externo compatible en este equipo.");
        if (!File.Exists(player.ExecutablePath))
            throw new PlaybackException(PlaybackError.PlayerNotFound, $"No se encuentra el reproductor en {player.ExecutablePath}. Revisa su configuración.");

        IRunningProcess process;
        try
        {
            // La ruta del vídeo es siempre el último argumento, separado del resto.
            process = launcher.Start(player.ExecutablePath, [.. player.Arguments, path]);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "No se pudo iniciar el reproductor {Player}", player.ExecutablePath);
            throw new PlaybackException(PlaybackError.StartFailed, $"Windows no ha podido abrir el reproductor externo ({player.ExecutablePath}). Comprueba que el programa funciona fuera de Koma.", ex);
        }

        var session = new PlaybackSession
        {
            EpisodeId = episodeId,
            MediaFileId = file.Id,
            Player = player.DisplayName,
            StartedAt = clock.UtcNow,
        };
        db.PlaybackSessions.Add(session);
        await db.SaveChangesAsync(ct);

        var busy = work?.BeginWork("reproduciendo en el reproductor externo");
        _ = RecordCloseAsync(session.Id, process, busy);
        return new PlaybackStarted(session.Id, player.DisplayName, path);
    }

    /// <summary>
    /// El archivo que se reproduce de un episodio (el principal o, si falta, otro presente) y su ruta completa, comprobada
    /// dentro de su carpeta autorizada. Si la carpeta existe pero el archivo no, lo marca como no encontrado.
    /// </summary>
    internal static async Task<(MediaFile File, string Path)> ResolveFileAsync(SeriesDbContext db, int episodeId, CancellationToken ct)
    {
        var link = await db.EpisodeFiles.Include(f => f.MediaFile).ThenInclude(m => m.Folder)
            .Where(f => f.EpisodeId == episodeId)
            .OrderByDescending(f => f.IsPrimary).ThenByDescending(f => f.MediaFile.Status == FileStatus.Present)
            .FirstOrDefaultAsync(ct)
            ?? throw new PlaybackException(PlaybackError.NoFile, "Este episodio no tiene ningún archivo asociado. Asócialo desde la Biblioteca de video o escanea tus carpetas.");

        var file = link.MediaFile;
        var root = file.Folder.CanonicalPath;
        var path = Path.GetFullPath(Path.Combine(root, file.RelativePath));
        if (!PathAuthorizer.IsInside(root, path))
            throw new PlaybackException(PlaybackError.FileMissing, "La ruta del archivo no está dentro de una carpeta autorizada.");
        if (!Directory.Exists(root))
            throw new PlaybackException(PlaybackError.FolderUnavailable, $"La carpeta {root} no está disponible. ¿Está conectado el disco?");
        if (!File.Exists(path))
        {
            // La carpeta existe pero el archivo no: se marca como no encontrado (la asociación y el progreso se conservan).
            file.Status = FileStatus.Missing;
            await db.SaveChangesAsync(ct);
            throw new PlaybackException(PlaybackError.FileMissing, $"No se encuentra el archivo:\n{path}\nPuede que se haya movido, renombrado o eliminado.");
        }
        return (file, path);
    }

    /// <summary>Anota cuándo se cerró el reproductor. No se usa como tiempo visto.</summary>
    private async Task RecordCloseAsync(long sessionId, IRunningProcess process, IDisposable? busy)
    {
        try
        {
            using (process) await process.WaitForExitAsync();
            await using var db = await contextFactory.CreateDbContextAsync();
            var session = await db.PlaybackSessions.FindAsync(sessionId);
            if (session is null) return;
            session.PlayerClosedAt = clock.UtcNow;
            await db.SaveChangesAsync();
            SessionClosed?.Invoke(sessionId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "No se pudo registrar el cierre del reproductor (sesión {SessionId})", sessionId);
        }
        finally
        {
            busy?.Dispose();
        }
    }

    /// <summary>Se produce (en otro hilo) cuando se anota el cierre de una sesión.</summary>
    public event Action<long>? SessionClosed;
}
