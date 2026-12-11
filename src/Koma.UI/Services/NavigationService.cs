using CommunityToolkit.Mvvm.ComponentModel;

namespace Koma.UI.Services;

/// <summary>Un ViewModel que quiere saber cuándo se muestra y cuándo se deja (para cargar datos o parar temporizadores).</summary>
public interface INavigationAware
{
    /// <summary>Se muestra la pantalla; <paramref name="parameter"/> es el de <see cref="INavigationService.NavigateTo"/>.</summary>
    void OnNavigatedTo(object? parameter);

    /// <summary>Se deja la pantalla (se navega a otra).</summary>
    void OnNavigatedFrom();
}

/// <summary>Datos de un cambio de pantalla.</summary>
public sealed record NavigatedEventArgs(string Key, object ViewModel, object? Parameter);

/// <summary>
/// Navegación del shell por claves («inicio», «manga.biblioteca»…): cada clave resuelve su ViewModel y el contenido
/// central del shell se enlaza a <see cref="Current"/> (la vista sale de su DataTemplate). Los módulos registran sus
/// pantallas sin conocerse entre sí.
/// </summary>
public interface INavigationService
{
    /// <summary>ViewModel de la pantalla actual (null antes de la primera navegación).</summary>
    object? Current { get; }

    string? CurrentKey { get; }

    bool CanGoBack { get; }

    IReadOnlyCollection<string> Keys { get; }

    event EventHandler<NavigatedEventArgs>? Navigated;

    /// <summary>Registra una pantalla. La fábrica decide si el ViewModel es nuevo cada vez o siempre el mismo.</summary>
    void Register(string key, Func<object> factory);

    bool IsRegistered(string key);

    /// <summary>Muestra la pantalla de <paramref name="key"/>; false si la clave no está registrada.</summary>
    bool NavigateTo(string key, object? parameter = null);

    /// <summary>Vuelve a la pantalla anterior; false si no hay.</summary>
    bool GoBack();
}

/// <summary>Implementación de <see cref="INavigationService"/> con historial (hasta <see cref="MaxHistory"/> pantallas).</summary>
public sealed partial class NavigationService : ObservableObject, INavigationService
{
    public const int MaxHistory = 50;

    // Clave tal como se registró y su fábrica; la búsqueda no distingue mayúsculas.
    private readonly Dictionary<string, (string Key, Func<object> Factory)> _screens = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Key, object? Parameter)> _history = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoBack))]
    public partial object? Current { get; private set; }

    [ObservableProperty]
    public partial string? CurrentKey { get; private set; }

    private object? _currentParameter;

    public bool CanGoBack => _history.Count > 0;

    public IReadOnlyCollection<string> Keys => _screens.Values.Select(s => s.Key).ToList();

    public event EventHandler<NavigatedEventArgs>? Navigated;

    public void Register(string key, Func<object> factory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(factory);
        _screens[key] = (key, factory);
    }

    /// <summary>Registra una pantalla cuyo ViewModel sale del contenedor de servicios (singleton o transitorio, según se registró).</summary>
    public void Register<TViewModel>(string key, IServiceProvider services) where TViewModel : class
    {
        ArgumentNullException.ThrowIfNull(services);
        Register(key, () => services.GetService(typeof(TViewModel))
            ?? throw new InvalidOperationException($"El ViewModel {typeof(TViewModel).Name} de «{key}» no está registrado en los servicios."));
    }

    public bool IsRegistered(string key) => _screens.ContainsKey(key);

    public bool NavigateTo(string key, object? parameter = null)
    {
        if (!_screens.TryGetValue(key, out var screen)) return false;
        var viewModel = screen.Factory(); // si falla, no se toca el historial
        if (CurrentKey is { } previous)
        {
            _history.Add((previous, _currentParameter));
            if (_history.Count > MaxHistory) _history.RemoveAt(0);
        }
        Show(screen.Key, viewModel, parameter);
        return true;
    }

    public bool GoBack()
    {
        while (_history.Count > 0)
        {
            var (key, parameter) = _history[^1];
            _history.RemoveAt(_history.Count - 1);
            if (!_screens.TryGetValue(key, out var screen)) continue; // la pantalla ya no existe (módulo quitado)
            Show(screen.Key, screen.Factory(), parameter);
            return true;
        }
        OnPropertyChanged(nameof(CanGoBack));
        return false;
    }

    private void Show(string key, object viewModel, object? parameter)
    {
        (Current as INavigationAware)?.OnNavigatedFrom();
        _currentParameter = parameter;
        CurrentKey = key;
        Current = viewModel;
        OnPropertyChanged(nameof(CanGoBack));
        (viewModel as INavigationAware)?.OnNavigatedTo(parameter);
        Navigated?.Invoke(this, new NavigatedEventArgs(key, viewModel, parameter));
    }
}
