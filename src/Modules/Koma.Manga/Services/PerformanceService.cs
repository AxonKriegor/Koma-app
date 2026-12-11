using Koma.Manga.Library;

namespace Koma.Manga.Services;

/// <summary>Configuración › Rendimiento. 0 = automático.</summary>
/// <param name="Cores">Núcleos para el trabajo local (convertir imágenes al exportar…).</param>
/// <param name="CacheMb">Memoria para los capítulos abiertos en el lector y en Revisar páginas.</param>
public sealed record PerformanceSettings(int Cores = 0, int CacheMb = 0)
{
    public const string Key = "performance";
}

/// <summary>Núcleos que puede usar el trabajo local en paralelo (lo fija <see cref="PerformanceService"/>).</summary>
public static class Workers
{
    private static int _max = AutoCores;

    /// <summary>La mitad de los hilos (como mínimo 1): el equipo sigue respondiendo.</summary>
    public static int AutoCores => Math.Max(1, Environment.ProcessorCount / 2);

    public static int MaxParallelism
    {
        get => _max;
        set => _max = Math.Clamp(value, 1, Environment.ProcessorCount);
    }
}

/// <summary>Aplica y guarda los ajustes de rendimiento (al arrancar y al cambiarlos, sin reiniciar).</summary>
public sealed class PerformanceService(SettingsService settings, ChapterCache cache)
{
    public static readonly int[] CoreOptions = [2, 4, 8, 16, 32];
    public static readonly int[] CacheOptions = [512, 1024, 2048, 4096];

    public PerformanceSettings Current { get; private set; } = new();

    /// <summary>Memoria automática: 1/32 de la RAM, entre 512 MB y 2 GB.</summary>
    public static int AutoCacheMb
    {
        get
        {
            var total = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            return (int)Math.Clamp(total / 32 / (1024 * 1024), 512, 2048);
        }
    }

    public static int TotalRamGb => (int)Math.Round(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024.0 * 1024 * 1024));

    public async Task LoadAsync(CancellationToken ct = default) =>
        Apply(await settings.GetAsync<PerformanceSettings>(PerformanceSettings.Key, ct) ?? new PerformanceSettings());

    public async Task SaveAsync(PerformanceSettings value, CancellationToken ct = default)
    {
        Apply(value);
        await settings.SetAsync(PerformanceSettings.Key, Current, ct);
    }

    private void Apply(PerformanceSettings value)
    {
        Current = value with
        {
            Cores = value.Cores is > 0 ? Math.Min(value.Cores, Environment.ProcessorCount) : 0,
            CacheMb = value.CacheMb is >= 256 and <= 16384 ? value.CacheMb : 0,
        };
        Workers.MaxParallelism = Current.Cores > 0 ? Current.Cores : Workers.AutoCores;
        cache.BudgetBytes = (Current.CacheMb > 0 ? Current.CacheMb : AutoCacheMb) * 1024L * 1024;
    }
}
