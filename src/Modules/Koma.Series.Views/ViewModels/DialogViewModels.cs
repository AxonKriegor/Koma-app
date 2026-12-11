using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts.Series;
using Koma.UI.Services;

namespace Koma.Series.Views.ViewModels;

/// <summary>
/// Buscar en TMDB e importar una serie nueva, o vincular con TMDB una creada a mano (<paramref name="linkSeriesId"/>).
/// Se cierra con el id de la serie.
/// </summary>
public sealed partial class TmdbSearchDialogViewModel(SeriesViewsContext context, int? linkSeriesId, string? query) : DialogViewModel
{
    public override string DialogTitle => linkSeriesId is null ? "Añadir desde TMDB" : "Vincular con TMDB";
    public override string? DialogSubtitle => "Este producto usa la API de TMDB, pero no está respaldado ni certificado por TMDB.";
    public override double DialogWidth => 720;

    public bool IsLink => linkSeriesId is not null;

    public ObservableCollection<TmdbCandidate> Results { get; } = [];

    [ObservableProperty]
    public partial string Query { get; set; } = query ?? "";

    [ObservableProperty]
    public partial string YearText { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NoResults))]
    public partial bool Searched { get; private set; }

    public bool NoResults => Searched && Results.Count == 0;

    [RelayCommand]
    private async Task SearchAsync()
    {
        ErrorMessage = null;
        int? year = int.TryParse(YearText.Trim(), out var y) ? y : null;
        IsBusy = true;
        try
        {
            var results = await context.Service.SearchTmdbAsync(Query, year);
            Results.Clear();
            foreach (var r in results) Results.Add(r);
            Searched = true;
            OnPropertyChanged(nameof(NoResults));
        }
        catch (Exception e) { ErrorMessage = e.Message; }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task ChooseAsync(TmdbCandidate? candidate)
    {
        if (candidate is null) return;
        ErrorMessage = null;
        IsBusy = true;
        try
        {
            if (linkSeriesId is int id)
            {
                var linked = await context.Service.LinkTmdbAsync(id, candidate.TmdbId);
                Close(linked.SeriesId);
                return;
            }
            if (candidate.ExistingSeriesId is int existing) { Close(existing); return; }
            var imported = await context.Service.ImportTmdbAsync(candidate.TmdbId, PersonalStatus.Pending);
            if (imported.Result is { } r) Close(r.SeriesId);
            else ErrorMessage = imported.Message ?? "La serie ya está en tu catálogo.";
        }
        catch (Exception e) { ErrorMessage = e.Message; }
        finally { IsBusy = false; }
    }
}

/// <summary>
/// Enlazar una serie con su anime de AniList (D-05). El módulo aplica los datos y las fechas de emisión y devuelve el
/// identificador externo, que este diálogo guarda en core.db › ExternalIds (a través del shell). Se cierra con el
/// <see cref="AniListLinkResult"/>.
/// </summary>
public sealed partial class AniListLinkDialogViewModel(SeriesViewsContext context, int seriesId, string? query) : DialogViewModel
{
    public override string DialogTitle => "Enlazar con AniList";
    public override string? DialogSubtitle => "Para el anime: completa los datos que falten y trae el calendario de emisión. Lo que editaste a mano no se toca.";
    public override double DialogWidth => 720;

    public ObservableCollection<AniListCandidate> Results { get; } = [];

    [ObservableProperty]
    public partial string Query { get; set; } = query ?? "";

    /// <summary>Temporada local a la que corresponde la entrada de AniList (vacío = la última).</summary>
    [ObservableProperty]
    public partial string SeasonText { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NoResults))]
    public partial bool Searched { get; private set; }

    public bool NoResults => Searched && Results.Count == 0;

    [RelayCommand]
    private async Task SearchAsync()
    {
        ErrorMessage = null;
        IsBusy = true;
        try
        {
            var results = await context.Service.SearchAniListAsync(Query);
            Results.Clear();
            foreach (var r in results) Results.Add(r);
            Searched = true;
            OnPropertyChanged(nameof(NoResults));
        }
        catch (Exception e) { ErrorMessage = e.Message; }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task ChooseAsync(AniListCandidate? candidate)
    {
        if (candidate is null) return;
        int? season = null;
        if (SeasonText.Trim() is { Length: > 0 } text)
        {
            if (!int.TryParse(text, out var s) || s < 0) { ErrorMessage = "La temporada debe ser un número (0 para especiales)."; return; }
            season = s;
        }
        ErrorMessage = null;
        IsBusy = true;
        try
        {
            var result = await context.Service.LinkAniListAsync(seriesId, candidate.AniListId, season);
            await context.ExternalIds.SaveAsync(result.ExternalId);
            Close(result);
        }
        catch (Exception e) { ErrorMessage = e.Message; }
        finally { IsBusy = false; }
    }
}

/// <summary>Alta a mano: título, año y episodios por temporada («8, 8, 6»), con los títulos pegados si se quiere.</summary>
public sealed partial class NewSeriesDialogViewModel(SeriesViewsContext context, string? title) : DialogViewModel
{
    public override string DialogTitle => "Nueva serie";
    public override string? DialogSubtitle => "Sin TMDB ni AniList: tú pones las temporadas y los episodios. Después se puede vincular.";
    public override double DialogWidth => 620;

    [ObservableProperty]
    public partial string Title { get; set; } = title ?? "";

    [ObservableProperty]
    public partial string YearText { get; set; } = "";

    [ObservableProperty]
    public partial string SeasonSpec { get; set; } = "";

    [ObservableProperty]
    public partial string RuntimeText { get; set; } = "";

    [ObservableProperty]
    public partial string EpisodeTitles { get; set; } = "";

    [RelayCommand]
    private async Task CreateAsync()
    {
        ErrorMessage = null;
        int? year = null, runtime = null;
        if (YearText.Trim() is { Length: > 0 } y)
        {
            if (!int.TryParse(y, out var v)) { ErrorMessage = "El año no es válido."; return; }
            year = v;
        }
        if (RuntimeText.Trim() is { Length: > 0 } r)
        {
            if (!int.TryParse(r, out var v)) { ErrorMessage = "La duración debe ser un número de minutos."; return; }
            runtime = v;
        }
        IsBusy = true;
        try
        {
            var input = new SeriesInput(Title, null, year, null, null, null, AirStatus.Unknown, runtime, [], null);
            var id = await context.Service.CreateSeriesAsync(new NewSeriesRequest(input, PersonalStatus.Pending, SeasonSpec,
                string.IsNullOrWhiteSpace(EpisodeTitles) ? null : EpisodeTitles));
            Close(id);
        }
        catch (Exception e) { ErrorMessage = e.Message; }
        finally { IsBusy = false; }
    }
}
