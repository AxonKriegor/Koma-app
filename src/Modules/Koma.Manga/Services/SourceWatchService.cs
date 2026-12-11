using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Koma.Core;
using Koma.Manga.Domain;
using Koma.Net;
using Koma.Manga.Services;
using Koma.Manga.Persistence;

namespace Koma.Manga.Services;

/// <summary>Configuración › Fuentes: vigilar las fuentes de fondo.</summary>
public sealed record SourceWatchSettings(bool Enabled = true)
{
    public const string Key = "sources.watch";
}

/// <summary>Lo último que se vio de una fuente al vigilarla.</summary>
/// <param name="Status">ok, fail (no responde bien), redirect (redirige a otro dominio) o blocked (pide verificación).</param>
/// <param name="SuggestedDomain">Cambio de dominio claro (redirección permanente al mismo sitio): el dominio nuevo.</param>
public sealed record SourceWatchEntry(string Status, string? Reason, string? SuggestedDomain, DateTime At);

public sealed record SourceWatchState(DateTime? LastCheck = null, Dictionary<string, SourceWatchEntry>? Sources = null)
{
    public const string Key = "sources.watch.state";
}

public sealed record SourceWatchResult(int Checked, int Problems, int NewAlerts);

/// <summary>
/// Vigilancia de las fuentes: cada 12 horas, de fondo, prueba cada fuente activa (como «Probar» en Configuración › Fuentes)
/// y mira si su web redirige a otro dominio. Si una empieza a fallar, se muda o pide verificación, deja un aviso en la
/// campana con el motivo (una vez, no en cada vuelta). Si es un cambio de dominio claro (redirección permanente al mismo
/// sitio, con la misma ruta), sugiere «Usar el dominio nuevo». Una petición por fuente y vuelta: no cambia el ritmo.
/// </summary>
public sealed class SourceWatchService(SourcesService sources, SettingsService settings, IDbContextFactory<MangaDbContext> contextFactory,
    SourceNetwork network, IClock clock, ILogger<SourceWatchService> logger) : IAsyncDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(12);

    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Task? _loop;

    /// <summary>Solo pruebas: la red de la petición sin redirecciones.</summary>
    internal Func<IHttpFetcher>? ProbeFactory { get; set; }

    /// <summary>Espera inicial (pruebas: cero).</summary>
    public TimeSpan StartDelay { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>Cambió el estado de la vigilancia (para refrescar Configuración › Fuentes).</summary>
    public event Action? Changed;

    public bool IsChecking { get; private set; }

    public async Task<SourceWatchSettings> SettingsAsync(CancellationToken ct = default) =>
        await settings.GetAsync<SourceWatchSettings>(SourceWatchSettings.Key, ct) ?? new SourceWatchSettings();

    public async Task SaveSettingsAsync(SourceWatchSettings value, CancellationToken ct = default) => await settings.SetAsync(SourceWatchSettings.Key, value, ct);

    public async Task<SourceWatchState> StateAsync(CancellationToken ct = default) =>
        await settings.GetAsync<SourceWatchState>(SourceWatchState.Key, ct) ?? new SourceWatchState();

    public void Start() => _loop ??= Task.Run(LoopAsync);

    private async Task LoopAsync()
    {
        try
        {
            await Task.Delay(StartDelay, _stop.Token);
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    var last = (await StateAsync(_stop.Token)).LastCheck;
                    if ((await SettingsAsync(_stop.Token)).Enabled && (last is null || clock.UtcNow - last.Value >= Interval))
                        await CheckAllAsync(_stop.Token);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    logger.LogError(e, "Error en la vigilancia de las fuentes");
                }
                await Task.Delay(TimeSpan.FromMinutes(15), _stop.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // cierre de la app
        }
    }

    /// <summary>Prueba ahora todas las fuentes activas y avisa de las que empiezan a fallar.</summary>
    public async Task<SourceWatchResult> CheckAllAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        IsChecking = true;
        Changed?.Invoke();
        try
        {
            var rows = (await sources.RowsAsync(ct)).Where(r => r.Enabled).ToList();
            var state = await StateAsync(ct);
            var map = new Dictionary<string, SourceWatchEntry>(state.Sources ?? [], StringComparer.Ordinal);
            int problems = 0, alerts = 0;
            foreach (var row in rows)
            {
                ct.ThrowIfCancellationRequested();
                var entry = await CheckOneAsync(row, ct);
                var previous = map.GetValueOrDefault(row.Id);
                map[row.Id] = entry;
                if (entry.Status == "ok") continue;
                problems++;
                // Solo se avisa cuando cambia algo (empieza a fallar, otro motivo, redirige a otro sitio).
                if (previous is not null && previous.Status == entry.Status && previous.SuggestedDomain == entry.SuggestedDomain
                    && (entry.Status != "redirect" || previous.Reason == entry.Reason)) continue;
                await AlertAsync(row, entry, ct);
                alerts++;
            }
            foreach (var gone in map.Keys.Where(k => rows.All(r => r.Id != k)).ToList()) map.Remove(gone);
            await settings.SetAsync(SourceWatchState.Key, new SourceWatchState(clock.UtcNow, map), ct);
            logger.LogInformation("Vigilancia de fuentes: {Checked} comprobadas, {Problems} con problemas, {Alerts} avisos nuevos", rows.Count, problems, alerts);
            return new SourceWatchResult(rows.Count, problems, alerts);
        }
        finally
        {
            IsChecking = false;
            _gate.Release();
            Changed?.Invoke();
        }
    }

    private async Task<SourceWatchEntry> CheckOneAsync(SourceRow row, CancellationToken ct)
    {
        var home = row.BaseUrl is { } b ? b.TrimEnd('/') + "/" : $"https://{row.Domain}/";
        // 1) ¿La web redirige a otro dominio? (petición sin seguir redirecciones)
        (string Host, bool Permanent, bool SamePath)? moved = null;
        try
        {
            var probe = await ProbeAsync(home, ct);
            if (probe.Status is 301 or 302 or 303 or 307 or 308 && probe.Header("location") is { Length: > 0 } location
                && Uri.TryCreate(new Uri(home), location, out var target) && target.Scheme is "http" or "https"
                && !SameHost(target.Host, new Uri(home).Host))
            {
                var path = target.AbsolutePath.TrimEnd('/');
                moved = (Bare(target.Host), probe.Status is 301 or 308, path.Length == 0 || path == new Uri(home).AbsolutePath.TrimEnd('/'));
            }
        }
        catch (Exception e) when (e is UriFormatException or InvalidOperationException or HttpRequestException)
        {
            logger.LogInformation("Vigilancia de {Source}: {Message}", row.Id, e.Message);
        }

        // 2) La prueba de siempre (guarda el estado de la fuente).
        SourceTestResult test;
        try
        {
            test = await sources.TestAsync(row.Id, ct);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or HttpRequestException)
        {
            test = new SourceTestResult(SourceHealth.Warning, e.Message);
        }

        var now = clock.UtcNow;
        if (test.Health == SourceHealth.Blocked) return new SourceWatchEntry("blocked", test.Message, null, now);
        if (moved is { } m)
        {
            var clear = m.Permanent && m.SamePath && row.DomainEditable && IsLikelyMove(Bare(row.Domain), m.Host);
            var reason = $"Su web redirige a {m.Host}" + (m.Permanent ? " (redirección permanente)" : "") + (test.Health == SourceHealth.Ok ? "" : ". " + test.Message);
            return new SourceWatchEntry("redirect", reason, clear ? m.Host : null, now);
        }
        if (test.Health != SourceHealth.Ok) return new SourceWatchEntry("fail", test.Message, null, now);
        return new SourceWatchEntry("ok", null, null, now);
    }

    private async Task<WebResponse> ProbeAsync(string url, CancellationToken ct)
    {
        if (ProbeFactory is not null) return await ProbeFactory().GetAsync(url, priority: NetPriority.Background, ct: ct, retries: 1);
        using var client = new SiteClient(new UrlGuard(), SiteClientOptions.From(network.Options) with { MaxRedirects = 0 });
        return await client.GetAsync(url, retries: 1, ct: ct);
    }

    private async Task AlertAsync(SourceRow row, SourceWatchEntry entry, CancellationToken ct)
    {
        await using var db = await contextFactory.CreateDbContextAsync(ct);
        db.Alerts.Add(new Alert
        {
            At = clock.UtcNow,
            Kind = entry.Status == "blocked" ? AlertKind.Error : AlertKind.Warning,
            Title = entry.Status switch
            {
                "blocked" => $"{row.Name}: pide una verificación anti-bot",
                "redirect" when entry.SuggestedDomain is { } d => $"{row.Name} se ha mudado a {d}",
                "redirect" => $"{row.Name} redirige a otro dominio",
                _ => $"{row.Name} no responde bien",
            },
            Detail = entry.SuggestedDomain is not null
                ? $"{entry.Reason}. En Configuración › Fuentes: «Usar el dominio nuevo»."
                : entry.Status == "blocked" ? $"{entry.Reason} No se descarga de ella hasta que vuelva a responder." : entry.Reason,
            Target = "settings",
        });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>«Usar el dominio nuevo»: cambia el dominio de la fuente por el sugerido y la vuelve a probar.</summary>
    public async Task<string?> UseSuggestedDomainAsync(string sourceId, CancellationToken ct = default)
    {
        var state = await StateAsync(ct);
        if (state.Sources?.GetValueOrDefault(sourceId)?.SuggestedDomain is not { } domain) return "No hay ningún dominio nuevo sugerido para esta fuente.";
        if (await sources.SetDomainAsync(sourceId, domain, ct) is { } error) return error;
        var test = await sources.TestAsync(sourceId, ct);
        var map = new Dictionary<string, SourceWatchEntry>(state.Sources, StringComparer.Ordinal)
        {
            [sourceId] = new SourceWatchEntry(test.Health == SourceHealth.Ok ? "ok" : "fail", test.Health == SourceHealth.Ok ? null : test.Message, null, clock.UtcNow),
        };
        await settings.SetAsync(SourceWatchState.Key, state with { Sources = map }, ct);
        logger.LogInformation("Fuente {Source}: dominio cambiado a {Domain} (sugerido por la vigilancia)", sourceId, domain);
        Changed?.Invoke();
        return null;
    }

    private static string Bare(string host) => host.ToLowerInvariant().StartsWith("www.", StringComparison.Ordinal) ? host[4..].ToLowerInvariant() : host.ToLowerInvariant();

    private static bool SameHost(string a, string b) => Bare(a) == Bare(b);

    /// <summary>¿El dominio nuevo parece el mismo sitio? (mismo nombre con otra terminación, o el mismo principio).</summary>
    internal static bool IsLikelyMove(string oldHost, string newHost)
    {
        static string Stem(string host)
        {
            var parts = host.Split('.');
            return parts.Length >= 2 ? parts[^2] : host;
        }
        var a = Stem(Bare(oldHost));
        var b = Stem(Bare(newHost));
        if (a == b) return true;
        var common = 0;
        while (common < Math.Min(a.Length, b.Length) && a[common] == b[common]) common++;
        return common >= 5;
    }

    private int _disposed;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        await _stop.CancelAsync();
        if (_loop is not null)
        {
            try { await _loop; } catch (OperationCanceledException) { }
        }
        _stop.Dispose();
    }
}
