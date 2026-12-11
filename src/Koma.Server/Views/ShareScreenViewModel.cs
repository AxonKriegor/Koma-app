using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using Koma.Contracts;
using Koma.Contracts.Server;

namespace Koma.Server.Views;

/// <summary>
/// ViewModel de la pantalla «Compartir» (grupo Sistema), sin dependencias de WPF: el shell pone la vista XAML encima (ver
/// el informe del módulo) y le pasa el proxy de <see cref="IShareService"/> y los diálogos. Muestra el interruptor, las
/// direcciones con su QR, el PIN, los dispositivos conectados y las acciones de progreso. Se refresca con las
/// notificaciones del módulo (<see cref="OnProgress"/>).
/// </summary>
/// <remarks>
/// No usa CommunityToolkit.Mvvm porque este proyecto no tiene WPF ni ese paquete; si la vista se mueve a Koma.App puede
/// pasarse a <c>[ObservableProperty]</c> sin cambiar nada más.
/// </remarks>
public sealed class ShareScreenViewModel : INotifyPropertyChanged
{
    private readonly IShareService _service;
    private readonly IShareDialogs _dialogs;
    private ShareStatusDto? _status;
    private ShareQrDto? _qr;
    private string _pin = "";
    private string? _message;
    private bool _busy;
    private int _port = ServerModule.DefaultPort;
    private string _address = "auto";
    private bool _opdsProgress = true;
    private ShareSettingsDto _settings = new();

    public ShareScreenViewModel(IShareService service, IShareDialogs dialogs)
    {
        _service = service;
        _dialogs = dialogs;
        RefreshCommand = new AsyncCommand(RefreshAsync, () => !Busy);
        ToggleCommand = new AsyncCommand(ToggleAsync, () => !Busy);
        SavePinCommand = new AsyncCommand(SavePinAsync, () => !Busy && Pin.Trim().Length >= 4);
        SaveSettingsCommand = new AsyncCommand(SaveSettingsAsync, () => !Busy);
        ExportProgressCommand = new AsyncCommand(ExportProgressAsync, () => !Busy);
        ImportProgressCommand = new AsyncCommand(ImportProgressAsync, () => !Busy);
        CopyUrlCommand = new AsyncCommand(() => { if (OpdsUrl is { } url) _dialogs.CopyToClipboard(url); return Task.CompletedTask; }, () => OpdsUrl is not null);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    // ===================================================================== estado

    public bool IsRunning => _status?.State == ShareRunState.Running;
    public bool IsEnabled => _status?.Enabled ?? false;
    public bool HasPin => _status?.HasPin ?? false;
    public bool LibraryConnected => _status?.LibraryConnected ?? false;
    public IReadOnlyList<string> Urls => _status?.Urls ?? [];
    public string? OpdsUrl => _status?.OpdsUrl;

    /// <summary>Texto bajo el interruptor («En marcha en 2 direcciones», «Apagado», el error…).</summary>
    public string StateText => _status switch
    {
        null => "Comprobando…",
        { State: ShareRunState.Running, Urls.Count: var n } when n > 0 => n == 1 ? "En marcha en la red local" : $"En marcha en {n} direcciones",
        { State: ShareRunState.Running } => "En marcha solo en este equipo",
        { State: ShareRunState.Starting } => "Arrancando…",
        { State: ShareRunState.Failed, Error: { } e } => e,
        _ => "Apagado",
    };

    /// <summary>Avisos: sin PIN, sin biblioteca, redes públicas (el cortafuegos no deja entrar al móvil).</summary>
    public IReadOnlyList<string> Warnings
    {
        get
        {
            var list = new List<string>();
            if (_status is null) return list;
            if (!_status.HasPin) list.Add("Configura un PIN para poder encender Compartir.");
            if (!_status.LibraryConnected) list.Add("El módulo Manga no responde: la biblioteca no está disponible.");
            if (_status.State == ShareRunState.Running && _status.Error is { } e) list.Add(e);
            foreach (var net in _status.PublicNetworks) list.Add($"La red «{net}» es pública en Windows: el móvil no podrá entrar hasta marcarla como privada.");
            return list;
        }
    }

    /// <summary>QR de la primera dirección (filas de «1»/«0»), o null si está apagado.</summary>
    public ShareQrDto? Qr
    {
        get => _qr;
        private set => Set(ref _qr, value);
    }

    public ObservableCollection<ShareDeviceDto> Devices { get; } = [];

    public string Pin
    {
        get => _pin;
        set
        {
            if (Set(ref _pin, value ?? "")) SavePinCommand.RaiseCanExecuteChanged();
        }
    }

    public int Port
    {
        get => _port;
        set => Set(ref _port, value);
    }

    /// <summary>«auto» o una de <see cref="Networks"/>.</summary>
    public string Address
    {
        get => _address;
        set => Set(ref _address, value);
    }

    public bool OpdsProgress
    {
        get => _opdsProgress;
        set => Set(ref _opdsProgress, value);
    }

    public ObservableCollection<ShareInterfaceDto> Networks { get; } = [];

    /// <summary>Último resultado de una acción (o el error), para la barra de avisos de la pantalla.</summary>
    public string? Message
    {
        get => _message;
        private set => Set(ref _message, value);
    }

    public bool Busy
    {
        get => _busy;
        private set
        {
            if (!Set(ref _busy, value)) return;
            foreach (var c in new[] { RefreshCommand, ToggleCommand, SavePinCommand, SaveSettingsCommand, ExportProgressCommand, ImportProgressCommand })
                c.RaiseCanExecuteChanged();
        }
    }

    public AsyncCommand RefreshCommand { get; }
    public AsyncCommand ToggleCommand { get; }
    public AsyncCommand SavePinCommand { get; }
    public AsyncCommand SaveSettingsCommand { get; }
    public AsyncCommand ExportProgressCommand { get; }
    public AsyncCommand ImportProgressCommand { get; }
    public AsyncCommand CopyUrlCommand { get; }

    // ===================================================================== acciones

    /// <summary>Al entrar a la pantalla y con cada aviso de estado del módulo.</summary>
    public async Task RefreshAsync()
    {
        await RunAsync(async () =>
        {
            _settings = await _service.GetShareSettingsAsync();
            Port = _settings.Port;
            Address = _settings.Address;
            OpdsProgress = _settings.OpdsProgress;
            var networks = await _service.GetNetworksAsync();
            Replace(Networks, networks.Interfaces);
            await ApplyStatusAsync(await _service.GetShareStatusAsync());
            Replace(Devices, await _service.GetDevicesAsync());
        });
    }

    private async Task ToggleAsync() => await RunAsync(async () =>
        await ApplyStatusAsync(IsRunning || IsEnabled ? await _service.TurnOffAsync() : await _service.TurnOnAsync()));

    private async Task SavePinAsync() => await RunAsync(async () =>
    {
        var r = await _service.SetPinAsync(Pin);
        Message = r.Ok ? "PIN guardado. Los dispositivos tendrán que volver a escribirlo." : r.Errors[0];
        if (r.Ok) Pin = "";
        await ApplyStatusAsync(await _service.GetShareStatusAsync());
    });

    private async Task SaveSettingsAsync() => await RunAsync(async () =>
    {
        var r = await _service.SaveShareSettingsAsync(_settings with { Port = Port, Address = Address, OpdsProgress = OpdsProgress });
        Message = r.Ok ? "Ajustes guardados." : string.Join(" ", r.Errors);
        await ApplyStatusAsync(await _service.GetShareStatusAsync());
    });

    private async Task ExportProgressAsync()
    {
        if (_dialogs.PickSaveFile("Exportar progreso", "progreso-koma.json", "JSON (*.json)|*.json|CSV (*.csv)|*.csv") is not { } file) return;
        await RunAsync(async () => Message = $"Progreso exportado: {await _service.ExportProgressAsync(file)} capítulos.");
    }

    private async Task ImportProgressAsync()
    {
        if (_dialogs.PickOpenFile("Importar progreso", "Progreso (*.json;*.csv;*.tachibk)|*.json;*.csv;*.tachibk") is not { } file) return;
        await RunAsync(async () =>
        {
            var r = await _service.ImportProgressAsync(file);
            Message = $"{r.ChaptersUpdated} capítulos actualizados de {r.Entries} en el archivo ({r.SeriesMatched} series reconocidas)."
                + (r.UnmatchedSeries.Count > 0 ? $" No están en la biblioteca: {string.Join(", ", r.UnmatchedSeries.Take(5))}." : "");
        });
    }

    /// <summary>Notificación del módulo Compartir (el shell la reenvía desde el cliente IPC).</summary>
    public void OnProgress(ProgressNotification progress)
    {
        if (progress.ModuleId != ModuleIds.Server) return;
        switch (progress.Operation)
        {
            case ServerOperations.State:
                _ = RefreshStatusQuietlyAsync();
                break;
            case ServerOperations.Devices:
                _ = RefreshDevicesQuietlyAsync();
                break;
            case ServerOperations.Epub or ServerOperations.Progress when progress.Message is { } m:
                Message = m;
                break;
        }
    }

    private async Task RefreshStatusQuietlyAsync()
    {
        try { await ApplyStatusAsync(await _service.GetShareStatusAsync()); }
        catch (Exception e) when (e is not OutOfMemoryException) { Message = e.Message; }
    }

    private async Task RefreshDevicesQuietlyAsync()
    {
        try { Replace(Devices, await _service.GetDevicesAsync()); }
        catch (Exception e) when (e is not OutOfMemoryException) { Message = e.Message; }
    }

    private async Task ApplyStatusAsync(ShareStatusDto status)
    {
        _status = status;
        Qr = status is { State: ShareRunState.Running, Urls.Count: > 0 } ? await _service.GetQrAsync(status.Urls[0]) : null;
        if (status.State == ShareRunState.Failed && status.Error is { } e) Message = e;
        foreach (var name in new[] { nameof(IsRunning), nameof(IsEnabled), nameof(HasPin), nameof(LibraryConnected), nameof(Urls), nameof(OpdsUrl), nameof(StateText), nameof(Warnings) })
            OnPropertyChanged(name);
        CopyUrlCommand.RaiseCanExecuteChanged();
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (Busy) return;
        Busy = true;
        try { await action(); }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Los errores del módulo traen un mensaje para mostrar tal cual (RemoteInvocationException.Message).
            Message = e.Message;
        }
        finally { Busy = false; }
    }

    private static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        target.Clear();
        foreach (var i in items) target.Add(i);
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    private void OnPropertyChanged(string? name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Diálogos que necesita la pantalla (los pone el shell con su <c>IDialogService</c>).</summary>
public interface IShareDialogs
{
    string? PickSaveFile(string title, string suggestedName, string filter);

    string? PickOpenFile(string title, string filter);

    void CopyToClipboard(string text);
}

/// <summary>Comando asíncrono mínimo (sin CommunityToolkit.Mvvm en este proyecto).</summary>
public sealed class AsyncCommand(Func<Task> execute, Func<bool>? canExecute = null) : ICommand
{
    private bool _running;

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => !_running && (canExecute?.Invoke() ?? true);

    public async void Execute(object? parameter)
    {
        if (!CanExecute(parameter)) return;
        _running = true;
        RaiseCanExecuteChanged();
        try { await execute(); }
        finally
        {
            _running = false;
            RaiseCanExecuteChanged();
        }
    }

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
