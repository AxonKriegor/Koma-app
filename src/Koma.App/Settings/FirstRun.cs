using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Data;
using Koma.Hosting.Paths;
using Koma.UI.Services;
using Microsoft.Extensions.Logging;

namespace Koma.App.Settings;

/// <summary>Si ya se hizo la primera configuración (<c>core.db › Settings["firstRun"]</c>).</summary>
internal sealed record FirstRunState(bool Done, DateTimeOffset At)
{
    public const string Key = "firstRun";

    /// <summary>
    /// Se muestra la primera configuración: una carpeta de datos nueva (sin core.db ni rutas de antes) que todavía no la
    /// hizo. Quien ya usaba Koma no la ve: al actualizar, su carpeta ya tiene core.db.
    /// </summary>
    public static bool ShouldShow(bool freshDataDirectory, FirstRunState? saved) => freshDataDirectory && saved is not { Done: true };
}

/// <summary>
/// La primera configuración, al abrir Koma por primera vez (o después de «Empezar de cero»): la carpeta de Koma, las
/// carpetas donde ya hay mangas o series (se leen donde están, sin moverlas) y cómo se ve. Todo se guarda al final con
/// la misma validación de Ajustes › Rutas; «Saltar» deja lo de siempre.
/// </summary>
internal sealed partial class FirstRunDialogViewModel : DialogViewModel
{
    private readonly PathSettingsService _paths;
    private readonly IDialogService _dialogs;
    private readonly ThemeService _theme;
    private readonly ISettingsStore _settings;
    private readonly Action _pathsSaved;
    private readonly ILogger _log;
    private string? _root;

    public FirstRunDialogViewModel(PathSettingsService paths, IDialogService dialogs, ThemeService theme, ISettingsStore settings, Action pathsSaved, ILogger log)
    {
        _paths = paths;
        _dialogs = dialogs;
        _theme = theme;
        _settings = settings;
        _pathsSaved = pathsSaved;
        _log = log;
        var current = paths.Current;
        _root = current.Settings.Root;
        RootPath = current.Root;
        foreach (var p in current.Settings.GetExtra(PathCategory.Manga)) MangaFolders.Add(p);
        foreach (var p in current.Settings.GetExtra(PathCategory.Video)) VideoFolders.Add(p);
        Styles = [.. AppearanceSettingsViewModel.StylePresets.Select(s => new StyleOption(s.Name, s.Backdrop, s.Accent, ChooseStyle))];
        Theme = theme.Current.Theme;
        SyncStyles();
        MangaFolders.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasMangaFolders));
        VideoFolders.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasVideoFolders));
    }

    public override string DialogTitle => "Te damos la bienvenida a Koma";
    public override string? DialogSubtitle => "Primera configuración. Todo se puede cambiar después en Ajustes.";
    public override double DialogWidth => 760;

    public const int Steps = 3;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFolders), nameof(IsLook), nameof(IsReady), nameof(CanGoBack), nameof(NextText), nameof(StepText))]
    public partial int Step { get; private set; }

    public bool IsFolders => Step == 0;
    public bool IsLook => Step == 1;
    public bool IsReady => Step == 2;
    public bool CanGoBack => Step > 0;
    public string NextText => IsReady ? "Empezar" : "Siguiente";
    public string StepText => $"Paso {Step + 1} de {Steps}";

    // ---- Carpetas ----

    /// <summary>La carpeta de Koma: biblioteca de manga, Listas, descargas, Series, Compresor y exportaciones.</summary>
    [ObservableProperty]
    public partial string RootPath { get; private set; }

    public ObservableCollection<string> MangaFolders { get; } = [];
    public ObservableCollection<string> VideoFolders { get; } = [];
    public bool HasMangaFolders => MangaFolders.Count > 0;
    public bool HasVideoFolders => VideoFolders.Count > 0;

    [RelayCommand]
    private void ChangeRoot()
    {
        if (_dialogs.PickFolder("Elige la carpeta de Koma", RootPath) is not { } picked) return;
        _root = picked;
        RootPath = Path.TrimEndingDirectorySeparator(picked);
        ErrorMessage = null;
    }

    [RelayCommand]
    private void AddMangaFolder() => Add(MangaFolders, "Una carpeta donde ya tienes mangas (no se mueve nada)");

    [RelayCommand]
    private void RemoveMangaFolder(string? path)
    {
        if (path is not null) MangaFolders.Remove(path);
    }

    [RelayCommand]
    private void AddVideoFolder() => Add(VideoFolders, "Una carpeta donde ya tienes series o películas (no se mueve nada)");

    [RelayCommand]
    private void RemoveVideoFolder(string? path)
    {
        if (path is not null) VideoFolders.Remove(path);
    }

    private void Add(ObservableCollection<string> list, string title)
    {
        if (_dialogs.PickFolder(title) is not { } picked) return;
        if (!list.Contains(picked, StringComparer.OrdinalIgnoreCase)) list.Add(picked);
        ErrorMessage = null;
    }

    /// <summary>Las rutas como quedarían (lo de antes, con la raíz y las carpetas de este diálogo).</summary>
    internal PathSettings Draft()
    {
        var draft = _paths.Current.Settings.Clone();
        draft.Root = _root;
        draft.Extra.Remove(PathCategory.Manga);
        draft.Extra.Remove(PathCategory.Video);
        foreach (var p in MangaFolders) draft.AddExtra(PathCategory.Manga, p);
        foreach (var p in VideoFolders) draft.AddExtra(PathCategory.Video, p);
        return draft;
    }

    // ---- Cómo se ve ----

    public IReadOnlyList<StyleOption> Styles { get; }

    [ObservableProperty]
    public partial KomaThemeMode Theme { get; set; }

    partial void OnThemeChanged(KomaThemeMode value)
    {
        if (value == _theme.Current.Theme) return;
        _ = SaveLookAsync(_theme.Current with { Theme = value });
    }

    private void ChooseStyle(StyleOption style)
    {
        Theme = KomaThemeMode.Dark; // los estilos son oscuros
        _ = SaveLookAsync(_theme.Current with { Theme = KomaThemeMode.Dark, Backdrop = style.Backdrop, Accent = style.Accent });
    }

    private async Task SaveLookAsync(AppearanceSettings value)
    {
        try { await _theme.SetAsync(value); }
        catch (Exception e) { _log.LogError(e, "No se pudo guardar la apariencia"); }
        SyncStyles();
    }

    private void SyncStyles()
    {
        var c = _theme.Current;
        foreach (var s in Styles) s.Sync(!_theme.IsLight && s.Backdrop == c.Backdrop && s.Accent == c.Accent);
    }

    // ---- Listo ----

    public string Summary
    {
        get
        {
            var lines = new List<string> { $"Carpeta de Koma: {RootPath}" };
            if (MangaFolders.Count > 0) lines.Add($"Mangas que ya tenías: {MangaFolders.Count} {(MangaFolders.Count == 1 ? "carpeta" : "carpetas")}");
            if (VideoFolders.Count > 0) lines.Add($"Series y películas: {VideoFolders.Count} {(VideoFolders.Count == 1 ? "carpeta" : "carpetas")}");
            lines.Add("Estilo: " + (Styles.FirstOrDefault(s => s.IsSelected)?.Name ?? (_theme.IsLight ? "claro" : "a tu gusto")));
            return string.Join(Environment.NewLine, lines);
        }
    }

    // ---- Botones ----

    [RelayCommand]
    private void Back()
    {
        if (Step > 0) Step--;
        ErrorMessage = null;
    }

    [RelayCommand]
    private async Task NextAsync()
    {
        ErrorMessage = null;
        if (IsFolders)
        {
            // Lo que no depende del disco (anidamientos, la carpeta de instalación) y lo que sí (que se pueda escribir).
            var check = _paths.Validate(Draft());
            if (!check.IsValid)
            {
                ErrorMessage = string.Join(Environment.NewLine, check.Errors.Select(e => e.Message).Distinct());
                return;
            }
        }
        if (!IsReady)
        {
            Step++;
            if (IsReady) OnPropertyChanged(nameof(Summary));
            return;
        }
        await FinishAsync();
    }

    private async Task FinishAsync()
    {
        IsBusy = true;
        try
        {
            var result = await _paths.SaveAsync(Draft());
            if (!result.IsValid)
            {
                Step = 0;
                ErrorMessage = string.Join(Environment.NewLine, result.Errors.Select(e => e.Message).Distinct());
                return;
            }
            _pathsSaved();
            await MarkDoneAsync(_settings);
            Close(true);
        }
        catch (Exception e)
        {
            _log.LogError(e, "No se pudo guardar la primera configuración");
            ErrorMessage = "No se pudo guardar. Los detalles están en el registro.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>«Saltar»: Koma queda con lo de siempre (Documentos\Koma, el estilo Koma) y no vuelve a preguntar.</summary>
    [RelayCommand]
    private async Task SkipAsync()
    {
        await MarkDoneAsync(_settings);
        Close(false);
    }

    public static Task MarkDoneAsync(ISettingsStore settings) =>
        settings.SetAsync(FirstRunState.Key, new FirstRunState(true, DateTimeOffset.Now), SettingsJson.Options);
}

/// <summary>«Empezar de cero»: qué se borra y si antes se guarda una copia de todo. Devuelve la ruta de la copia, "" sin copia, o null si se canceló.</summary>
internal sealed partial class StartOverDialogViewModel(string backupPath) : DialogViewModel
{
    public override string DialogTitle => "Empezar de cero";
    public override string? DialogSubtitle => "Koma se cierra, borra sus datos y vuelve a abrirse como recién instalado.";
    public override double DialogWidth => 580;

    public string BackupPath { get; } = backupPath;

    [ObservableProperty]
    public partial bool KeepBackup { get; set; } = true;

    [RelayCommand]
    private void Confirm() => Close(KeepBackup ? BackupPath : "");
}
