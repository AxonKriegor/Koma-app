using System.Net;
using Koma.Contracts.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Koma.Server;

/// <summary>
/// Servidor HTTP de Compartir (Kestrel mínimo, sin MVC ni archivos estáticos: todo lo atiende <see cref="ShareHandler"/>).
/// Escucha solo en las IP privadas del equipo y en 127.0.0.1, en el puerto elegido; nunca en 0.0.0.0. Vive en el proceso
/// del módulo (<c>Koma.exe --module server</c>): arranca con él si Compartir está encendido y se detiene al cerrarlo.
/// </summary>
public sealed class ShareServer(ShareSettingsService settings, ShareHandler handler, ILogger<ShareServer> logger) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private WebApplication? _app;

    public ShareRunState State { get; private set; }
    /// <summary>Por qué no arrancó (puerto ocupado, sin PIN…) o un aviso con el servidor en marcha.</summary>
    public string? Error { get; private set; }
    /// <summary>Direcciones para el móvil (http://192.168.x.x:puerto/), sin la del propio equipo.</summary>
    public IReadOnlyList<string> Urls { get; private set; } = [];
    /// <summary>Puerto real (con 0 en las pruebas, el que asignó el sistema).</summary>
    public int Port { get; private set; }

    public event Action? StateChanged;

    /// <summary>Al arrancar el módulo: arranca solo si el usuario lo dejó encendido.</summary>
    public async Task StartIfEnabledAsync()
    {
        if (!settings.Current.Enabled) return;
        try { await StartAsync(); }
        catch (Exception e) { logger.LogWarning(e, "Compartir: el servidor no arrancó al abrir el módulo"); }
    }

    /// <summary>
    /// Arranca (o reinicia con los ajustes actuales). Devuelve el error para mostrarlo, o null. Con
    /// <paramref name="addresses"/> (pruebas) escucha solo ahí y en un puerto efímero.
    /// </summary>
    public async Task<string?> StartAsync(IReadOnlyList<IPAddress>? addresses = null)
    {
        await _gate.WaitAsync();
        try
        {
            await StopCoreAsync();
            var s = settings.Current;
            if (!s.HasPin) return Fail("Configura primero un PIN o una contraseña.");
            var bind = addresses ?? ShareNetwork.BindAddresses(s.Address, ShareNetwork.PrivateAddresses());
            if (addresses is null && s.Address != "auto" && bind.Count == 1)
                return Fail($"La IP {s.Address} ya no es de este equipo. Elige otra red o «Automática».");
            Set(ShareRunState.Starting, null);

            var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
            {
                ApplicationName = "Koma.Share",
                ContentRootPath = AppContext.BaseDirectory,
            });
            builder.Services.AddLogging();
            builder.WebHost.UseKestrelCore();
            var port = addresses is null ? s.Port : 0;
            builder.WebHost.ConfigureKestrel(k =>
            {
                k.AddServerHeader = false;
                k.Limits.MaxRequestBodySize = 64 * 1024;
                k.Limits.MaxConcurrentConnections = 64;
                k.Limits.MaxRequestHeadersTotalSize = 32 * 1024;
                k.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(60);
                foreach (var ip in bind) k.Listen(ip, port);
            });
            var app = builder.Build();
            app.Run(handler.HandleAsync);
            try
            {
                await app.StartAsync();
            }
            catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or InvalidOperationException)
            {
                await app.DisposeAsync();
                logger.LogWarning(e, "Compartir: no se pudo abrir el puerto {Port}", s.Port);
                return Fail($"No se pudo abrir el puerto {s.Port}: ¿lo usa otro programa? Prueba con otro.");
            }
            _app = app;
            var actual = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses.ToList() ?? [];
            Port = actual.Select(a => Uri.TryCreate(a, UriKind.Absolute, out var u) ? u.Port : 0).FirstOrDefault(p => p > 0);
            if (Port == 0) Port = port;
            var machine = Environment.MachineName.ToLowerInvariant();
            var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "localhost", machine, machine + ".local" };
            foreach (var ip in bind) hosts.Add(ip.ToString().ToLowerInvariant());
            handler.AllowedHosts = hosts;
            Urls = bind.Where(ip => !IPAddress.IsLoopback(ip)).Select(ip => $"http://{ip}:{Port}/").ToList();
            logger.LogInformation("Compartir: servidor en marcha en {Urls} (y 127.0.0.1)", string.Join(", ", Urls));
            Set(ShareRunState.Running, Urls.Count == 0 ? "No se encontró ninguna red local: solo responde en este equipo (127.0.0.1)." : null);
            return null;
        }
        finally { _gate.Release(); }
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await StopCoreAsync();
            Set(ShareRunState.Stopped, null);
        }
        finally { _gate.Release(); }
    }

    private async Task StopCoreAsync()
    {
        if (_app is not { } app) return;
        _app = null;
        Urls = [];
        Port = 0;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await app.StopAsync(timeout.Token);
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
        {
            // Conexiones que no terminaron a tiempo: se cortan.
        }
        await app.DisposeAsync();
        logger.LogInformation("Compartir: servidor detenido");
    }

    private string Fail(string message)
    {
        Set(ShareRunState.Failed, message);
        return message;
    }

    private void Set(ShareRunState state, string? error)
    {
        State = state;
        Error = error;
        StateChanged?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        try { await StopAsync(); }
        catch (Exception e) { logger.LogDebug(e, "Compartir: al detener el servidor"); }
        _gate.Dispose();
    }
}
