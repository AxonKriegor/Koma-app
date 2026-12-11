using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Koma.Reader.Input;

namespace Koma.Reader.Services;

/// <summary>
/// Mando de Xbox (o de PlayStation a través de XInput) para el lector: lee el estado con XInput (xinput1_4.dll) unas 60
/// veces por segundo, solo mientras se llama a <see cref="Start"/> (el lector activo), y pasa cada sondeo por
/// <see cref="GamepadMapper"/>. Sin mando conectado solo lo busca cada 2 s; sin XInput en el sistema no hace nada.
/// </summary>
public sealed class XInputGamepad : IDisposable
{
    private const int ErrorSuccess = 0;
    private static readonly TimeSpan SearchEvery = TimeSpan.FromSeconds(2);

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputGamepadState
    {
        public ushort Buttons;
        public byte LeftTrigger;
        public byte RightTrigger;
        public short ThumbLX;
        public short ThumbLY;
        public short ThumbRX;
        public short ThumbRY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputState
    {
        public uint PacketNumber;
        public XInputGamepadState Gamepad;
    }

    [DllImport("xinput1_4.dll")]
    private static extern int XInputGetState(int userIndex, out XInputState state);

    private readonly GamepadMapper _mapper = new();
    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Func<bool> _analogScroll;
    private readonly Action<PadFrame> _onFrame;
    private int _slot = -1;
    private TimeSpan _nextSearch;
    private bool _unavailable;
    private bool _wasScrolling;

    /// <param name="analogScroll">¿El stick vertical desplaza de forma continua (modo continuo)?</param>
    /// <param name="onFrame">Se llama en el hilo de la interfaz con las acciones de cada sondeo (y mientras se desplaza con el stick).</param>
    public XInputGamepad(Func<bool> analogScroll, Action<PadFrame> onFrame)
    {
        _analogScroll = analogScroll;
        _onFrame = onFrame;
        _timer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(16) };
        _timer.Tick += (_, _) => Poll();
    }

    /// <summary>Hay un mando conectado.</summary>
    public bool IsConnected => _slot >= 0;

    public void Start()
    {
        if (_unavailable || _timer.IsEnabled) return;
        _nextSearch = TimeSpan.Zero;
        _timer.Start();
    }

    public void Stop()
    {
        _timer.Stop();
        _mapper.Reset();
        if (_wasScrolling) _onFrame(new PadFrame([], 0));
        _wasScrolling = false;
    }

    private void Poll()
    {
        var now = _clock.Elapsed;
        try
        {
            if (_slot < 0)
            {
                if (now < _nextSearch) return;
                _nextSearch = now + SearchEvery;
                for (var i = 0; i < 4 && _slot < 0; i++)
                    if (XInputGetState(i, out _) == ErrorSuccess) _slot = i;
                if (_slot < 0) return;
            }
            if (XInputGetState(_slot, out var state) != ErrorSuccess)
            {
                // Se desconectó: se suelta lo pulsado y se vuelve a buscar.
                _slot = -1;
                Stop();
                _timer.Start();
                return;
            }
            var g = state.Gamepad;
            var frame = _mapper.Update(new PadState((PadButtons)g.Buttons, g.ThumbLX, g.ThumbLY, g.LeftTrigger, g.RightTrigger), now, _analogScroll());
            var scrolling = frame.Scroll != 0;
            if (frame.Actions.Count > 0 || scrolling || _wasScrolling) _onFrame(frame);
            _wasScrolling = scrolling;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            // Windows sin XInput: el lector sigue sin mando.
            _unavailable = true;
            _timer.Stop();
        }
    }

    public void Dispose() => _timer.Stop();
}
