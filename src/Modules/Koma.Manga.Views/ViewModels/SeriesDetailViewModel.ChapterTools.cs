using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts.Manga;
using Koma.UI.Services;

namespace Koma.Manga.Views.ViewModels;

/// <summary>
/// Ficha › Capítulos: la vista en lista (nombre, estado, páginas, lectura y su botón) o en cuadrícula de chips, y lo que
/// se hace con cada capítulo: leer, descargar, editar sus páginas y su nombre, agregarlo desde el equipo si falta y
/// mandarlo a la papelera.
/// </summary>
public sealed partial class SeriesDetailViewModel
{
    /// <summary>false: lista (una fila por capítulo); true: cuadrícula de chips (más compacta).</summary>
    [ObservableProperty]
    public partial bool ChapterGrid { get; set; }

    /// <summary>El botón de la fila: leer o seguir, descargar o, si no está en ninguna parte, agregarlo desde el equipo.</summary>
    [RelayCommand]
    private Task ChapterPrimaryAsync(ChapterChipViewModel? chip)
    {
        if (chip is null) return Task.CompletedTask;
        if (!chip.IsOnDisk && !chip.IsQueued && chip.State != CatalogChapterState.Available) return ImportChapterAsync(chip);
        return ChapterAsync(chip);
    }

    [RelayCommand]
    private Task ReadChapterAsync(ChapterChipViewModel? chip) => chip is { IsOnDisk: true } ? ChapterAsync(chip) : Task.CompletedTask;

    /// <summary>«Editar páginas y nombre…»: quitar o agregar páginas, ponerle imagen a una que falta, ordenarlas, número y título.</summary>
    [RelayCommand]
    private async Task EditChapterAsync(ChapterChipViewModel? chip)
    {
        if (chip?.LocalChapterId is not { } id) return;
        var dialog = new ChapterEditorDialogViewModel(Context, id, Title);
        _ = dialog.LoadAsync();
        if (await Dialogs.ShowAsync<bool>(dialog) || dialog.Changed) await TryAsync(RefreshChaptersAsync);
    }

    /// <summary>Agregar desde el equipo este capítulo (el número ya viene puesto).</summary>
    [RelayCommand]
    private Task ImportChapterAsync(ChapterChipViewModel? chip) => AddChapterFromDiskAsync(chip?.Number);

    /// <summary>«Agregar capítulo desde el equipo…» de la barra: propone el primer número que falta en disco.</summary>
    [RelayCommand]
    private Task AddChapterAsync() => AddChapterFromDiskAsync(Chips.FirstOrDefault(c => c.CanImport)?.Number);

    private async Task AddChapterFromDiskAsync(string? number)
    {
        if (Detail is null) return;
        var dialog = new AddChapterDialogViewModel(Context, SeriesId, Title, number ?? "");
        if (await Dialogs.ShowAsync<MangaChapterImport>(dialog) is not { } added) return;
        Toasts.Show($"Cap. {dialog.Number.Trim()} agregado ({MangaFormat.Plural(added.Pages, "página", "páginas")}).");
        await TryAsync(RefreshChaptersAsync);
    }

    /// <summary>Manda el archivo del capítulo a la papelera de Windows (se puede recuperar desde ahí).</summary>
    [RelayCommand]
    private async Task RecycleChapterAsync(ChapterChipViewModel? chip)
    {
        if (chip?.LocalChapterId is not { } id) return;
        if (!await Dialogs.ConfirmAsync("Mandar a la papelera", $"¿Mandar el cap. {chip.Number} a la papelera de Windows? Se puede recuperar desde ahí.", "A la papelera"))
            return;
        MangaRecycleResult? r = null;
        if (!await TryAsync(async () => r = await Tools.RecycleChaptersAsync([id]))) return;
        if (r!.Problems.Count > 0) Toasts.ShowError(r.Problems[0]);
        else Toasts.Show($"Cap. {chip.Number} en la papelera.");
        await TryAsync(RefreshChaptersAsync);
    }
}
