using System.Windows;
using Koma.Compressor.Views.ViewModels;
using Koma.Contracts;
using Koma.Contracts.Compressor;
using Koma.UI.Services;

namespace Koma.Compressor.Views;

/// <summary>Una pantalla del Compresor para el menú lateral del shell.</summary>
/// <param name="Key">Clave de navegación (la de <c>Screens.cs</c> del shell; también vale para <c>--page</c>).</param>
/// <param name="Icon">Clave del icono de Koma.UI (Icons.xaml).</param>
public sealed record CompressorScreen(string Key, string Group, string Title, string Icon, string Description);

/// <summary>
/// Punto de registro de las vistas del Compresor en el shell: la lista de pantallas, sus plantillas (vista de cada
/// ViewModel y de los diálogos) y <see cref="Register"/>, que crea los ViewModels sobre el proxy de
/// <see cref="ICompressorService"/> y los registra en la navegación.
/// </summary>
/// <example>
/// <code>
/// CompressorUi.LoadTemplates(Application.Current.Resources);
/// var compressor = CompressorUi.Register(navigation, client.GetService&lt;ICompressorService&gt;(), dialogs, toasts,
///     () =&gt; new CompressorFolders(paths.Get(PathCategory.CompressorReview), paths.Get(PathCategory.CompressorDone)));
/// client.Progress += (_, n) =&gt; dispatcher.InvokeAsync(() =&gt; compressor.OnProgress(n));
/// </code>
/// </example>
public static class CompressorUi
{
    public const string CompressKey = "herramientas.compresor";
    public const string ReviewKey = "herramientas.revisar";
    public const string EditorKey = "herramientas.editor";
    public const string Group = "Herramientas";

    public static IReadOnlyList<CompressorScreen> Screens { get; } =
    [
        new(CompressKey, Group, "Compresor", "IconCompress",
            "Convierte carpetas y archivos en CBZ y optimiza capítulos, usando todos los núcleos con prioridad baja."),
        new(ReviewKey, Group, "Revisar", "IconScan", "Lo que salió del Compresor, para revisarlo antes de llevarlo a Listos."),
        new(EditorKey, Group, "Editor de CBZ", "IconEdit", "Reordena, quita o renombra páginas y edita el ComicInfo.xml."),
    ];

    /// <summary>Las plantillas (DataTemplate) de las pantallas y los diálogos del Compresor.</summary>
    public static Uri TemplatesSource { get; } = new("pack://application:,,,/Koma.Compressor.Views;component/Themes/CompressorTemplates.xaml", UriKind.Absolute);

    /// <summary>Fusiona las plantillas en <paramref name="target"/> (normalmente <c>Application.Current.Resources</c>, después de Koma.UI).</summary>
    public static ResourceDictionary LoadTemplates(ResourceDictionary target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var templates = new ResourceDictionary { Source = TemplatesSource };
        target.MergedDictionaries.Add(templates);
        return templates;
    }

    /// <summary>Crea los ViewModels (uno por pantalla, se conservan entre navegaciones) y registra las tres pantallas.</summary>
    /// <param name="folders">Las carpetas «Por revisar» y «Listos» de Ajustes › Rutas (null = las del módulo).</param>
    /// <param name="openInReader">Abre un CBZ en el lector de Koma (el editor y Revisar ofrecen «Abrir en el lector»); null = no se ofrece.</param>
    public static CompressorViews Register(INavigationService navigation, ICompressorService service, IDialogService dialogs, IToastService? toasts = null,
        Func<CompressorFolders?>? folders = null, Action<string>? openInReader = null)
    {
        ArgumentNullException.ThrowIfNull(navigation);
        var views = new CompressorViews(new CompressorContext(service, folders, Read: openInReader), dialogs, toasts);
        views.Compress.OpenEditor = path => navigation.NavigateTo(EditorKey, path);
        views.Compress.OpenReview = () => navigation.NavigateTo(ReviewKey);
        navigation.Register(CompressKey, () => views.Compress);
        navigation.Register(ReviewKey, () => views.Review);
        navigation.Register(EditorKey, () => views.Editor);
        return views;
    }
}

/// <summary>Los ViewModels del Compresor ya creados, con lo que el shell les pasa de afuera (argumentos y notificaciones).</summary>
public sealed class CompressorViews(CompressorContext context, IDialogService dialogs, IToastService? toasts)
{
    public CompressViewModel Compress { get; } = new(context, dialogs, toasts);
    public ReviewViewModel Review { get; } = new(context, dialogs, toasts);
    public EditorViewModel Editor { get; } = new(context, dialogs, toasts);

    /// <summary>Notificación del módulo (en el hilo de la interfaz): el panel «En vivo» mira enseguida.</summary>
    public void OnProgress(ProgressNotification notification)
    {
        if (notification.ModuleId == ModuleIds.Compressor) Compress.OnProgress(notification);
    }

    /// <summary><c>--compress</c>, <c>--each</c>, <c>--chapters</c> o el menú del Explorador: agrega las rutas y, si se pide, empieza.</summary>
    public Task CompressAsync(IEnumerable<string> paths, CompressMode? mode = null, bool start = true) => Compress.AddPathsAsync(paths, mode, start);

    /// <summary><c>--edit &lt;cbz&gt;</c>: abre el editor con ese archivo (navegar luego a <see cref="CompressorUi.EditorKey"/>).</summary>
    public Task EditAsync(string path) => Editor.OpenAsync(path);
}
