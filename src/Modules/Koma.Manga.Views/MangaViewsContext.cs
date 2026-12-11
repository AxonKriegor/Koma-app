using System.Windows;
using Koma.Contracts;
using Koma.Contracts.Manga;
using Koma.UI.Services;

namespace Koma.Manga.Views;

/// <summary>
/// Reparte las notificaciones de progreso del módulo Manga (las que llegan por <c>IModuleClient.Progress</c>) a los
/// ViewModels, en el hilo de la interfaz. Las de otros módulos se ignoran.
/// </summary>
public sealed class MangaProgressHub(Action<Action>? dispatch = null)
{
    private readonly Action<Action> _dispatch = dispatch ?? DispatchToUi;

    public event EventHandler<ProgressNotification>? Received;

    public void Publish(ProgressNotification notification)
    {
        ArgumentNullException.ThrowIfNull(notification);
        if (notification.ModuleId != MangaModule.Id) return;
        _dispatch(() => Received?.Invoke(this, notification));
    }

    private static void DispatchToUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(action);
    }
}

/// <summary>
/// Lo que comparten los ViewModels del módulo: los cuatro contratos (en el shell, los proxies IPC), los servicios del
/// shell, el lector (otro proceso) y el lado anime.
/// </summary>
public sealed class MangaViewsContext(
    IMangaService library, IMangaDownloadsService downloads, IMangaDiscoverService discover, IMangaToolsService tools,
    INavigationService navigation, IDialogService dialogs, IToastService toasts, IReaderLauncher reader, IAnimeLinkProvider anime,
    MangaProgressHub progress, Func<DateTime>? now = null)
{
    public IMangaService Library { get; } = library;
    public IMangaDownloadsService Downloads { get; } = downloads;
    public IMangaDiscoverService Discover { get; } = discover;
    public IMangaToolsService Tools { get; } = tools;
    public INavigationService Navigation { get; } = navigation;
    public IDialogService Dialogs { get; } = dialogs;
    public IToastService Toasts { get; } = toasts;
    public IReaderLauncher Reader { get; } = reader;
    public IAnimeLinkProvider Anime { get; } = anime;
    public MangaProgressHub Progress { get; } = progress;

    /// <summary>El Compresor (otro proceso), que hace el CBZ de cada tomo; null = sin «Crear CBZ del tomo».</summary>
    public Koma.Contracts.Compressor.ICompressorService? Compressor { get; init; }

    /// <summary>Copiar mangas a la biblioteca, el Explorador y abrir archivos sueltos (los da el shell).</summary>
    public ILibraryFiles Files { get; init; } = NoLibraryFiles.Instance;

    /// <summary>Hora local actual; las pruebas la fijan.</summary>
    public Func<DateTime> Now { get; } = now ?? (() => DateTime.Now);

    /// <summary>El módulo pidió reiniciarse (se restauró manga.db). El shell reinicia el proceso Manga.</summary>
    public event EventHandler? RestartRequested;

    internal void RequestRestart() => RestartRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>¿Está a la vista esta pantalla? (las ocultas no releen con cada notificación: lo hacen al volver).</summary>
    internal bool IsCurrent(object viewModel) => ReferenceEquals(Navigation.Current, viewModel);
}
