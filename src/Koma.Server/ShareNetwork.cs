using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Koma.Server;

/// <summary>Una IP privada del equipo y el nombre de su adaptador («Wi-Fi», «Ethernet»…).</summary>
public sealed record ShareInterface(string Name, IPAddress Address)
{
    public override string ToString() => $"{Address} · {Name}";
}

/// <summary>
/// Direcciones de la red local. El servidor solo escucha en IP privadas del equipo (nunca en 0.0.0.0) y solo atiende a
/// clientes de la red local: si alguien abre el puerto en el router, las peticiones desde Internet se rechazan igual.
/// </summary>
public static class ShareNetwork
{
    /// <summary>10.0.0.0/8, 172.16.0.0/12 y 192.168.0.0/16 (las de una red doméstica).</summary>
    public static bool IsPrivate(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168);
    }

    /// <summary>
    /// Cliente aceptado: el propio equipo, la red privada, el enlace local (169.254.x.x, fe80::) o IPv6 de la red local
    /// (fc00::/7). Cualquier dirección pública se rechaza.
    /// </summary>
    public static bool IsAllowedClient(IPAddress? ip)
    {
        if (ip is null) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip) || IsPrivate(ip)) return true;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 169 && b[1] == 254;
        }
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            return ip.IsIPv6LinkLocal || (ip.GetAddressBytes()[0] & 0xFE) == 0xFC;
        return false;
    }

    /// <summary>IP privadas (IPv4) de los adaptadores conectados, sin los virtuales de bucle ni los túneles.</summary>
    public static IReadOnlyList<ShareInterface> PrivateAddresses()
    {
        var list = new List<ShareInterface>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up
                    || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;
                foreach (var a in nic.GetIPProperties().UnicastAddresses)
                {
                    if (IsPrivate(a.Address) && !list.Any(x => x.Address.Equals(a.Address)))
                        list.Add(new ShareInterface(nic.Name, a.Address));
                }
            }
        }
        catch (NetworkInformationException)
        {
            // Sin información de red: no hay IP que ofrecer (solo el propio equipo).
        }
        // Primero las de 192.168 (lo normal en casa), después el resto.
        return list.OrderByDescending(x => x.Address.GetAddressBytes()[0] == 192).ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>
    /// Redes conectadas que Windows tiene como «Públicas» (lista de redes de Windows, NetworkListManager): en ellas el
    /// cortafuegos no deja entrar al móvil aunque se permita la app en las privadas. Vacía si no se puede saber.
    /// </summary>
    public static IReadOnlyList<string> PublicNetworks()
    {
        var result = new List<string>();
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B"));
            if (type is null || Activator.CreateInstance(type) is not { } instance) return result;
            dynamic manager = instance;
            foreach (dynamic network in manager.GetNetworks(1)) // 1: conectadas
                if ((int)network.GetCategory() == 0) result.Add((string)network.GetName()); // 0: pública
        }
        catch (Exception)
        {
            // Sin acceso a la lista de redes (COM no disponible): no se avisa.
        }
        return result;
    }

    /// <summary>
    /// Direcciones donde escucha el servidor según el ajuste: «auto» = todas las privadas; una IP concreta solo si sigue
    /// siendo del equipo. Siempre también 127.0.0.1 (el propio equipo).
    /// </summary>
    public static IReadOnlyList<IPAddress> BindAddresses(string setting, IReadOnlyList<ShareInterface> available)
    {
        var result = new List<IPAddress>();
        if (setting == "auto") result.AddRange(available.Select(a => a.Address));
        else if (IPAddress.TryParse(setting, out var ip) && IsPrivate(ip) && available.Any(a => a.Address.Equals(ip))) result.Add(ip);
        result.Add(IPAddress.Loopback);
        return result;
    }
}
