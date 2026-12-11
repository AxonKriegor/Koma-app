using System.Diagnostics;
using Koma.Core.IO;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Koma.Library;

/// <summary>
/// Fase 1 del escaneo: recorre las carpetas raíz (solo lectura) y devuelve lo que cuenta según
/// las <see cref="ScanRules"/>: vídeos, CBZ o carpetas de capítulo. No sigue uniones ni enlaces simbólicos (el recorrido no
/// puede salir de la raíz) y cada listado de carpeta pasa por <see cref="DiskGate"/>, porque la biblioteca real está en un
/// disco mecánico. Una raíz que no existe o que desaparece a mitad (disco desconectado) queda «sin conexión» y no aporta
/// nada: quien aplique el resultado no debe dar por desaparecido lo que tenía registrado en ella. Nunca modifica nada.
/// </summary>
public sealed class FolderEnumerator
{
    private readonly ScanRules _rules;
    private readonly IDirectoryReader _reader;
    private readonly ILogger _logger;

    public FolderEnumerator(ScanRules rules, ILogger<FolderEnumerator>? logger = null)
        : this(rules, PhysicalDirectoryReader.Instance, logger) { }

    internal FolderEnumerator(ScanRules rules, IDirectoryReader reader, ILogger? logger)
    {
        _rules = rules;
        _reader = reader;
        _logger = logger ?? NullLogger.Instance;
    }

    public ScanRules Rules => _rules;

    /// <summary>Recorre las raíces (enteras o solo las carpetas de <paramref name="scopes"/>) y devuelve lo encontrado.</summary>
    /// <param name="scopes">
    /// Por id de raíz, las rutas relativas que hay que releer (lo que avisó el <see cref="LibraryWatcher"/>); una raíz que
    /// no aparece se recorre entera. Una ruta que ya no existe no aporta nada: lo registrado debajo pasa a desaparecido.
    /// </param>
    /// <exception cref="OperationCanceledException">Se canceló; no hay resultado parcial.</exception>
    public async Task<EnumerationResult> EnumerateAsync(IReadOnlyList<LibraryRoot> roots, IReadOnlyDictionary<string, IReadOnlyList<string>>? scopes = null,
        IProgress<ScanProgress>? progress = null, CancellationToken ct = default)
    {
        var walk = new Walk(this, progress, ct);
        var statuses = new List<RootStatus>();
        var entries = new List<FoundEntry>();
        for (var i = 0; i < roots.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var root = roots[i];
            IReadOnlyList<string>? scope = scopes is not null && scopes.TryGetValue(root.Id, out var s) ? s : null;
            if (Overlaps(root, roots, i))
            {
                statuses.Add(new RootStatus(root, RootState.Overlapping, scope, []));
                walk.Report(root.Path, $"Omitida: {root.Path} está dentro de otra carpeta de la biblioteca.");
                continue;
            }
            var (state, found, unreadable) = await walk.RootAsync(root, scope).ConfigureAwait(false);
            statuses.Add(new RootStatus(root, state, scope, unreadable));
            if (state == RootState.Available) entries.AddRange(found);
            else walk.Report(root.Path, $"No disponible: {root.Path}. Sus archivos se conservan sin cambios.");
        }
        walk.Report(null, null, force: true);
        return new EnumerationResult(entries, statuses, walk.Examined, walk.Ignored, walk.SkippedLinks);
    }

    /// <summary>
    /// Las carpetas de primer nivel de una raíz con su fecha (la de la propia carpeta: la del listado del padre puede ir
    /// retrasada), para releer solo las series que cambiaron (<see cref="FolderSnapshot"/>). null si la raíz no está.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, DateTime>?> ListTopFoldersAsync(LibraryRoot root, CancellationToken ct = default)
    {
        if (!_reader.DirectoryExists(root.Path)) return null;
        try
        {
            using (await DiskGate.EnterAsync(root.Path, ct).ConfigureAwait(false))
            {
                var result = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
                foreach (var e in _reader.List(root.Path))
                {
                    if (!e.IsDirectory || Skip(e) || _rules.IsIgnoredFolder(e.Name)) continue;
                    result[e.Name] = _reader.GetLastWriteUtc(e.FullPath);
                }
                return result;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("No se pudo leer {Root}: {Message}", root.Path, e.Message);
            return null;
        }
    }

    /// <summary>Una raíz dentro de otra de la lista (o repetida) no se recorre: sus archivos ya salen con la otra.</summary>
    private static bool Overlaps(LibraryRoot root, IReadOnlyList<LibraryRoot> roots, int index)
    {
        for (var j = 0; j < roots.Count; j++)
        {
            if (j == index) continue;
            if (PathAuthorizer.IsInside(roots[j].Path, root.Path)) return true;
            if (j < index && string.Equals(Normalize(roots[j].Path), Normalize(root.Path), StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static string Normalize(string path)
    {
        try { return Path.GetFullPath(path).TrimEnd('\\', '/'); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return path; }
    }

    /// <summary>Lo que nunca se recorre: puntos de reanálisis (se cuentan aparte), archivos de sistema y, si se pide, ocultos.</summary>
    private bool Skip(FsEntry e) =>
        (e.Attributes & (FileAttributes.ReparsePoint | FileAttributes.System)) != 0
        || (_rules.SkipHidden && ((e.Attributes & FileAttributes.Hidden) != 0 || e.Name.StartsWith('.')));

    /// <summary>Estado de un recorrido: contadores, progreso y cancelación.</summary>
    private sealed class Walk(FolderEnumerator owner, IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        private readonly Stopwatch _lastReport = Stopwatch.StartNew();
        private int _found;

        public int Examined { get; private set; }
        public int Ignored { get; private set; }
        public int SkippedLinks { get; private set; }

        public void Report(string? path, string? ev, bool force = false)
        {
            if (progress is null || (!force && ev is null && _lastReport.ElapsedMilliseconds < 80)) return;
            _lastReport.Restart();
            progress.Report(new ScanProgress(ScanStage.Enumerating, Examined, _found, path, ev));
        }

        public async Task<(RootState, List<FoundEntry>, List<string>)> RootAsync(LibraryRoot root, IReadOnlyList<string>? scope)
        {
            var found = new List<FoundEntry>();
            var unreadable = new List<string>();
            var reader = owner._reader;
            if (!reader.DirectoryExists(root.Path)) return (RootState.Offline, found, unreadable);
            Report(root.Path, $"Carpeta: {root.Path}", force: true);

            var pending = new Stack<string>();
            if (scope is null)
            {
                pending.Push(root.Path);
            }
            else
            {
                foreach (var relative in scope.Reverse())
                {
                    var full = Path.Combine(root.Path, relative);
                    if (!PathAuthorizer.IsInside(root.Path, full)) continue;
                    if (reader.DirectoryExists(full))
                    {
                        pending.Push(full);
                    }
                    else if (!await SingleFileAsync(root, full, found, unreadable).ConfigureAwait(false))
                    {
                        _found -= found.Count;
                        return (RootState.Offline, [], []);
                    }
                }
            }

            while (pending.TryPop(out var dir))
            {
                ct.ThrowIfCancellationRequested();
                var items = await ListAsync(root, dir).ConfigureAwait(false);
                if (items is null)
                {
                    // ¿Se desconectó el disco o falló solo esta carpeta? En el primer caso no vale nada de lo leído.
                    if (string.Equals(dir, root.Path, StringComparison.OrdinalIgnoreCase) || !reader.DirectoryExists(root.Path))
                    {
                        _found -= found.Count;
                        return (RootState.Offline, [], []);
                    }
                    unreadable.Add(Path.GetRelativePath(root.Path, dir));
                    continue;
                }
                var subfolders = Folder(root, dir, items, found);
                for (var i = subfolders.Count - 1; i >= 0; i--) pending.Push(subfolders[i]); // en el orden del listado
            }
            return (RootState.Available, found, unreadable);
        }

        /// <summary>El listado de una carpeta, con turno de disco; null si no se pudo leer.</summary>
        private async Task<IReadOnlyList<FsEntry>?> ListAsync(LibraryRoot root, string dir)
        {
            try
            {
                using (await DiskGate.EnterAsync(dir, ct).ConfigureAwait(false))
                {
                    return owner._reader.List(dir);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                owner._logger.LogWarning("No se pudo leer {Dir} (raíz {Root}): {Message}", dir, root.Path, e.Message);
                return null;
            }
        }

        /// <summary>Una ruta del ámbito que no es carpeta: se busca en el listado de su carpeta. false si la raíz se fue.</summary>
        private async Task<bool> SingleFileAsync(LibraryRoot root, string full, List<FoundEntry> found, List<string> unreadable)
        {
            var parent = Path.GetDirectoryName(full)!;
            if (!owner._reader.DirectoryExists(parent)) return owner._reader.DirectoryExists(root.Path); // ya no está: nada que aportar
            var items = await ListAsync(root, parent).ConfigureAwait(false);
            if (items is null)
            {
                if (!owner._reader.DirectoryExists(root.Path)) return false;
                unreadable.Add(Path.GetRelativePath(root.Path, full));
                return true;
            }
            var name = Path.GetFileName(full);
            Folder(root, parent, items.Where(e => !e.IsDirectory && string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase)).ToList(), found, asChapter: false);
            return true;
        }

        /// <summary>Procesa el listado de una carpeta: añade lo que cuenta y devuelve las subcarpetas en las que hay que entrar.</summary>
        private List<string> Folder(LibraryRoot root, string dir, IReadOnlyList<FsEntry> items, List<FoundEntry> found, bool asChapter = true)
        {
            var rules = owner._rules;
            var subfolders = new List<string>();
            var pages = new List<FsEntry>();
            var manifest = false;
            var media = false;
            foreach (var e in items)
            {
                ct.ThrowIfCancellationRequested();
                if ((e.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    // No se recorren enlaces simbólicos ni uniones: el escaneo no puede salir de la carpeta.
                    SkippedLinks++;
                    continue;
                }
                if (owner.Skip(e)) continue;
                if (e.IsDirectory)
                {
                    if (rules.Recursive && !rules.IsIgnoredFolder(e.Name)) subfolders.Add(e.FullPath);
                    continue;
                }

                Examined++;
                if (rules.ChapterFolders)
                {
                    if (ScanRules.IsPage(e.Name)) pages.Add(e);
                    else if (e.Name.Equals(ScanRules.ManifestFileName, StringComparison.OrdinalIgnoreCase)) manifest = true;
                }
                if (!rules.IsMediaFile(e.Name) || !PathAuthorizer.IsInside(root.Path, e.FullPath)) continue;
                if (rules.IsIgnored(e.Name))
                {
                    Ignored++;
                    Report(e.FullPath, $"Ignorado por patrón: {e.Name}");
                    continue;
                }
                media = true;
                found.Add(new FoundEntry(root.Id, Path.GetRelativePath(root.Path, e.FullPath), e.FullPath, EntryKind.File, e.Length, e.LastWriteUtc));
                _found++;
                Report(e.FullPath, null);
            }

            // Carpeta de capítulo: tiene páginas o su chapter.json y ningún CBZ (eso sería la carpeta de la serie). Es una hoja:
            // no se entra en sus subcarpetas. La raíz nunca lo es.
            var isRoot = string.Equals(dir.TrimEnd('\\'), root.Path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
            if (asChapter && rules.ChapterFolders && !isRoot && !media && (pages.Count > 0 || manifest) && PathAuthorizer.IsInside(root.Path, dir))
            {
                var modified = owner._reader.GetLastWriteUtc(dir);
                foreach (var p in pages) if (p.LastWriteUtc > modified) modified = p.LastWriteUtc;
                found.Add(new FoundEntry(root.Id, Path.GetRelativePath(root.Path, dir), dir, EntryKind.ChapterFolder, pages.Sum(p => p.Length), modified,
                    pages.Count, FileFingerprint.ComputeFolder(pages.Select(p => (p.Name, p.Length)))));
                _found++;
                Report(dir, null);
                return [];
            }
            return subfolders;
        }
    }
}
