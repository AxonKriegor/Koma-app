namespace Koma.Core;

/// <summary>
/// Reloj inyectable para que las pruebas controlen la fecha actual: <see cref="UtcNow"/> y
/// <see cref="Today"/> (el día local para calendarios y estrenos).
/// </summary>
public interface IClock
{
    DateTime UtcNow { get; }
    DateOnly Today { get; }
}

public sealed class SystemClock : IClock
{
    public DateTime UtcNow => DateTime.UtcNow;
    public DateOnly Today => DateOnly.FromDateTime(DateTime.Now);
}
