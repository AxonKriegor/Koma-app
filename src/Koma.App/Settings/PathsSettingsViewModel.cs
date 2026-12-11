using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.App.Shell;
using Koma.Hosting;
using Koma.Hosting.Paths;
using Koma.UI.Services;
using Microsoft.Extensions.Logging;

namespace Koma.App.Settings;

/// <summary>Una categoría de Ajustes › Rutas: ruta efectiva, si hereda o es propia, carpetas extra y su error de validación.</summary>
internal sealed partial class PathRowViewModel(string category, PathsSettingsViewModel owner) : ObservableObject
{
    public string Category { get; } = category;
    public string Title => PathCategory.DisplayName(Category);
    public bool AllowsExtra => PathCategory.AllowsExtra(Category);

    /// <summary>Copias y caché heredan de la carpeta de datos; el resto, de la raíz.</summary>
    public bool InheritsFromData => Category is PathCategory.Backups or PathCategory.Cache;

    public string? Hint => Category switch
    {
        PathCategory.Work => "Mejor en el mismo disco que la biblioteca: al terminar, mover un capítulo es solo renombrarlo.",
        PathCategory.Backups => "Las copias de core.db van aquí; el cambio se aplica al reiniciar Koma.",
        PathCategory.Cache => "Se puede vaciar sin perder datos.",
        PathCategory.CompressorDone => "Puede apuntar a «Listas» para unir los dos flujos.",
        _ => null,
    };

    [ObservableProperty]
    public partial string Path { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InheritText), nameof(InheritKind))]
    public partial bool IsCustom { get; private set; }

    [ObservableProperty]
    public partial string? Error { get; set; }

    public ObservableCollection<string> Extras { get; } = [];

    public string InheritText => IsCustom ? "propia" : InheritsFromData ? "hereda de los datos" : "hereda de la raíz";

    /// <summary>Color de la etiqueta («accent» propia, «mute» heredada).</summary>
    public string InheritKind => IsCustom ? "accent" : "mute";

    public void Load(PathResolver resolver)
    {
        Path = resolver.Get(Category);
        IsCustom = !resolver.IsInherited(Category);
        Extras.Clear();
        foreach (var extra in resolver.Settings.GetExtra(Category)) Extras.Add(extra);
    }

    [RelayCommand]
    private Task ChangeAsync() => owner.ChangeCategoryAsync(this);

    [RelayCommand]
    private Task ResetAsync() => owner.ResetCategoryAsync(this);

    [RelayCommand]
    private Task AddExtraAsync() => owner.AddExtraAsync(this);

    [RelayCommand]
    private Task RemoveExtraAsync(string path) => owner.RemoveExtraAsync(this, path);
}

/// <summary>
/// Ajustes › Rutas (D-11): la raíz y cada categoría con «hereda / propia», carpetas extra para manga y video, Cambiar con el
/// selector de carpetas, Restablecer y la validación de <see cref="PathValidator"/> (no se guarda nada con errores). Al
/// cambiar la raíz pregunta qué hacer con el contenido: por ahora solo se puede apuntar a la nueva; mover llega con el
/// carril de disco.
/// </summary>
internal sealed partial class PathsSettingsViewModel : ObservableObject, ISettingsSection
{
    private readonly PathSettingsService _service;
    private readonly IDialogService _dialogs;
    private readonly IToastService _toasts;
    private readonly ILogger _log;

    public PathsSettingsViewModel(PathSettingsService service, IDialogService dialogs, IToastService toasts, AppPaths paths, ILogger<PathsSettingsViewModel> log)
    {
        _service = service;
        _dialogs = dialogs;
        _toasts = toasts;
        _log = log;
        InstallDirectory = AppPaths.InstallDirectory;
        DataDirectory = paths.DataDirectory;
        Rows = [.. PathCategory.All.Select(c => new PathRowViewModel(c, this))];
        Reload();
    }

    public string Key => SettingsSections.Paths;
    public string Title => "Rutas";
    public string Icon => "IconFolder";

    public string InstallDirectory { get; }
    public string DataDirectory { get; }
    public IReadOnlyList<PathRowViewModel> Rows { get; }

    /// <summary>La raíz por defecto (para el texto de ayuda).</summary>
    public string DefaultRoot => _service.Environment.DefaultRoot;

    [ObservableProperty]
    public partial string RootPath { get; private set; } = "";

    [ObservableProperty]
    public partial bool RootIsCustom { get; private set; }

    [ObservableProperty]
    public partial string? RootError { get; private set; }

    /// <summary>Errores de la última vez que no se pudo guardar (uno por línea).</summary>
    [ObservableProperty]
    public partial string? Errors { get; private set; }

    /// <summary>Se guardaron rutas nuevas (los módulos en marcha vuelven a leerlas: Series, sus carpetas de video).</summary>
    public event EventHandler? Saved;

    public void OnShown() => Reload();

    /// <summary>Otro lado guardó rutas nuevas (la primera configuración): se releen y se avisa a los módulos.</summary>
    public void NotifySaved()
    {
        Reload();
        Saved?.Invoke(this, EventArgs.Empty);
    }

    public void OnHidden() { }

    private void Reload()
    {
        var resolver = _service.Current;
        RootPath = resolver.Root;
        RootIsCustom = resolver.Settings.Root is not null;
        foreach (var row in Rows) row.Load(resolver);
    }

    private PathSettings Draft() => _service.Current.Settings.Clone();

    // ---- Raíz ----

    [RelayCommand]
    private async Task ChangeRootAsync()
    {
        var picked = _dialogs.PickFolder("Elige la raíz de Koma", RootPath);
        if (picked is null) return;
        await ApplyRootAsync(picked);
    }

    [RelayCommand]
    private Task ResetRootAsync() => ApplyRootAsync(null);

    private async Task ApplyRootAsync(string? newRoot)
    {
        var draft = Draft();
        var target = newRoot is null ? DefaultRoot : newRoot;
        if (string.Equals(System.IO.Path.TrimEndingDirectorySeparator(target), RootPath, StringComparison.OrdinalIgnoreCase)) return;
        draft.Root = newRoot;

        // Antes de preguntar, lo que no depende del disco (instalación, anidamientos): sin crear carpetas todavía.
        var quick = _service.Validate(draft, checkAccess: false);
        if (!quick.IsValid)
        {
            ShowErrors(quick, draft);
            return;
        }
        ClearErrors();
        var inherited = PathCategory.All.Where(c => !draft.IsCustom(c) && c is not (PathCategory.Backups or PathCategory.Cache))
            .Select(PathCategory.DisplayName).ToList();
        var choice = await _dialogs.ShowAsync<RootChangeChoice?>(new RootChangeDialogViewModel(target, inherited));
        if (choice != RootChangeChoice.PointOnly) return;
        await SaveAsync(draft, newRoot is null ? "Koma vuelve a la raíz por defecto" : "Koma ahora apunta a la nueva raíz");
    }

    // ---- Categorías ----

    internal async Task ChangeCategoryAsync(PathRowViewModel row)
    {
        var picked = _dialogs.PickFolder($"Elige la carpeta: {row.Title}", row.Path);
        if (picked is null) return;
        var draft = Draft();
        draft.SetCustom(row.Category, picked);
        await SaveAsync(draft, $"{row.Title}: ruta guardada");
    }

    internal async Task ResetCategoryAsync(PathRowViewModel row)
    {
        var draft = Draft();
        draft.Reset(row.Category);
        await SaveAsync(draft, $"{row.Title}: vuelve a heredar");
    }

    internal async Task AddExtraAsync(PathRowViewModel row)
    {
        var picked = _dialogs.PickFolder($"Agregar una carpeta a «{row.Title}» (no se mueve nada)");
        if (picked is null) return;
        var draft = Draft();
        draft.AddExtra(row.Category, picked);
        await SaveAsync(draft, "Carpeta agregada: Koma la indexará sin moverla");
    }

    internal async Task RemoveExtraAsync(PathRowViewModel row, string path)
    {
        var draft = Draft();
        if (!draft.RemoveExtra(row.Category, path)) return;
        await SaveAsync(draft, "Carpeta quitada (sus archivos siguen donde estaban)");
    }

    private async Task SaveAsync(PathSettings draft, string done)
    {
        PathValidationResult result;
        try
        {
            result = await _service.SaveAsync(draft);
        }
        catch (Exception e)
        {
            _log.LogError(e, "No se pudieron guardar las rutas");
            _toasts.ShowError("No se pudieron guardar las rutas. Los detalles están en el registro.");
            return;
        }
        if (!result.IsValid)
        {
            ShowErrors(result, draft);
            return;
        }
        ClearErrors();
        Reload();
        Saved?.Invoke(this, EventArgs.Empty);
        var warnings = result.Issues.Where(i => i.Severity == PathIssueSeverity.Warning).Select(i => i.Message).ToList();
        if (warnings.Count > 0) _toasts.Show(done + ". Aviso: " + string.Join(" ", warnings), ToastKind.Warning);
        else _toasts.Show(done);
        _log.LogInformation("Rutas guardadas: {Done}", done);
    }

    private void ShowErrors(PathValidationResult result, PathSettings draft)
    {
        ClearErrors();
        // Si el problema es la raíz, las categorías que heredan de ella repiten el mismo error: basta con decirlo una vez.
        var rootKinds = result.Errors.Where(e => e.Category == PathValidator.RootCategory).Select(e => e.Kind).ToHashSet();
        var errors = result.Errors.Where(e => e.Category == PathValidator.RootCategory || !rootKinds.Contains(e.Kind)
                                              || draft.IsCustom(e.Category) || e.Category is PathCategory.Backups or PathCategory.Cache).ToList();
        Errors = string.Join(Environment.NewLine, errors.Select(e => e.Message));
        RootError = string.Join(" ", errors.Where(e => e.Category == PathValidator.RootCategory).Select(e => e.Message)) is { Length: > 0 } r ? r : null;
        foreach (var row in Rows)
        {
            var mine = errors.Where(e => e.Category == row.Category).Select(e => e.Message).ToList();
            row.Error = mine.Count > 0 ? string.Join(" ", mine) : null;
        }
    }

    private void ClearErrors()
    {
        Errors = null;
        RootError = null;
        foreach (var row in Rows) row.Error = null;
    }

    [RelayCommand]
    private void DismissErrors() => ClearErrors();
}

internal enum RootChangeChoice
{
    PointOnly,
    Move,
}

/// <summary>«¿Qué hago con el contenido?» al cambiar la raíz (demo: Mover el contenido / Solo apuntar a la nueva).</summary>
internal sealed partial class RootChangeDialogViewModel(string newRoot, IReadOnlyList<string> inherited) : DialogViewModel
{
    public override string DialogTitle => "¿Qué hago con el contenido?";
    public override string? DialogSubtitle => "Koma nunca mueve archivos sin preguntar.";
    public override double DialogWidth => 560;

    public string NewRoot { get; } = newRoot;
    public IReadOnlyList<string> Inherited { get; } = inherited;
    public bool HasInherited => Inherited.Count > 0;

    [RelayCommand]
    private void PointOnly() => Close(RootChangeChoice.PointOnly);

    /// <summary>Mover llega con el carril de disco (Descargas): por ahora no se puede elegir.</summary>
    [RelayCommand(CanExecute = nameof(CanMove))]
    private void Move() => Close(RootChangeChoice.Move);

    private static bool CanMove() => false;
}
