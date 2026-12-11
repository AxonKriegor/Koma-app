using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.App.Shell;
using Koma.Data;
using Koma.Data.Core;
using Koma.Hosting.Paths;
using Koma.UI.Services;
using Microsoft.Extensions.Logging;

namespace Koma.App.Settings;

/// <summary>Una copia de seguridad en la lista.</summary>
internal sealed class BackupRow(BackupInfo info)
{
    public BackupInfo Info { get; } = info;
    public string FileName => Info.FileName;
    public string Created => Info.CreatedAt.ToLocalTime().ToString("dd-MM-yyyy HH:mm", CultureInfo.CurrentCulture);
    public string Size => FormatSize(Info.SizeBytes);
    public string Schema => Info.SchemaVersion is { } v ? v[(v.IndexOf('_') + 1)..] : "—";

    public string KindText => Info.Kind switch
    {
        BackupKind.Automatic => "automática",
        BackupKind.BeforeRestore => "antes de restaurar",
        BackupKind.BeforeMigration => "antes de migrar",
        _ => "manual",
    };

    public string KindTag => Info.Kind switch
    {
        BackupKind.Manual => "accent",
        BackupKind.Automatic => "good",
        _ => "info",
    };

    internal static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes / (1024.0 * 1024):0.#} MB",
    };
}

/// <summary>Una opción de un desplegable (texto y valor).</summary>
internal sealed record Choice<T>(string Label, T Value)
{
    public override string ToString() => Label;
}

/// <summary>
/// Ajustes › Copias de seguridad de <c>core.db</c> con <see cref="BackupManager{TContext}"/>: lista, crear, restaurar
/// (con copia previa del estado actual), borrar, la frecuencia de las automáticas y la copia espejo en otra carpeta.
/// </summary>
internal sealed partial class BackupsSettingsViewModel : ObservableObject, ISettingsSection
{
    private readonly BackupManager<CoreDbContext> _backups;
    private readonly ISettingsStore _settings;
    private readonly IDialogService _dialogs;
    private readonly IToastService _toasts;
    private readonly ThemeService _theme;
    private readonly PathSettingsService _paths;
    private readonly Koma.Hosting.AppPaths _appPaths;
    private readonly ShellState _shell;
    private readonly ILogger _log;
    private bool _loading;

    public BackupsSettingsViewModel(BackupManager<CoreDbContext> backups, ISettingsStore settings, IDialogService dialogs, IToastService toasts,
        ThemeService theme, PathSettingsService paths, Koma.Hosting.AppPaths appPaths, ShellState shell, ILogger<BackupsSettingsViewModel> log)
    {
        _backups = backups;
        _settings = settings;
        _dialogs = dialogs;
        _toasts = toasts;
        _theme = theme;
        _paths = paths;
        _appPaths = appPaths;
        _shell = shell;
        _log = log;
    }

    /// <summary>La carpeta de datos que se vacía al empezar de cero (para el texto de la tarjeta).</summary>
    public string DataDirectory => _appPaths.DataDirectory;

    /// <summary>
    /// «Empezar de cero»: con una copia de todo (por defecto, en la carpeta de Koma) o sin ella, cierra Koma y otro proceso
    /// vacía la carpeta de datos y lo vuelve a abrir (<see cref="Setup.DataReset"/>). No se hace si alguna carpeta de la
    /// biblioteca está dentro de la de datos: se borraría con ella.
    /// </summary>
    [RelayCommand]
    private async Task StartOverAsync()
    {
        var current = _paths.Current;
        var inside = PathCategory.All.Where(c => c is not (PathCategory.Backups or PathCategory.Cache))
            .SelectMany(current.GetAll)
            .FirstOrDefault(p => Koma.Core.IO.PathAuthorizer.IsInside(_appPaths.DataDirectory, p));
        if (inside is not null)
        {
            await _dialogs.MessageAsync("Empezar de cero",
                $"La carpeta «{inside}» está dentro de los datos de Koma y se borraría con ellos. Cámbiala en Ajustes › Rutas antes de empezar de cero.",
                DialogKind.Warning);
            return;
        }
        var zip = System.IO.Path.Combine(current.Root, $"Copia de Koma {DateTime.Now:yyyy-MM-dd HHmm}.zip");
        var choice = await _dialogs.ShowAsync<string>(new StartOverDialogViewModel(zip));
        if (choice is null) return;
        try
        {
            Setup.DataReset.Start(Environment.ProcessId, choice.Length > 0 ? choice : null, _shell.DataDirectoryArgument);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _log.LogError(e, "No se pudo empezar de cero");
            _toasts.ShowError("No se pudo empezar de cero. Los detalles están en el registro.");
            return;
        }
        _log.LogInformation("Empezar de cero: Koma se cierra (copia: {Zip})", choice.Length > 0 ? choice : "no");
        _shell.Exit?.Invoke();
    }

    public string Key => SettingsSections.Backups;
    public string Title => "Copias de seguridad";
    public string Icon => "IconArchive";

    public string Folder => _backups.Folder;
    public ObservableCollection<BackupRow> Backups { get; } = [];

    public IReadOnlyList<Choice<BackupFrequency>> Frequencies { get; } =
        [new("Nunca", BackupFrequency.Never), new("Cada día", BackupFrequency.Daily), new("Cada semana", BackupFrequency.Weekly)];

    public IReadOnlyList<Choice<int>> KeepOptions { get; } =
        [.. new[] { 3, 5, 10, 20, 30, 50 }.Select(n => new Choice<int>($"{n} copias", n))];

    [ObservableProperty]
    public partial BackupPolicy Policy { get; private set; } = BackupPolicy.Default;

    [ObservableProperty]
    public partial Choice<BackupFrequency>? Frequency { get; set; }

    [ObservableProperty]
    public partial Choice<int>? Keep { get; set; }

    [ObservableProperty]
    public partial Choice<int>? MirrorKeep { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMirror))]
    public partial string? MirrorFolder { get; private set; }

    public bool HasMirror => MirrorFolder is not null;

    [ObservableProperty]
    public partial string? MirrorStatus { get; private set; }

    [ObservableProperty]
    public partial string MirrorStatusKind { get; private set; } = "mute";

    [ObservableProperty]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    public partial string Summary { get; private set; } = "";

    public void OnShown() => _ = LoadAsync();

    public void OnHidden() { }

    private async Task LoadAsync()
    {
        try
        {
            var policy = (await _settings.GetAsync<BackupPolicy>(BackupPolicy.Key, SettingsJson.Options) ?? BackupPolicy.Default).Normalize();
            ApplyPolicy(policy);
            await RefreshListAsync();
        }
        catch (Exception e)
        {
            _log.LogError(e, "No se pudieron leer las copias de seguridad");
            _toasts.ShowError("No se pudieron leer las copias de seguridad. Los detalles están en el registro.");
        }
    }

    private void ApplyPolicy(BackupPolicy policy)
    {
        _loading = true;
        try
        {
            Policy = policy;
            Frequency = Frequencies.First(f => f.Value == policy.Frequency);
            Keep = KeepOptions.FirstOrDefault(k => k.Value == policy.Keep) ?? AddKeep(policy.Keep);
            MirrorKeep = KeepOptions.FirstOrDefault(k => k.Value == policy.MirrorKeep) ?? AddKeep(policy.MirrorKeep);
            MirrorFolder = policy.MirrorFolder;
            ShowMirrorStatus();
        }
        finally
        {
            _loading = false;
        }
    }

    private Choice<int> AddKeep(int n) => KeepOptions.OrderBy(k => Math.Abs(k.Value - n)).First();

    private async Task RefreshListAsync()
    {
        var list = await Task.Run(() => _backups.List());
        Backups.Clear();
        foreach (var b in list) Backups.Add(new BackupRow(b));
        var total = list.Sum(b => b.SizeBytes);
        Summary = list.Count == 0 ? "Todavía no hay copias." : $"{list.Count} copia(s) · {BackupRow.FormatSize(total)}";
    }

    private void ShowMirrorStatus()
    {
        if (_backups.LastMirror is { } last)
        {
            MirrorStatus = $"{last.At.ToLocalTime():dd-MM-yyyy HH:mm} · {last.Message}";
            MirrorStatusKind = last.Ok ? "good" : "bad";
        }
        else
        {
            MirrorStatus = MirrorFolder is null ? null : "Aún no se copió nada en esta sesión.";
            MirrorStatusKind = "mute";
        }
    }

    partial void OnFrequencyChanged(Choice<BackupFrequency>? value)
    {
        if (!_loading && value is not null) _ = SavePolicyAsync(Policy with { Frequency = value.Value });
    }

    partial void OnKeepChanged(Choice<int>? value)
    {
        if (!_loading && value is not null) _ = SavePolicyAsync(Policy with { Keep = value.Value });
    }

    partial void OnMirrorKeepChanged(Choice<int>? value)
    {
        if (!_loading && value is not null) _ = SavePolicyAsync(Policy with { MirrorKeep = value.Value });
    }

    private async Task SavePolicyAsync(BackupPolicy policy)
    {
        policy = policy.Normalize();
        try
        {
            await _settings.SetAsync(BackupPolicy.Key, policy, SettingsJson.Options);
            ApplyPolicy(policy);
        }
        catch (Exception e)
        {
            _log.LogError(e, "No se pudo guardar la configuración de las copias");
            _toasts.ShowError("No se pudo guardar la configuración de las copias.");
        }
    }

    [RelayCommand]
    private async Task CreateAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var created = await _backups.CreateAsync(BackupKind.Manual);
            var message = $"Copia creada: {created.FileName}";
            if (Policy.MirrorFolder is { } mirror)
            {
                var result = await Task.Run(() => _backups.Mirror(created.Path, mirror, Policy.MirrorKeep));
                message += result.Ok ? " (y copiada al espejo)" : $" · {result.Message}";
                ShowMirrorStatus();
            }
            _toasts.Show(message);
            await RefreshListAsync();
        }
        catch (Exception e)
        {
            _log.LogError(e, "No se pudo crear la copia");
            _toasts.ShowError(e is BackupException ? e.Message : "No se pudo crear la copia. Los detalles están en el registro.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private Task RestoreAsync(BackupRow row) => RestoreFromAsync(row.Info.Path, row.FileName);

    [RelayCommand]
    private Task RestoreFromFileAsync()
    {
        var file = _dialogs.PickFile("Elige una copia de core.db", "Copias de Koma|core_*.db|Bases de datos|*.db", Folder);
        return file is null ? Task.CompletedTask : RestoreFromAsync(file, System.IO.Path.GetFileName(file));
    }

    private async Task RestoreFromAsync(string path, string name)
    {
        var problem = await _backups.ValidateAsync(path);
        if (problem is not null)
        {
            await _dialogs.MessageAsync("No se puede restaurar", problem, DialogKind.Error);
            return;
        }
        var ok = await _dialogs.ConfirmAsync("¿Restaurar esta copia?",
            $"Los ajustes de Koma (core.db) vuelven al estado de «{name}». Antes se guarda una copia del estado actual, así que se puede deshacer.",
            "Restaurar", danger: true);
        if (!ok) return;
        IsBusy = true;
        try
        {
            var previous = await _backups.RestoreAsync(path);
            // La base cambió: se vuelven a leer la apariencia y las rutas.
            _theme.LoadAndApply();
            await _paths.LoadAsync();
            await LoadAsync();
            _toasts.Show(previous is null ? "Copia restaurada." : $"Copia restaurada. El estado anterior quedó en {previous.FileName}.");
        }
        catch (Exception e)
        {
            _log.LogError(e, "No se pudo restaurar {File}", path);
            _toasts.ShowError(e is BackupException ? e.Message : "No se pudo restaurar la copia. Los detalles están en el registro.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task DeleteAsync(BackupRow row)
    {
        var ok = await _dialogs.ConfirmAsync("¿Eliminar esta copia?", $"Se borra «{row.FileName}» de la carpeta de copias. No se puede deshacer.", "Eliminar");
        if (!ok) return;
        try
        {
            await _backups.DeleteAsync(row.Info.Path);
            await RefreshListAsync();
            _toasts.Show("Copia eliminada.");
        }
        catch (Exception e)
        {
            _log.LogError(e, "No se pudo borrar {File}", row.FileName);
            _toasts.ShowError(e is BackupException ? e.Message : "No se pudo borrar la copia.");
        }
    }

    [RelayCommand]
    private async Task ChooseMirrorAsync()
    {
        var folder = _dialogs.PickFolder("Carpeta espejo (OneDrive, un disco externo…)", MirrorFolder);
        if (folder is null) return;
        if (BackupManager<CoreDbContext>.ValidateMirrorFolder(folder, Folder) is { } problem)
        {
            await _dialogs.MessageAsync("Esa carpeta no sirve", problem, DialogKind.Warning);
            return;
        }
        await SavePolicyAsync(Policy with { MirrorFolder = System.IO.Path.GetFullPath(folder) });
        _toasts.Show("Las copias se copiarán también en esa carpeta.");
    }

    [RelayCommand]
    private Task ClearMirrorAsync() => SavePolicyAsync(Policy with { MirrorFolder = null });

    [RelayCommand]
    private void OpenFolder() => ShellCommands.OpenFolder(Folder);

    [RelayCommand]
    private void OpenMirror()
    {
        if (MirrorFolder is { } m) ShellCommands.OpenFolder(m);
    }
}
