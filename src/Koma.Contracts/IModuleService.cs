namespace Koma.Contracts;

/// <summary>
/// Contrato base que expone todo proceso de módulo, además del suyo propio (<c>IMangaService</c>…). Lo usa el
/// supervisor para el latido, el estado de la pantalla Procesos y el cierre ordenado.
/// </summary>
public interface IModuleService
{
    /// <summary>Latido: responde en cuanto puede, sin tocar la base ni el disco.</summary>
    Task<PingReply> PingAsync(CancellationToken cancellationToken = default);

    Task<ModuleStatus> GetStatusAsync(CancellationToken cancellationToken = default);

    /// <summary>Pide al módulo que termine lo que tenga a medias y salga (código 0). Responde antes de cerrarse.</summary>
    Task ShutdownAsync(CancellationToken cancellationToken = default);
}

public sealed record PingReply(string ModuleId, int ProcessId, DateTimeOffset UtcNow);

public enum ModuleActivity
{
    Idle,
    Busy,
}

/// <param name="IdleSince">Desde cuándo no tiene trabajo (null mientras está ocupado).</param>
/// <param name="Connections">Clientes conectados a su pipe (el shell cuenta como uno).</param>
public sealed record ModuleStatus(
    string ModuleId,
    int ProcessId,
    ModuleActivity Activity,
    DateTimeOffset? IdleSince,
    int ContractVersion,
    string AppVersion,
    DateTimeOffset StartedAt,
    int Connections,
    string? Detail);
