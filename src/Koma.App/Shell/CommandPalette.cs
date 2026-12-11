using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Compressor.Views;
using Koma.Contracts.Manga;
using Koma.Contracts.Series;
using Koma.Manga.Views;
using Koma.Series.Views;
using Koma.UI.Services;
using Serilog;

namespace Koma.App.Shell;

/// <summary>Un resultado de la barra Ctrl+K. <see cref="Run"/> devuelve el texto del aviso que confirma lo hecho (null = sin aviso).</summary>
internal sealed class PaletteItem(string group, string label, string detail, Func<Task<string?>> run)
{
    public string Group { get; } = group;
    public string Label { get; } = label;
    public string Detail { get; } = detail;
    public Func<Task<string?>> Run { get; } = run;

    /// <summary>Primero de su grupo: la lista pinta el título del grupo encima.</summary>
    public bool IsFirstInGroup { get; set; }
}

/// <summary>
/// Barra «Buscar y hacer» (Ctrl+K), como la de la demo: pantallas, manga (series y capítulos, por
/// <see cref="IMangaService.SearchAsync"/>), series y animes (por <see cref="ISeriesService.SearchAsync"/>), solo con dos
/// letras o más y sin frenar la escritura, y acciones (continuar leyendo, buscar novedades, pausar descargas…). Intro
/// ejecuta el elegido, cierra la barra y confirma con un aviso, para que no parezca que Intro solo cerró la ventana.
/// </summary>
internal sealed partial class CommandPaletteViewModel : DialogViewModel
{
    private const string ScreensGroup = "Pantallas";
    private const string MangaGroup = "Manga";
    private const string SeriesGroup = "Series y anime";
    private const string ActionsGroup = "Acciones";

    private readonly ShellViewModel _shell;
    private readonly ModuleScreens _modules;
    private CancellationTokenSource? _search;
    private IReadOnlyList<PaletteItem> _seriesHits = [];
    private IReadOnlyList<PaletteItem> _mangaHits = [];

    public CommandPaletteViewModel(ShellViewModel shell, ModuleScreens modules)
    {
        _shell = shell;
        _modules = modules;
        Rebuild();
    }

    public override string DialogTitle => "Buscar y hacer";
    public override double DialogWidth => 620;

    public ObservableCollection<PaletteItem> Items { get; } = [];

    [ObservableProperty]
    public partial string Query { get; set; } = "";

    [ObservableProperty]
    public partial PaletteItem? Selected { get; set; }

    [ObservableProperty]
    public partial bool IsSearching { get; private set; }

    public bool IsEmpty => Items.Count == 0;

    partial void OnQueryChanged(string value)
    {
        _seriesHits = [];
        _mangaHits = [];
        Rebuild();
        _ = SearchSeriesAsync(value);
    }

    /// <summary>Flechas arriba y abajo (las pasa la vista).</summary>
    public void Move(int delta)
    {
        if (Items.Count == 0) return;
        var index = Selected is null ? -1 : Items.IndexOf(Selected);
        Selected = Items[Math.Clamp(index + delta, 0, Items.Count - 1)];
    }

    [RelayCommand]
    private async Task Run(PaletteItem? item)
    {
        item ??= Selected;
        if (item is null) return;
        Close(true);
        _search?.Cancel();
        try
        {
            if (await item.Run() is { Length: > 0 } message) _shell.Toasts.Show(message, ToastKind.Info);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log.Warning(e, "Falló la acción «{Action}» de la barra Ctrl+K", item.Label);
            _shell.Toasts.ShowError($"No se pudo hacer «{item.Label}». Los detalles están en el registro.");
        }
    }

    private void Rebuild()
    {
        var q = Normalize(Query);
        bool Match(string text) => q.Length == 0 || Normalize(text).Contains(q, StringComparison.Ordinal);
        var list = new List<PaletteItem>();
        list.AddRange(_mangaHits);
        list.AddRange(_seriesHits);
        list.AddRange(Actions().Where(a => Match(a.Label) || Match(a.Detail)));
        list.AddRange(Screens.All.Where(s => s.InMenu && (Match(s.Title) || Match(s.Group)))
            .Select(s => new PaletteItem(ScreensGroup, s.Title, s.Group, () =>
            {
                _shell.Open(s.Key);
                return Task.FromResult<string?>(s.Group == s.Title ? s.Title : $"{s.Group} › {s.Title}");
            })));
        string? last = null;
        foreach (var item in list)
        {
            item.IsFirstInGroup = item.Group != last;
            last = item.Group;
        }
        Items.Clear();
        foreach (var item in list) Items.Add(item);
        Selected = Items.FirstOrDefault();
        OnPropertyChanged(nameof(IsEmpty));
    }

    private IEnumerable<PaletteItem> Actions()
    {
        var nav = _shell.Navigation;
        yield return new(ActionsGroup, "Continuar leyendo lo último", "Lector", ContinueReadingAsync);
        yield return new(ActionsGroup, "Buscar novedades ahora", "Manga", () =>
        {
            nav.NavigateTo(MangaViews.NewsKey);
            _ = CheckNewsAsync();
            return Task.FromResult<string?>("Buscando capítulos nuevos de las series que sigues…");
        });
        yield return new(ActionsGroup, "Pausar todas las descargas", "Manga", async () =>
        {
            await _modules.MangaDownloads.PauseAllQueuesAsync();
            return "Descargas en pausa: se reanudan desde Manga › Descargas";
        });
        yield return new(ActionsGroup, "Reanudar las descargas", "Manga", async () =>
        {
            await _modules.MangaDownloads.ResumeAllQueuesAsync();
            return "Descargas reanudadas";
        });
        yield return new(ActionsGroup, "Añadir manga por URL…", "Manga", () =>
        {
            nav.NavigateTo(MangaViews.AddKey);
            return Task.FromResult<string?>("Manga › Añadir: pega la URL de una ficha o de un capítulo");
        });
        yield return new(ActionsGroup, "Compartir en la red (OPDS)", "Sistema", () =>
        {
            nav.NavigateTo(ScreenKeys.Share);
            return Task.FromResult<string?>("Sistema › Compartir");
        });
        yield return new(ActionsGroup, "Comprimir carpetas…", "Compresor", () =>
        {
            nav.NavigateTo(CompressorUi.CompressKey);
            return Task.FromResult<string?>("Compresor abierto: suelta carpetas o usa «Agregar carpetas»");
        });
        yield return new(ActionsGroup, "Revisar lo comprimido", "Compresor", () =>
        {
            nav.NavigateTo(CompressorUi.ReviewKey);
            return Task.FromResult<string?>("Revisar: lo que salió del Compresor, antes de llevarlo a Listos");
        });
        yield return new(ActionsGroup, "Abrir la carpeta de la biblioteca", "Manga", () =>
        {
            nav.NavigateTo(Koma.Manga.Views.MangaViews.LibraryKey);
            if (nav.Current is Koma.Manga.Views.ViewModels.LibraryViewModel library) library.ShowInExplorerCommand.Execute(null);
            return Task.FromResult<string?>("Mi Biblioteca, en el Explorador");
        });
        yield return new(ActionsGroup, "Escanear las carpetas de video", "Series", async () =>
        {
            nav.NavigateTo(SeriesViews.LibraryKey);
            _ = ScanAsync();
            await Task.CompletedTask;
            return "Escaneando las carpetas de video…";
        });
        yield return new(ActionsGroup, "Modo cine (series a pantalla completa)", "Series", () =>
        {
            nav.NavigateTo(SeriesViews.CinemaKey);
            return Task.FromResult<string?>(null);
        });
        yield return new(ActionsGroup, "Cambiar rutas de la biblioteca", "Ajustes", () =>
        {
            nav.NavigateTo(ScreenKeys.Settings, SettingsSections.Paths);
            return Task.FromResult<string?>("Ajustes › Rutas");
        });
        yield return new(ActionsGroup, "Ver los procesos", "Ajustes", () =>
        {
            nav.NavigateTo(ScreenKeys.Settings, SettingsSections.Processes);
            return Task.FromResult<string?>("Ajustes › Procesos");
        });
        yield return new(ActionsGroup, "Cambiar tema claro/oscuro", "Apariencia", async () => $"Tema {await _shell.ToggleThemeAndDescribeAsync()} activado");
    }

    /// <summary>El capítulo a medias más reciente del historial (o, si todo está leído, el siguiente de la última serie).</summary>
    private async Task<string?> ContinueReadingAsync()
    {
        var overview = await _modules.MangaService.GetReadingOverviewAsync(20, 1);
        var last = overview.Recent.FirstOrDefault(e => !e.Finished) ?? overview.Recent.FirstOrDefault();
        if (last is null) return "Todavía no leíste nada: abre una serie en Manga › Biblioteca";
        var target = !last.Finished ? await _modules.MangaService.ResolveChapterAsync(last.LocalChapterId)
            : last.SeriesId is { } sid ? await _modules.MangaService.ResolveContinueAsync(sid) : null;
        if (target is null) return $"«{last.Series}»: no hay más capítulos en disco";
        var page = target.StartPage > 1 ? target.StartPage : (int?)null;
        await _modules.OpenTargetAsync(target, page);
        return $"Abriendo «{target.SeriesTitle}» · {(target.Number is { } n ? "cap. " + n : System.IO.Path.GetFileName(target.Path))}";
    }

    private async Task CheckNewsAsync()
    {
        try
        {
            var r = await _modules.MangaClient.GetService<Koma.Contracts.Manga.IMangaDiscoverService>().CheckNewsAsync();
            _shell.Toasts.Show(r.NewChapters == 0 ? "Novedades: no hay capítulos nuevos"
                : $"Novedades: {r.NewChapters} capítulos nuevos en {r.Series} series" + (r.Queued > 0 ? $" ({r.Queued} a la cola)" : ""), ToastKind.Success);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log.Warning(e, "La búsqueda de novedades pedida desde Ctrl+K falló");
            _shell.Toasts.ShowError("No se pudieron buscar novedades. Los detalles están en el registro.");
        }
    }

    private async Task ScanAsync()
    {
        try
        {
            var summary = await _modules.Series.ScanAsync(new ScanRequest());
            _shell.Toasts.Show($"Escaneo terminado: {summary.Videos} vídeos revisados", ToastKind.Success);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log.Warning(e, "El escaneo pedido desde Ctrl+K falló");
            _shell.Toasts.ShowError("No se pudo escanear la biblioteca de video. Los detalles están en el registro.");
        }
    }

    /// <summary>Series y animes del módulo Series (que arranca si hace falta), un poco después de la última tecla.</summary>
    private async Task SearchSeriesAsync(string query)
    {
        _search?.Cancel();
        var text = query.Trim();
        if (text.Length < 2)
        {
            IsSearching = false;
            return;
        }
        var cts = _search = new CancellationTokenSource();
        try
        {
            await Task.Delay(250, cts.Token);
            IsSearching = true;
            // Manga y Series a la vez: cada grupo aparece en cuanto responde su módulo.
            var manga = SearchMangaAsync(text, cts);
            var hits = await _modules.Series.SearchAsync(text, 6, cts.Token).WaitAsync(TimeSpan.FromSeconds(15), cts.Token);
            if (cts.IsCancellationRequested || IsClosed) return;
            _seriesHits = [.. hits.Select(ToItem)];
            Rebuild();
            await manga;
        }
        catch (OperationCanceledException)
        {
            // otra tecla o se cerró la barra
        }
        catch (Exception e)
        {
            Log.Information(e, "La búsqueda de series de Ctrl+K no respondió");
        }
        finally
        {
            if (ReferenceEquals(_search, cts)) IsSearching = false;
        }
    }

    /// <summary>Series y capítulos de la biblioteca de manga (<see cref="IMangaService.SearchAsync"/>).</summary>
    private async Task SearchMangaAsync(string text, CancellationTokenSource cts)
    {
        try
        {
            var r = await _modules.MangaService.SearchAsync(text, 6, cts.Token).WaitAsync(TimeSpan.FromSeconds(15), cts.Token);
            if (cts.IsCancellationRequested || IsClosed) return;
            var list = new List<PaletteItem>();
            foreach (var s in r.Series.Take(5))
            {
                var detail = (s.Root == MangaRoot.Ready ? "Listas" : "Biblioteca") + (s.Matched is { } m && m != s.Title ? $" · «{m}»" : "");
                list.Add(new PaletteItem(MangaGroup, s.Title, detail, () =>
                {
                    _modules.Manga.OpenSeries(s.Id);
                    return Task.FromResult<string?>($"Ficha de «{s.Title}»");
                }));
            }
            foreach (var c in r.Chapters.Where(c => c.LocalChapterId is not null).Take(4))
            {
                var label = $"{c.SeriesTitle} · cap. {c.Number}" + (string.IsNullOrWhiteSpace(c.ChapterTitle) ? "" : $" {c.ChapterTitle}");
                list.Add(new PaletteItem(MangaGroup, label, c.IsRead ? "Leer otra vez" : "Leer", async () =>
                {
                    await _modules.OpenTargetAsync(await _modules.MangaService.ResolveChapterAsync(c.LocalChapterId!.Value), null);
                    return $"Abriendo «{c.SeriesTitle}» · cap. {c.Number}";
                }));
            }
            _mangaHits = list;
            Rebuild();
        }
        catch (OperationCanceledException)
        {
            // otra tecla o se cerró la barra
        }
        catch (Exception e)
        {
            Log.Information(e, "La búsqueda de manga de Ctrl+K no respondió");
        }
    }

    private PaletteItem ToItem(SearchHit hit)
    {
        var label = hit.EpisodeId is null
            ? hit.SeriesTitle
            : $"{hit.SeriesTitle} · T{hit.Season}E{hit.Episode}" + (string.IsNullOrWhiteSpace(hit.EpisodeTitle) ? "" : $" {hit.EpisodeTitle}");
        return new PaletteItem(SeriesGroup, label, hit.Subtitle ?? (hit.EpisodeId is null ? "Ficha" : "Episodio"), () =>
        {
            _shell.Navigation.NavigateTo(SeriesViews.DetailKey, hit.SeriesId);
            return Task.FromResult<string?>($"Ficha de «{hit.SeriesTitle}»");
        });
    }

    /// <summary>Sin tildes ni mayúsculas («Catálogo» = «catalogo»).</summary>
    internal static string Normalize(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text.Trim().Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }
}
