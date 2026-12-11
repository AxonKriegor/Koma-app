using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts.Manga;

namespace Koma.Manga.Views.ViewModels;

public sealed partial class SeriesDetailViewModel
{
    // ===================== Reglas (Taller por serie) y datos propios =====================

    public IReadOnlyList<FilterOption<MangaReadStatus>> ReadStatusOptions { get; } =
        Enum.GetValues<MangaReadStatus>().Select(s => new FilterOption<MangaReadStatus>(MangaFormat.ReadStatus(s), s)).ToList();

    /// <summary>Scan preferido de la regla («» = cualquiera).</summary>
    [ObservableProperty]
    public partial string RulePreferredGroup { get; set; } = "";

    [ObservableProperty]
    public partial string RuleFromChapter { get; set; } = "";

    [ObservableProperty]
    public partial bool RuleAutoDownload { get; set; }

    [ObservableProperty]
    public partial bool RuleMoveToReady { get; set; }

    [ObservableProperty]
    public partial string RuleMaxPages { get; set; } = "";

    [ObservableProperty]
    public partial bool RuleSkipEmpty { get; set; }

    /// <summary>Taller por serie (D-06): optimizar a WebP cada capítulo al terminar su descarga.</summary>
    [ObservableProperty]
    public partial bool RuleOptimizeAfterDownload { get; set; }

    /// <summary>Calidad WebP de la serie («» = la general de Descargas).</summary>
    [ObservableProperty]
    public partial string RuleOptimizeQuality { get; set; } = "";

    /// <summary>Nota del usuario, de 0 (sin valorar) a 10 (medias estrellas, como el control <c>StarRating</c>).</summary>
    [ObservableProperty]
    public partial int Rating { get; set; }

    [ObservableProperty]
    public partial MangaReadStatus ReadStatus { get; set; }

    [ObservableProperty]
    public partial string UserNote { get; set; } = "";

    [ObservableProperty]
    public partial bool IsAdult { get; set; }

    private bool _loadingRules;

    public string FolderText => Detail is null ? "" : $"{(Detail.Root == MangaRoot.Ready ? "Listas" : "Biblioteca")} › {Detail.FolderName ?? Detail.Title}";

    private void LoadRules(MangaSeriesDetail detail)
    {
        _loadingRules = true;
        try
        {
            var r = detail.Rules;
            RulePreferredGroup = r.PreferredGroup ?? "";
            RuleFromChapter = r.FromChapter ?? "";
            RuleAutoDownload = r.AutoDownload;
            RuleMoveToReady = r.MoveToReadyWhenDone;
            RuleMaxPages = r.MaxPages?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";
            RuleSkipEmpty = r.SkipEmpty;
            RuleOptimizeAfterDownload = r.OptimizeAfterDownload;
            RuleOptimizeQuality = r.OptimizeQuality?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";
            Rating = detail.Rating ?? 0;
            ReadStatus = detail.ReadStatus;
            UserNote = detail.UserNote ?? "";
            IsAdult = detail.IsAdult;
        }
        finally { _loadingRules = false; }
        OnPropertyChanged(nameof(FolderText));
    }

    /// <summary>Las reglas escritas; null y un aviso si algún número no es válido.</summary>
    internal MangaRulesDto? ReadRules()
    {
        int? maxPages = null;
        if (!string.IsNullOrWhiteSpace(RuleMaxPages))
        {
            if (!int.TryParse(RuleMaxPages.Trim(), out var m) || m <= 0)
            {
                Toasts.ShowError("El máximo de páginas tiene que ser un número mayor que 0 (o vacío: sin límite).");
                return null;
            }
            maxPages = m;
        }
        if (!string.IsNullOrWhiteSpace(RuleFromChapter) && !MangaFormat.TryParseChapter(RuleFromChapter, out _))
        {
            Toasts.ShowError("«Descargar desde» tiene que ser un número de capítulo (o vacío).");
            return null;
        }
        int? quality = null;
        if (!string.IsNullOrWhiteSpace(RuleOptimizeQuality))
        {
            if (!int.TryParse(RuleOptimizeQuality.Trim(), out var q) || q is < 50 or > 100)
            {
                Toasts.ShowError("La calidad WebP tiene que ser un número entre 50 y 100 (o vacío: la general de Descargas).");
                return null;
            }
            quality = q;
        }
        return new MangaRulesDto(
            string.IsNullOrWhiteSpace(RulePreferredGroup) ? null : RulePreferredGroup.Trim(),
            string.IsNullOrWhiteSpace(RuleFromChapter) ? null : RuleFromChapter.Trim(),
            RuleAutoDownload, RuleMoveToReady, maxPages, RuleSkipEmpty, RuleOptimizeAfterDownload, quality);
    }

    [RelayCommand]
    private async Task SaveRulesAsync()
    {
        if (ReadRules() is not { } rules) return;
        if (!await TryAsync(() => Library.SetRulesAsync(SeriesId, rules))) return;
        Toasts.Show("Reglas guardadas");
        await TryAsync(ReloadDetailAsync);
    }

    [RelayCommand]
    private async Task SavePersonalAsync()
    {
        var data = new MangaPersonalDto(Rating == 0 ? null : Rating, string.IsNullOrWhiteSpace(UserNote) ? null : UserNote.Trim(), ReadStatus);
        if (await TryAsync(() => Library.SetPersonalAsync(SeriesId, data))) Toasts.Show("Guardado");
    }

    // El estado de lectura y la nota con estrellas se guardan al cambiar.
    partial void OnReadStatusChanged(MangaReadStatus value)
    {
        if (!_loadingRules && SeriesId > 0) _ = SavePersonalAsync();
    }

    partial void OnRatingChanged(int value)
    {
        if (!_loadingRules && SeriesId > 0) _ = SavePersonalAsync();
    }

    partial void OnIsAdultChanged(bool value)
    {
        if (!_loadingRules && SeriesId > 0) _ = TryAsync(() => Library.SetAdultAsync(SeriesId, value));
    }
}
