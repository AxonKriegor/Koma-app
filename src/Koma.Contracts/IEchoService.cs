namespace Koma.Contracts;

/// <summary>Servicio del módulo de prueba (<c>--module echo</c>): ida y vuelta y notificaciones de progreso.</summary>
public interface IEchoService
{
    Task<string> EchoAsync(string text, CancellationToken cancellationToken = default);

    /// <summary>Cuenta de 1 a <paramref name="count"/>, con una notificación de progreso por paso. Devuelve los pasos hechos.</summary>
    Task<int> CountAsync(int count, int delayMilliseconds, CancellationToken cancellationToken = default);
}
