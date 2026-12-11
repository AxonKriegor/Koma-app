using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.Input;
using Koma.App.Shell;
using Koma.App.Updates;
using Koma.Contracts;
using Koma.Hosting;

namespace Koma.App.Settings;

/// <summary>Un dato de Acerca de.</summary>
internal sealed record AboutFact(string Label, string Value, bool Mono = false);

/// <summary>Ajustes › Acerca de: versión, contrato, entorno y carpetas.</summary>
internal sealed partial class AboutViewModel : ISettingsSection
{
    private readonly AppPaths _paths;

    public AboutViewModel(AppPaths paths, UpdatesViewModel updates)
    {
        _paths = paths;
        Updates = updates;
        Facts =
        [
        new("Versión", KomaVersion.Current),
        new("Contrato entre procesos", $"v{ContractInfo.Version}"),
        new(".NET", RuntimeInformation.FrameworkDescription),
        new("Windows", Environment.OSVersion.VersionString),
        new("Proceso del shell", $"pid {Environment.ProcessId} · {(Environment.Is64BitProcess ? "64 bits" : "32 bits")}"),
        new("Ejecutable", Environment.ProcessPath ?? "—", Mono: true),
        new("Instalación", AppPaths.InstallDirectory, Mono: true),
        new("Datos internos", paths.DataDirectory, Mono: true),
        new("Registros", paths.LogsDirectory, Mono: true),
        ];
    }

    public string Key => SettingsSections.About;
    public string Title => "Acerca de";
    public string Icon => "IconInfo";

    public string Version => $"Versión {KomaVersion.Current}";

    public IReadOnlyList<AboutFact> Facts { get; }

    public UpdatesViewModel Updates { get; }

    public void OnShown() => _ = Updates.LoadAsync();

    public void OnHidden() { }

    [RelayCommand]
    private void OpenData() => ShellCommands.OpenFolder(_paths.DataDirectory);

    [RelayCommand]
    private void OpenLogs() => ShellCommands.OpenFolder(_paths.LogsDirectory);

    /// <summary>Repositorio público con el código de Koma.</summary>
    public const string SourceUrl = "https://github.com/AxonKriegor/Koma-app";

    [RelayCommand]
    private void OpenLicense() => ShellCommands.OpenFile(System.IO.Path.Combine(AppPaths.InstallDirectory, "LICENSE.txt"));

    [RelayCommand]
    private void OpenNotices() => ShellCommands.OpenFile(System.IO.Path.Combine(AppPaths.InstallDirectory, "THIRD-PARTY-NOTICES.txt"));

    [RelayCommand]
    private void OpenSource() => ShellCommands.OpenUrl(SourceUrl);
}
