using System.Globalization;
using System.IO;
using LibVLCSharp.Shared;
using LibVLCSharp.Shared.Structures;

namespace Koma.Player.Engine;

/// <summary>
/// <see cref="IMediaEngine"/> con libvlc (D-17): reproduce MKV, MP4, AVI, HEVC y los subtítulos internos sin códecs del
/// sistema. Los nativos van en <c>libvlc\win-x64</c> junto a Koma.exe. Los eventos de libvlc llegan en su hilo y no se puede
/// llamar a libvlc desde ellos: aquí solo se reenvían.
/// </summary>
public sealed class VlcMediaEngine : IMediaEngine
{
    private readonly LibVLC _vlc;

    public VlcMediaEngine()
    {
        // Sin el título del archivo encima del vídeo (la ventana ya lo muestra) y sin la consola de libvlc.
        _vlc = VlcRuntime.Create("--no-video-title-show", "--quiet", "--no-stats");
        Player = new MediaPlayer(_vlc) { EnableHardwareDecoding = true };
        Player.TimeChanged += (_, _) => TimeChanged?.Invoke(this, EventArgs.Empty);
        Player.LengthChanged += (_, _) => LengthChanged?.Invoke(this, EventArgs.Empty);
        Player.Playing += (_, _) => PlayingChanged?.Invoke(this, EventArgs.Empty);
        Player.Paused += (_, _) => PlayingChanged?.Invoke(this, EventArgs.Empty);
        Player.Stopped += (_, _) => PlayingChanged?.Invoke(this, EventArgs.Empty);
        Player.ESAdded += (_, _) => TracksChanged?.Invoke(this, EventArgs.Empty);
        Player.ESDeleted += (_, _) => TracksChanged?.Invoke(this, EventArgs.Empty);
        Player.EndReached += (_, _) => EndReached?.Invoke(this, EventArgs.Empty);
        Player.EncounteredError += (_, _) => Failed?.Invoke(this, "No se pudo reproducir el vídeo. Puede que el archivo esté dañado.");
    }

    /// <summary>Lo que muestra el <c>VideoView</c> de la ventana.</summary>
    public MediaPlayer Player { get; }

    public void Open(string path, long startMs)
    {
        using var media = new Media(_vlc, path, FromType.FromPath);
        if (startMs > 0) media.AddOption(":start-time=" + (startMs / 1000.0).ToString("0.###", CultureInfo.InvariantCulture));
        Player.Play(media);
    }

    public void Play() => Player.SetPause(false);
    public void Pause() => Player.SetPause(true);
    public bool IsPlaying => Player.IsPlaying;
    public long TimeMs => Math.Max(0, Player.Time);
    public long LengthMs => Math.Max(0, Player.Length);

    public void Seek(long ms) => Player.Time = Math.Clamp(ms, 0, Math.Max(0, LengthMs - 500));

    public int Volume
    {
        get => Math.Clamp(Player.Volume, 0, 100);
        set => Player.Volume = Math.Clamp(value, 0, 100);
    }

    public bool Muted
    {
        get => Player.Mute;
        set => Player.Mute = value;
    }

    public IReadOnlyList<MediaTrack> AudioTracks => Tracks(Player.AudioTrackDescription);
    public int AudioTrack => Player.AudioTrack;
    public void SetAudioTrack(int id) => Player.SetAudioTrack(id);

    public IReadOnlyList<MediaTrack> SubtitleTracks => Tracks(Player.SpuDescription);
    public int SubtitleTrack => Player.Spu;
    public void SetSubtitleTrack(int id) => Player.SetSpu(id);

    private static IReadOnlyList<MediaTrack> Tracks(TrackDescription[] tracks) =>
        [.. tracks.Where(t => t.Id >= 0).Select(t => new MediaTrack(t.Id, string.IsNullOrWhiteSpace(t.Name) ? $"Pista {t.Id}" : t.Name))];

    /// <summary>
    /// Guarda el fotograma que se ve en <paramref name="path"/> (PNG). libvlc lo escribe aparte: se espera su aviso, con un tope.
    /// Lo usa el modo cine para dejar el vídeo pausado y difuminado detrás del menú.
    /// </summary>
    public async Task<bool> SnapshotAsync(string path, TimeSpan timeout)
    {
        var taken = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnTaken(object? sender, MediaPlayerSnapshotTakenEventArgs e) => taken.TrySetResult(true);
        Player.SnapshotTaken += OnTaken;
        try
        {
            // Fuera del hilo de la interfaz: libvlc espera a que el vídeo entregue un fotograma y no debe trabar la pantalla.
            var asked = Task.Run(() => Player.TakeSnapshot(0, path, 0, 0));
            if (await Task.WhenAny(asked, Task.Delay(timeout)) != asked || !await asked) return false;
            return await Task.WhenAny(taken.Task, Task.Delay(timeout)) == taken.Task && File.Exists(path);
        }
        finally { Player.SnapshotTaken -= OnTaken; }
    }

    public event EventHandler? TimeChanged;
    public event EventHandler? LengthChanged;
    public event EventHandler? PlayingChanged;
    public event EventHandler? TracksChanged;
    public event EventHandler? EndReached;
    public event EventHandler<string>? Failed;

    public void Dispose()
    {
        Player.Stop();
        Player.Dispose();
        _vlc.Dispose();
    }
}
