using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;

namespace Koma.UI.Services;

/// <summary>Tipo de un mensaje: decide el icono y el color.</summary>
public enum DialogKind
{
    Info,
    Success,
    Warning,
    Error,
}

/// <summary>
/// Diálogos para los ViewModels, que nunca llaman a <c>MessageBox</c> ni a los selectores de Windows directamente: así se
/// pueden probar con un doble. Los diálogos propios se muestran sobre la ventana principal (capa «DialogLayer»).
/// </summary>
public interface IDialogService
{
    /// <summary>Diálogos abiertos, el de arriba el último (el shell los enlaza con el estilo «DialogLayer»).</summary>
    ObservableCollection<DialogViewModel> Open { get; }

    /// <summary>Muestra un diálogo propio y espera a que se cierre; default si se canceló.</summary>
    Task<T?> ShowAsync<T>(DialogViewModel dialog);

    /// <summary>Pregunta de sí o no. <paramref name="danger"/> pinta el botón de confirmar en rojo (borrar, sobrescribir).</summary>
    Task<bool> ConfirmAsync(string title, string message, string confirmLabel, bool danger = true);

    /// <summary>Aviso con un solo botón.</summary>
    Task MessageAsync(string title, string message, DialogKind kind = DialogKind.Info);

    /// <summary>Elegir una entre varias opciones (p. ej. «Reemplazar», «Conservar ambos», «Omitir»): su índice, o -1 si se canceló.</summary>
    Task<int> ChooseAsync(string title, string message, IReadOnlyList<string> options);

    /// <summary>Elegir una carpeta; null si se canceló.</summary>
    string? PickFolder(string title, string? initialFolder = null);

    /// <summary>Elegir un archivo para abrir. <paramref name="filter"/> con el formato de Windows: «Imágenes|*.jpg;*.png».</summary>
    string? PickFile(string title, string filter, string? initialFolder = null);

    /// <summary>Elegir varios archivos para abrir; vacía si se canceló.</summary>
    IReadOnlyList<string> PickFiles(string title, string filter, string? initialFolder = null);

    /// <summary>Elegir dónde guardar un archivo; null si se canceló.</summary>
    string? PickSaveFile(string title, string filter, string? fileName = null, string? initialFolder = null);

    /// <summary>Cierra el diálogo superior como si se hubiera cancelado (tecla Esc).</summary>
    void CancelTop();
}

/// <summary>Diálogo mostrado sobre la ventana principal. Se cierra con un resultado o sin él (cancelar).</summary>
public abstract partial class DialogViewModel : ObservableObject
{
    private readonly TaskCompletionSource<object?> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public abstract string DialogTitle { get; }
    public virtual string? DialogSubtitle => null;
    public virtual double DialogWidth => 680;

    [ObservableProperty]
    public partial bool IsBusy { get; protected set; }

    [ObservableProperty]
    public partial string? ErrorMessage { get; protected set; }

    internal Task<object?> Completion => _completion.Task;

    public bool IsClosed => _completion.Task.IsCompleted;

    protected void Close(object? result) => _completion.TrySetResult(result);

    [RelayCommand]
    public void Cancel() => Close(null);
}

public sealed partial class ConfirmDialogViewModel(string title, string message, string confirmLabel, bool danger) : DialogViewModel
{
    public override string DialogTitle => title;
    public override double DialogWidth => 470;
    public string Message => message;
    public string ConfirmLabel => confirmLabel;
    public bool IsDanger => danger;

    [RelayCommand]
    private void Confirm() => Close(true);
}

public sealed partial class MessageDialogViewModel(string title, string message, DialogKind kind) : DialogViewModel
{
    public override string DialogTitle => title;
    public override double DialogWidth => 470;
    public string Message => message;
    public DialogKind Kind => kind;

    [RelayCommand]
    private void Accept() => Close(true);
}

/// <summary>Una opción de <see cref="ChoiceDialogViewModel"/>.</summary>
public sealed record DialogOption(int Index, string Label, bool IsPrimary);

public sealed partial class ChoiceDialogViewModel : DialogViewModel
{
    private readonly string _title;

    public ChoiceDialogViewModel(string title, string message, IReadOnlyList<string> options)
    {
        if (options.Count == 0) throw new ArgumentException("Hace falta al menos una opción.", nameof(options));
        _title = title;
        Message = message;
        // La primera es la recomendada (botón principal).
        Options = options.Select((label, i) => new DialogOption(i, label, i == 0)).ToList();
    }

    public override string DialogTitle => _title;
    public override double DialogWidth => 520;
    public string Message { get; }
    public IReadOnlyList<DialogOption> Options { get; }

    [RelayCommand]
    private void Choose(DialogOption option) => Close(option.Index);
}

/// <summary>Implementación de <see cref="IDialogService"/>: diálogos propios en la capa del shell y selectores de Windows.</summary>
public sealed class DialogService : IDialogService
{
    public ObservableCollection<DialogViewModel> Open { get; } = [];

    public async Task<T?> ShowAsync<T>(DialogViewModel dialog)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        Open.Add(dialog);
        try
        {
            var result = await dialog.Completion;
            return result is T value ? value : default;
        }
        finally
        {
            Open.Remove(dialog);
        }
    }

    public Task<bool> ConfirmAsync(string title, string message, string confirmLabel, bool danger = true) =>
        ShowAsync<bool>(new ConfirmDialogViewModel(title, message, confirmLabel, danger));

    public Task MessageAsync(string title, string message, DialogKind kind = DialogKind.Info) =>
        ShowAsync<bool>(new MessageDialogViewModel(title, message, kind));

    public async Task<int> ChooseAsync(string title, string message, IReadOnlyList<string> options) =>
        await ShowAsync<int?>(new ChoiceDialogViewModel(title, message, options)) ?? -1;

    public void CancelTop()
    {
        if (Open.Count > 0 && !Open[^1].IsBusy) Open[^1].Cancel();
    }

    public string? PickFolder(string title, string? initialFolder = null)
    {
        var dialog = new OpenFolderDialog { Title = title, Multiselect = false };
        if (ExistingFolder(initialFolder) is { } folder) dialog.InitialDirectory = folder;
        return dialog.ShowDialog(Owner) == true ? dialog.FolderName : null;
    }

    public string? PickFile(string title, string filter, string? initialFolder = null)
    {
        var dialog = CreateOpen(title, filter, initialFolder, multiselect: false);
        return dialog.ShowDialog(Owner) == true ? dialog.FileName : null;
    }

    public IReadOnlyList<string> PickFiles(string title, string filter, string? initialFolder = null)
    {
        var dialog = CreateOpen(title, filter, initialFolder, multiselect: true);
        return dialog.ShowDialog(Owner) == true ? dialog.FileNames : [];
    }

    public string? PickSaveFile(string title, string filter, string? fileName = null, string? initialFolder = null)
    {
        var dialog = new SaveFileDialog { Title = title, Filter = filter, FileName = fileName ?? "", OverwritePrompt = true, AddExtension = true };
        if (ExistingFolder(initialFolder) is { } folder) dialog.InitialDirectory = folder;
        return dialog.ShowDialog(Owner) == true ? dialog.FileName : null;
    }

    private static OpenFileDialog CreateOpen(string title, string filter, string? initialFolder, bool multiselect)
    {
        var dialog = new OpenFileDialog { Title = title, Filter = filter, CheckFileExists = true, Multiselect = multiselect };
        if (ExistingFolder(initialFolder) is { } folder) dialog.InitialDirectory = folder;
        return dialog;
    }

    private static string? ExistingFolder(string? folder) => !string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder) ? folder : null;

    /// <summary>La ventana activa (o la principal), para que el selector quede delante de ella.</summary>
    private static Window? Owner =>
        Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? Application.Current?.MainWindow;
}
