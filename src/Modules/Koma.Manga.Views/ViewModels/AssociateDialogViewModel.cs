using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts.Manga;
using Koma.UI.Services;

namespace Koma.Manga.Views.ViewModels;

/// <summary>
/// «Comparar con una fuente…» en la ficha de una serie de tu biblioteca (un manga copiado a mano): se une a la ficha de
/// una fuente (la que dicen sus chapter.json, una que se busca en la fuente elegida o la de una URL) o a otra serie que ya
/// tengas. Desde entonces sus capítulos (y lo que se copie a su carpeta) son de esa serie, y la ficha compara capítulo por
/// capítulo lo que hay en disco con lo que publica la fuente: los que faltan, los incompletos y los que la fuente no tiene.
/// Se deshace con «Separar» en «Fusionar fuentes». Devuelve la serie con la que quedó (para abrir su ficha).
/// </summary>
public sealed partial class AssociateDialogViewModel(MangaViewsContext context, int seriesId, string title) : DialogViewModel
{
    public override string DialogTitle => "Comparar con una fuente";
    public override string? DialogSubtitle => $"Elige de dónde es «{SeriesTitle}»: Koma compara capítulo por capítulo lo que tienes con lo que publica. Tus archivos no se mueven.";

    public string SeriesTitle { get; } = title;
    public override double DialogWidth => 760;

    /// <summary>La fuente que dicen sus archivos (sus chapter.json), si lo dicen.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOrigin), nameof(OriginText))]
    public partial MangaSeriesOrigin? Origin { get; private set; }

    public bool HasOrigin => Origin is not null;

    public string OriginText => Origin is not { } o ? ""
        : $"{o.Chapters} {(o.Chapters == 1 ? "capítulo dice" : "capítulos dicen")} venir de {o.SourceName}" + (o.Title is { Length: > 0 } t ? $": «{t}»." : ".");

    public ObservableCollection<MangaExploreSource> Sources { get; } = [];

    [ObservableProperty]
    public partial MangaExploreSource? SelectedSource { get; set; }

    /// <summary>Lo que encontró la búsqueda en la fuente elegida.</summary>
    public ObservableCollection<MangaExploreItem> Results { get; } = [];

    [ObservableProperty]
    public partial string ResultsText { get; private set; } = "";

    public ObservableCollection<MangaMergeCandidate> Candidates { get; } = [];

    [ObservableProperty]
    public partial string Search { get; set; } = "";

    public async Task LoadAsync()
    {
        if (Search.Length == 0) Search = SeriesTitle;
        try
        {
            Origin = await context.Tools.GetSeriesOriginAsync(seriesId);
            foreach (var s in (await context.Discover.GetExploreSourcesAsync()).Where(s => s.Search && s.Unavailable is null)) Sources.Add(s);
            SelectedSource = Sources.FirstOrDefault(s => s.Id == Origin?.SourceId) ?? Sources.FirstOrDefault();
        }
        catch (Exception e) when (e is not OperationCanceledException) { ErrorMessage = e.Message; }
        await SearchCandidatesAsync();
    }

    /// <summary>La URL de la ficha en una fuente (ZonaTMO, MangaDex…).</summary>
    [ObservableProperty]
    public partial string Url { get; set; } = "";

    /// <summary>La ficha que dicen sus archivos.</summary>
    [RelayCommand]
    private Task UseOriginAsync() => Origin is { } o ? LinkAsync(o.Url) : Task.CompletedTask;

    /// <summary>Busca el título en la fuente elegida.</summary>
    [RelayCommand]
    private async Task SearchSourceAsync()
    {
        if (SelectedSource is not { } source || string.IsNullOrWhiteSpace(Search)) return;
        IsBusy = true;
        ErrorMessage = null;
        try
        {
            var page = await context.Discover.BrowseAsync(source.Id, new MangaExploreQuery(Title: Search.Trim()));
            Results.Clear();
            foreach (var item in page.Items) Results.Add(item);
            ResultsText = Results.Count == 0 ? $"{source.Name} no tiene nada con «{Search.Trim()}»." : "";
        }
        catch (Exception e) when (e is not OperationCanceledException) { ErrorMessage = e.Message; }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private Task ChooseResultAsync(MangaExploreItem? item) => item is null ? Task.CompletedTask : LinkAsync(item.Url);

    [RelayCommand]
    private async Task SearchCandidatesAsync()
    {
        try
        {
            ErrorMessage = null;
            var list = await context.Tools.GetMergeCandidatesAsync(seriesId, string.IsNullOrWhiteSpace(Search) ? null : Search.Trim());
            Candidates.Clear();
            foreach (var c in list.Where(c => c.SeriesId != seriesId)) Candidates.Add(c);
        }
        catch (Exception e) when (e is not OperationCanceledException) { ErrorMessage = e.Message; }
    }

    [RelayCommand]
    private async Task AssociateAsync(MangaMergeCandidate? candidate)
    {
        if (candidate is null) return;
        await RunAsync(async () =>
        {
            await context.Tools.AddToMergeAsync(candidate.SeriesId, seriesId);
            return candidate.SeriesId;
        });
    }

    /// <summary>Lee la ficha de la URL (la agrega a la biblioteca si no estaba) y asocia esta serie a ella.</summary>
    [RelayCommand]
    private async Task AssociateUrlAsync()
    {
        var url = Url.Trim();
        if (url.Length == 0)
        {
            ErrorMessage = "Pega la URL de la ficha de la serie en una fuente.";
            return;
        }
        await LinkAsync(url);
    }

    private Task LinkAsync(string url) => RunAsync(async () =>
    {
        var added = await context.Discover.AddSeriesAsync(url);
        await context.Tools.AddToMergeAsync(added.SeriesId, seriesId);
        return added.SeriesId;
    });

    private async Task RunAsync(Func<Task<int>> action)
    {
        IsBusy = true;
        ErrorMessage = null;
        try { Close(await action()); }
        catch (Exception e) when (e is not OperationCanceledException) { ErrorMessage = e.Message; }
        finally { IsBusy = false; }
    }
}
