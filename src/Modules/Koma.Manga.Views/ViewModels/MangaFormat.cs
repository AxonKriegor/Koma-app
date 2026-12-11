using System.Globalization;
using Koma.Contracts.Manga;

namespace Koma.Manga.Views.ViewModels;

/// <summary>Textos comunes de las pantallas de Manga.</summary>
public static class MangaFormat
{
    private static readonly CultureInfo Es = CultureInfo.GetCultureInfo("es-ES");

    public static string Plural(int count, string one, string many) => $"{count.ToString("N0", Es)} {(count == 1 ? one : many)}";

    public static string Size(long bytes) => bytes switch
    {
        >= 1L << 40 => (bytes / (double)(1L << 40)).ToString("0.0", Es) + " TB",
        >= 1L << 30 => (bytes / (double)(1L << 30)).ToString("0.0", Es) + " GB",
        >= 1L << 20 => (bytes / (double)(1L << 20)).ToString("0", Es) + " MB",
        _ => (bytes / 1024.0).ToString("0", Es) + " KB",
    };

    public static string Speed(long bytesPerSecond) => bytesPerSecond >= 1 << 20
        ? (bytesPerSecond / (double)(1 << 20)).ToString("0.0", Es) + " MB/s"
        : (bytesPerSecond / 1024.0).ToString("0", Es) + " KB/s";

    public static string Number(int value) => value.ToString("N0", Es);

    public static string Date(DateTime? value) => value is { } d ? d.ToString("d MMM yyyy, HH:mm", Es) : "nunca";

    public static string ShortDate(DateTime value) => value.ToString("d MMM", Es);

    public static string DayName(DateOnly date) => Es.TextInfo.ToTitleCase(date.ToString("ddd", Es).TrimEnd('.'));

    public static string Ago(DateTime? value, DateTime now)
    {
        if (value is not { } t) return "nunca";
        var span = now - t;
        return span.TotalMinutes < 1 ? "ahora" : span.TotalHours < 1 ? $"hace {(int)span.TotalMinutes} min"
            : span.TotalDays < 1 ? $"hace {(int)span.TotalHours} h" : span.TotalDays < 7 ? $"hace {(int)span.TotalDays} d" : Date(t);
    }

    public static string Kind(MangaKind kind) => kind switch
    {
        MangaKind.Manga => "Manga", MangaKind.Manhwa => "Manhwa", MangaKind.Manhua => "Manhua", MangaKind.Novel => "Novela",
        MangaKind.OneShot => "One shot", MangaKind.Doujinshi => "Doujinshi", MangaKind.Other => "Otro", _ => "",
    };

    public static string Publication(MangaPublication status) => status switch
    {
        MangaPublication.Ongoing => "En publicación", MangaPublication.Finished => "Finalizada", MangaPublication.Paused => "En pausa",
        MangaPublication.Cancelled => "Cancelada", _ => "",
    };

    public static string ReadStatus(MangaReadStatus status) => status switch
    {
        MangaReadStatus.Reading => "Leyendo", MangaReadStatus.Planned => "Pendiente", MangaReadStatus.OnHold => "En pausa",
        MangaReadStatus.Dropped => "Abandonada", MangaReadStatus.Completed => "Completada", _ => "Sin estado",
    };

    /// <summary>Color de la etiqueta (los de <c>KindToBrush</c> de Koma.UI).</summary>
    public static string ReadStatusKind(MangaReadStatus status) => status switch
    {
        MangaReadStatus.Reading => "accent", MangaReadStatus.Completed => "good", MangaReadStatus.OnHold => "warn",
        MangaReadStatus.Dropped => "bad", MangaReadStatus.Planned => "info", _ => "mute",
    };

    /// <summary>Nombre de los cinco estados del catálogo (D-10).</summary>
    public static string CatalogState(CatalogChapterState state) => state switch
    {
        CatalogChapterState.Read => "Leído", CatalogChapterState.OnDisk => "En disco", CatalogChapterState.Available => "Disponible en la fuente",
        CatalogChapterState.PublishedNotAvailable => "Publicado, no disponible", _ => "Hueco",
    };

    public static string QueueState(MangaQueueState state, bool disk) => state switch
    {
        MangaQueueState.Running => disk ? "En marcha" : "Descargando", MangaQueueState.Waiting => "En espera", MangaQueueState.Paused => "En pausa",
        MangaQueueState.Done => "Terminada", MangaQueueState.Failed => "Con problemas", _ => "Detenida",
    };

    public static string QueueStateKind(MangaQueueState state) => state switch
    {
        MangaQueueState.Running => "accent", MangaQueueState.Waiting => "info", MangaQueueState.Paused => "warn",
        MangaQueueState.Done => "good", MangaQueueState.Failed => "bad", _ => "mute",
    };

    public static string DownloadStatus(MangaDownloadStatus status) => status switch
    {
        MangaDownloadStatus.Analyzing => "Analizando", MangaDownloadStatus.Downloading => "Descargando", MangaDownloadStatus.Completed => "Completada",
        MangaDownloadStatus.Partial => "Parcial", MangaDownloadStatus.Failed => "Fallida", _ => "Cancelada",
    };

    public static string DownloadStatusKind(MangaDownloadStatus status) => status switch
    {
        MangaDownloadStatus.Completed => "good", MangaDownloadStatus.Partial => "warn", MangaDownloadStatus.Failed => "bad",
        MangaDownloadStatus.Downloading or MangaDownloadStatus.Analyzing => "info", _ => "mute",
    };

    /// <summary>«3 ya en disco, 2 ya en cola, 1 por las reglas».</summary>
    public static string Skipped(MangaEnqueueResult r)
    {
        var parts = new List<string>();
        if (r.AlreadyDownloaded > 0) parts.Add($"{r.AlreadyDownloaded} ya en disco");
        if (r.AlreadyQueued > 0) parts.Add($"{r.AlreadyQueued} ya en cola");
        if (r.SkippedByRules > 0) parts.Add($"{r.SkippedByRules} por las reglas de la serie");
        return parts.Count == 0 ? "nada que añadir" : string.Join(", ", parts);
    }

    // ===================== Números de capítulo =====================

    /// <summary>Número de capítulo como valor («012» → 12, «10,5» → 10.5), o null si no es un número.</summary>
    public static decimal? ChapterValue(string? number)
    {
        if (string.IsNullOrWhiteSpace(number)) return null;
        var text = number.Trim().Replace(',', '.');
        return decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    /// <summary>Un número para mostrar y para <c>--reader</c>: sin ceros sobrantes («12», «10.5»).</summary>
    public static string ChapterText(decimal value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>Lee un número escrito por el usuario (acepta coma o punto).</summary>
    public static bool TryParseChapter(string? text, out decimal value)
    {
        value = 0;
        if (ChapterValue(text) is not { } v) return false;
        value = v;
        return true;
    }
}
