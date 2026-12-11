using Koma.Contracts;
using Koma.Contracts.Server;
using Koma.Hosting.Modules;
using Koma.Server.Epub;
using Koma.Server.Library;
using Koma.Server.Progress;
using Microsoft.Extensions.Logging;

namespace Koma.Server;

/// <summary>
/// <see cref="IShareService"/> en el proceso del módulo: enciende y apaga el servidor, guarda los ajustes y el PIN, y hace
/// las exportaciones. Mientras el servidor está en marcha el módulo cuenta como ocupado (no se cierra por inactividad);
/// apagado, solo sigue vivo mientras la pantalla Compartir lo usa (exportar a EPUB, importar progreso).
/// </summary>
public sealed class ShareService : IShareService, IDisposable
{
    private readonly ShareServer _server;
    private readonly ShareSettingsService _settings;
    private readonly ShareAuth _auth;
    private readonly ShareDevices _devices;
    private readonly IShareLibrary _library;
    private readonly EpubExportService _epub;
    private readonly ProgressTransferService _progress;
    private readonly ModuleWorkTracker _work;
    private readonly IModuleNotifier _notifier;
    private readonly ILogger<ShareService> _logger;
    private readonly Lock _lock = new();
    private IDisposable? _running;

    public ShareService(ShareServer server, ShareSettingsService settings, ShareAuth auth, ShareDevices devices, IShareLibrary library,
        EpubExportService epub, ProgressTransferService progress, ModuleWorkTracker work, IModuleNotifier notifier, ILogger<ShareService> logger)
    {
        _server = server;
        _settings = settings;
        _auth = auth;
        _devices = devices;
        _library = library;
        _epub = epub;
        _progress = progress;
        _work = work;
        _notifier = notifier;
        _logger = logger;
        _server.StateChanged += OnStateChanged;
        _devices.Changed += OnDevicesChanged;
        _settings.Changed += _ => _auth.Reset();
    }

    /// <summary>Al arrancar el módulo: enciende el servidor si el usuario lo dejó encendido.</summary>
    public Task StartIfEnabledAsync() => _server.StartIfEnabledAsync();

    public Task StopServerAsync() => _server.StopAsync();

    private void OnStateChanged()
    {
        lock (_lock)
        {
            if (_server.State is ShareRunState.Running or ShareRunState.Starting) _running ??= _work.BeginWork("Compartir en la red local");
            else
            {
                _running?.Dispose();
                _running = null;
            }
        }
        _ = Notify(ServerOperations.State, _server.Error);
    }

    private void OnDevicesChanged() => _ = Notify(ServerOperations.Devices, null);

    private async Task Notify(string operation, string? message, string? key = null, long done = 0, long total = 0)
    {
        try { await _notifier.ProgressAsync(new ProgressNotification(ModuleIds.Server, operation, key, done, total, message)); }
        catch (Exception e) { _logger.LogDebug(e, "Compartir: aviso {Operation} sin entregar", operation); }
    }

    // ===================================================================== servidor

    public async Task<ShareStatusDto> GetShareStatusAsync(CancellationToken cancellationToken = default)
    {
        bool connected;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            try { connected = await _library.PingAsync(timeout.Token); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { connected = false; }
        }
        var s = _settings.Current;
        return new ShareStatusDto(_server.State, s.Enabled, _server.Error, _server.Urls, _server.Port, s.HasPin, connected,
            _server.State == ShareRunState.Running ? ShareNetwork.PublicNetworks() : []);
    }

    public async Task<ShareStatusDto> TurnOnAsync(CancellationToken cancellationToken = default)
    {
        if (!_settings.Current.HasPin) return await StatusWithError("Configura primero un PIN o una contraseña.", cancellationToken);
        var errors = await _settings.SaveAsync(_settings.Current with { Enabled = true }, cancellationToken);
        if (errors.Count > 0) return await StatusWithError(errors[0], cancellationToken);
        await _server.StartAsync();
        return await GetShareStatusAsync(cancellationToken);
    }

    private async Task<ShareStatusDto> StatusWithError(string error, CancellationToken ct) => (await GetShareStatusAsync(ct)) with { Error = error };

    public async Task<ShareStatusDto> TurnOffAsync(CancellationToken cancellationToken = default)
    {
        if (_settings.Current.Enabled) await _settings.SaveAsync(_settings.Current with { Enabled = false }, cancellationToken);
        await _server.StopAsync();
        return await GetShareStatusAsync(cancellationToken);
    }

    public Task<ShareSettingsDto> GetShareSettingsAsync(CancellationToken cancellationToken = default) => Task.FromResult(_settings.Current.ToDto());

    public async Task<ShareSaveResult> SaveShareSettingsAsync(ShareSettingsDto settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var before = _settings.Current;
        var errors = await _settings.SaveAsync(before.With(settings), cancellationToken);
        if (errors.Count > 0) return new ShareSaveResult(errors);
        var now = _settings.Current;
        // Cambió la red o el puerto con el servidor en marcha: se reinicia con lo nuevo.
        if (_server.State == ShareRunState.Running && (now.Port != before.Port || now.Address != before.Address))
        {
            if (await _server.StartAsync() is { } error) return ShareSaveResult.Fail(error);
        }
        return ShareSaveResult.Success;
    }

    public async Task<ShareSaveResult> SetPinAsync(string pin, CancellationToken cancellationToken = default) =>
        await _settings.SetPinAsync(pin, cancellationToken) is { } error ? ShareSaveResult.Fail(error) : ShareSaveResult.Success;

    public Task<ShareNetworksDto> GetNetworksAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new ShareNetworksDto(ShareNetwork.PrivateAddresses().Select(i => new ShareInterfaceDto(i.Name, i.Address.ToString())).ToList(),
            ShareNetwork.PublicNetworks()));

    public Task<IReadOnlyList<ShareDeviceDto>> GetDevicesAsync(int withinMinutes = 60, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ShareDeviceDto>>(_devices.Recent(TimeSpan.FromMinutes(Math.Clamp(withinMinutes, 1, 60 * 24 * 7)))
            .Select(d => new ShareDeviceDto(d.Address, d.Name, d.Kind, d.FirstSeen, d.LastSeen, d.Requests)).ToList());

    public Task<ShareQrDto> GetQrAsync(string text, CancellationToken cancellationToken = default)
    {
        var qr = QrCode.Encode(text ?? "");
        return Task.FromResult(new ShareQrDto(qr.Size, qr.ToRows()));
    }

    // ===================================================================== EPUB

    public Task<IReadOnlyList<EpubProfileDto>> GetEpubProfilesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<EpubProfileDto>>(EpubProfile.All.Select(p => new EpubProfileDto(p.Id, p.Name, p.Width, p.Height)).ToList());

    public async Task<EpubSeriesDto?> GetEpubSeriesAsync(int seriesId, CancellationToken cancellationToken = default)
    {
        var info = await _epub.SeriesInfoAsync(seriesId, _settings.Current.EpubChaptersPerVolume, cancellationToken);
        if (info is null) return null;
        var direction = _settings.Current.EpubDirection;
        return new EpubSeriesDto(info.SeriesId, info.Title,
            info.Volumes.Select(v => new EpubVolumeDto(v.Number, v.Label, v.Range, v.LocalChapterIds)).ToList(),
            info.Chapters.Select(c => new EpubChapterDto(c.Id, c.Label, c.Title, c.Pages, c.Finished)).ToList(),
            direction == "auto" ? info.RightToLeft : direction == "rtl", info.PerVolume);
    }

    public async Task<EpubResultDto> ExportEpubAsync(EpubExportRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var busy = _work.BeginWork("Exportando a EPUB");
        var rtl = request.RightToLeft;
        if (rtl is null)
        {
            var direction = _settings.Current.EpubDirection;
            rtl = direction == "auto"
                ? (await _epub.SeriesInfoAsync(request.SeriesId, 1, cancellationToken))?.RightToLeft ?? true
                : direction == "rtl";
        }
        var options = new EpubOptions(Math.Clamp(request.Width, 0, 4000), Math.Clamp(request.Height, 0, 4000), request.Grayscale, request.Trim, rtl.Value,
            Math.Clamp(request.Quality, 40, 100));
        var progress = new Progress<EpubProgress>(p => _ = Notify(ServerOperations.Epub, p.Text, request.SeriesId.ToString(System.Globalization.CultureInfo.InvariantCulture), p.Done, p.Total));
        var r = await _epub.ExportAsync(request.SeriesId, request.LocalChapterIds, request.Label, request.Volume, options, progress, cancellationToken);
        return new EpubResultDto(r.Path, r.Pages, r.Bytes, r.Chapters, r.Skipped);
    }

    // ===================================================================== progreso

    public async Task<int> ExportProgressAsync(string file, CancellationToken cancellationToken = default)
    {
        var full = CheckFile(file, ".json", ".csv");
        using var busy = _work.BeginWork("Exportando el progreso");
        var n = await _progress.ExportAsync(full, cancellationToken);
        await Notify(ServerOperations.Progress, $"Progreso exportado: {n} capítulos.");
        return n;
    }

    public async Task<ProgressImportResultDto> ImportProgressAsync(string file, CancellationToken cancellationToken = default)
    {
        var full = CheckFile(file, ".json", ".csv", ".tachibk", ".gz", ".proto");
        using var busy = _work.BeginWork("Importando el progreso");
        var r = await _progress.ImportAsync(full, cancellationToken);
        await Notify(ServerOperations.Progress, $"Progreso importado: {r.ChaptersUpdated} capítulos actualizados.");
        return new ProgressImportResultDto(r.Entries, r.SeriesMatched, r.ChaptersUpdated, r.AlreadyUpToDate, r.UnmatchedSeries, r.UnmatchedChapters);
    }

    /// <summary>Ruta completa con una extensión esperada (la elige el usuario en el diálogo del shell).</summary>
    private static string CheckFile(string file, params string[] extensions)
    {
        if (string.IsNullOrWhiteSpace(file) || !Path.IsPathFullyQualified(file))
            throw new ArgumentException("Indica la ruta completa del archivo.", nameof(file));
        var full = Path.GetFullPath(file);
        if (!extensions.Contains(Path.GetExtension(full), StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException($"El archivo debe ser {string.Join(", ", extensions)}.", nameof(file));
        return full;
    }

    public void Dispose()
    {
        _server.StateChanged -= OnStateChanged;
        _devices.Changed -= OnDevicesChanged;
        lock (_lock)
        {
            _running?.Dispose();
            _running = null;
        }
    }
}
