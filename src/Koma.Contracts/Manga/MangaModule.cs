namespace Koma.Contracts.Manga;

/// <summary>
/// Identidad del módulo Manga (<c>Koma.exe --module manga</c>, único escritor de <c>manga.db</c>) y nombres de sus
/// operaciones en las notificaciones de progreso (<see cref="ProgressNotification.Operation"/>).
/// </summary>
public static class MangaModule
{
    /// <summary>El mismo valor que <see cref="ModuleIds.Manga"/>: va en el pipe, en el mutex y en <c>--module</c>.</summary>
    public const string Id = ModuleIds.Manga;

    /// <summary>Módulo en la tabla <c>ExternalIds</c> de core.db (columna <c>Module</c>).</summary>
    public const string ExternalIdModule = "manga";

    /// <summary>Proveedor AniList en <c>ExternalIds</c> (el id también vive en manga.db, <c>Series.AniListId</c>).</summary>
    public const string AniListProvider = "anilist";
}

/// <summary>
/// Valores de <see cref="ProgressNotification.Operation"/> que manda el módulo Manga. Todas llegan por la notificación de
/// progreso (<see cref="RpcMethodNames.Progress"/>): la vista filtra por operación y, con <c>Key</c>, por fila.
/// </summary>
public static class MangaOperations
{
    /// <summary>
    /// Avance de una cola en marcha (como mucho unas 4 por segundo): <c>Key</c> = id de la cola, <c>Done</c>/<c>Total</c> =
    /// páginas del capítulo actual (o capítulos en un movimiento a Listas), <c>Message</c> = «Capítulo 012 · 1,2 MB/s».
    /// </summary>
    public const string Download = "descarga";

    /// <summary>Cambió la composición o el estado de las colas: volver a pedir <see cref="IMangaDownloadsService.GetQueuesAsync"/>.</summary>
    public const string QueuesChanged = "colas";

    /// <summary>Terminó una cola (bien o con problemas): <c>Key</c> = id de la cola, <c>Message</c> = resultado.</summary>
    public const string QueueFinished = "cola.fin";

    /// <summary>
    /// Las descargas empiezan o dejan de esperar: <c>Message</c> = motivo (poco espacio, horario, disco sin conexión) o
    /// null si ya no esperan. <c>Total</c> = 1 si la espera es por el horario («Descargar ahora de todos modos»).
    /// </summary>
    public const string Hold = "espera";

    /// <summary>Terminó un capítulo: <c>Key</c> = id de la serie (o null): refrescar la ficha y la tarjeta.</summary>
    public const string ChapterFinished = "capitulo";

    /// <summary>Cambió el índice de la biblioteca (el vigilante releyó carpetas): refrescar Mis series y Listas.</summary>
    public const string LibraryChanged = "biblioteca";

    /// <summary>
    /// Una carpeta de la biblioteca quedó sin conexión (<c>Done</c> = 0) o volvió (<c>Done</c> = 1): <c>Key</c> = la ruta.
    /// Su índice se conserva (D-11).
    /// </summary>
    public const string FolderAvailability = "biblioteca.carpeta";

    /// <summary>Relectura completa de la biblioteca: <c>Message</c> = resumen al terminar.</summary>
    public const string Scan = "escaneo";

    /// <summary>Consulta del catálogo de capítulos (D-10): <c>Key</c> = id de la serie, <c>Done</c> de <c>Total</c> series en lote.</summary>
    public const string Catalog = "catalogo";

    /// <summary>Búsqueda de novedades: <c>Done</c> de <c>Total</c> series; al terminar, <c>Message</c> = resumen.</summary>
    public const string News = "novedades";

    /// <summary>Metadatos de AniList/MangaDex en lote: <c>Done</c> de <c>Total</c>, <c>Message</c> = serie.</summary>
    public const string Metadata = "metadatos";

    /// <summary>Una fuente quedó bloqueada (verificación anti-bot, <c>Done</c> = 1) o se levantó el bloqueo (0): <c>Key</c> = fuente.</summary>
    public const string SourceBlock = "fuente.bloqueo";

    /// <summary>Se guardó por dónde va la lectura de un capítulo: <c>Key</c> = id de la serie (o null). Refrescar la ficha.</summary>
    public const string Reading = "lectura";

    /// <summary>Hay un aviso nuevo en la campana: <c>Message</c> = título.</summary>
    public const string Alert = "aviso";
}
