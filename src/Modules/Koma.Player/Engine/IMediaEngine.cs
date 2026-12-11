namespace Koma.Player.Engine;

/// <summary>Una pista de audio o de subtítulos tal como la da el motor (el id es el suyo; -1 = ninguna).</summary>
public sealed record MediaTrack(int Id, string Name);

/// <summary>
/// El motor de vídeo visto por <see cref="ViewModels.PlayerViewModel"/>: en Koma, LibVLC (<see cref="VlcMediaEngine"/>); en las
/// pruebas, uno falso. Los eventos pueden llegar desde otro hilo (el de LibVLC): quien los atiende pasa al de la interfaz.
/// </summary>
public interface IMediaEngine : IDisposable
{
    /// <summary>Abre el archivo y empieza a reproducir desde <paramref name="startMs"/>.</summary>
    void Open(string path, long startMs);

    void Play();
    void Pause();
    bool IsPlaying { get; }

    long TimeMs { get; }

    /// <summary>Duración; 0 mientras no se conoce.</summary>
    long LengthMs { get; }

    void Seek(long ms);

    /// <summary>De 0 a 100.</summary>
    int Volume { get; set; }

    bool Muted { get; set; }

    IReadOnlyList<MediaTrack> AudioTracks { get; }
    int AudioTrack { get; }
    void SetAudioTrack(int id);

    /// <summary>Las del archivo (las internas de un MKV incluidas), sin la «desactivada».</summary>
    IReadOnlyList<MediaTrack> SubtitleTracks { get; }

    /// <summary>-1 = sin subtítulos.</summary>
    int SubtitleTrack { get; }

    void SetSubtitleTrack(int id);

    event EventHandler? TimeChanged;
    event EventHandler? LengthChanged;
    event EventHandler? PlayingChanged;
    event EventHandler? TracksChanged;
    event EventHandler? EndReached;

    /// <summary>No se pudo abrir o reproducir: el texto es para el usuario.</summary>
    event EventHandler<string>? Failed;
}
