using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts;
using Koma.Hosting;
using Koma.Hosting.Paths;
using Koma.Hosting.Supervision;
using Koma.UI.Services;

namespace Koma.App.Shell;

/// <summary>Una fila de Diagnóstico: un archivo (base o registro) con su peso y su fecha.</summary>
internal sealed record DiagnosticFile(string Name, string Detail, string Size, string Modified, bool Exists, string Path);

/// <summary>Un módulo y su estado, para el informe.</summary>
internal sealed record DiagnosticModule(string Name, string State, string Detail);

/// <summary>
/// Sistema › Diagnóstico: dónde están los datos, cómo están las bases (core.db, manga.db, series.db), los registros de
/// cada proceso y el estado de los módulos, con un informe para copiar cuando algo falla. Solo lee: no abre ninguna base.
/// </summary>
internal sealed partial class DiagnosticsScreen(AppPaths paths, PathSettingsService library, Supervisor supervisor, INavigationService navigation,
    IToastService toasts) : ObservableObject, INavigationAware
{
    public string DataDirectory => paths.DataDirectory;
    public string LogsDirectory => paths.LogsDirectory;
    public string Version => $"Koma {KomaVersion.Current} · .NET {Environment.Version} · {Environment.OSVersion.VersionString}";

    public ObservableCollection<DiagnosticFile> Databases { get; } = [];
    public ObservableCollection<DiagnosticFile> Logs { get; } = [];
    public ObservableCollection<DiagnosticModule> Modules { get; } = [];

    [ObservableProperty]
    public partial string LibraryText { get; private set; } = "";

    /// <summary>Cuántos procesos hay, la memoria que ocupan entre todos y la versión del contrato entre procesos.</summary>
    [ObservableProperty]
    public partial string ProcessSummary { get; private set; } = "";

    public void OnNavigatedTo(object? parameter) => Refresh();

    public void OnNavigatedFrom() { }

    [RelayCommand]
    private void Refresh()
    {
        Databases.Clear();
        foreach (var (file, what) in new[] { ("core.db", "ajustes del shell"), ("manga.db", "biblioteca de manga"), ("series.db", "series y anime") })
            Databases.Add(Describe(Path.Combine(paths.DataDirectory, file), what));
        Logs.Clear();
        try
        {
            if (Directory.Exists(paths.LogsDirectory))
                foreach (var f in new DirectoryInfo(paths.LogsDirectory).EnumerateFiles("*.log").OrderByDescending(f => f.LastWriteTime).Take(15))
                    Logs.Add(Describe(f.FullName, ProcessOf(f.Name)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        // Los procesos: la ventana principal y un proceso por módulo, con su memoria (antes en la barra de estado y en Acerca de).
        var snapshots = supervisor.GetSnapshots();
        long shellMemory;
        using (var self = Process.GetCurrentProcess()) shellMemory = self.PrivateMemorySize64;
        var running = snapshots.Count(s => s.State is ModuleState.Running or ModuleState.Starting or ModuleState.Restarting);
        var total = shellMemory + snapshots.Sum(s => s.MemoryBytes ?? 0);
        ProcessSummary = $"{(running == 0 ? "1 proceso (solo la ventana principal)" : $"{running + 1} procesos")} · {Megabytes(total)} en total · " +
                         $"contrato entre procesos v{ContractInfo.Version}";
        Modules.Clear();
        Modules.Add(new DiagnosticModule("Ventana principal", "en marcha",
            $"pid {Environment.ProcessId} · {Megabytes(shellMemory)} · {(Environment.Is64BitProcess ? "64 bits" : "32 bits")}"));
        foreach (var s in snapshots)
            Modules.Add(new DiagnosticModule(s.DisplayName, StateText(s.State), s.LastError ?? s.Detail ?? ProcessText(s.ProcessId, s.MemoryBytes)));
        var current = library.Current;
        LibraryText = $"Manga: {current.Get(PathCategory.Manga)} · Listas: {current.Get(PathCategory.MangaReady)}";
    }

    // ===================== Prueba de resistencia (módulo eco) =====================

    private const int MaxTestLines = 100;

    /// <summary>El eco por el proxy que se reconecta: la prueba sigue funcionando después de «Simular caída».</summary>
    private ReconnectingModuleClient? _echo;

    /// <summary>Lo que van dejando «Simular caída» y «Probar», lo último arriba.</summary>
    public ObservableCollection<string> TestLog { get; } = [];

    [RelayCommand]
    private void SimulateCrash()
    {
        if (supervisor.Kill(ModuleIds.Echo))
        {
            AddTestLine("Se cerró el eco a propósito; el supervisor lo reinicia.");
            toasts.Show("Se cerró el proceso del eco a propósito. La ventana y los demás módulos siguen; el supervisor lo reinicia.", ToastKind.Warning);
        }
        else toasts.Show("El eco no está en marcha: pulsa «Probar» para arrancarlo.", ToastKind.Info);
    }

    [RelayCommand]
    private async Task ProbeAsync()
    {
        var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        _echo ??= new ReconnectingModuleClient(supervisor, ModuleIds.Echo);
        try
        {
            var watch = Stopwatch.StartNew();
            var ping = await _echo.Module.PingAsync();
            AddTestLine($"Ping a {ping.ModuleId} (pid {ping.ProcessId}): {watch.ElapsedMilliseconds} ms");
            void OnProgress(object? sender, Koma.Contracts.ProgressNotification n) =>
                dispatcher.InvokeAsync(() => AddTestLine($"  progreso {n.Done}/{n.Total} ({n.Fraction:P0}) {n.Message}"));
            _echo.Progress += OnProgress;
            try { await _echo.GetService<Koma.Contracts.IEchoService>().CountAsync(5, 150); }
            finally { _echo.Progress -= OnProgress; }
        }
        catch (Exception e)
        {
            Serilog.Log.Warning(e, "Prueba del eco");
            AddTestLine($"La prueba del eco falló: {e.Message}");
        }
        Refresh();
    }

    private void AddTestLine(string text)
    {
        TestLog.Insert(0, $"{DateTime.Now:HH:mm:ss}  {text}");
        while (TestLog.Count > MaxTestLines) TestLog.RemoveAt(TestLog.Count - 1);
    }

    [RelayCommand]
    private void OpenLogs() => OpenFolder(paths.LogsDirectory);

    [RelayCommand]
    private void OpenData() => OpenFolder(paths.DataDirectory);

    [RelayCommand]
    private void OpenProcesses() => navigation.NavigateTo(ScreenKeys.Settings, SettingsSections.Processes);

    /// <summary>Copia un informe de texto (sin contenido de la biblioteca ni datos personales, solo rutas y estados).</summary>
    [RelayCommand]
    private void CopyReport()
    {
        Refresh();
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"{Version} · {DateTime.Now:yyyy-MM-dd HH:mm}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Datos: {DataDirectory}");
        sb.AppendLine(LibraryText);
        sb.AppendLine("Bases:");
        foreach (var d in Databases) sb.AppendLine(CultureInfo.InvariantCulture, $"  {d.Name}: {(d.Exists ? $"{d.Size}, {d.Modified}" : "no existe")}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Procesos: {ProcessSummary}");
        foreach (var m in Modules) sb.AppendLine(CultureInfo.InvariantCulture, $"  {m.Name}: {m.State} {m.Detail}");
        sb.AppendLine("Registros recientes:");
        foreach (var l in Logs) sb.AppendLine(CultureInfo.InvariantCulture, $"  {l.Name} ({l.Size}, {l.Modified})");
        try
        {
            Clipboard.SetText(sb.ToString());
            toasts.Show("Informe copiado: pégalo donde lo necesites", ToastKind.Info);
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            toasts.ShowError("No se pudo copiar: el portapapeles está ocupado por otra aplicación.");
        }
    }

    private void OpenFolder(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { folder }, UseShellExecute = false });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            toasts.ShowError($"No se pudo abrir «{folder}».");
        }
    }

    private static DiagnosticFile Describe(string path, string detail)
    {
        var info = new FileInfo(path);
        return info.Exists
            ? new DiagnosticFile(info.Name, detail, Size(info.Length), info.LastWriteTime.ToString("g", CultureInfo.CurrentCulture), true, path)
            : new DiagnosticFile(info.Name, detail, "—", "—", false, path);
    }

    private static string StateText(ModuleState state) => state switch
    {
        ModuleState.Running => "en marcha",
        ModuleState.Starting => "arrancando",
        ModuleState.Restarting => "reiniciando",
        ModuleState.Stopping => "deteniendo",
        ModuleState.Failed => "con error",
        _ => "detenido",
    };

    /// <summary>«pid 1234 · 85 MB» (lo que se sepa); vacío si el módulo no tiene proceso.</summary>
    private static string ProcessText(int? processId, long? memoryBytes) => (processId, memoryBytes) switch
    {
        ({ } pid, { } memory) => $"pid {pid} · {Megabytes(memory)}",
        ({ } pid, null) => $"pid {pid}",
        _ => "",
    };

    private static string Megabytes(long bytes) => $"{bytes / (1024 * 1024)} MB";

    /// <summary>«manga-20261031.log» → «proceso manga».</summary>
    private static string ProcessOf(string fileName)
    {
        var dash = fileName.IndexOf('-', StringComparison.Ordinal);
        return dash > 0 ? $"proceso {fileName[..dash]}" : "registro";
    }

    private static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes / (1024.0 * 1024):0.#} MB",
    };
}
