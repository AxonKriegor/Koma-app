using System.Diagnostics;
using Koma.Contracts;

namespace Koma.Hosting.Supervision;

/// <summary>
/// Cómo corre el proceso de un módulo (tabla «Proceso / Arranca / Se cierra / Prioridad» de arquitectura.md).
/// </summary>
/// <param name="IdleTimeout">Tiempo inactivo tras el que el supervisor lo detiene (null = nunca).</param>
/// <param name="EcoQoS">Modo eficiencia de Windows 11 (el compresor).</param>
/// <param name="ServerGc">GC de servidor (el compresor: paralelismo = núcleos); el resto, de estación de trabajo.</param>
public sealed record ModulePolicy(
    string ModuleId,
    string DisplayName,
    ProcessPriorityClass Priority = ProcessPriorityClass.Normal,
    bool EcoQoS = false,
    bool ServerGc = false,
    TimeSpan? IdleTimeout = null,
    bool AutoRestart = true)
{
    public static ModulePolicy Default(string moduleId) => moduleId switch
    {
        ModuleIds.Manga => new(moduleId, "Manga", IdleTimeout: TimeSpan.FromMinutes(10)),
        ModuleIds.Series => new(moduleId, "Series", ProcessPriorityClass.BelowNormal, IdleTimeout: TimeSpan.FromMinutes(10)),
        ModuleIds.Compressor => new(moduleId, "Compresor", ProcessPriorityClass.BelowNormal, EcoQoS: true, ServerGc: true,
            IdleTimeout: TimeSpan.FromMinutes(2)),
        ModuleIds.Server => new(moduleId, "Compartir (OPDS)"),
        ModuleIds.Echo => new(moduleId, "Eco (prueba)"),
        _ => new(moduleId, moduleId),
    };

    /// <summary>Texto de la prioridad para la pantalla Procesos.</summary>
    public string PriorityText
    {
        get
        {
            var text = Priority switch
            {
                ProcessPriorityClass.Idle => "Baja",
                ProcessPriorityClass.BelowNormal => "Por debajo de lo normal",
                ProcessPriorityClass.AboveNormal => "Por encima de lo normal",
                ProcessPriorityClass.High => "Alta",
                ProcessPriorityClass.RealTime => "Tiempo real",
                _ => "Normal",
            };
            return EcoQoS ? text + " + modo eficiencia" : text;
        }
    }
}

/// <summary>Espera creciente entre reinicios: 1, 2, 4, 8, 16 y 30 s como máximo. Vuelve a 1 s tras una racha estable.</summary>
public sealed class RestartBackoff(TimeSpan? initial = null, TimeSpan? maximum = null)
{
    private readonly TimeSpan _initial = initial ?? TimeSpan.FromSeconds(1);
    private readonly TimeSpan _maximum = maximum ?? TimeSpan.FromSeconds(30);

    /// <summary>Intentos seguidos desde el último reinicio estable.</summary>
    public int Attempt { get; private set; }

    public TimeSpan Next()
    {
        var factor = Math.Pow(2, Math.Min(Attempt, 30));
        Attempt++;
        var delay = TimeSpan.FromTicks((long)Math.Min(_initial.Ticks * factor, _maximum.Ticks));
        return delay;
    }

    public void Reset() => Attempt = 0;
}
