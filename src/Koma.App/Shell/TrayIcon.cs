using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace Koma.App.Shell;

/// <summary>
/// Icono de Koma en la bandeja: Abrir, Ajustes › Procesos y Salir; doble clic abre la
/// ventana. La primera vez que la ventana se esconde en la bandeja, avisa de dónde sigue Koma.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly WinForms.NotifyIcon _icon;
    private bool _hintShown;

    public TrayIcon(Action open, Action openProcesses, Action exit)
    {
        _icon = new WinForms.NotifyIcon { Text = "Koma", Icon = KomaIcon.Tray, Visible = true };
        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Abrir Koma", null, (_, _) => open());
        menu.Items.Add("Procesos…", null, (_, _) => openProcesses());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Salir", null, (_, _) => exit());
        _icon.ContextMenuStrip = menu;
        _icon.DoubleClick += (_, _) => open();
        _icon.BalloonTipClicked += (_, _) => open();
    }

    /// <summary>La ventana se escondió en la bandeja: la primera vez se explica dónde sigue Koma.</summary>
    public void OnHidden()
    {
        if (_hintShown) return;
        _hintShown = true;
        _icon.ShowBalloonTip(5000, "Koma sigue en la bandeja",
            "Los módulos siguen trabajando. Para salir del todo: clic derecho en este icono › Salir.", WinForms.ToolTipIcon.Info);
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.ContextMenuStrip?.Dispose();
        _icon.Dispose();
    }
}

/// <summary>
/// El icono de Koma (D-14, símbolo M2): el mismo <c>koma.ico</c> que lleva el exe, incrustado en el ensamblado, para la
/// bandeja y las ventanas (shell y lector).
/// </summary>
internal static class KomaIcon
{
    /// <summary>El .ico con todos sus tamaños (16 a 256 px).</summary>
    public static readonly Uri Source = new("pack://application:,,,/Koma;component/koma.ico", UriKind.Absolute);

    private static readonly Lazy<Drawing.Icon> TrayIcon = new(CreateTrayIcon);
    private static readonly Lazy<BitmapFrame> WindowIcon = new(CreateWindowIcon);

    public static Drawing.Icon Tray => TrayIcon.Value;

    /// <summary>Para <c>Window.Icon</c>: WPF elige del .ico el tamaño de la barra de título y el de la barra de tareas.</summary>
    public static ImageSource Window => WindowIcon.Value;

    /// <summary>
    /// Pone el icono a todas las ventanas que se carguen en este proceso sin icono propio (el lector corre en su propio
    /// proceso y crea sus ventanas en Koma.Reader).
    /// </summary>
    public static void ApplyToAllWindows() =>
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((sender, _) =>
        {
            if (sender is Window { Icon: null } w) w.Icon = Window;
        }));

    private static Drawing.Icon CreateTrayIcon()
    {
        using var stream = OpenIco();
        // El tamaño pequeño del sistema (16 px a 100 %, 20 a 125 %…): Windows no tiene que reescalar uno grande.
        return new Drawing.Icon(stream, WinForms.SystemInformation.SmallIconSize);
    }

    private static BitmapFrame CreateWindowIcon()
    {
        using var stream = OpenIco();
        var frame = BitmapFrame.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        frame.Freeze();
        return frame;
    }

    private static System.IO.Stream OpenIco()
    {
        _ = System.IO.Packaging.PackUriHelper.UriSchemePack; // registra «pack://» aunque no haya Application todavía
        return Application.GetResourceStream(Source)?.Stream ?? throw new InvalidOperationException("Falta koma.ico en los recursos de Koma.");
    }
}
