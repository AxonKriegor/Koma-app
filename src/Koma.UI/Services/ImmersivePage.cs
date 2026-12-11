namespace Koma.UI.Services;

/// <summary>
/// Pantalla a pantalla completa (el modo cine de Series): mientras es la actual, el shell oculta su barra de título, el
/// menú lateral y la barra de estado, y la ventana ocupa todo el monitor. Al navegar a otra pantalla vuelve como estaba.
/// </summary>
public interface IImmersivePage;

/// <summary>
/// Pantalla que se ve en el panel y puede pasar a pantalla completa cuando el usuario lo pide (el lector): mientras
/// <see cref="IsFullscreen"/> es true, el shell oculta su barra de título, el menú y la barra de estado sin mover la
/// pantalla de su sitio, y la ventana ocupa todo el monitor.
/// </summary>
public interface IFullscreenPage : System.ComponentModel.INotifyPropertyChanged
{
    bool IsFullscreen { get; }
}
