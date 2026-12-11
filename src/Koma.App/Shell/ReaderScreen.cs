using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using Koma.Contracts;
using Koma.Reader.ViewModels;
using Koma.Reader.Views;
using Koma.UI.Services;
using Microsoft.Extensions.Logging;

namespace Koma.App.Shell;

/// <summary>
/// El lector dentro de Koma: el cómic se lee en el panel central, con el menú a la vista. «Ventana aparte» lo sigue en su
/// propia ventana (un proceso, como siempre) en la misma página; la pantalla completa oculta el resto de Koma. Al salir de
/// la pantalla (Cerrar, Esc o ir a otra) se guarda la posición y se cierra el archivo.
/// </summary>
/// <remarks>
/// La pantalla guarda su <see cref="ReaderView"/>: el lector es uno solo por vez y su vista vive lo mismo que su ViewModel
/// (la pantalla completa no la saca del panel, así que nunca cambia de contenedor).
/// </remarks>
internal sealed partial class ReaderScreen(Func<ReaderViewModel> create, IReaderLauncher separate, INavigationService navigation, IToastService toasts,
    ILogger log) : ObservableObject, INavigationAware, IFullscreenPage
{
    /// <summary>Clave de navegación (no está en el menú: se llega abriendo un cómic).</summary>
    public const string Key = "lector.leer";

    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(3);
    private bool _leaving;

    /// <summary>El lector que se ve (null si no hay nada abierto).</summary>
    [ObservableProperty]
    public partial ReaderView? View { get; private set; }

    [ObservableProperty]
    public partial bool IsFullscreen { get; private set; }

    /// <summary>Abre el cómic o el capítulo en el panel (cierra antes el que hubiera, guardando su posición).</summary>
    public async Task OpenAsync(ReadRequest request)
    {
        await CloseCurrentAsync();
        var vm = create();
        vm.OpenSeparatelyHandler = OpenSeparatelyAsync;
        var view = new ReaderView(vm) { ManagesPriority = false, SetFullscreen = on => IsFullscreen = on };
        view.CloseRequested += () => _ = CloseAsync();
        View = view;
        if (!ReferenceEquals(navigation.Current, this)) navigation.NavigateTo(Key);
        var ok = request.FilePath is { } file
            ? await vm.OpenAsync(file, request.Page)
            : await vm.OpenChapterAsync(request.SeriesId!, request.Chapter!, request.Page);
        if (ok) log.LogInformation("Lector en Koma: {Title}, {Pages} páginas", vm.Title, vm.PageCount);
        else log.LogWarning("El lector en Koma no pudo abrir {Request}: {Error}", request, vm.Error);
    }

    /// <summary>Cerrar (botón, Esc): guarda y vuelve a la pantalla de antes.</summary>
    public async Task CloseAsync()
    {
        await CloseCurrentAsync();
        if (!ReferenceEquals(navigation.Current, this)) return;
        _leaving = true;
        try
        {
            if (!navigation.GoBack()) navigation.NavigateTo(ScreenKeys.Library);
        }
        finally { _leaving = false; }
    }

    /// <summary>«Ventana aparte»: se cierra aquí (guardando la página) y sigue en su ventana, en la página que se veía.</summary>
    private async Task OpenSeparatelyAsync(ReadRequest request)
    {
        await CloseAsync();
        try
        {
            await separate.OpenAsync(request);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            log.LogWarning(e, "No se pudo abrir la ventana del lector con {Request}", request);
            toasts.ShowError("No se pudo abrir la ventana del lector. Los detalles están en el registro.");
        }
    }

    private async Task CloseCurrentAsync()
    {
        if (View is not { } view) return;
        View = null;
        IsFullscreen = false;
        view.Shutdown();
        try { await view.ViewModel.DisposeAsync().AsTask().WaitAsync(CloseTimeout); }
        catch (Exception e) when (e is TimeoutException or IOException or ObjectDisposedException)
        {
            log.LogWarning(e, "El lector en Koma no se cerró a tiempo");
        }
    }

    public void OnNavigatedTo(object? parameter) { }

    /// <summary>Ir a otra pantalla con el lector abierto: se guarda la posición y se cierra.</summary>
    public void OnNavigatedFrom()
    {
        if (!_leaving) _ = CloseCurrentAsync();
    }
}

/// <summary>
/// El lector del shell: abre en el panel de Koma (<see cref="ReaderScreen"/>). Para un capítulo de la biblioteca arranca
/// antes el módulo Manga (el lector solo se conecta a él).
/// </summary>
internal sealed class InAppReaderLauncher(Func<ReaderScreen> screen, Koma.Hosting.Supervision.Supervisor supervisor, ILogger log) : IReaderLauncher
{
    public async Task OpenAsync(ReadRequest request, CancellationToken cancellationToken = default)
    {
        if (!request.IsFile)
        {
            try { await supervisor.StartAsync(ModuleIds.Manga, cancellationToken); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning(e, "El módulo Manga no arrancó antes de abrir el lector");
            }
        }
        await System.Windows.Application.Current.Dispatcher.InvokeAsync(() => screen().OpenAsync(request)).Task.Unwrap();
    }
}

/// <summary>El lector en su propia ventana (un proceso por cómic): «Ventana aparte».</summary>
internal sealed class SeparateReaderLauncher(IReaderLauncher inner) : IReaderLauncher
{
    public Task OpenAsync(ReadRequest request, CancellationToken cancellationToken = default) => inner.OpenAsync(request, cancellationToken);
}
