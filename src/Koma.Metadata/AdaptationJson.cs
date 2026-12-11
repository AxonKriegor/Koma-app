using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Koma.Core;
using Koma.Core.Naming;

namespace Koma.Metadata;

/// <summary>Tramos de un anime tal como se exportan o importan.</summary>
public sealed record AdaptationFile(string? Anime, int? AniListId, IReadOnlyList<AdaptationRange> Ranges, int Version = AdaptationJson.CurrentVersion);

/// <summary>
/// Formato JSON versionado de los tramos, para reutilizarlos o compartirlos:
/// <code>{ "version": 1, "anime": "Kaze no Tsurugi", "anilistId": 101922,
///   "ranges": [ { "entry": "T1", "from": 1, "to": 38, "origin": "manual" } ] }</code>
/// Al importar se acepta también el formato de la demo (sin «version», con «anilist») y números como texto
/// («105.5»); los tramos importados quedan con origen «importado».
/// </summary>
public static class AdaptationJson
{
    public const int CurrentVersion = 1;
    public const int MaxRanges = 500;
    public const int MaxEntryLength = 100;
    /// <summary>Tamaño máximo del archivo que se importa.</summary>
    public const int MaxBytes = 1 << 20;

    public static string Export(AdaptationFile file)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteNumber("version", CurrentVersion);
            if (file.Anime is null) w.WriteNull("anime"); else w.WriteString("anime", file.Anime);
            if (file.AniListId is { } id) w.WriteNumber("anilistId", id); else w.WriteNull("anilistId");
            w.WriteStartArray("ranges");
            foreach (var r in file.Ranges)
            {
                w.WriteStartObject();
                w.WriteString("entry", r.Entry);
                w.WriteNumber("from", Normalized(r.From));
                w.WriteNumber("to", Normalized(r.To));
                w.WriteString("origin", r.Origin);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>Lee un archivo de tramos. Lanza <see cref="ValidationException"/> con un mensaje para el usuario si no sirve.</summary>
    public static AdaptationFile Import(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) throw Invalid("El archivo está vacío.");
        if (Encoding.UTF8.GetByteCount(json) > MaxBytes) throw Invalid("El archivo es demasiado grande para ser un archivo de tramos.");
        if (JsonRead.Parse(json.TrimStart('﻿')) is not JsonObject root) throw Invalid("El archivo no tiene el formato de tramos.");

        var version = root["version"] is null ? CurrentVersion : root.Int("version") ?? throw Invalid("La versión del archivo no es válida.");
        if (version < 1) throw Invalid("La versión del archivo no es válida.");
        if (version > CurrentVersion) throw Invalid($"El archivo es de una versión más nueva de Koma (versión {version}).");

        if (root["ranges"] is not JsonArray list) throw Invalid("El archivo no tiene la lista de tramos («ranges»).");
        if (list.Count > MaxRanges) throw Invalid($"El archivo tiene demasiados tramos (máximo {MaxRanges}).");

        var ranges = new List<AdaptationRange>(list.Count);
        for (var i = 0; i < list.Count; i++)
        {
            var item = list[i];
            var where = $"Tramo {i + 1}";
            var entry = item.Str("entry") ?? throw Invalid($"{where}: falta la entrada del anime («entry»).");
            if (entry.Length > MaxEntryLength || entry.Any(char.IsControl)) throw Invalid($"{where}: la entrada no es válida.");
            if (!ChapterRange.TryParse(item.Str("from"), item.Str("to"), out var range, out var error)) throw Invalid($"{where} («{entry}»): {error}");
            ranges.Add(new AdaptationRange(entry, range.From, range.To, AdaptationRange.Imported));
        }

        var anime = MetadataText.Clean(root.Str("anime"), 300);
        var aniList = root.Int("anilistId") ?? root.Int("anilist");
        return new AdaptationFile(anime, aniList is > 0 ? aniList : null, ranges, version);
    }

    /// <summary>Como <see cref="Import"/>, sin excepción: null y el mensaje si no sirve.</summary>
    public static AdaptationFile? TryImport(string json, out string? error)
    {
        try
        {
            error = null;
            return Import(json);
        }
        catch (ValidationException e)
        {
            error = e.Message;
            return null;
        }
    }

    private static ValidationException Invalid(string message) => new(message);

    /// <summary>«38», no «38.0»: el número con la forma normalizada de <see cref="ChapterNumber.Text"/>.</summary>
    private static decimal Normalized(ChapterNumber n) => decimal.Parse(n.Text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
}
