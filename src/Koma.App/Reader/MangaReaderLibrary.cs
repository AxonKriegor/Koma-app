using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using Koma.Contracts;
using Koma.Contracts.Manga;
using Koma.Hosting.Ipc;
using Koma.Hosting.Supervision;
using Koma.Reader.Library;
using Serilog;

namespace Koma.App.Reader;

/// <summary>
/// La biblioteca vista desde el proceso del lector (<c>Koma.exe --reader &lt;serie&gt;:&lt;cap&gt;[:&lt;pág&gt;]</c>): cliente
/// IPC del módulo Manga, que es el único que abre manga.db. Resuelve el capítulo a su archivo, pasa al anterior o al
/// siguiente que esté en disco, guarda la posición y, al terminar, ofrece descargar lo que falta. El lector no es el
/// supervisor: no arranca el módulo (lo arranca el shell antes de abrirlo), solo se conecta, reintentando unos segundos
/// por si todavía está arrancando.
/// </summary>
/// <remarks>
/// El capítulo se nombra por su número («12», «12.5»); uno sin número, por su id en el índice con «#» delante («#812»).
/// Los errores del módulo llegan al lector como <see cref="InvalidOperationException"/> (es lo que él sabe atender).
/// </remarks>
internal sealed class MangaReaderLibrary : IReaderLibrary, IModuleClientSource, IAsyncDisposable
{
    private readonly Func<CancellationToken, Task<IModuleClient>> _connect;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, MangaReadTarget> _targets = new(StringComparer.Ordinal);
    private readonly ReconnectingModuleClient _client;
    private IModuleClient? _current;

    public MangaReaderLibrary(Func<CancellationToken, Task<IModuleClient>>? connect = null)
    {
        _connect = connect ?? ConnectWithRetriesAsync;
        _client = new ReconnectingModuleClient(this, ModuleIds.Manga);
    }

    private IMangaService Manga => _client.GetService<IMangaService>();
    private IMangaDownloadsService Downloads => _client.GetService<IMangaDownloadsService>();

    public bool IsAvailable => true;

    /// <summary>Nunca lo avisa (no supervisa): la reconexión la dispara el fallo de una llamada.</summary>
    public event EventHandler<ModuleEvent>? ModuleRestarted
    {
        add { }
        remove { }
    }

    public async Task<IModuleClient> GetClientAsync(string moduleId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_current is { IsConnected: true } ready) return ready;
            if (_current is not null) await _current.DisposeAsync();
            _current = null;
            return _current = await _connect(cancellationToken);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Hasta unos 20 s: el shell arranca el módulo justo antes de abrir el lector y puede estar migrando manga.db.</summary>
    private static async Task<IModuleClient> ConnectWithRetriesAsync(CancellationToken ct)
    {
        var limit = DateTime.UtcNow.AddSeconds(20);
        while (true)
        {
            try
            {
                return await ModuleClient.ConnectAsync(ModuleIds.Manga, TimeSpan.FromSeconds(3), "reader", ct);
            }
            catch (Exception e) when (e is TimeoutException or IOException && DateTime.UtcNow < limit)
            {
                await Task.Delay(500, ct);
            }
            catch (Exception e) when (e is TimeoutException or IOException)
            {
                throw new InvalidOperationException("El módulo Manga no responde: abre Koma y vuelve a intentarlo.", e);
            }
        }
    }

    public Task<LibraryChapter?> ResolveAsync(string seriesId, string chapter, CancellationToken ct = default) =>
        CallAsync(async () => await ResolveTargetAsync(seriesId, chapter, ct) is { } t ? ToChapter(t) : null);

    public Task<LibraryChapter?> NeighbourAsync(string seriesId, string chapter, int step, CancellationToken ct = default) =>
        CallAsync(async () =>
        {
            if (await ResolveTargetAsync(seriesId, chapter, ct) is not { } current) return null;
            var link = step > 0 ? current.Next : current.Previous;
            if (link is null) return null;
            var target = await Manga.ResolveChapterAsync(link.LocalChapterId, ct);
            Remember(target);
            return ToChapter(target);
        });

    public Task ReportProgressAsync(LibraryProgress progress, CancellationToken ct = default) =>
        CallAsync(async () =>
        {
            if (await ResolveTargetAsync(progress.SeriesId, progress.Chapter, ct) is not { } t) return true;
            var pages = Math.Max(1, progress.PageCount);
            await Manga.SaveReadingPositionAsync(t.LocalChapterId, Math.Clamp(progress.Page, 1, pages), pages, progress.Finished, ct);
            return true;
        });

    public Task<ChapterEnd> EndOfChapterAsync(string seriesId, string chapter, CancellationToken ct = default) =>
        CallAsync(async () =>
        {
            if (!int.TryParse(seriesId, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                return new ChapterEnd("No hay más capítulos en el disco.", []);
            var current = await ResolveTargetAsync(seriesId, chapter, ct);
            var after = current?.Number is { } n && TryNumber(n, out var v) ? v : double.MinValue;
            var missing = (await AllChaptersAsync(id, ct))
                .Where(c => c.SortKey > after && c.LocalChapterId is null && c.Versions.Count > 0
                            && c.Status is MangaChapterStatus.Pending or MangaChapterStatus.Failed or MangaChapterStatus.Incomplete)
                .OrderBy(c => c.SortKey).Take(10).ToList();
            if (missing.Count == 0) return new ChapterEnd("Estás al día: no hay más capítulos en la fuente.", []);
            var source = current?.SeriesTitle is { } title ? $"«{title}»" : "la serie";
            var message = missing.Count == 1
                ? $"El cap. {missing[0].Number} de {source} está en la fuente pero no en el disco."
                : $"Los caps. {missing[0].Number}–{missing[^1].Number} de {source} están en la fuente pero no en el disco.";
            return new ChapterEnd(message, [.. missing.Select(c => c.Number)]);
        });

    public Task RequestDownloadAsync(string seriesId, IReadOnlyList<string> chapters, CancellationToken ct = default) =>
        CallAsync(async () =>
        {
            if (!int.TryParse(seriesId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || chapters.Count == 0) return true;
            var detail = await Manga.GetSeriesDetailAsync(id, ct);
            var group = detail?.Rules.PreferredGroup ?? detail?.PreferredGroup;
            var wanted = chapters.ToHashSet(StringComparer.Ordinal);
            var versions = new List<int>();
            foreach (var c in await AllChaptersAsync(id, ct))
            {
                if (!wanted.Contains(c.Number) || c.Versions.Count == 0) continue;
                var pick = (group is { Length: > 0 } ? c.Versions.FirstOrDefault(v => v.Group?.Contains(group, StringComparison.CurrentCultureIgnoreCase) == true) : null)
                           ?? c.Versions.OrderByDescending(v => v.PublishedAt).First();
                versions.Add(pick.Id);
            }
            if (versions.Count > 0) await Downloads.EnqueueAsync(id, versions, cancellationToken: ct);
            return true;
        });

    // ------------------------------------------------------------ ayudantes

    private async Task<MangaReadTarget?> ResolveTargetAsync(string seriesId, string chapter, CancellationToken ct)
    {
        var key = Key(seriesId, chapter);
        if (_targets.TryGetValue(key, out var cached)) return cached;
        MangaReadTarget? target;
        if (chapter.StartsWith('#') && int.TryParse(chapter.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var localId))
            target = await Manga.ResolveChapterAsync(localId, ct);
        else if (int.TryParse(seriesId, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            target = await Manga.ResolveSeriesChapterAsync(id, chapter, ct);
        else
            return null;
        if (target is not null)
        {
            _targets[key] = target;
            Remember(target);
        }
        return target;
    }

    private void Remember(MangaReadTarget t) => _targets[Key(SeriesKey(t), ChapterKey(t))] = t;

    private async Task<List<MangaChapterDto>> AllChaptersAsync(int seriesId, CancellationToken ct)
    {
        var all = new List<MangaChapterDto>();
        for (var offset = 0; ; )
        {
            var page = await Manga.GetChaptersAsync(seriesId, offset, 500, ct);
            all.AddRange(page.Items);
            if (!page.HasMore || page.Items.Count == 0) return all;
            offset += page.Items.Count;
        }
    }

    private static string Key(string seriesId, string chapter) => seriesId + ":" + chapter;

    private static string SeriesKey(MangaReadTarget t) => t.SeriesId?.ToString(CultureInfo.InvariantCulture) ?? "0";

    /// <summary>Cómo se nombra el capítulo en <c>--reader</c>: su número o, sin número, «#id».</summary>
    internal static string ChapterKey(MangaReadTarget t) => t.Number ?? "#" + t.LocalChapterId.ToString(CultureInfo.InvariantCulture);

    internal static LibraryChapter ToChapter(MangaReadTarget t)
    {
        var label = t.Number is { } n ? $"Capítulo {n}" + (string.IsNullOrWhiteSpace(t.Title) ? "" : $" · {t.Title}") : Path.GetFileNameWithoutExtension(t.Path.TrimEnd('\\', '/'));
        var type = t.Kind switch
        {
            MangaKind.Manga => "Manga",
            MangaKind.Manhwa => "Manhwa",
            MangaKind.Manhua => "Manhua",
            _ => null,
        };
        // Un capítulo terminado se vuelve a abrir desde el principio; uno a medias, donde se dejó.
        int? saved = t.Finished ? null : t.SavedPage;
        return new LibraryChapter(SeriesKey(t), ChapterKey(t), t.Path, t.SeriesTitle, label, type, saved);
    }

    private static bool TryNumber(string text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    /// <summary>Lo que falle por la conexión o en el módulo llega como <see cref="InvalidOperationException"/> con un mensaje para mostrar.</summary>
    private static async Task<T> CallAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (Exception e) when (e is not (OperationCanceledException or InvalidOperationException))
        {
            Log.Warning(e, "El lector no pudo hablar con el módulo Manga");
            throw new InvalidOperationException(e.Message, e);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _client.DisposeAsync();
        if (_current is not null) await _current.DisposeAsync();
        _gate.Dispose();
    }
}
