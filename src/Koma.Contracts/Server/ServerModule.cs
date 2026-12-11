namespace Koma.Contracts.Server;

/// <summary>Identidad del módulo Compartir (<c>Koma.exe --module server</c>) y sus valores fijos.</summary>
public static class ServerModule
{
    /// <summary>El mismo valor que <see cref="ModuleIds.Server"/>: va en el pipe, en el mutex y en <c>--module</c>.</summary>
    public const string Id = ModuleIds.Server;

    /// <summary>Puerto por defecto.</summary>
    public const int DefaultPort = 8790;
}

/// <summary>
/// Valores de <see cref="ProgressNotification.Operation"/> que manda el módulo Compartir (todas por
/// <see cref="RpcMethodNames.Progress"/>).
/// </summary>
public static class ServerOperations
{
    /// <summary>Cambió el estado del servidor: volver a pedir <see cref="IShareService.GetShareStatusAsync"/>. <c>Message</c> = error o aviso.</summary>
    public const string State = "compartir.estado";

    /// <summary>Se conectó un dispositivo nuevo: volver a pedir <see cref="IShareService.GetDevicesAsync"/>.</summary>
    public const string Devices = "compartir.dispositivos";

    /// <summary>Avance de una exportación a EPUB: <c>Key</c> = id de la serie, <c>Done</c> de <c>Total</c> capítulos, <c>Message</c> = capítulo.</summary>
    public const string Epub = "compartir.epub";

    /// <summary>Importación o exportación del progreso: <c>Message</c> = resumen al terminar.</summary>
    public const string Progress = "compartir.progreso";
}
