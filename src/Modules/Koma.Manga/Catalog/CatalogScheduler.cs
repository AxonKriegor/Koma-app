using Koma.Manga.Services;
using Microsoft.Extensions.Logging;

namespace Koma.Manga.Catalog;

/// <summary>
/// Actualización del catálogo de capítulos en segundo plano: cada <see cref="CatalogSyncOptions.Interval"/> consulta las
/// series cuya última consulta pasó de <see cref="CatalogSyncOptions.MaxAge"/> (como mucho
/// <see cref="CatalogSyncOptions.PerRound"/> por vuelta), de a una y con pausa, igual que la vigilancia de fuentes. La
/// primera vuelta espera unos minutos tras arrancar para no competir con las descargas del arranque.
/// </summary>
public sealed class CatalogScheduler(ChapterCatalogService catalog, SettingsService settings, ILogger<CatalogScheduler> logger) : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;

    /// <summary>Espera inicial (pruebas: cero).</summary>
    public TimeSpan StartDelay { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Se llama al empezar y terminar cada vuelta (el host marca el trabajo del módulo).</summary>
    public Func<IDisposable>? BeginWork { get; set; }

    /// <summary>Avance de una vuelta: hechas, total y serie en curso.</summary>
    public event Action<(int Done, int Total, string Title)>? Progress;

    public async Task<CatalogSyncOptions> OptionsAsync(CancellationToken ct = default) =>
        await settings.GetAsync<CatalogSyncOptions>(CatalogSyncOptions.Key, ct) ?? CatalogSyncOptions.Default;

    public void Start() => _loop ??= Task.Run(LoopAsync);

    private async Task LoopAsync()
    {
        try
        {
            await Task.Delay(StartDelay, _stop.Token);
            while (!_stop.IsCancellationRequested)
            {
                var options = CatalogSyncOptions.Default;
                try
                {
                    options = await OptionsAsync(_stop.Token);
                    using (BeginWork?.Invoke())
                    {
                        var done = await catalog.SyncDueAsync(options, new Progress<(int, int, string)>(p => Progress?.Invoke(p)), _stop.Token);
                        if (done > 0) logger.LogInformation("Catálogo de capítulos: {Count} series consultadas", done);
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    logger.LogError(e, "Error al actualizar el catálogo de capítulos");
                }
                await Task.Delay(options.Interval, _stop.Token);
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
