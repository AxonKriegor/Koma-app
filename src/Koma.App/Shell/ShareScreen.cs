using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Koma.Contracts;
using Koma.Contracts.Server;
using Koma.Hosting.Supervision;
using Koma.Server.Views;
using Koma.UI.Services;
using Microsoft.Extensions.Logging;

namespace Koma.App.Shell;

/// <summary>
/// Pantalla «Compartir» (grupo Sistema) sobre <see cref="ShareScreenViewModel"/> de Koma.Server: al entrar arranca el
/// módulo Manga (la biblioteca que se sirve) y el de Compartir aunque esté apagado, y refresca el estado. Las
/// notificaciones del módulo llegan al hilo de la interfaz. También da el texto de la barra de estado.
/// </summary>
internal sealed partial class ShareScreen : ObservableObject, INavigationAware
{
    private readonly Supervisor _supervisor;
    private readonly Dispatcher _dispatcher;
    private readonly ILogger _log;

    public ShareScreen(IShareService service, IShareDialogs dialogs, Supervisor supervisor, ILogger log)
    {
        _supervisor = supervisor;
        _log = log;
        _dispatcher = Dispatcher.CurrentDispatcher;
        Vm = new ShareScreenViewModel(service, dialogs);
        Vm.PropertyChanged += OnVmChanged;
        Vm.Networks.CollectionChanged += (_, _) => OnPropertyChanged(nameof(AddressChoices));
        Vm.Devices.CollectionChanged += (_, _) => RefreshDevices();
    }

    public ShareScreenViewModel Vm { get; }

    /// <summary>Los dispositivos con la hora en la del equipo (el módulo la da en UTC).</summary>
    public ObservableCollection<ShareDeviceRow> Devices { get; } = [];

    public bool HasDevices => Devices.Count > 0;

    private void RefreshDevices()
    {
        Devices.Clear();
        foreach (var d in Vm.Devices) Devices.Add(new ShareDeviceRow(d));
        OnPropertyChanged(nameof(HasDevices));
    }

    /// <summary>Si ya hay PIN (nunca se muestra: solo se sabe que existe).</summary>
    public string PinState => Vm.HasPin ? "Ya hay un PIN guardado." : "Todavía no hay PIN: hace falta para encender Compartir.";

    /// <summary>Qué dirección lleva el QR.</summary>
    public string QrCaption => Vm.Urls.Count > 0 ? Vm.Urls[0] : "El código lleva la dirección del lector web.";

    /// <summary>«auto» más cada IP privada del equipo (el desplegable «Red»).</summary>
    public IReadOnlyList<string> AddressChoices => ["auto", .. Vm.Networks.Select(n => n.Address)];

    /// <summary>«apagado» o «encendido :8790» (barra de estado del shell).</summary>
    [ObservableProperty]
    public partial string StatusBarText { get; private set; } = "apagado";

    [ObservableProperty]
    public partial bool IsOn { get; private set; }

    public void OnNavigatedTo(object? parameter) => _ = EnterAsync();

    public void OnNavigatedFrom() { }

    private async Task EnterAsync()
    {
        // La biblioteca primero: sin Manga, Compartir no tiene nada que servir (y lo avisa).
        try { await _supervisor.StartAsync(ModuleIds.Manga); }
        catch (Exception e) when (e is not OperationCanceledException) { _log.LogWarning(e, "Compartir: el módulo Manga no arrancó"); }
        await Vm.RefreshAsync();
    }

    /// <summary>Notificación del módulo Compartir (desde el hilo de la conexión).</summary>
    public void OnProgress(ProgressNotification n)
    {
        if (n.ModuleId != ModuleIds.Server) return;
        _dispatcher.InvokeAsync(() => Vm.OnProgress(n));
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShareScreenViewModel.HasPin)) OnPropertyChanged(nameof(PinState));
        if (e.PropertyName == nameof(ShareScreenViewModel.Urls)) OnPropertyChanged(nameof(QrCaption));
        if (e.PropertyName is not (nameof(ShareScreenViewModel.IsRunning) or nameof(ShareScreenViewModel.Urls) or nameof(ShareScreenViewModel.StateText))) return;
        IsOn = Vm.IsRunning;
        var port = Vm.Urls.Count > 0 && Uri.TryCreate(Vm.Urls[0], UriKind.Absolute, out var u) ? u.Port : (int?)null;
        StatusBarText = Vm.IsRunning ? port is { } p ? $"encendido :{p}" : "encendido" : "apagado";
    }
}

/// <summary>Un dispositivo que entró con el PIN, para la lista de la pantalla.</summary>
internal sealed record ShareDeviceRow(ShareDeviceDto Device)
{
    public string Name => Device.Name;
    public string Kind => Device.Kind;

    public string Detail
    {
        get
        {
            var last = Device.LastSeen.Kind == DateTimeKind.Local ? Device.LastSeen : DateTime.SpecifyKind(Device.LastSeen, DateTimeKind.Utc).ToLocalTime();
            return $"{Device.Address} · {Device.Requests} {(Device.Requests == 1 ? "petición" : "peticiones")} · último acceso {last:HH:mm}";
        }
    }
}

/// <summary><see cref="IShareDialogs"/> con los diálogos del shell.</summary>
internal sealed class ShareDialogs(IDialogService dialogs, IToastService toasts) : IShareDialogs
{
    public string? PickSaveFile(string title, string suggestedName, string filter) => dialogs.PickSaveFile(title, filter, suggestedName);

    public string? PickOpenFile(string title, string filter) => dialogs.PickFile(title, filter);

    public void CopyToClipboard(string text)
    {
        try
        {
            Clipboard.SetText(text);
            toasts.Show("Dirección copiada: pégala en tu app de lectura compatible con OPDS", ToastKind.Info);
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            toasts.ShowError("No se pudo copiar: el portapapeles está ocupado por otra aplicación.");
        }
    }
}

/// <summary>Dibuja un código QR a partir de sus filas de «1» (oscuro) y «0» (claro), con su margen blanco.</summary>
internal sealed class QrView : FrameworkElement
{
    public static readonly DependencyProperty RowsProperty = DependencyProperty.Register(nameof(Rows), typeof(IReadOnlyList<string>), typeof(QrView),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Margen alrededor, en módulos (el estándar pide 4).</summary>
    private const int Quiet = 4;

    public IReadOnlyList<string>? Rows
    {
        get => (IReadOnlyList<string>?)GetValue(RowsProperty);
        set => SetValue(RowsProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var size = Math.Min(ActualWidth, ActualHeight);
        if (size <= 0) return;
        dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, size, size));
        if (Rows is not { Count: > 0 } rows) return;
        var n = rows.Count + Quiet * 2;
        var k = size / n;
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            for (var y = 0; y < rows.Count; y++)
                for (var x = 0; x < rows[y].Length; x++)
                {
                    if (rows[y][x] != '1') continue;
                    var r = new Rect((x + Quiet) * k, (y + Quiet) * k, k + 0.3, k + 0.3); // un poco más ancho: sin rendijas entre módulos
                    g.BeginFigure(r.TopLeft, true, true);
                    g.LineTo(r.TopRight, false, false);
                    g.LineTo(r.BottomRight, false, false);
                    g.LineTo(r.BottomLeft, false, false);
                }
        }
        geometry.Freeze();
        dc.DrawGeometry(Brushes.Black, null, geometry);
    }
}
