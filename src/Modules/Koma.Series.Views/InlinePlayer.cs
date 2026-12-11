using System.Windows;
using System.Windows.Media;

namespace Koma.Series.Views;

/// <summary>
/// El reproductor de Koma dentro de una pantalla (el modo cine), en vez de su ventana aparte. Lo da el shell (que tiene
/// Koma.Player y la biblioteca de Series por IPC); cada uno reproduce un episodio y se descarta al cerrarlo, guardando la
/// posición.
/// </summary>
public interface IInlinePlayer : IAsyncDisposable
{
    /// <summary>El vídeo con sus mandos (ocupa la pantalla mientras se mira).</summary>
    FrameworkElement View { get; }

    /// <summary>«Serie · T1E5 · Título» del episodio que se ve.</summary>
    string Title { get; }

    /// <summary>Abre el episodio (sigue donde se dejó); false si no se pudo (el error se ve en el reproductor).</summary>
    Task<bool> OpenAsync(int episodeId);

    void Pause();

    void Resume();

    /// <summary>El fotograma que se ve (para dejarlo difuminado detrás del menú); null si no se pudo.</summary>
    Task<ImageSource?> SnapshotAsync();

    /// <summary>Esc o «Menú» en el reproductor.</summary>
    event Action? MenuRequested;
}
