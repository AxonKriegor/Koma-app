using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Koma.UI.Services;

/// <summary>Tipo de un aviso: decide el icono y el color.</summary>
public enum ToastKind
{
    Success,
    Info,
    Warning,
    Error,
}

public sealed partial class ToastViewModel(string message, ToastKind kind, string? actionLabel, IAsyncRelayCommand? action, IRelayCommand dismiss) : ObservableObject
{
    public string Message { get; } = message;
    public ToastKind Kind { get; } = kind;
    public bool IsError => Kind == ToastKind.Error;
    public string? ActionLabel { get; } = actionLabel;
    public IAsyncRelayCommand? Action { get; } = action;

    /// <summary>Cierra el aviso (botón «×» de la plantilla «ToastHost»).</summary>
    public IRelayCommand DismissCommand { get; } = dismiss;
}

/// <summary>Avisos breves en la esquina inferior derecha, con una acción opcional (p. ej. «Deshacer»).</summary>
public interface IToastService
{
    /// <summary>El aviso visible (el shell lo enlaza con el estilo «ToastHost»); null si no hay.</summary>
    ToastViewModel? Current { get; }

    void Show(string message, ToastKind kind = ToastKind.Success);

    void ShowError(string message);

    /// <summary>Aviso con una acción. La acción solo puede ejecutarse una vez.</summary>
    void ShowWithAction(string message, string actionLabel, Func<Task> action);

    void Dismiss();
}

/// <summary>
/// Implementación de <see cref="IToastService"/>. Se crea en el hilo de la interfaz.
/// Si falla la acción de un aviso se muestra un error y se avisa con <see cref="ActionFailed"/> (para el registro).
/// </summary>
public sealed partial class ToastService : ObservableObject, IToastService
{
    public static readonly TimeSpan ShortDuration = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan ErrorDuration = TimeSpan.FromSeconds(8);
    public static readonly TimeSpan ActionDuration = TimeSpan.FromSeconds(9);

    private readonly DispatcherTimer _timer;

    public ToastService()
    {
        _timer = new DispatcherTimer();
        _timer.Tick += (_, _) => Dismiss();
    }

    [ObservableProperty]
    public partial ToastViewModel? Current { get; private set; }

    /// <summary>La acción de un aviso lanzó una excepción (texto de la acción y error).</summary>
    public event Action<string, Exception>? ActionFailed;

    /// <summary>Se mostró un aviso (el shell guarda los de advertencia y error para la campana de la barra de título).</summary>
    public event Action<ToastViewModel>? Shown;

    public void Show(string message, ToastKind kind = ToastKind.Success) =>
        Present(new ToastViewModel(message, kind, null, null, DismissCommand), kind == ToastKind.Error ? ErrorDuration : ShortDuration);

    public void ShowError(string message) => Show(message, ToastKind.Error);

    public void ShowWithAction(string message, string actionLabel, Func<Task> action)
    {
        ToastViewModel? toast = null;
        var command = new AsyncRelayCommand(async () =>
        {
            if (Current == toast) Dismiss();
            try { await action(); }
            catch (Exception ex)
            {
                ActionFailed?.Invoke(actionLabel, ex);
                ShowError("No se ha podido completar la acción. Los detalles están en el registro.");
            }
        });
        toast = new ToastViewModel(message, ToastKind.Info, actionLabel, command, DismissCommand);
        Present(toast, ActionDuration);
    }

    [RelayCommand]
    public void Dismiss()
    {
        _timer.Stop();
        Current = null;
    }

    private void Present(ToastViewModel toast, TimeSpan duration)
    {
        _timer.Stop();
        Current = toast;
        _timer.Interval = duration;
        _timer.Start();
        Shown?.Invoke(toast);
    }
}
