namespace Koma.Contracts;

/// <summary>
/// Progreso de una operación larga de un módulo. Llega al shell como notificación JSON-RPC
/// (<see cref="RpcMethodNames.Progress"/>) y alimenta las vistas, la barra de estado y la bandeja.
/// </summary>
/// <param name="Operation">Qué se está haciendo («descarga», «compresión», «escaneo»…).</param>
/// <param name="Key">Identifica el trabajo concreto (id de cola, ruta…) para que la vista sepa a qué fila va.</param>
/// <param name="Total">0 si no se sabe.</param>
public sealed record ProgressNotification(
    string ModuleId,
    string Operation,
    string? Key,
    long Done,
    long Total,
    string? Message)
{
    /// <summary>De 0 a 1, o null si no se conoce el total.</summary>
    public double? Fraction => Total > 0 ? Math.Clamp((double)Done / Total, 0, 1) : null;
}
