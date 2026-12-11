using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Koma.Core;
using Koma.Manga.Domain;
using Koma.Net;
using Koma.Manga.Services;
using Koma.Manga.Persistence;
using Koma.Manga.Sources;
using Koma.Manga.Sources.Madara;

namespace Koma.Manga.Services;

/// <summary>Una fuente en Configuración › Fuentes.</summary>
public sealed record SourceRow(
    string Id, string Name, string Domain, string DefaultDomain, bool DomainEditable, bool Enabled, SourceHealth Health, string? HealthDetail,
    DateTime? LastCheckAt, SourceFamily Family, string Rate, string Images, bool IsMadara, string? BaseUrl);

/// <summary>Resultado de «Probar» una fuente.</summary>
public sealed record SourceTestResult(SourceHealth Health, string Message);

/// <summary>
/// Configuración › Fuentes: activar o desactivar cada fuente, cambiar el dominio de las que se mudan, probarlas y añadir o
/// quitar sitios WordPress Madara. Cada cambio rehace la lista de fuentes activas en caliente.
/// </summary>
public sealed class SourcesService(IDbContextFactory<MangaDbContext> contextFactory, SourceRegistry registry, SourceNetwork network, SourceFactoryOptions factoryOptions,
    IClock clock, ILogger<SourcesService> logger)
{
    private static readonly Dictionary<string, string> TestUrls = new()
    {
        [SourceCatalog.MangaDex] = "https://api.mangadex.org/ping",
    };

    /// <summary>Monta las fuentes según lo guardado (al arrancar y tras cada cambio).</summary>
    public async Task ApplyAsync(CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var settings = await db.Sources.AsNoTracking().Select(s => new SourceSetting(s.Id, s.Enabled, s.DomainOverride, s.ApiOverride)).ToListAsync(ct);
        var madara = await db.MadaraSites.AsNoTracking().OrderBy(s => s.Id).Select(s => new MadaraSetting(s.Id, s.Name, s.BaseUrl, s.Enabled)).ToListAsync(ct);
        SourceFactory.Apply(registry, network, settings, madara, factoryOptions, logger);
    }

    public async Task<IReadOnlyList<SourceRow>> RowsAsync(CancellationToken ct = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var states = await db.Sources.AsNoTracking().ToDictionaryAsync(s => s.Id, ct);
        var rows = new List<SourceRow>();
        foreach (var d in SourceCatalog.BuiltIn)
        {
            var s = states.GetValueOrDefault(d.Id);
            rows.Add(new SourceRow(d.Id, d.Name, s?.DomainOverride ?? d.Domain, d.Domain, SourceFactory.DomainEditable(d.Id), s?.Enabled ?? true,
                s?.Health ?? SourceHealth.Ok, s?.HealthDetail, s?.LastCheckAt, d.Family, d.Rate, d.Images, false, null));
        }
        foreach (var m in await db.MadaraSites.AsNoTracking().OrderBy(s => s.Name).ToListAsync(ct))
        {
            var host = new Uri(m.BaseUrl).Host;
            rows.Add(new SourceRow(SourceCatalog.MadaraPrefix + m.Id, m.Name, host, host, false, m.Enabled, m.Health, null, null,
                SourceFamily.Madara, "2 peticiones/s", "Servidores del sitio", true, m.BaseUrl));
        }
        return rows;
    }

    public async Task SetEnabledAsync(string id, bool enabled, CancellationToken ct = default)
    {
        if (MadaraId(id) is { } mid)
        {
            await using var db = await contextFactory.CreateDbContextAsync(ct);
            await db.MadaraSites.Where(s => s.Id == mid).ExecuteUpdateAsync(x => x.SetProperty(s => s.Enabled, enabled), ct);
        }
        else await UpdateStateAsync(id, s => s.Enabled = enabled, ct);
        await ApplyAsync(ct);
    }

    /// <summary>Cambia el dominio (vacío = el de fábrica). Devuelve el error si el dominio no es válido.</summary>
    public async Task<string?> SetDomainAsync(string id, string? domain, CancellationToken ct = default)
    {
        if (!SourceFactory.DomainEditable(id)) return "El dominio de esta fuente no se puede cambiar.";
        string? host = null;
        if (!string.IsNullOrWhiteSpace(domain))
        {
            var text = domain.Trim();
            if (!text.Contains("://")) text = "https://" + text;
            if (!Uri.TryCreate(text, UriKind.Absolute, out var u) || u.Host.Length < 4 || !u.Host.Contains('.'))
                return "Escribe solo el dominio, por ejemplo olympusxyz.com.";
            host = u.Host.ToLowerInvariant().StartsWith("www.", StringComparison.Ordinal) ? u.Host[4..].ToLowerInvariant() : u.Host.ToLowerInvariant();
            if (host == SourceCatalog.Find(id)?.Domain) host = null;
        }
        await UpdateStateAsync(id, s =>
        {
            s.DomainOverride = host;
            s.Health = SourceHealth.Ok; // dominio nuevo: hay que volver a probar
            s.HealthDetail = null;
        }, ct);
        await ApplyAsync(ct);
        return null;
    }

    /// <summary>Prueba la fuente con una petición a su web (o a su API) y guarda el estado.</summary>
    public async Task<SourceTestResult> TestAsync(string id, CancellationToken ct = default)
    {
        var rows = await RowsAsync(ct);
        var row = rows.FirstOrDefault(r => r.Id == id) ?? throw new ArgumentException("Fuente desconocida.");
        var url = TestUrls.GetValueOrDefault(id) ?? row.BaseUrl ?? $"https://{row.Domain}/";
        var r = await network.For(id).GetAsync(url, priority: NetPriority.Interactive, ct: ct);
        var result = r.IsChallenge
            ? new SourceTestResult(SourceHealth.Blocked, "El sitio pide una verificación anti-bot: la fuente queda bloqueada (Koma no la evade).")
            : r.Ok
                ? new SourceTestResult(SourceHealth.Ok, $"Responde bien ({r.TimeMs:0} ms).")
                : new SourceTestResult(SourceHealth.Warning, r.Describe());
        await SaveHealthAsync(id, result.Health, result.Message, ct);
        return result;
    }

    public async Task SaveHealthAsync(string id, SourceHealth health, string? detail, CancellationToken ct = default)
    {
        if (MadaraId(id) is { } mid)
        {
            await using var db = await contextFactory.CreateDbContextAsync(ct);
            await db.MadaraSites.Where(s => s.Id == mid).ExecuteUpdateAsync(x => x.SetProperty(s => s.Health, health), ct);
            return;
        }
        await UpdateStateAsync(id, s =>
        {
            s.Health = health;
            s.HealthDetail = detail;
            s.LastCheckAt = clock.UtcNow;
        }, ct);
    }

    /// <summary>Añade un sitio Madara tras comprobar que responde y que usa el tema. Devuelve el error, o null.</summary>
    public async Task<string?> AddMadaraAsync(string name, string url, CancellationToken ct = default)
    {
        var text = url.Trim();
        if (!text.Contains("://")) text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http")) return "La dirección no es válida (ej.: https://sitio.com).";
        var baseUrl = $"{u.Scheme}://{u.Host}";
        await using (var db = await contextFactory.CreateDbContextAsync(ct))
        {
            if (await db.MadaraSites.AnyAsync(s => s.BaseUrl == baseUrl, ct)) return "Ese sitio ya está añadido.";
        }
        if (SourceCatalog.BuiltIn.Any(d => u.Host.EndsWith(d.Domain, StringComparison.OrdinalIgnoreCase))) return "Ese sitio ya es una fuente integrada.";
        var probe = $"madara-test-{Guid.NewGuid():N}";
        network.SetProfile(probe, new SourceProfile(MaxRequestsPerSecond: 2));
        var r = await network.For(probe).GetAsync(baseUrl + "/", priority: NetPriority.Interactive, ct: ct);
        if (r.IsChallenge) return "El sitio pide una verificación anti-bot: no se puede usar (Koma no la evade).";
        if (!r.Ok) return "El sitio no responde: " + r.Describe();
        if (!MadaraSource.LooksLikeMadara(r.Text)) return "No parece un sitio WordPress con el tema Madara (no se encontró wp-manga).";
        await using (var db = await contextFactory.CreateDbContextAsync(ct))
        {
            db.MadaraSites.Add(new MadaraSite
            {
                Name = string.IsNullOrWhiteSpace(name) ? u.Host : name.Trim(), BaseUrl = baseUrl, Enabled = true, Health = SourceHealth.Ok, AddedAt = clock.UtcNow,
            });
            await db.SaveChangesAsync(ct);
        }
        await ApplyAsync(ct);
        logger.LogInformation("Sitio Madara añadido: {Url}", baseUrl);
        return null;
    }

    /// <summary>Quita un sitio Madara. Las series que ya tenía se quedan en la biblioteca, pero sin poder descargar.</summary>
    public async Task RemoveMadaraAsync(string id, CancellationToken ct = default)
    {
        if (MadaraId(id) is not { } mid) return;
        await using (var db = await contextFactory.CreateDbContextAsync(ct))
            await db.MadaraSites.Where(s => s.Id == mid).ExecuteDeleteAsync(ct);
        await ApplyAsync(ct);
    }

    private static int? MadaraId(string id) =>
        id.StartsWith(SourceCatalog.MadaraPrefix, StringComparison.Ordinal) && int.TryParse(id[SourceCatalog.MadaraPrefix.Length..], out var n) ? n : null;

    /// <summary>Cambia la fila de una fuente integrada (creándola si aún no existe).</summary>
    private async Task UpdateStateAsync(string id, Action<SourceState> change, CancellationToken ct)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        var s = await db.Sources.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (s is null)
        {
            s = new SourceState { Id = id };
            db.Sources.Add(s);
        }
        change(s);
        await db.SaveChangesAsync(ct);
    }
}
