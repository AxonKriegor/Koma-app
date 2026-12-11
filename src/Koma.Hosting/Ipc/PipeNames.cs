using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Koma.Hosting.Ipc;

/// <summary>
/// Nombres y permisos de los pipes de Koma: <c>\\.\pipe\Koma.&lt;SID&gt;.&lt;módulo&gt;</c>. El SID hace que dos usuarios
/// del mismo equipo no se crucen, y la ACL deja entrar solo al usuario actual (nadie de la red).
/// </summary>
public static class PipeNames
{
    private static readonly Lazy<SecurityIdentifier> UserSid = new(() =>
        WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("No se pudo leer el SID del usuario actual."));

    // Dueño del pipe: el dueño por omisión del token, que es lo que compara el cliente con PipeOptions.CurrentUserOnly.
    // Suele ser el usuario; con Koma «como administrador» (o en un servidor de compilación, que corre elevado) es el
    // grupo Administradores, y si el pipe llevara al usuario como dueño el cliente lo rechazaría.
    private static readonly Lazy<SecurityIdentifier> OwnerSid = new(() =>
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.Owner ?? UserSid.Value;
    });

    public static string CurrentUserSid => UserSid.Value.Value;

    /// <summary>El dueño que llevan los pipes de Koma (ver <see cref="CurrentUserOnly"/>).</summary>
    public static SecurityIdentifier PipeOwner => OwnerSid.Value;

    public static string ForModule(string moduleId) => $"Koma.{CurrentUserSid}.{moduleId}";

    /// <summary>Pipe del shell para reenviar argumentos de una segunda instancia.</summary>
    public static string Shell => $"Koma.{CurrentUserSid}.shell";

    /// <summary>Control total para el usuario actual; denegado a los accesos por red.</summary>
    public static PipeSecurity CurrentUserOnly()
    {
        var security = new PipeSecurity();
        security.SetOwner(OwnerSid.Value);
        security.AddAccessRule(new PipeAccessRule(UserSid.Value, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        return security;
    }

    /// <summary>Una instancia más del servidor de un pipe con la ACL de <see cref="CurrentUserOnly"/>.</summary>
    public static NamedPipeServerStream CreateServer(string pipeName, PipeDirection direction = PipeDirection.InOut) =>
        NamedPipeServerStreamAcl.Create(pipeName, direction, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, inBufferSize: 0, outBufferSize: 0, CurrentUserOnly());

    /// <summary>
    /// Cliente que además comprueba que el servidor sea del usuario actual (<see cref="PipeOptions.CurrentUserOnly"/>):
    /// otro usuario no puede hacerse pasar por un módulo.
    /// </summary>
    public static NamedPipeClientStream CreateClient(string pipeName, PipeDirection direction = PipeDirection.InOut) =>
        new(".", pipeName, direction, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
}
