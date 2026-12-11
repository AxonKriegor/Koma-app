using System.Diagnostics;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using Koma.Hosting;
using Koma.Hosting.Paths;
using Serilog;

namespace Koma.App.Setup;

/// <summary>
/// <c>Koma.exe --setup &lt;acción&gt; [valores] [&lt;acción&gt; …]</c>: los pasos del instalador. Koma.exe es una app de ventana,
/// así que no abre consola; las herramientas de Windows que hagan falta (netsh, PowerShell) se lanzan sin ventana
/// (<c>CreateNoWindow</c>), algo que Inno Setup no puede pedir. Las que necesitan administrador (certificado y cortafuegos)
/// las lanza el instalador con «runas» en una sola llamada, con un solo aviso de UAC.
/// </summary>
/// <remarks>
/// Acciones:
/// <list type="bullet">
/// <item><c>trust-cert &lt;Koma.cer&gt;</c> y <c>untrust-cert &lt;huella&gt;</c> (administrador): LocalMachine\TrustedPeople.</item>
/// <item><c>cert-trusted &lt;huella&gt;</c>: 0 si ya está, 1 si no (leer no pide administrador).</item>
/// <item><c>firewall-add &lt;puerto&gt; &lt;Koma.exe&gt;</c> y <c>firewall-remove</c> (administrador); <c>firewall-exists</c>: 0 o 1.</item>
/// <item><c>menu-add &lt;Koma-menu.msix&gt; &lt;carpeta&gt;</c>, <c>menu-remove</c>: el paquete del menú de Windows 11.</item>
/// <item><c>menu-servers-stop</c>: cierra los Koma.exe del menú que el Explorador dejó vivos.</item>
/// <item><c>restart-explorer</c>: reinicia el Explorador para que lea el menú nuevo.</item>
/// </list>
/// Devuelve 0 si todas salieron bien.
/// </remarks>
internal static class SetupCommands
{
    public const string FirewallRule = "Koma - Compartir (puerto 8790)";
    public const string MenuPackage = "Koma.MenuContextual";

    public static int Run(IReadOnlyList<string> args, AppPaths paths)
    {
        paths.EnsureCreated();
        KomaLogging.Configure(paths, "setup");
        try
        {
            if (args.Count == 0) return ExitCodes.BadArguments;
            var ok = true;
            for (var i = 0; i < args.Count; i++)
            {
                var action = args[i].ToLowerInvariant();
                try
                {
                    var done = action switch
                    {
                        "trust-cert" => TrustCertificate(Next(args, ref i)),
                        "untrust-cert" => UntrustCertificate(Next(args, ref i)),
                        "cert-trusted" => IsTrusted(Next(args, ref i)),
                        "firewall-add" => FirewallAdd(Next(args, ref i), Next(args, ref i)),
                        "firewall-remove" => Tool("netsh.exe", ["advfirewall", "firewall", "delete", "rule", "name=" + FirewallRule]),
                        "firewall-exists" => Tool("netsh.exe", ["advfirewall", "firewall", "show", "rule", "name=" + FirewallRule]),
                        "menu-add" => MenuAdd(Next(args, ref i), Next(args, ref i)),
                        "menu-remove" => PowerShell($"Get-AppxPackage -Name '{MenuPackage}' | Remove-AppxPackage -ErrorAction SilentlyContinue"),
                        "menu-servers-stop" => StopMenuServers(),
                        "restart-explorer" => RestartExplorer(),
                        _ => throw new ArgumentException($"Acción desconocida: «{action}»."),
                    };
                    Log.Information("Instalador: {Action} → {Result}", action, done ? "bien" : "no");
                    ok &= done;
                }
                catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception
                                              or System.Security.Cryptography.CryptographicException or InvalidOperationException)
                {
                    Log.Warning(e, "Instalador: {Action} falló", action);
                    ok = false;
                }
            }
            return ok ? ExitCodes.Ok : ExitCodes.Error;
        }
        finally
        {
            Log.CloseAndFlush();
        }
    }

    private static string Next(IReadOnlyList<string> args, ref int i) =>
        ++i < args.Count && args[i].Length > 0 ? args[i] : throw new ArgumentException($"Falta un valor después de «{args[i - 1]}».");

    private static bool TrustCertificate(string cerPath)
    {
        using var cert = X509CertificateLoader.LoadCertificateFromFile(cerPath);
        using var store = new X509Store(StoreName.TrustedPeople, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadWrite);
        store.Add(cert);
        return true;
    }

    private static bool UntrustCertificate(string thumbprint)
    {
        using var store = new X509Store(StoreName.TrustedPeople, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadWrite);
        foreach (var cert in store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false)) store.Remove(cert);
        return true;
    }

    private static bool IsTrusted(string thumbprint)
    {
        using var store = new X509Store(StoreName.TrustedPeople, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        return store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false).Count > 0;
    }

    private static bool FirewallAdd(string port, string program)
    {
        // Sin duplicados si se reinstala.
        Tool("netsh.exe", ["advfirewall", "firewall", "delete", "rule", "name=" + FirewallRule]);
        return Tool("netsh.exe", ["advfirewall", "firewall", "add", "rule", "name=" + FirewallRule, "dir=in", "action=allow", "protocol=TCP",
            "localport=" + port, "profile=private", "program=" + program, "enable=yes"]);
    }

    private static bool MenuAdd(string msix, string externalLocation) =>
        PowerShell($"Get-AppxPackage -Name '{MenuPackage}' | Remove-AppxPackage -ErrorAction SilentlyContinue; " +
                   $"Add-AppxPackage -Path {Quote(msix)} -ExternalLocation {Quote(externalLocation)} -ErrorAction Stop");

    private static bool StopMenuServers() =>
        PowerShell("Get-CimInstance Win32_Process -Filter \"Name = 'Koma.exe'\" | Where-Object { $_.CommandLine -like '*--menu-server*' } | " +
                   "ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }");

    private static bool RestartExplorer()
    {
        foreach (var p in Process.GetProcessesByName("explorer"))
        {
            using (p)
            {
                try { p.Kill(); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
        // Windows suele volver a abrirlo solo; si no, se abre aquí.
        Thread.Sleep(2000);
        if (Process.GetProcessesByName("explorer").Length == 0)
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")) { UseShellExecute = false })?.Dispose();
        return true;
    }

    private static bool PowerShell(string command) =>
        Tool(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", command]);

    /// <summary>Una herramienta de consola de Windows, sin ventana de consola. true si terminó con 0.</summary>
    private static bool Tool(string exe, IReadOnlyList<string> arguments)
    {
        var psi = new ProcessStartInfo(Path.IsPathRooted(exe) ? exe : Path.Combine(Environment.SystemDirectory, exe))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in arguments) psi.ArgumentList.Add(a);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"No se pudo abrir {exe}.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromMinutes(2)))
        {
            try { process.Kill(); }
            catch (InvalidOperationException) { }
            Log.Warning("Instalador: {Exe} no terminó a tiempo", Path.GetFileName(exe));
            return false;
        }
        if (process.ExitCode != 0)
            Log.Information("Instalador: {Exe} salió con {Code}: {Error}", Path.GetFileName(exe), process.ExitCode, (error.Result + output.Result).Trim());
        return process.ExitCode == 0;
    }

    private static string Quote(string text) => "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'";
}
