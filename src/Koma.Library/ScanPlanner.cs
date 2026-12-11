using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Koma.Library;

/// <summary>
/// Fases 2 y 3 del escaneo, separadas de la base: compara lo registrado con lo encontrado en disco y
/// devuelve el diff (nuevos, desaparecidos, recuperados, movidos o renombrados, duplicados) y, si hay emparejador, qué
/// asociar. Un movimiento se reconoce por tamaño y huella, así se conservan la asociación y el historial. Lo registrado en
/// una raíz sin conexión, fuera del ámbito recorrido o debajo de una carpeta que no se pudo leer no se da por desaparecido.
/// No toca la base ni el disco, salvo para calcular huellas (con <see cref="FileFingerprint"/> o la función que se pase).
/// </summary>
public sealed partial class ScanPlanner
{
    private readonly ScanPlanOptions _options;
    private readonly IMatcher? _matcher;
    private readonly Func<FoundEntry, CancellationToken, Task<string?>> _fingerprint;

    /// <param name="matcher">Sin emparejador no hay <see cref="ScanPlan{T}.Matches"/> (el módulo empareja por su cuenta).</param>
    /// <param name="fingerprint">Cómo calcular la huella de un archivo; por defecto, <see cref="FileFingerprint.TryComputeAsync"/>.</param>
    public ScanPlanner(ScanPlanOptions? options = null, IMatcher? matcher = null, Func<FoundEntry, CancellationToken, Task<string?>>? fingerprint = null)
    {
        _options = options ?? ScanPlanOptions.Default;
        _matcher = matcher;
        _fingerprint = fingerprint ?? ((e, ct) => FileFingerprint.TryComputeAsync(e.FullPath, ct));
    }

    [GeneratedRegex(@"\(\d+\)\s*$|\b(copia|copy|duplicad[oa])\b", RegexOptions.IgnoreCase)]
    private static partial Regex CopyName();

    /// <summary>¿El nombre parece una copia? («Serie.S01E02 (1)», «… copia»).</summary>
    public static bool LooksLikeCopy(string relativePath) => CopyName().IsMatch(Path.GetFileNameWithoutExtension(relativePath));

    /// <summary>Clave de una ruta relativa: sin distinguir «\» de «/» ni mayúsculas.</summary>
    internal static string Key(string relativePath) => relativePath.Replace('/', '\\').Trim('\\').ToUpperInvariant();

    /// <exception cref="OperationCanceledException">Se canceló; no hay plan parcial.</exception>
    public async Task<ScanPlan<T>> PlanAsync<T>(IReadOnlyCollection<T> known, EnumerationResult found, IProgress<ScanProgress>? progress = null,
        CancellationToken ct = default) where T : class, IKnownFile
    {
        var examined = found.Examined;
        var lastReport = Stopwatch.StartNew();
        void Report(ScanStage stage, string? path, string? ev = null, bool force = false)
        {
            if (progress is null || (!force && ev is null && lastReport.ElapsedMilliseconds < 80)) return;
            lastReport.Restart();
            progress.Report(new ScanProgress(stage, examined, found.Entries.Count, path, ev));
        }

        var roots = found.Roots.Where(r => r.Accessible).ToDictionary(r => r.Root.Id, StringComparer.Ordinal);
        bool Covered(T k) => roots.TryGetValue(k.RootId, out var r) && InScope(r, k.RelativePath);

        // ===================== Comparación con lo registrado =====================
        Report(ScanStage.Comparing, null, "Comparando con la biblioteca…", true);
        var byKey = new Dictionary<(string, string), T>();
        foreach (var k in known)
        {
            if (Covered(k)) byKey.TryAdd((k.RootId, Key(k.RelativePath)), k);
        }

        var updated = new List<KnownChange<T>>();
        var restored = new List<KnownChange<T>>();
        var seen = new HashSet<T>(ReferenceEqualityComparer.Instance);
        var present = new List<(T? Known, FoundEntry Entry, string? Fingerprint)>(); // lo que queda presente, para duplicados y emparejamiento
        var fresh = new List<FoundEntry>();
        var unchanged = 0;
        foreach (var f in found.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (!byKey.TryGetValue((f.RootId, Key(f.RelativePath)), out var rec) || !seen.Add(rec))
            {
                fresh.Add(f);
                continue;
            }
            var wasMissing = rec.Status == KnownFileStatus.Missing;
            var changed = rec.Size != f.Size || Math.Abs((rec.ModifiedUtc - f.ModifiedUtc).TotalSeconds) > _options.ModifiedToleranceSeconds;
            var hash = rec.Fingerprint;
            if (changed)
            {
                Report(ScanStage.Fingerprinting, f.FullPath);
                hash = await HashAsync(f, ct).ConfigureAwait(false);
            }
            present.Add((rec, f, hash));
            if (wasMissing) restored.Add(new KnownChange<T>(rec, f, hash, changed, true));
            else if (changed) updated.Add(new KnownChange<T>(rec, f, hash, true, false));
            else unchanged++;
        }

        var gone = known.Where(k => Covered(k) && !seen.Contains(k) && k.Status != KnownFileStatus.Missing).ToList();
        // Un movimiento puede venir de lo que acaba de faltar o de algo que ya faltaba (incluso en otra raíz).
        var candidates = new Dictionary<(long, string), Queue<T>>();
        foreach (var c in gone.Concat(known.Where(k => k.Status == KnownFileStatus.Missing && !seen.Contains(k))))
        {
            if (c.Fingerprint is null) continue;
            if (!candidates.TryGetValue((c.Size, c.Fingerprint), out var q)) candidates[(c.Size, c.Fingerprint)] = q = new Queue<T>();
            q.Enqueue(c);
        }

        var added = new List<NewEntry>();
        var moved = new List<MovedEntry<T>>();
        var movedFrom = new HashSet<T>(ReferenceEqualityComparer.Instance);
        foreach (var f in fresh)
        {
            ct.ThrowIfCancellationRequested();
            Report(ScanStage.Fingerprinting, f.FullPath);
            var hash = await HashAsync(f, ct).ConfigureAwait(false);
            if (hash is not null && candidates.TryGetValue((f.Size, hash), out var q) && q.TryDequeue(out var origin))
            {
                // Mismo contenido en otra ruta: es un archivo movido o renombrado; se conserva su asociación.
                Report(ScanStage.Comparing, f.FullPath, $"Movido: {origin.RelativePath} → {f.RelativePath}");
                movedFrom.Add(origin);
                var sameFolder = origin.RootId == f.RootId
                                 && string.Equals(Key(Path.GetDirectoryName(origin.RelativePath.Replace('/', '\\')) ?? ""), Key(Path.GetDirectoryName(f.RelativePath) ?? ""), StringComparison.Ordinal);
                moved.Add(new MovedEntry<T>(origin, f, sameFolder ? MoveKind.Renamed : MoveKind.Moved, origin.Status == KnownFileStatus.Missing));
                present.Add((origin, f, hash));
                continue;
            }
            added.Add(new NewEntry(f, hash));
            present.Add((null, f, hash));
        }

        var missing = gone.Where(g => !movedFrom.Contains(g) && g.Status != KnownFileStatus.Ignored).ToList(); // la asociación y el historial se conservan
        if (missing.Count > 0) Report(ScanStage.Comparing, null, $"{missing.Count} archivos ya no están en su ruta", true);

        var duplicates = present.Where(p => p.Fingerprint is not null && p.Known?.Status != KnownFileStatus.Ignored)
            .GroupBy(p => (p.Entry.Size, p.Fingerprint!))
            .Where(g => g.Count() > 1)
            .Select(g => new DuplicateGroup(g.Key.Item2, g.Key.Size, g.Select(p => new FileLocation(p.Entry.RootId, p.Entry.RelativePath)).ToList()))
            .ToList();

        // ===================== Emparejamiento =====================
        var matches = new List<MatchDecision<T>>();
        if (_matcher is not null)
        {
            Report(ScanStage.Matching, null, "Emparejando con el catálogo…", true);
            // También se reintentan los pendientes de escaneos anteriores (puede haber series nuevas). Si hay varios
            // archivos del mismo episodio, el principal será el que no parece una copia y, después, el más grande.
            var toMatch = present.Where(p => p.Known is null || (p.Known.NeedsMatch && p.Known.Status != KnownFileStatus.Ignored))
                .OrderBy(p => LooksLikeCopy(p.Entry.RelativePath)).ThenByDescending(p => p.Entry.Size).ToList();
            var targets = new HashSet<(int, int)>();
            foreach (var (k, f, _) in toMatch)
            {
                ct.ThrowIfCancellationRequested();
                var result = _matcher.Match(f.RootId, f.RelativePath);
                var kind = result is null ? MatchKind.Unmatched
                    : result.EpisodeId is not null && result.Confidence >= _options.AutoAssociateThreshold ? MatchKind.Auto
                    : MatchKind.NeedsReview;
                var shares = kind == MatchKind.Auto && !targets.Add((result!.SeriesId, result.EpisodeId!.Value));
                matches.Add(new MatchDecision<T>(f.RootId, f.RelativePath, k, kind, result, LooksLikeCopy(f.RelativePath), shares));
                Report(ScanStage.Matching, f.FullPath);
            }
        }

        ct.ThrowIfCancellationRequested();
        Report(ScanStage.Completed, null, "Comparación terminada", true);
        return new ScanPlan<T>
        {
            Roots = found.Roots,
            Added = added,
            Updated = updated,
            Restored = restored,
            Moved = moved,
            Missing = missing,
            Duplicates = duplicates,
            Matches = matches,
            Unchanged = unchanged,
            KeptOffline = known.Count(k => !roots.ContainsKey(k.RootId)),
            Examined = found.Examined,
            Ignored = found.Ignored,
            Found = found.Entries.Count,
        };
    }

    /// <summary>¿Lo recorrido cubre esta ruta? (dentro del ámbito y fuera de las carpetas que no se pudieron leer).</summary>
    private static bool InScope(RootStatus root, string relativePath)
    {
        var key = Key(relativePath);
        if (root.Unreadable.Any(u => Under(key, Key(u)))) return false;
        return root.Scope is null || root.Scope.Any(s => Under(key, Key(s)));
    }

    private static bool Under(string key, string prefix) =>
        prefix.Length == 0 || key == prefix || (key.Length > prefix.Length && key[prefix.Length] == '\\' && key.StartsWith(prefix, StringComparison.Ordinal));

    private async Task<string?> HashAsync(FoundEntry f, CancellationToken ct)
    {
        if (f.Fingerprint is not null) return f.Fingerprint; // carpetas de capítulo: ya viene del listado
        return _options.DetectMoved ? await _fingerprint(f, ct).ConfigureAwait(false) : null;
    }
}
