namespace Koma.Contracts;

/// <summary>Identificadores de los módulos (D-13): van en <c>--module &lt;id&gt;</c>, en el pipe y en el mutex de cada uno.</summary>
public static class ModuleIds
{
    public const string Manga = "manga";
    public const string Series = "series";
    public const string Compressor = "compressor";
    public const string Server = "server";

    /// <summary>Módulo de prueba del modelo de procesos (selftest y pantalla Procesos).</summary>
    public const string Echo = "echo";

    public static IReadOnlyList<string> All { get; } = [Manga, Series, Compressor, Server, Echo];

    public static bool IsKnown(string? id) => id is not null && All.Contains(id, StringComparer.Ordinal);
}
