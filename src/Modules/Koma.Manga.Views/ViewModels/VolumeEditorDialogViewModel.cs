using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts.Manga;
using Koma.UI.Services;

namespace Koma.Manga.Views.ViewModels;

/// <summary>Un tomo en el editor: número, nombre opcional y su tramo (o la lista de capítulos, si se armó así).</summary>
public sealed partial class VolumeRowViewModel : ObservableObject
{
    [ObservableProperty]
    public partial string Number { get; set; } = "";

    [ObservableProperty]
    public partial string Label { get; set; } = "";

    [ObservableProperty]
    public partial string From { get; set; } = "";

    [ObservableProperty]
    public partial string To { get; set; } = "";

    /// <summary>Si el tomo es una lista de capítulos (no un tramo), los números; null si es un tramo.</summary>
    public IReadOnlyList<string>? Chapters { get; init; }

    public bool IsList => Chapters is { Count: > 0 };

    public string ListText => IsList ? "Caps. " + string.Join(", ", Chapters!.Take(12)) + (Chapters!.Count > 12 ? "…" : "") : "";

    public static VolumeRowViewModel Of(MangaVolumeDto v) => new()
    {
        Number = v.Number.ToString(CultureInfo.InvariantCulture), Label = v.Label ?? "", From = v.From ?? "", To = v.To ?? "", Chapters = v.Chapters,
    };
}

/// <summary>
/// «Organizar tomos» de una serie: armarlos a mano (tramos desde–hasta), repartir cada N capítulos (como tomos fijos que
/// suman solos los capítulos nuevos, o como tramos para retocar) o copiar los tomos de la obra. Los capítulos que quedan
/// sin tomo se avisan antes de guardar.
/// </summary>
public sealed partial class VolumeEditorDialogViewModel(MangaViewsContext context, int seriesId, string title) : DialogViewModel
{
    public override string DialogTitle => "Organizar tomos";
    public override string? DialogSubtitle => title;
    public override double DialogWidth => 640;

    public ObservableCollection<VolumeRowViewModel> Rows { get; } = [];

    private IReadOnlyList<MangaVolumeDto> _work = [];
    private IReadOnlyList<string> _chapters = [];
    private bool _hadPlan;

    /// <summary>true: tomos de tamaño fijo (cada <see cref="PerVolume"/> capítulos); false: armados a mano.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsManual), nameof(FixedSummary))]
    public partial bool IsFixed { get; set; }

    public bool IsManual => !IsFixed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FixedSummary))]
    public partial string PerVolume { get; set; } = "10";

    public bool HasWork => _work.Count > 0;
    public string WorkLabel => $"Usar los tomos de la obra ({_work.Count})";
    public bool CanClear => _hadPlan;
    public bool HasRows => Rows.Count > 0;

    public string FixedSummary => TryPerVolume(out var n) && _chapters.Count > 0
        ? $"{MangaFormat.Plural(Split(_chapters, n).Count, "tomo", "tomos")} con los capítulos de ahora; los nuevos se suman solos."
        : "Los capítulos nuevos se suman solos al tomo que les toca.";

    public async Task LoadAsync()
    {
        IsBusy = true;
        ErrorMessage = null;
        try
        {
            var plan = await context.Library.GetVolumePlanAsync(seriesId);
            if (plan is null)
            {
                ErrorMessage = "La serie ya no está en la biblioteca.";
                return;
            }
            _work = plan.WorkVolumes;
            _chapters = plan.Chapters;
            _hadPlan = plan.Volumes.Count > 0 || plan.ChaptersPerVolume is not null;
            Rows.Clear();
            foreach (var v in plan.Volumes) Rows.Add(VolumeRowViewModel.Of(v));
            IsFixed = plan.Volumes.Count == 0 && plan.ChaptersPerVolume is not null;
            if (plan.ChaptersPerVolume is { } n) PerVolume = n.ToString(CultureInfo.InvariantCulture);
            OnPropertyChanged(nameof(HasWork));
            OnPropertyChanged(nameof(WorkLabel));
            OnPropertyChanged(nameof(CanClear));
            OnPropertyChanged(nameof(HasRows));
            OnPropertyChanged(nameof(FixedSummary));
        }
        catch (Exception e) { ErrorMessage = e.Message; }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private void SetManual() => IsFixed = false;

    [RelayCommand]
    private void SetFixed() => IsFixed = true;

    [RelayCommand]
    private void AddRow()
    {
        var next = Rows.Select(r => int.TryParse(r.Number, out var n) ? n : 0).DefaultIfEmpty(0).Max() + 1;
        // Empieza en el capítulo siguiente al último tomo.
        var lastTo = Rows.Select(r => MangaFormat.ChapterValue(r.To)).Where(v => v is not null).DefaultIfEmpty(null).Max();
        var from = _chapters.FirstOrDefault(c => MangaFormat.ChapterValue(c) is { } v && (lastTo is null || v > lastTo)) ?? "";
        Rows.Add(new VolumeRowViewModel { Number = next.ToString(CultureInfo.InvariantCulture), From = from });
        OnPropertyChanged(nameof(HasRows));
    }

    [RelayCommand]
    private void RemoveRow(VolumeRowViewModel? row)
    {
        if (row is null) return;
        Rows.Remove(row);
        OnPropertyChanged(nameof(HasRows));
    }

    /// <summary>«Repartir cada N»: tramos de N capítulos (por número) con los capítulos de ahora, para retocarlos.</summary>
    [RelayCommand]
    private void SplitEvery()
    {
        if (!TryPerVolume(out var n))
        {
            ErrorMessage = "Escribe cuántos capítulos lleva cada tomo (de 1 a 500).";
            return;
        }
        ErrorMessage = null;
        Replace(Split(_chapters, n));
        IsFixed = false;
    }

    [RelayCommand]
    private void UseWork()
    {
        ErrorMessage = null;
        Replace(_work);
        IsFixed = false;
    }

    /// <summary>Sin tomos propios: la ficha vuelve a los tomos de la obra (o a bloques de 10).</summary>
    [RelayCommand]
    private async Task ClearAsync()
    {
        if (!await context.Dialogs.ConfirmAsync("Quitar los tomos propios", "La serie vuelve a agruparse con los tomos de la obra o de a 10 capítulos.",
                "Quitar", danger: false)) return;
        if (await SaveCoreAsync([], null)) Close(true);
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        ErrorMessage = null;
        if (IsFixed)
        {
            if (!TryPerVolume(out var n))
            {
                ErrorMessage = "Escribe cuántos capítulos lleva cada tomo (de 1 a 500).";
                return;
            }
            if (await SaveCoreAsync([], n)) Close(true);
            return;
        }
        var volumes = new List<MangaVolumeDto>();
        foreach (var r in Rows)
        {
            if (!int.TryParse(r.Number.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 1)
            {
                ErrorMessage = $"«{r.Number}» no sirve como número de tomo: usa 1, 2, 3…";
                return;
            }
            volumes.Add(r.IsList
                ? new MangaVolumeDto(number, Blank(r.Label), null, null, r.Chapters)
                : new MangaVolumeDto(number, Blank(r.Label), Blank(r.From), Blank(r.To)));
        }
        if (await SaveCoreAsync(volumes, null)) Close(true);
    }

    /// <summary>Comprueba; si quedan capítulos sin tomo, pregunta; y guarda. false si no se guardó.</summary>
    private async Task<bool> SaveCoreAsync(IReadOnlyList<MangaVolumeDto> volumes, int? perVolume)
    {
        IsBusy = true;
        try
        {
            var check = await context.Library.SaveVolumePlanAsync(seriesId, volumes, perVolume, save: false);
            if (check.Problems.Count > 0)
            {
                ErrorMessage = string.Join("\n", check.Problems.Take(4));
                return false;
            }
            if (check.Uncovered.Count > 0 && !await context.Dialogs.ConfirmAsync("Capítulos sin tomo",
                    $"{MangaFormat.Plural(check.Uncovered.Count, "capítulo queda", "capítulos quedan")} sin tomo ({Short(check.Uncovered)}). " +
                    "Se muestran en «Sin tomo».", "Guardar igual", danger: false))
                return false;
            var saved = await context.Library.SaveVolumePlanAsync(seriesId, volumes, perVolume, save: true);
            if (!saved.Saved)
            {
                ErrorMessage = string.Join("\n", saved.Problems.Take(4));
                return false;
            }
            return true;
        }
        catch (Exception e)
        {
            ErrorMessage = e.Message;
            return false;
        }
        finally { IsBusy = false; }
    }

    private void Replace(IEnumerable<MangaVolumeDto> volumes)
    {
        Rows.Clear();
        foreach (var v in volumes) Rows.Add(VolumeRowViewModel.Of(v));
        OnPropertyChanged(nameof(HasRows));
    }

    private bool TryPerVolume(out int n) =>
        int.TryParse(PerVolume.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out n) && n is >= 1 and <= 500;

    /// <summary>Tomo de un capítulo con N por tomo: 1…N en el 1, N+1…2N en el 2 (lo de antes del 1, en el 1). Igual que el módulo.</summary>
    internal static int FixedVolume(decimal value, int size) => value < 1 ? 1 : (int)Math.Floor((value - 1) / size) + 1;

    internal static List<MangaVolumeDto> Split(IReadOnlyList<string> chapters, int size) =>
        chapters.Select(c => (Text: c, Value: MangaFormat.ChapterValue(c))).Where(c => c.Value is not null)
            .GroupBy(c => FixedVolume(c.Value!.Value, size)).OrderBy(g => g.Key)
            .Select(g => new MangaVolumeDto(g.Key, null, g.MinBy(c => c.Value)!.Text, g.MaxBy(c => c.Value)!.Text))
            .ToList();

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static string Short(IReadOnlyList<string> numbers) => string.Join(", ", numbers.Take(8)) + (numbers.Count > 8 ? "…" : "");
}
