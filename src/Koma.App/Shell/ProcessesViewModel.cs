using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.App.Settings;
using Koma.Contracts;
using Koma.Hosting;
using Koma.Hosting.Supervision;
using Koma.UI.Services;
using Serilog;

namespace Koma.App.Shell;

/// <summary>
/// Ajustes › Procesos (D-13): el shell y cada módulo del supervisor, con estado, CPU, memoria, prioridad y la base que
/// escribe, refrescados cada segundo mientras se ve: Manga, Series, el Compresor, Compartir y el lector. El eco de prueba y
/// cómo trabajan los procesos están en Sistema › Diagnóstico.
/// </summary>
internal sealed partial class ProcessesViewModel : ObservableObject, ISettingsSection
{
    private const int MaxEvents = 200;

    private readonly Supervisor _supervisor;
    private readonly Dispatcher _dispatcher;
    private readonly IToastService _toasts;
    private readonly DispatcherTimer _timer;
    private readonly ProcessRow _shellRow;
    private readonly CpuMeter _shellCpu = new();

    public ProcessesViewModel(Supervisor supervisor, IToastService toasts)
    {
        _supervisor = supervisor;
        _dispatcher = Dispatcher.CurrentDispatcher;
        _toasts = toasts;
        _shellRow = new ProcessRow(null, "Koma (ventana principal)", "Koma.exe", null) { Priority = "Normal", WritesTo = "core.db" };
        Rows.Add(_shellRow);
        // El eco es solo de prueba: se ve y se prueba en Sistema › Diagnóstico.
        foreach (var id in supervisor.Modules.Where(id => id != ModuleIds.Echo))
            Rows.Add(new ProcessRow(id, supervisor.GetPolicy(id).DisplayName, $"Koma.exe --module {id}", supervisor) { WritesTo = WritesTo(id) });
        // El lector no lo supervisa nadie: cada archivo abre su propio proceso (dentro del Job Object del shell).
        Rows.Add(ProcessRow.Unsupervised("Lector (una ventana por proceso)", "Koma.exe --reader …", "Por encima de lo normal con foco",
            "manga.db · lecturas", "se abre con cada capítulo o archivo"));

        _timer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => Refresh(), _dispatcher);
        _timer.Stop();
        supervisor.ModuleEvent += (_, e) => _dispatcher.InvokeAsync(() => AddEvent(Describe(e)));
        supervisor.StateChanged += (_, _) => _dispatcher.InvokeAsync(Refresh);
        Refresh();
    }

    public string Key => SettingsSections.Processes;
    public string Title => "Procesos";
    public string Icon => "IconCpu";

    public ObservableCollection<ProcessRow> Rows { get; } = [];
    public ObservableCollection<string> Events { get; } = [];

    [ObservableProperty]
    public partial string TotalText { get; private set; } = "";

    public void OnShown()
    {
        Refresh();
        _timer.Start();
    }

    public void OnHidden() => _timer.Stop();

    private static string WritesTo(string id) => id switch
    {
        ModuleIds.Manga => "manga.db",
        ModuleIds.Series => "series.db",
        ModuleIds.Server => "lee por IPC",
        _ => "—",
    };

    private void Refresh()
    {
        using (var self = Process.GetCurrentProcess())
            _shellRow.Apply(ModuleState.Running, "siempre", self.Id, _shellCpu.Update(self.TotalProcessorTime, DateTimeOffset.UtcNow), self.PrivateMemorySize64);
        long total = _shellRow.MemoryBytes ?? 0;
        var running = 1;
        foreach (var s in _supervisor.GetSnapshots())
        {
            var row = Rows.FirstOrDefault(r => r.ModuleId == s.ModuleId);
            if (row is null) continue;
            row.Apply(s.State, DetailText(s), s.ProcessId, s.CpuPercent, s.MemoryBytes);
            row.Priority = s.Priority;
            row.Restarts = s.Restarts;
            total += s.MemoryBytes ?? 0;
            if (s.State is ModuleState.Running) running++;
        }
        TotalText = $"{running} en marcha · {total / (1024 * 1024)} MB en total";
    }

    private void AddEvent(string text)
    {
        Events.Insert(0, $"{DateTime.Now:HH:mm:ss}  {text}");
        while (Events.Count > MaxEvents) Events.RemoveAt(Events.Count - 1);
    }

    private static string Describe(ModuleEvent e) => e.Kind switch
    {
        ModuleEventKind.Started => $"{e.ModuleId}: arrancó (pid {e.ProcessId})",
        ModuleEventKind.Crashed => $"{e.ModuleId}: se cayó (pid {e.ProcessId}, código {e.ExitCode})",
        ModuleEventKind.Restarted => $"{e.ModuleId}: reiniciado (pid {e.ProcessId}, intento {e.Attempt}, espera {e.Delay?.TotalSeconds:0.#} s)",
        _ => $"{e.ModuleId}: detenido ({e.Reason})",
    };

    private static string DetailText(ModuleSnapshot s) => s.State switch
    {
        ModuleState.Running => (s.Activity == ModuleActivity.Busy ? s.Detail ?? "ocupado" : "inactivo") + (s.Restarts > 0 ? $" · {s.Restarts} reinicio(s)" : ""),
        ModuleState.Failed or ModuleState.Restarting => s.LastError ?? "",
        _ => "se abre cuando hace falta",
    };
}

/// <summary>Una fila de la tabla de procesos.</summary>
internal sealed partial class ProcessRow : ObservableObject
{
    private readonly Supervisor? _supervisor;
    private ModuleState _state = ModuleState.Stopped;

    public ProcessRow(string? moduleId, string name, string commandLine, Supervisor? supervisor)
    {
        ModuleId = moduleId;
        Name = name;
        CommandLine = commandLine;
        _supervisor = supervisor;
        StartCommand = new AsyncRelayCommand(() => RunAsync(id => _supervisor!.StartAsync(id)), () => IsModule && _state is ModuleState.Stopped or ModuleState.Failed);
        RestartCommand = new AsyncRelayCommand(() => RunAsync(id => _supervisor!.RestartAsync(id)), () => IsModule && _state == ModuleState.Running);
        StopCommand = new AsyncRelayCommand(() => RunAsync(id => _supervisor!.StopAsync(id)), () => IsModule && _state is ModuleState.Running or ModuleState.Restarting or ModuleState.Failed);
    }

    /// <summary>Disponible pero sin supervisor (el lector: un proceso por archivo, que abre el shell): sin acciones.</summary>
    public static ProcessRow Unsupervised(string name, string commandLine, string priority, string writesTo, string detail) =>
        new(null, name, commandLine, null)
        {
            Priority = priority,
            WritesTo = writesTo,
            State = "disponible",
            StateKind = "mute",
            Detail = detail,
        };

    public string? ModuleId { get; }
    public string Name { get; }
    public string CommandLine { get; }
    public bool IsModule => ModuleId is not null && _supervisor is not null;
    public long? MemoryBytes { get; private set; }

    public IAsyncRelayCommand StartCommand { get; }
    public IAsyncRelayCommand RestartCommand { get; }
    public IAsyncRelayCommand StopCommand { get; }

    [ObservableProperty]
    public partial string State { get; private set; } = "detenido";

    /// <summary>Color de la etiqueta de estado (good, warn, bad, mute).</summary>
    [ObservableProperty]
    public partial string StateKind { get; private set; } = "mute";

    [ObservableProperty]
    public partial string Detail { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CommandLineText))]
    public partial string Pid { get; private set; } = "";

    [ObservableProperty]
    public partial string Cpu { get; private set; } = "—";

    [ObservableProperty]
    public partial string Memory { get; private set; } = "—";

    [ObservableProperty]
    public partial string Priority { get; set; } = "";

    [ObservableProperty]
    public partial int Restarts { get; set; }

    [ObservableProperty]
    public partial string WritesTo { get; set; } = "—";

    public string CommandLineText => Pid.Length > 0 ? $"{CommandLine} · pid {Pid}" : CommandLine;

    public void Apply(ModuleState state, string detail, int? pid, double? cpu, long? memory)
    {
        State = state switch
        {
            ModuleState.Starting => "arrancando…",
            ModuleState.Running => "en marcha",
            ModuleState.Restarting => "reiniciando…",
            ModuleState.Stopping => "deteniendo…",
            ModuleState.Failed => "con error",
            _ => "detenido",
        };
        StateKind = state switch
        {
            ModuleState.Running => "good",
            ModuleState.Starting or ModuleState.Restarting or ModuleState.Stopping => "warn",
            ModuleState.Failed => "bad",
            _ => "mute",
        };
        Detail = detail;
        Pid = pid?.ToString() ?? "";
        var on = state == ModuleState.Running;
        Cpu = on && cpu is { } c ? $"{c:0.0} %" : "—";
        MemoryBytes = memory;
        Memory = on && memory is { } m ? $"{m / (1024 * 1024)} MB" : "—";
        if (_state == state) return;
        _state = state;
        StartCommand.NotifyCanExecuteChanged();
        RestartCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
    }

    private async Task RunAsync(Func<string, Task> action)
    {
        try { await action(ModuleId!); }
        catch (Exception e)
        {
            Log.Warning(e, "Acción sobre el módulo {Module}", ModuleId);
            Application.Current?.Dispatcher.InvokeAsync(() => Detail = e.Message);
        }
    }
}
