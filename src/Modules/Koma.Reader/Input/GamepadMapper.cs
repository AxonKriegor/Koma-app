namespace Koma.Reader.Input;

/// <summary>Botones del mando (los valores de XInput: XINPUT_GAMEPAD_*).</summary>
[Flags]
public enum PadButtons : ushort
{
    None = 0,
    DPadUp = 0x0001,
    DPadDown = 0x0002,
    DPadLeft = 0x0004,
    DPadRight = 0x0008,
    Start = 0x0010,
    Back = 0x0020,
    LeftThumb = 0x0040,
    RightThumb = 0x0080,
    LeftShoulder = 0x0100,
    RightShoulder = 0x0200,
    A = 0x1000,
    B = 0x2000,
    X = 0x4000,
    Y = 0x8000,
}

/// <summary>Estado del mando en un sondeo (como XINPUT_GAMEPAD; el eje Y de los sticks es positivo hacia arriba).</summary>
public readonly record struct PadState(PadButtons Buttons, short LeftX = 0, short LeftY = 0, byte LeftTrigger = 0, byte RightTrigger = 0);

/// <summary>Lo que hay que hacer tras un sondeo.</summary>
/// <param name="Actions">Acciones del lector (las mismas que los atajos de teclado, <see cref="ReaderActions"/>).</param>
/// <param name="Scroll">Desplazamiento continuo con el stick (−1 sube a toda velocidad … 1 baja), 0 si está en reposo.</param>
public readonly record struct PadFrame(IReadOnlyList<string> Actions, double Scroll);

/// <summary>
/// Asignación del mando (Xbox, o PlayStation a través de XInput), sin hardware: recibe el estado de cada sondeo y dice
/// qué acciones hacer. Los botones actúan al pulsarlos; la cruceta, el stick hecho «cruceta» y los gatillos repiten si se
/// mantienen (tras <see cref="RepeatDelay"/>, cada <see cref="RepeatInterval"/>). En el modo continuo el stick vertical
/// desplaza de forma continua (<see cref="PadFrame.Scroll"/>, proporcional a lo inclinado).
/// </summary>
public sealed class GamepadMapper
{
    /// <summary>Zona muerta del stick izquierdo (la de XInput).</summary>
    public const int Deadzone = 7849;
    /// <summary>Inclinación del stick (0..1) que cuenta como pulsar la cruceta.</summary>
    public const double StickPress = 0.55;
    /// <summary>Gatillo pulsado (0..255).</summary>
    public const int TriggerPress = 110;
    public static readonly TimeSpan RepeatDelay = TimeSpan.FromMilliseconds(400);
    public static readonly TimeSpan RepeatInterval = TimeSpan.FromMilliseconds(140);

    /// <summary>Entradas «virtuales» además de los botones: stick hecho cruceta y gatillos.</summary>
    [Flags]
    private enum Virtual : uint
    {
        None = 0,
        StickUp = 1 << 16,
        StickDown = 1 << 17,
        StickLeft = 1 << 18,
        StickRight = 1 << 19,
        LeftTrigger = 1 << 20,
        RightTrigger = 1 << 21,
    }

    /// <summary>Asignación de fábrica.</summary>
    public static IReadOnlyDictionary<PadButtons, string> DefaultMap { get; } = new Dictionary<PadButtons, string>
    {
        [PadButtons.DPadLeft] = ReaderActions.TurnLeft,
        [PadButtons.DPadRight] = ReaderActions.TurnRight,
        [PadButtons.DPadUp] = ReaderActions.Back,
        [PadButtons.DPadDown] = ReaderActions.Forward,
        [PadButtons.LeftShoulder] = ReaderActions.PrevFile,
        [PadButtons.RightShoulder] = ReaderActions.NextFile,
        [PadButtons.A] = ReaderActions.Bars,
        [PadButtons.B] = ReaderActions.Close,
        [PadButtons.X] = ReaderActions.AutoScroll,
        [PadButtons.Y] = ReaderActions.Bookmark,
        [PadButtons.Start] = ReaderActions.Fullscreen,
        [PadButtons.Back] = ReaderActions.Flow,
    };

    /// <summary>Los que repiten si se mantienen.</summary>
    private const uint Repeating = (uint)(PadButtons.DPadUp | PadButtons.DPadDown | PadButtons.DPadLeft | PadButtons.DPadRight)
        | (uint)(Virtual.StickUp | Virtual.StickDown | Virtual.StickLeft | Virtual.StickRight | Virtual.LeftTrigger | Virtual.RightTrigger);

    private readonly IReadOnlyDictionary<PadButtons, string> _map;
    private uint _held;
    private readonly Dictionary<uint, TimeSpan> _nextRepeat = [];

    public GamepadMapper(IReadOnlyDictionary<PadButtons, string>? map = null) => _map = map ?? DefaultMap;

    /// <summary>Inclinación de un eje con la zona muerta quitada: −1..1, 0 dentro de la zona muerta.</summary>
    public static double Axis(short value)
    {
        var v = Math.Max(-32767, (int)value);
        if (Math.Abs(v) <= Deadzone) return 0;
        return Math.Sign(v) * (Math.Abs(v) - Deadzone) / (32767.0 - Deadzone);
    }

    /// <summary>Olvida lo pulsado (se desconectó el mando o la ventana dejó de estar activa).</summary>
    public void Reset()
    {
        _held = 0;
        _nextRepeat.Clear();
    }

    /// <param name="now">Hora del sondeo (cualquier reloj que avance).</param>
    /// <param name="analogScroll">Modo continuo: el stick vertical desplaza en vez de hacer de cruceta.</param>
    public PadFrame Update(PadState state, TimeSpan now, bool analogScroll)
    {
        var x = Axis(state.LeftX);
        var y = Axis(state.LeftY);
        var pressed = (uint)state.Buttons;
        if (x <= -StickPress) pressed |= (uint)Virtual.StickLeft;
        if (x >= StickPress) pressed |= (uint)Virtual.StickRight;
        if (!analogScroll && y >= StickPress) pressed |= (uint)Virtual.StickUp;
        if (!analogScroll && y <= -StickPress) pressed |= (uint)Virtual.StickDown;
        if (state.LeftTrigger >= TriggerPress) pressed |= (uint)Virtual.LeftTrigger;
        if (state.RightTrigger >= TriggerPress) pressed |= (uint)Virtual.RightTrigger;

        var actions = new List<string>();
        for (var bit = 1u; bit != 0 && bit <= (uint)Virtual.RightTrigger; bit <<= 1)
        {
            var isDown = (pressed & bit) != 0;
            var wasDown = (_held & bit) != 0;
            if (!isDown)
            {
                _nextRepeat.Remove(bit);
                continue;
            }
            if (ActionOf(bit) is not { } action) continue;
            if (!wasDown)
            {
                actions.Add(action);
                if ((Repeating & bit) != 0) _nextRepeat[bit] = now + RepeatDelay;
            }
            else if (_nextRepeat.TryGetValue(bit, out var due) && now >= due)
            {
                actions.Add(action);
                _nextRepeat[bit] = now + RepeatInterval;
            }
        }
        _held = pressed;
        // El stick vertical en el modo continuo: hacia abajo (eje negativo) baja la página.
        var scroll = analogScroll ? -y : 0;
        return new PadFrame(actions, scroll);
    }

    private string? ActionOf(uint bit) => bit switch
    {
        (uint)Virtual.StickLeft => _map.GetValueOrDefault(PadButtons.DPadLeft),
        (uint)Virtual.StickRight => _map.GetValueOrDefault(PadButtons.DPadRight),
        (uint)Virtual.StickUp => _map.GetValueOrDefault(PadButtons.DPadUp),
        (uint)Virtual.StickDown => _map.GetValueOrDefault(PadButtons.DPadDown),
        (uint)Virtual.LeftTrigger => ReaderActions.Slower,
        (uint)Virtual.RightTrigger => ReaderActions.Faster,
        _ => _map.GetValueOrDefault((PadButtons)bit),
    };
}
