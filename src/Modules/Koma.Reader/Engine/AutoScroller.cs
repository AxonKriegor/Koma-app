namespace Koma.Reader.Engine;

/// <summary>Resultado de un fotograma del autodesplazamiento.</summary>
/// <param name="Offset">Desplazamiento al que llevar la vista (con decimales: el avance por fotograma suele ser menor que un píxel).</param>
/// <param name="Moved">Hay que mover la vista.</param>
/// <param name="ReachedEnd">Se llegó al final: el autodesplazamiento se detuvo.</param>
public readonly record struct AutoScrollFrame(double Offset, bool Moved, bool ReachedEnd);

/// <summary>
/// Autodesplazamiento del modo continuo: avanza a una velocidad fija (px por segundo) según el tiempo real entre
/// fotogramas, acumulando la posición con decimales (a 60 fotogramas por segundo y poca velocidad, cada fotograma avanza
/// menos de un píxel: redondear cada vez lo dejaría parado o a saltos). Si otra cosa mueve la vista (la barra, el
/// teclado, un cambio de alto de las páginas), sigue desde allí. Se detiene al llegar al final.
/// </summary>
public sealed class AutoScroller
{
    public const double MinSpeed = 15;
    public const double MaxSpeed = 1500;
    public const double DefaultSpeed = 90;
    /// <summary>Cada «más rápido» multiplica la velocidad por esto (y «más lento» la divide).</summary>
    public const double SpeedStep = 1.25;
    /// <summary>Un salto entre fotogramas mayor que esto (la ventana estuvo ocupada) cuenta como esto, sin saltar de golpe.</summary>
    public static readonly TimeSpan MaxFrame = TimeSpan.FromMilliseconds(100);
    /// <summary>Diferencia con la posición propia a partir de la cual se entiende que otro movió la vista.</summary>
    public const double ExternalMoveThreshold = 1.5;

    private double _position;
    private TimeSpan? _last;

    public AutoScroller(double speed = DefaultSpeed) => Speed = ClampSpeed(speed);

    public double Speed { get; private set; }
    public bool IsRunning { get; private set; }

    public static double ClampSpeed(double speed) =>
        double.IsNaN(speed) || double.IsInfinity(speed) ? DefaultSpeed : Math.Round(Math.Clamp(speed, MinSpeed, MaxSpeed), 1);

    /// <summary>Velocidad tras un paso más rápido o más lento.</summary>
    public static double NextSpeed(double speed, bool faster) => ClampSpeed(faster ? speed * SpeedStep : speed / SpeedStep);

    public void SetSpeed(double speed) => Speed = ClampSpeed(speed);

    public double Faster() => Speed = NextSpeed(Speed, faster: true);

    public double Slower() => Speed = NextSpeed(Speed, faster: false);

    public void Start()
    {
        IsRunning = true;
        _last = null; // el primer fotograma solo toma la hora y la posición
    }

    public void Stop()
    {
        IsRunning = false;
        _last = null;
    }

    /// <summary>Se pide que la siguiente cuenta parta de la posición actual de la vista (se movió a propósito).</summary>
    public void Resync() => _last = null;

    /// <param name="time">Hora del fotograma (la de CompositionTarget.Rendering).</param>
    /// <param name="offset">Desplazamiento actual de la vista.</param>
    /// <param name="maxOffset">Desplazamiento máximo (el final).</param>
    public AutoScrollFrame Tick(TimeSpan time, double offset, double maxOffset)
    {
        if (!IsRunning) return new(offset, false, false);
        if (_last is not { } last)
        {
            _last = time;
            _position = offset;
            return new(offset, false, false);
        }
        var dt = time - last;
        if (dt <= TimeSpan.Zero) return new(_position, false, false); // el mismo fotograma, otra vez
        if (dt > MaxFrame) dt = MaxFrame;
        _last = time;
        if (Math.Abs(offset - _position) > ExternalMoveThreshold) _position = offset;
        if (_position >= maxOffset - 0.5)
        {
            Stop();
            return new(Math.Max(offset, maxOffset), false, true);
        }
        _position = Math.Min(maxOffset, _position + Speed * dt.TotalSeconds);
        return new(_position, true, false);
    }
}
