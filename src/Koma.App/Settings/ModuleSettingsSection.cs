using Koma.UI.Services;

namespace Koma.App.Settings;

/// <summary>
/// Una sección de Ajustes que es la pantalla de un módulo (Manga › Fuentes, Manga › Importar): se crea al mostrarse por
/// primera vez, se dibuja con la plantilla del módulo para su ViewModel y recibe los avisos de navegación como si se
/// hubiera entrado a ella.
/// </summary>
internal sealed class ModuleSettingsSection(string key, string title, string icon, Func<object> content) : ISettingsSection
{
    private readonly Lazy<object> _content = new(content);

    public string Key { get; } = key;
    public string Title { get; } = title;
    public string Icon { get; } = icon;

    /// <summary>El ViewModel de la pantalla del módulo.</summary>
    public object Content => _content.Value;

    public void OnShown() => (Content as INavigationAware)?.OnNavigatedTo(null);

    public void OnHidden() => (Content as INavigationAware)?.OnNavigatedFrom();
}
