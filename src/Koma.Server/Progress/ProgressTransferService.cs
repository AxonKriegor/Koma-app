using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Koma.Core;
using Koma.Core.Naming;
using Koma.Core.Text;
using Koma.Server.Library;

namespace Koma.Server.Progress;

/// <summary>Lectura de un capítulo en un archivo de progreso (propio o de una copia .tachibk).</summary>
/// <param name="Source">Fuente (zonatmo, mangadex…) en los propios; «tachibk:{id}» en las copias .tachibk.</param>
/// <param name="Url">Página de la serie en su fuente (solo en los propios: con ella se reconoce la serie sin dudas).</param>
/// <param name="Chapter">Número de capítulo («12», «109.5»).</param>
/// <param name="Page">Página donde se dejó (desde 1), si se dejó a medias.</param>
public sealed record ProgressEntry(string Series, string? Source, string? Url, string Chapter, int? Page, int? Pages, bool Read, DateTime? ViewedAt, DateTime? UpdatedAt);

/// <param name="Entries">Capítulos leídos en el archivo.</param>
/// <param name="ChaptersUpdated">Capítulos del disco cuya lectura cambió.</param>
/// <param name="UnmatchedSeries">Series del archivo que no están en la biblioteca (las primeras).</param>
/// <param name="UnmatchedChapters">Capítulos de series reconocidas que no están en el disco.</param>
public sealed record ProgressImportResult(int Entries, int SeriesMatched, int ChaptersUpdated, int AlreadyUpToDate, IReadOnlyList<string> UnmatchedSeries, int UnmatchedChapters);

/// <summary>
/// Exportar e importar el progreso de lectura: un JSON o CSV propio (serie, capítulo, leído, página y fechas) y la copia
/// de seguridad .tachibk. Al importar, cada capítulo se reconoce por serie (URL de la fuente o
/// título, también los alternativos) y número, y solo se avanza: nunca se borra lo leído ni se vuelve atrás una lectura
/// más reciente. Se leen y se escriben las lecturas por <see cref="IShareLibrary"/> (el módulo Manga es quien guarda).
/// </summary>
public sealed class ProgressTransferService(IShareLibrary library, IClock clock)
{
    public const string JsonFormat = "koma-progress";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private static readonly string[] CsvHeader = ["serie", "fuente", "url", "capitulo", "leido", "pagina", "paginas", "ultima_lectura", "actualizado"];

    // ===================================================================== exportar

    /// <summary>Todas las lecturas guardadas de capítulos de series (las marcas a mano también).</summary>
    public async Task<IReadOnlyList<ProgressEntry>> CollectAsync(CancellationToken ct = default)
    {
        var rows = await library.ReadingsAsync(null, ct);
        return rows.Where(r => r.Page is not null || r.Finished)
            .Select(r => new ProgressEntry(r.SeriesTitle, r.SourceId, r.Url, r.Number,
                r.Finished && (r.Page is not { } p || r.Pages is not { } n || p >= n) ? null : r.Page, r.Pages, r.Finished, r.ViewedAt, r.UpdatedAt))
            .OrderBy(e => e.Series, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(e => ChapterNumber.TryParse(e.Chapter, out var n) ? n.SortKey : double.MaxValue).ThenBy(e => e.Chapter)
            .ToList();
    }

    /// <summary>Guarda el progreso en <paramref name="file"/> (.csv o .json según la extensión). Devuelve los capítulos.</summary>
    public async Task<int> ExportAsync(string file, CancellationToken ct = default)
    {
        var entries = await CollectAsync(ct);
        var bytes = Path.GetExtension(file).Equals(".csv", StringComparison.OrdinalIgnoreCase)
            ? Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(ToCsv(entries))).ToArray()
            : ToJson(entries, clock.UtcNow);
        var dir = Path.GetDirectoryName(Path.GetFullPath(file));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = file + ".part";
        await File.WriteAllBytesAsync(tmp, bytes, ct);
        File.Move(tmp, file, overwrite: true);
        return entries.Count;
    }

    public static byte[] ToJson(IReadOnlyList<ProgressEntry> entries, DateTime exportedAt) =>
        JsonSerializer.SerializeToUtf8Bytes(new ProgressFile(JsonFormat, 1, exportedAt, entries), Json);

    private sealed record ProgressFile(string Format, int Version, DateTime ExportedAt, IReadOnlyList<ProgressEntry> Entries);

    /// <summary>CSV con «;» (Excel en español lo abre en columnas) y fechas ISO 8601 en UTC.</summary>
    public static string ToCsv(IEnumerable<ProgressEntry> entries)
    {
        var sb = new StringBuilder();
        sb.Append(string.Join(';', CsvHeader)).Append("\r\n");
        foreach (var e in entries)
        {
            string?[] fields =
            [
                e.Series, e.Source, e.Url, e.Chapter, e.Read ? "sí" : "no", e.Page?.ToString(CultureInfo.InvariantCulture), e.Pages?.ToString(CultureInfo.InvariantCulture),
                Iso(e.ViewedAt), Iso(e.UpdatedAt),
            ];
            sb.Append(string.Join(';', fields.Select(Quote))).Append("\r\n");
        }
        return sb.ToString();
    }

    private static string? Iso(DateTime? d) => d is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) : null;

    private static string Quote(string? s) => s is null ? "" : s.IndexOfAny([';', '"', '\r', '\n']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

    // ===================================================================== importar

    /// <summary>Lee un archivo de progreso: .tachibk/.proto.gz, .csv o .json propios.</summary>
    public static IReadOnlyList<ProgressEntry> Read(string file)
    {
        var info = new FileInfo(file);
        if (!info.Exists) throw new FileNotFoundException("No se encontró el archivo de progreso.", file);
        if (info.Length > 256L * 1024 * 1024) throw new InvalidDataException("El archivo de progreso es demasiado grande.");
        var bytes = File.ReadAllBytes(file);
        var ext = Path.GetExtension(file).ToLowerInvariant();
        if (ext is ".tachibk" or ".gz" or ".proto" || (bytes.Length > 2 && bytes[0] == 0x1F && bytes[1] == 0x8B)) return TachibkBackup.Parse(bytes);
        if (ext == ".csv") return ParseCsv(Encoding.UTF8.GetString(bytes));
        return ParseJson(bytes);
    }

    public static IReadOnlyList<ProgressEntry> ParseJson(byte[] json)
    {
        ProgressFile? file;
        try { file = JsonSerializer.Deserialize<ProgressFile>(json, Json); }
        catch (JsonException e) { throw new InvalidDataException("El archivo no es un progreso de Koma (JSON no válido).", e); }
        if (file is null || file.Format is not JsonFormat || file.Entries is null)
            throw new InvalidDataException("El archivo no es un progreso exportado compatible.");
        return file.Entries.Where(e => !string.IsNullOrWhiteSpace(e.Series) && !string.IsNullOrWhiteSpace(e.Chapter)).ToList();
    }

    public static IReadOnlyList<ProgressEntry> ParseCsv(string text)
    {
        var rows = CsvRows(text.TrimStart('﻿')).ToList();
        if (rows.Count == 0 || !rows[0].Take(CsvHeader.Length).SequenceEqual(CsvHeader, StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("El CSV no tiene las columnas de un progreso exportado por Koma.");
        var result = new List<ProgressEntry>();
        foreach (var r in rows.Skip(1))
        {
            if (r.Count < CsvHeader.Length || string.IsNullOrWhiteSpace(r[0]) || string.IsNullOrWhiteSpace(r[3])) continue;
            static int? Int(string s) => int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : null;
            static DateTime? Date(string s) => DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? d : null;
            var read = r[4].Trim().ToLowerInvariant() is "sí" or "si" or "1" or "true" or "yes";
            result.Add(new ProgressEntry(r[0], Empty(r[1]), Empty(r[2]), r[3].Trim(), Int(r[5]), Int(r[6]), read, Date(r[7]), Date(r[8])));
        }
        return result;
    }

    private static string? Empty(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static IEnumerable<List<string>> CsvRows(string text)
    {
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else field.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ';')
            {
                row.Add(field.ToString());
                field.Clear();
            }
            else if (c is '\n' or '\r')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                row.Add(field.ToString());
                field.Clear();
                if (row.Count > 1 || row[0].Length > 0) yield return row;
                row = [];
            }
            else field.Append(c);
        }
        if (field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString());
            yield return row;
        }
    }

    /// <summary>Importa un archivo (ver <see cref="Read"/>) y aplica su progreso a la biblioteca.</summary>
    public async Task<ProgressImportResult> ImportAsync(string file, CancellationToken ct = default) =>
        await ApplyAsync(await Task.Run(() => Read(file), ct), ct);

    /// <summary>Lectura de un capítulo mientras se decide qué cambia (como la fila de ReadingPositions del original).</summary>
    private sealed class Row
    {
        public int Page;
        public int Pages;
        public bool Finished;
        public DateTime? ViewedAt;
        public DateTime UpdatedAt;

        public (int, int, bool, DateTime?) Snapshot => (Page, Pages, Finished, ViewedAt);
    }

    /// <summary>
    /// Aplica las lecturas a los capítulos del disco que coinciden por serie y número (todas las copias de ese número).
    /// «Leído» marca el capítulo como terminado; una página a medias solo se aplica si es más reciente que lo guardado y
    /// el capítulo no estaba terminado. La fecha de lectura más reciente se conserva (decide el «último leído»).
    /// </summary>
    public async Task<ProgressImportResult> ApplyAsync(IReadOnlyList<ProgressEntry> entries, CancellationToken ct = default)
    {
        var series = await library.SeriesKeysAsync(ct);
        var byUrl = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var byTitle = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var s in series)
        {
            if (!string.IsNullOrEmpty(s.Url)) byUrl.TryAdd(s.SourceId + "|" + s.Url, s.Id);
            foreach (var t in s.AltTitles.Prepend(s.Title))
            {
                var key = TitleNormalizer.Normalize(t);
                if (key.Length > 0) byTitle.TryAdd(key, s.Id);
            }
        }
        int? Find(ProgressEntry e) =>
            e.Url is not null && byUrl.TryGetValue(e.Source + "|" + e.Url, out var id) ? id
            : byTitle.TryGetValue(TitleNormalizer.Normalize(e.Series), out var t) ? t
            : null;

        var matched = entries.Select(e => (Entry: e, SeriesId: Find(e))).ToList();
        var ids = matched.Where(m => m.SeriesId is not null).Select(m => m.SeriesId!.Value).Distinct().ToList();
        var readings = ids.Count == 0 ? [] : await library.ReadingsAsync(ids, ct);
        var local = readings.Where(c => ChapterNumber.TryParse(c.Number, out _))
            .ToLookup(c => (c.SeriesId, ChapterNumber.Parse(c.Number).Text));
        var positions = readings.Where(r => r.Page is not null || r.Finished).ToDictionary(r => r.LocalChapterId, r => new Row
        {
            Pages = Math.Max(1, r.Pages ?? r.ReaderPages),
            Page = Math.Max(1, r.Page ?? r.Pages ?? r.ReaderPages),
            Finished = r.Finished,
            ViewedAt = r.ViewedAt,
            UpdatedAt = r.UpdatedAt ?? r.ViewedAt ?? DateTime.MinValue,
        });

        var now = clock.UtcNow;
        int updated = 0, upToDate = 0, unmatchedChapters = 0;
        var changed = new HashSet<int>();
        foreach (var (e, seriesId) in matched)
        {
            if (seriesId is not { } sid) continue;
            if (!ChapterNumber.TryParse(e.Chapter, out var number) || !local.Contains((sid, number.Text)))
            {
                unmatchedChapters++;
                continue;
            }
            foreach (var c in local[(sid, number.Text)])
            {
                var pages = Math.Max(1, e.Pages is > 0 && e.Pages.Value <= c.RawPages ? e.Pages.Value : c.ReaderPages);
                var stamp = e.UpdatedAt ?? e.ViewedAt ?? now;
                positions.TryGetValue(c.LocalChapterId, out var row);
                var before = row?.Snapshot;
                if (e.Read)
                {
                    if (row is null)
                    {
                        row = new Row { Page = pages, Pages = pages, UpdatedAt = stamp };
                        positions[c.LocalChapterId] = row;
                    }
                    else if (!row.Finished && row.UpdatedAt <= stamp)
                    {
                        row.Page = row.Pages;
                        row.UpdatedAt = stamp;
                    }
                    row.Finished = true;
                }
                else if (e.Page is > 0 && (row is null || (!row.Finished && row.UpdatedAt < stamp)))
                {
                    if (row is null)
                    {
                        row = new Row();
                        positions[c.LocalChapterId] = row;
                    }
                    row.Pages = row.Pages > 0 ? row.Pages : pages;
                    row.Page = Math.Clamp(e.Page.Value, 1, row.Pages);
                    row.UpdatedAt = stamp;
                }
                if (row is not null && e.ViewedAt is { } viewed && (row.ViewedAt is null || row.ViewedAt < viewed) && viewed <= now.AddDays(1))
                    row.ViewedAt = viewed;
                var after = row?.Snapshot;
                if (!Equals(before, after) && changed.Add(c.LocalChapterId)) updated++;
                else if (Equals(before, after)) upToDate++;
            }
        }
        var changes = changed.Select(id => (Id: id, Row: positions[id]))
            .Select(x => new ShareReadingChange(x.Id, x.Row.Page, x.Row.Pages, x.Row.Finished, x.Row.ViewedAt, x.Row.UpdatedAt)).ToList();
        if (changes.Count > 0) await library.ApplyReadingsAsync(changes, ct);
        var unmatchedSeries = matched.Where(m => m.SeriesId is null).Select(m => m.Entry.Series).Distinct(StringComparer.CurrentCultureIgnoreCase).ToList();
        return new ProgressImportResult(entries.Count, ids.Count, updated, upToDate, unmatchedSeries.Take(30).ToList(), unmatchedChapters);
    }
}
