using Koma.Data;
using Koma.Manga.Persistence;
using Microsoft.Extensions.Logging;

namespace Koma.Manga.Services;

/// <summary>
/// Copias de seguridad de manga.db con el <see cref="BackupManager{TContext}"/> común:
/// copia consistente en caliente comprobada con integrity_check, automáticas según la política guardada
/// en manga.db (clave <see cref="BackupPolicy.Key"/>), carpeta espejo opcional y restauración con copia previa.
/// </summary>
public sealed class MangaBackupService(BackupManager<MangaDbContext> manager, SettingsService settings, ILogger<MangaBackupService> logger) : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;

    public BackupManager<MangaDbContext> Manager => manager;

    public async Task<BackupPolicy> PolicyAsync(CancellationToken ct = default) =>
        (await settings.GetAsync<BackupPolicy>(BackupPolicy.Key, ct) ?? BackupPolicy.Default).Normalize();

    /// <summary>Guarda la política; devuelve el problema de la carpeta espejo, o null.</summary>
    public async Task<string?> SavePolicyAsync(BackupPolicy policy, CancellationToken ct = default)
    {
        var normalized = policy.Normalize();
        if (BackupManager<MangaDbContext>.ValidateMirrorFolder(normalized.MirrorFolder, manager.Folder) is { } problem) return problem;
        await settings.SetAsync(BackupPolicy.Key, normalized, ct);
        return null;
    }

    /// <summary>La copia automática si toca (al arrancar y cada 6 horas) y el mantenimiento de la carpeta.</summary>
    public void Start() => _loop ??= Task.Run(LoopAsync);

    private async Task LoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    var policy = await PolicyAsync(_stop.Token);
                    if (await manager.RunScheduledAsync(policy, _stop.Token) is { } created)
                        logger.LogInformation("Copia automática de manga.db: {File}", created.FileName);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    logger.LogWarning(e, "No se pudo hacer la copia automática de manga.db");
                }
                await Task.Delay(TimeSpan.FromHours(6), _stop.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // cierre del módulo
        }
    }

    private int _disposed;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        await _stop.CancelAsync();
        if (_loop is not null)
        {
            try { await _loop; } catch (OperationCanceledException) { }
        }
        _stop.Dispose();
    }
}
