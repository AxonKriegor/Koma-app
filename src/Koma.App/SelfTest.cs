using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using Koma.Contracts;
using Koma.Hosting;
using Koma.Hosting.Supervision;
using Serilog;

namespace Koma.App;

/// <summary>
/// <c>Koma.exe --selftest [--data-dir …]</c>: prueba real del modelo de procesos, sin ventana. Arranca el supervisor,
/// lanza <c>--module echo</c>, hace ping, lo mata, comprueba que el supervisor lo reinicia y que el ping vuelve a
/// responder, y lo cierra. También arranca libvlc (y deja su índice de complementos, si falta: así lo lleva el
/// instalador). Escribe el resultado en <c>Logs\selftest.txt</c> y sale con 0 (todo bien) o 1.
/// </summary>
internal static class SelfTest
{
    public static int Run(AppPaths paths)
    {
        paths.EnsureCreated();
        KomaLogging.Configure(paths, "selftest");
        var report = new Report();
        report.Line($"Koma {KomaVersion.Current} · selftest del modelo de procesos · {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}");
        report.Line($"Exe: {Environment.ProcessPath} · pid {Environment.ProcessId} · datos: {paths.DataDirectory}");
        try
        {
            RunAsync(paths, report).GetAwaiter().GetResult();
            CheckVlc(report);
        }
        catch (Exception e)
        {
            report.Fail("Excepción", e.ToString());
        }
        report.Line(report.Ok ? "RESULTADO: OK" : "RESULTADO: FALLO");
        var file = Path.Combine(paths.LogsDirectory, "selftest.txt");
        File.WriteAllText(file, report.ToString(), new UTF8Encoding(true));
        Log.Information("Selftest {Result}: {File}", report.Ok ? "correcto" : "fallido", file);
        Log.CloseAndFlush();
        return report.Ok ? ExitCodes.Ok : ExitCodes.Error;
    }

    /// <summary>libvlc arranca; si se pudo escribir su índice de complementos, queda hecho.</summary>
    private static void CheckVlc(Report report)
    {
        var t = Stopwatch.StartNew();
        using (Koma.Player.Engine.VlcRuntime.Create("--quiet", "--no-stats")) { }
        report.Check("libvlc", true, $"{t.ElapsedMilliseconds} ms");
        report.Line($"  índice de complementos: {(File.Exists(Koma.Player.Engine.VlcRuntime.CacheFile) ? "sí" : "no")} ({Koma.Player.Engine.VlcRuntime.CacheFile})");
    }

    private static async Task RunAsync(AppPaths paths, Report report)
    {
        var loggerFactory = KomaLogging.CreateLoggerFactory();
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("No se sabe la ruta del exe.");
        using var job = new JobObject();
        var launcher = new ProcessModuleLauncher(exe, paths.DataDirectory, job, loggerFactory.CreateLogger("Koma.Supervisor"));
        var supervisor = new Supervisor(launcher, new PipeModuleConnector("selftest"), new SupervisorOptions(),
            loggerFactory.CreateLogger("Koma.Supervisor"));
        var restarted = new TaskCompletionSource<ModuleEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var crashed = new TaskCompletionSource<ModuleEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = Stopwatch.StartNew();
        supervisor.ModuleEvent += (_, e) =>
        {
            report.Line($"  evento +{clock.ElapsedMilliseconds} ms: {e.Kind} {e.ModuleId} pid={e.ProcessId} código={e.ExitCode} " +
                        $"intento={e.Attempt} espera={e.Delay?.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture)} s {e.Reason}");
            if (e.Kind == ModuleEventKind.Crashed) crashed.TrySetResult(e);
            if (e.Kind == ModuleEventKind.Restarted) restarted.TrySetResult(e);
        };
        supervisor.Register(ModulePolicy.Default(ModuleIds.Echo));

        int firstPid;
        int secondPid;
        try
        {
            // 1. Arranque bajo demanda y ping.
            var t = Stopwatch.StartNew();
            var client = await supervisor.GetClientAsync(ModuleIds.Echo).WaitAsync(TimeSpan.FromSeconds(30));
            firstPid = client.ServerProcessId;
            report.Check("Arranque de --module echo", firstPid > 0 && firstPid != Environment.ProcessId, $"pid {firstPid}, {t.ElapsedMilliseconds} ms");

            var ping = await client.Module.PingAsync().WaitAsync(TimeSpan.FromSeconds(5));
            report.Check("Ping", ping.ModuleId == ModuleIds.Echo && ping.ProcessId == firstPid, $"{ping.ModuleId} pid {ping.ProcessId}");

            var status = await client.Module.GetStatusAsync().WaitAsync(TimeSpan.FromSeconds(5));
            report.Check("Estado y versión del contrato", status.ContractVersion == ContractInfo.Version,
                $"contrato {status.ContractVersion}, versión {status.AppVersion}, {status.Activity}, {status.Connections} cliente(s)");

            using (var p = Process.GetProcessById(firstPid))
                report.Check("Dentro del Job Object (KILL_ON_JOB_CLOSE)", job.Contains(p), "");

            // 2. Ida y vuelta y notificaciones de progreso.
            var echo = client.GetService<IEchoService>();
            var text = await echo.EchoAsync("hola, Koma").WaitAsync(TimeSpan.FromSeconds(5));
            report.Check("Eco", text == "hola, Koma", text);
            var received = 0;
            var allProgress = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Progress += (_, n) =>
            {
                if (Interlocked.Increment(ref received) == 5) allProgress.TrySetResult();
            };
            var counted = await echo.CountAsync(5, 20).WaitAsync(TimeSpan.FromSeconds(10));
            await Task.WhenAny(allProgress.Task, Task.Delay(3000));
            report.Check("Notificaciones de progreso", counted == 5 && received == 5, $"{received} de 5");

            // 3. Caída: se mata el proceso y el supervisor tiene que reiniciarlo.
            t.Restart();
            report.Check("Matar el proceso del eco", supervisor.Kill(ModuleIds.Echo), $"pid {firstPid}");
            await crashed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var again = await restarted.Task.WaitAsync(TimeSpan.FromSeconds(45));
            report.Check("Reinicio automático", again.ProcessId is { } np && np != firstPid,
                $"pid nuevo {again.ProcessId}, espera {again.Delay?.TotalSeconds:0.#} s, {t.ElapsedMilliseconds} ms desde la caída");

            var client2 = await supervisor.GetClientAsync(ModuleIds.Echo).WaitAsync(TimeSpan.FromSeconds(10));
            secondPid = client2.ServerProcessId;
            var ping2 = await client2.Module.PingAsync().WaitAsync(TimeSpan.FromSeconds(5));
            report.Check("El ping vuelve a responder", ping2.ProcessId == secondPid && secondPid != firstPid, $"pid {ping2.ProcessId}");
            report.Check("El proceso anterior ya no existe", !IsAlive(firstPid), $"pid {firstPid}");

            var snapshot = supervisor.GetSnapshot(ModuleIds.Echo);
            report.Check("Métricas para Procesos", snapshot.MemoryBytes > 0,
                $"{snapshot.State}, memoria {snapshot.MemoryBytes / (1024 * 1024)} MB, reinicios {snapshot.Restarts}, prioridad {snapshot.Priority}");
        }
        finally
        {
            // 4. Cierre ordenado: ShutdownAsync y espera a que salga.
            await supervisor.DisposeAsync();
        }
        await Task.Delay(300);
        report.Check("Cierre ordenado del módulo", !IsAlive(secondPid), $"pid {secondPid}");
        loggerFactory.Dispose();
    }

    private static bool IsAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private sealed class Report
    {
        private readonly StringBuilder _text = new();
        private readonly Lock _lock = new();

        public bool Ok { get; private set; } = true;

        public void Line(string line)
        {
            lock (_lock) _text.AppendLine(line);
        }

        public void Check(string name, bool ok, string detail)
        {
            if (!ok) Ok = false;
            Line($"[{(ok ? "OK" : "FALLO")}] {name}{(detail.Length > 0 ? ": " + detail : "")}");
            if (ok) Log.Information("Selftest: {Name} correcto ({Detail})", name, detail);
            else Log.Error("Selftest: {Name} FALLÓ ({Detail})", name, detail);
        }

        public void Fail(string name, string detail) => Check(name, false, detail);

        public override string ToString()
        {
            lock (_lock) return _text.ToString();
        }
    }
}
