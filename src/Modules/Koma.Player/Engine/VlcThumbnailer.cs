using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Media.Imaging;
using LibVLCSharp.Shared;
using PixelFormats = System.Windows.Media.PixelFormats;

namespace Koma.Player.Engine;

/// <summary>
/// Saca un fotograma de un vídeo con libvlc, sin mostrar nada: libvlc decodifica a un búfer en memoria (RV32, al ancho pedido
/// y con la proporción del vídeo) y se guarda en JPEG. Se toma hacia el 25 % del vídeo (lejos del opening y de las
/// pantallas negras); si sale casi negro, se prueba más adelante. El vídeo solo se lee.
/// </summary>
/// <remarks>No se usa <c>Media.Parse</c> para saber la duración: con el vídeo ya analizado así, libvlc 3 se caía al reproducirlo.</remarks>
public sealed class VlcThumbnailer : IDisposable
{
    /// <summary>Dónde se busca el fotograma (fracción de la duración), en orden.</summary>
    private static readonly float[] Positions = [0.25f, 0.4f, 0.6f];

    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(8);
    private readonly LibVLC _vlc;

    public VlcThumbnailer()
    {
        _vlc = VlcRuntime.Create("--quiet", "--no-stats", "--aout=none", "--no-spu", "--no-osd", "--no-video-title-show");
    }

    /// <summary>Guarda en <paramref name="output"/> un fotograma de <paramref name="width"/> px de ancho. false si no se pudo.</summary>
    public Task<bool> SaveAsync(string video, string output, int width, CancellationToken ct = default) =>
        new Session(_vlc, video, width).SaveAsync(output, ct);

    public void Dispose() => _vlc.Dispose();

    /// <summary>Un vídeo abierto: libvlc le avisa el tamaño, lo decodifica al búfer y aquí se espera el fotograma tras cada salto.</summary>
    private sealed class Session(LibVLC vlc, string video, int width)
    {
        private readonly object _gate = new();
        private IntPtr _buffer;
        private int _height, _pitch;
        private int _framesAfterSeek = -1;
        private TaskCompletionSource<byte[]?>? _frame;

        // Los delegados viven mientras dura el reproductor (libvlc los llama desde sus hilos).
        private MediaPlayer.LibVLCVideoFormatCb? _formatCb;
        private MediaPlayer.LibVLCVideoCleanupCb? _cleanupCb;
        private MediaPlayer.LibVLCVideoLockCb? _lockCb;
        private MediaPlayer.LibVLCVideoUnlockCb? _unlockCb;
        private MediaPlayer.LibVLCVideoDisplayCb? _displayCb;

        public async Task<bool> SaveAsync(string output, CancellationToken ct)
        {
            _formatCb = OnFormat;
            _cleanupCb = OnCleanup;
            _lockCb = OnLock;
            _unlockCb = (_, _, _) => { };
            _displayCb = OnDisplay;
            using var media = new Media(vlc, video, FromType.FromPath);
            media.AddOption(":no-audio");
            using var player = new MediaPlayer(media) { EnableHardwareDecoding = false };
            player.SetVideoFormatCallbacks(_formatCb, _cleanupCb);
            player.SetVideoCallbacks(_lockCb, _unlockCb, _displayCb);
            var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            player.EncounteredError += (_, _) => failed.TrySetResult();
            try
            {
                if (!player.Play()) return false;
                // La duración llega al empezar a reproducir.
                var until = DateTime.UtcNow + StepTimeout;
                while (player.Length <= 0 || _height == 0)
                {
                    if (failed.Task.IsCompleted || DateTime.UtcNow > until) return false;
                    await Task.Delay(50, ct);
                }

                foreach (var position in Positions)
                {
                    var frame = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
                    lock (_gate)
                    {
                        _frame = frame;
                        _framesAfterSeek = 0;
                    }
                    player.Position = position;
                    using (ct.Register(() => frame.TrySetCanceled(ct)))
                        if (await Task.WhenAny(frame.Task, failed.Task, Task.Delay(StepTimeout, CancellationToken.None)) != frame.Task) return false;
                    var pixels = await frame.Task;
                    if (pixels is null) return false;
                    if (IsDark(pixels) && position != Positions[^1]) continue;
                    Encode(pixels, width, _height, _pitch, output);
                    return true;
                }
                return false;
            }
            finally
            {
                // Stop espera a los hilos de libvlc: nunca desde uno de sus avisos ni en el hilo de la interfaz.
                await Task.Run(player.Stop, CancellationToken.None);
                GC.KeepAlive(_formatCb);
                GC.KeepAlive(_cleanupCb);
                GC.KeepAlive(_lockCb);
                GC.KeepAlive(_unlockCb);
                GC.KeepAlive(_displayCb);
            }
        }

        /// <summary>libvlc dice el tamaño del vídeo: se pide RV32 al ancho de la miniatura, con su proporción.</summary>
        private uint OnFormat(ref IntPtr opaque, IntPtr chroma, ref uint w, ref uint h, ref uint pitches, ref uint lines)
        {
            Marshal.Copy(Encoding.ASCII.GetBytes("RV32"), 0, chroma, 4);
            var height = w == 0 ? width * 9 / 16 : (int)Math.Round(width * (double)h / w);
            height = Math.Clamp(height + (height & 1), 16, width * 2);
            lock (_gate)
            {
                if (_buffer != IntPtr.Zero) Marshal.FreeHGlobal(_buffer);
                _height = height;
                _pitch = width * 4;
                _buffer = Marshal.AllocHGlobal(_pitch * _height);
            }
            w = (uint)width;
            h = (uint)height;
            pitches = (uint)(width * 4);
            lines = (uint)height;
            return 1;
        }

        private void OnCleanup(ref IntPtr opaque)
        {
            lock (_gate)
            {
                if (_buffer != IntPtr.Zero) Marshal.FreeHGlobal(_buffer);
                _buffer = IntPtr.Zero;
            }
        }

        private IntPtr OnLock(IntPtr opaque, IntPtr planes)
        {
            Marshal.WriteIntPtr(planes, _buffer);
            return IntPtr.Zero;
        }

        /// <summary>Tras un salto, el primer fotograma puede salir a medio decodificar: se toma el tercero.</summary>
        private void OnDisplay(IntPtr opaque, IntPtr picture)
        {
            lock (_gate)
            {
                if (_frame is not { } frame || _framesAfterSeek < 0 || ++_framesAfterSeek < 3 || _buffer == IntPtr.Zero) return;
                var bytes = new byte[_pitch * _height];
                Marshal.Copy(_buffer, bytes, 0, bytes.Length);
                _framesAfterSeek = -1;
                frame.TrySetResult(bytes);
            }
        }
    }

    /// <summary>Casi negro (un fundido o un corte): brillo medio muy bajo, mirando uno de cada 64 píxeles.</summary>
    private static bool IsDark(byte[] bgra)
    {
        long sum = 0, n = 0;
        for (var i = 0; i + 2 < bgra.Length; i += 256)
        {
            sum += (bgra[i] + bgra[i + 1] + bgra[i + 2]) / 3;
            n++;
        }
        return n == 0 || sum / n < 20;
    }

    private static void Encode(byte[] bgra, int width, int height, int pitch, string output)
    {
        var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, bgra, pitch);
        var encoder = new JpegBitmapEncoder { QualityLevel = 82 };
        encoder.Frames.Add(BitmapFrame.Create(image));
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var temp = output + ".tmp";
        using (var file = File.Create(temp)) encoder.Save(file);
        File.Move(temp, output, overwrite: true);
    }
}
