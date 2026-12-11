using System.Diagnostics;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.App.Settings;
using Koma.Hosting;
using Koma.UI.Services;
using Microsoft.Extensions.Logging;

namespace Koma.App.Updates;

/// <summary>Ajustes › Acerca de › Actualizaciones, y el aviso al iniciar Koma.</summary>
internal sealed partial class UpdatesViewModel : ObservableObject
{
    /// <summary>Al iniciar se busca como mucho una vez cada tanto (GitHub limita las consultas sin cuenta).</summary>
    private static readonly TimeSpan StartupInterval = TimeSpan.FromHours(20);

    private readonly UpdateService _service;
    private readonly IToastService _toasts;
    private readonly IDialogService _dialogs;
    private readonly ShellState _shell;
    private readonly ILogger _log;
    private bool _loaded;

    public UpdatesViewModel(UpdateService service, IToastService toasts, IDialogService dialogs, ShellState shell, ILoggerFactory logs)
    {
        _service = service;
        _toasts = toasts;
        _dialogs = dialogs;
        _shell = shell;
        _log = logs.CreateLogger("Koma.Updates");
        Status = $"Tienes la versión {KomaVersion.Current}.";
    }

    [ObservableProperty]
    public partial string Status { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUpdate), nameof(AvailableTitle))]
    public partial UpdateRelease? Available { get; private set; }

    public bool HasUpdate => Available is not null;

    public string AvailableTitle => Available is { } a ? $"Koma {a.Version} está disponible" : "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand), nameof(InstallCommand))]
    public partial bool Busy { get; private set; }

    [ObservableProperty]
    public partial bool Downloading { get; private set; }

    /// <summary>De 0 a 1 mientras se descarga.</summary>
    [ObservableProperty]
    public partial double Progress { get; private set; }

    [ObservableProperty]
    public partial bool CheckAtStartup { get; set; } = true;

    async partial void OnCheckAtStartupChanged(bool value)
    {
        if (!_loaded) return;
        try
        {
            var saved = await _service.LoadSettingsAsync();
            await _service.SaveSettingsAsync(saved with { CheckAtStartup = value });
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "No se pudo guardar el ajuste de actualizaciones");
        }
    }

    /// <summary>Lee el ajuste guardado (al mostrar Acerca de y al iniciar).</summary>
    public async Task LoadAsync()
    {
        if (_loaded) return;
        var saved = await _service.LoadSettingsAsync();
        CheckAtStartup = saved.CheckAtStartup;
        _loaded = true;
    }

    /// <summary>
    /// Al iniciar Koma: si toca, busca en segundo plano y, si hay una versión nueva que no se pidió ignorar, lo avisa con
    /// un acceso a Acerca de. Sin conexión no dice nada.
    /// </summary>
    public async Task StartupCheckAsync(Action openAbout)
    {
        try
        {
            await LoadAsync();
            var saved = await _service.LoadSettingsAsync();
            if (!saved.CheckAtStartup || saved.LastCheck is { } last && DateTimeOffset.UtcNow - last < StartupInterval) return;
            var found = await _service.CheckAsync();
            Available = found;
            if (found is null) return;
            Status = "Hay una versión nueva.";
            if (string.Equals(saved.Ignored, found.Version, StringComparison.Ordinal)) return;
            _toasts.ShowWithAction($"Hay una versión nueva de Koma: la {found.Version}.", "Ver", () =>
            {
                openAbout();
                return Task.CompletedTask;
            });
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            _log.LogInformation("Actualizaciones: sin respuesta al iniciar ({Message})", e.Message);
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "Actualizaciones: al buscar al iniciar");
        }
    }

    private bool CanRun() => !Busy;

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task CheckAsync()
    {
        Busy = true;
        Status = "Buscando…";
        try
        {
            Available = await _service.CheckAsync();
            Status = Available is null ? $"Koma está al día (versión {KomaVersion.Current})." : "Hay una versión nueva.";
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            _log.LogInformation(e, "Actualizaciones: sin respuesta");
            Status = "No se pudo consultar: revisa la conexión a internet e inténtalo de nuevo.";
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "Actualizaciones: al buscar");
            Status = "No se pudo buscar. Los detalles están en el registro.";
        }
        finally
        {
            Busy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task InstallAsync()
    {
        if (Available is not { } release) return;
        if (!await _dialogs.ConfirmAsync($"Instalar Koma {release.Version}",
                "Se descarga el instalador y Koma se cierra para actualizarse; al terminar se vuelve a abrir solo. " +
                "Tus bibliotecas, ajustes y lo leído no se tocan.", "Descargar e instalar", danger: false))
            return;
        Busy = true;
        Downloading = true;
        Progress = 0;
        Status = $"Descargando la versión {release.Version}…";
        try
        {
            var installer = await _service.DownloadAsync(release, new Progress<double>(p => Progress = p));
            Status = "Instalando: Koma se cierra y vuelve a abrirse.";
            _service.Launch(installer);
            _shell.Exit?.Invoke();
        }
        catch (UpdateException e)
        {
            Status = e.Message;
            await _dialogs.MessageAsync("No se instaló la actualización", e.Message + "\n\nPor seguridad, el archivo descargado se borró.", DialogKind.Warning);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            _log.LogInformation(e, "Actualizaciones: descarga interrumpida");
            Status = "Se cortó la descarga: revisa la conexión e inténtalo de nuevo.";
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "Actualizaciones: al descargar o lanzar el instalador");
            Status = "No se pudo actualizar. Los detalles están en el registro.";
        }
        finally
        {
            Busy = false;
            Downloading = false;
        }
    }

    [RelayCommand]
    private async Task IgnoreAsync()
    {
        if (Available is not { } release) return;
        try
        {
            var saved = await _service.LoadSettingsAsync();
            await _service.SaveSettingsAsync(saved with { Ignored = release.Version });
            _toasts.Show($"No se volverá a avisar de la {release.Version} al iniciar.");
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "No se pudo guardar el ajuste de actualizaciones");
        }
    }

    [RelayCommand]
    private void OpenPage()
    {
        var url = (Available?.Page ?? UpdateFeed.ReleasesPage).AbsoluteUri;
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _log.LogWarning(e, "No se pudo abrir {Url}", url);
        }
    }
}
