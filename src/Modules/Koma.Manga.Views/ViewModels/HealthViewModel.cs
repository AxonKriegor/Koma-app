using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts.Manga;
using Koma.UI.Services;

namespace Koma.Manga.Views.ViewModels;

/// <summary>Una tarjeta del resumen de Salud (como en koma-demo.html › Salud).</summary>
public sealed record HealthCard(string Title, int Count, string Detail, string Kind)
{
    public string CountText => Count == 0 ? "OK" : MangaFormat.Number(Count);
}

/// <summary>Una serie con capítulos incompletos (se puede elegir para reintentar).</summary>
public sealed partial class HealthIncompleteRow(MangaHealthIncomplete item) : ObservableObject
{
    public MangaHealthIncomplete Item { get; } = item;
    public string Title => Item.Series.Title;
    public string Detail => $"{MangaFormat.Plural(Item.Incomplete, "capítulo incompleto", "capítulos incompletos")} · {Item.Series.SourceId}";

    [ObservableProperty]
    public partial bool IsSelected { get; set; } = true;
}

/// <summary>Un capítulo repetido en disco: sus copias, con la recomendada para conservar.</summary>
public sealed record HealthRepeatedRow(MangaHealthRepeated Item)
{
    public string Title => $"{Item.SeriesTitle} · Cap. {Item.Number}";
    public string Detail => string.Join("  |  ", Item.Copies.Select(c => $"{(c.Keep ? "✓ " : "")}{c.Group ?? "sin scan"} · {c.Pages} págs. · {MangaFormat.Size(c.Bytes)}"));
    public IReadOnlyList<int> ExtraCopies => Item.Copies.Where(c => !c.Keep).Select(c => c.LocalChapterId).ToList();
}

/// <summary>
/// Salud de la biblioteca (en solo lectura salvo las acciones): capítulos incompletos (se
/// reintentan), series que parecen la misma obra (se ofrecen para «Fusionar fuentes de una serie»), capítulos repetidos
/// (las copias de más van a la papelera, nunca se borran del todo), sin portada, listas para Listas, sin actualizar y
/// raras, y el estado de cada carpeta.
/// </summary>
public sealed partial class HealthViewModel(MangaViewsContext context) : MangaPageViewModel(context)
{
    public ObservableCollection<HealthCard> Cards { get; } = [];
    public ObservableCollection<HealthIncompleteRow> Incomplete { get; } = [];
    public ObservableCollection<MangaHealthDuplicate> Duplicates { get; } = [];
    public ObservableCollection<HealthRepeatedRow> Repeated { get; } = [];
    public ObservableCollection<MangaHealthNote> Notes { get; } = [];
    public ObservableCollection<MangaHealthNote> ReadyCandidates { get; } = [];
    public ObservableCollection<MangaFolderStatus> Folders { get; } = [];

    [ObservableProperty]
    public partial string? ElapsedText { get; private set; }

    protected override async Task OnLoadAsync(object? parameter)
    {
        var report = await Tools.AnalyzeHealthAsync();
        Apply(report);
    }

    private void Apply(MangaHealthReport r)
    {
        Cards.Clear();
        Cards.Add(new("Capítulos incompletos", r.Incomplete.Sum(i => i.Incomplete), "Páginas que fallaron al descargar; se pueden reintentar.", "bad"));
        Cards.Add(new("Series parecidas", r.Duplicates.Count, "La misma obra en dos fuentes: se pueden fusionar.", "warn"));
        Cards.Add(new("Capítulos repetidos", r.Repeated.Count, "El mismo capítulo en varias copias (otro scan).", "warn"));
        Cards.Add(new("Sin portada", r.NoCover.Count, "Series sin imagen de portada.", "info"));
        Cards.Add(new("Para Listas", r.ReadyCandidates.Count, "Terminadas y completas: se pueden pasar a Listas.", "info"));
        Cards.Add(new("Sin actualizar", r.Stale.Count + r.Odd.Count, "Series que hace mucho no se revisan o con datos raros.", "info"));

        Incomplete.Clear();
        foreach (var i in r.Incomplete) Incomplete.Add(new HealthIncompleteRow(i));
        Duplicates.Clear();
        foreach (var d in r.Duplicates) Duplicates.Add(d);
        Repeated.Clear();
        foreach (var x in r.Repeated) Repeated.Add(new HealthRepeatedRow(x));
        ReadyCandidates.Clear();
        foreach (var n in r.ReadyCandidates) ReadyCandidates.Add(n);
        Notes.Clear();
        foreach (var n in r.NoCover.Concat(r.Stale).Concat(r.Odd)) Notes.Add(n);
        Folders.Clear();
        foreach (var f in r.Folders) Folders.Add(f);
        ElapsedText = $"Revisada en {r.Elapsed.TotalSeconds:0.0} s";
    }

    [RelayCommand]
    private async Task RetryIncompleteAsync()
    {
        var ids = Incomplete.Where(i => i.IsSelected).Select(i => i.Item.Series.Id).ToList();
        if (ids.Count == 0) return;
        MangaDiskJobResult? r = null;
        if (!await TryAsync(async () => r = await Tools.RetryIncompleteAsync(ids))) return;
        Toasts.Show($"{MangaFormat.Plural(r!.Added, "capítulo", "capítulos")} de nuevo a la cola");
        await LoadAsync();
    }

    /// <summary>Dos series que parecen la misma obra: la segunda aporta sus capítulos a la primera.</summary>
    [RelayCommand]
    private async Task MergeAsync(MangaHealthDuplicate? pair)
    {
        if (pair is null) return;
        if (!await Dialogs.ConfirmAsync("Fusionar fuentes de una serie",
                $"«{pair.Other.Title}» ({pair.Other.SourceId}) aportará a «{pair.Keep.Title}» ({pair.Keep.SourceId}) los capítulos que le falten. Motivo: {pair.Reason}.",
                "Fusionar", danger: false)) return;
        if (!await TryAsync(() => Tools.AddToMergeAsync(pair.Keep.Id, pair.Other.Id))) return;
        Duplicates.Remove(pair);
        Toasts.Show("Fuentes fusionadas");
    }

    /// <summary>Manda a la papelera las copias de más de un capítulo repetido (se conserva la recomendada).</summary>
    [RelayCommand]
    private async Task RecycleCopiesAsync(HealthRepeatedRow? row)
    {
        if (row is null || row.ExtraCopies.Count == 0) return;
        if (!await Dialogs.ConfirmAsync("Mandar copias a la papelera",
                $"Se mandan a la papelera de Windows {MangaFormat.Plural(row.ExtraCopies.Count, "copia", "copias")} de «{row.Title}» y se conserva la marcada con ✓. Se pueden recuperar desde la papelera.",
                "Mandar a la papelera")) return;
        MangaRecycleResult? r = null;
        if (!await TryAsync(async () => r = await Tools.RecycleCopiesAsync(row.ExtraCopies))) return;
        Repeated.Remove(row);
        if (r!.Problems.Count > 0) await Dialogs.MessageAsync("Algunas copias no se pudieron mover", string.Join(Environment.NewLine, r.Problems), DialogKind.Warning);
        else Toasts.Show($"{MangaFormat.Plural(r.Recycled, "copia", "copias")} en la papelera");
    }

    [RelayCommand]
    private async Task MoveToReadyAsync(MangaHealthNote? note)
    {
        if (note is null) return;
        if (!await TryAsync(() => Downloads.MoveToReadyAsync(note.Series.Id))) return;
        ReadyCandidates.Remove(note);
        Toasts.Show($"«{note.Series.Title}» pasa a Listas (carril de disco)");
    }

    [RelayCommand]
    private void Open(int seriesId) => OpenSeries(seriesId);

    /// <summary>«Revisar de nuevo».</summary>
    [RelayCommand]
    private Task ReloadAsync() => LoadAsync();

    [RelayCommand]
    private async Task ReindexAsync()
    {
        if (!await Dialogs.ConfirmAsync("Releer la biblioteca",
                "Se vuelve a leer entera la biblioteca. Normalmente no hace falta: los cambios se detectan solos. Puede tardar varios minutos.", "Releer", danger: false))
            return;
        var count = 0;
        if (await TryAsync(async () => count = await Tools.ReindexLibraryAsync()))
            Toasts.Show($"Biblioteca releída: {MangaFormat.Plural(count, "capítulo", "capítulos")}");
    }
}
