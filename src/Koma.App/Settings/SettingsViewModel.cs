using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Koma.App.Shell;
using Koma.UI.Services;

namespace Koma.App.Settings;

/// <summary>Una sección de Ajustes. Se avisa cuando se muestra y cuando se deja (cargar datos, parar temporizadores).</summary>
internal interface ISettingsSection
{
    string Key { get; }
    string Title { get; }
    string Icon { get; }

    void OnShown();

    void OnHidden();
}

/// <summary>Pestaña de la columna izquierda de Ajustes.</summary>
internal sealed class SettingsTab(ISettingsSection section, Action<SettingsTab> select) : ObservableObject
{
    private bool _isSelected;
    private bool _syncing;

    public ISettingsSection Section { get; } = section;
    public string Title => Section.Title;
    public Geometry? Icon => Application.Current?.TryFindResource(Section.Icon) as Geometry;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (!SetProperty(ref _isSelected, value) || !value || _syncing) return;
            select(this);
        }
    }

    public void Sync(bool selected)
    {
        _syncing = true;
        try { IsSelected = selected; }
        finally { _syncing = false; }
    }
}

/// <summary>
/// Ajustes (como en la demo): Rutas, Procesos, Apariencia, Copias de seguridad, Fuentes (pantalla del módulo Manga) y
/// Acerca de. El parámetro de la navegación elige la sección («ajustes:procesos»); sin él, se queda en la última
/// vista.
/// </summary>
internal sealed partial class SettingsViewModel : ObservableObject, INavigationAware
{
    private bool _visible;

    public SettingsViewModel(PathsSettingsViewModel paths, ProcessesViewModel processes, AppearanceSettingsViewModel appearance,
        BackupsSettingsViewModel backups, AboutViewModel about, ModuleScreens modules)
    {
        var sources = new ModuleSettingsSection(SettingsSections.Sources, "Fuentes", "IconWifi", () => modules.Manga.Sources);
        ISettingsSection[] sections = [paths, processes, appearance, backups, sources, about];
        Tabs = [.. sections.Select(s => new SettingsTab(s, t => Show(t.Section.Key)))];
        Current = paths;
        Tabs[0].Sync(true);
    }

    public IReadOnlyList<SettingsTab> Tabs { get; }

    [ObservableProperty]
    public partial ISettingsSection Current { get; private set; }

    public string Section => Current.Key;

    /// <summary>Cambió la sección (el shell lo usa para marcar «Copias» en el menú lateral).</summary>
    public event EventHandler? SectionChanged;

    public void OnNavigatedTo(object? parameter)
    {
        // Primero la sección (sin avisos: la página aún no se ve) y después se muestra.
        if (parameter is string key && SettingsSections.All.Contains(key, StringComparer.OrdinalIgnoreCase))
            Show(key.ToLowerInvariant(), notify: false);
        _visible = true;
        Current.OnShown();
    }

    public void OnNavigatedFrom()
    {
        _visible = false;
        Current.OnHidden();
    }

    private void Show(string key, bool notify = true)
    {
        var tab = Tabs.FirstOrDefault(t => t.Section.Key == key) ?? Tabs[0];
        if (!ReferenceEquals(tab.Section, Current))
        {
            if (_visible) Current.OnHidden();
            Current = tab.Section;
            OnPropertyChanged(nameof(Section));
            if (_visible && notify) Current.OnShown();
        }
        foreach (var t in Tabs) t.Sync(ReferenceEquals(t, tab));
        if (notify) SectionChanged?.Invoke(this, EventArgs.Empty);
    }
}
