using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts;
using Koma.Contracts.Manga;
using Koma.UI.Services;

namespace Koma.Manga.Views.ViewModels;

/// <summary>Mi Biblioteca: agregar mangas desde el disco, el Explorador, Listas y la búsqueda de carátulas en AniList.</summary>
public sealed partial class LibraryViewModel
{
    public const string ComicFilter = "Cómics y PDF|*.cbz;*.cbr;*.cb7;*.cbt;*.zip;*.rar;*.7z;*.tar;*.pdf|Todos|*.*";

    private bool _prepared;
    private bool _fillingAniList;

    /// <summary>Lo que se está haciendo ahora («Copiando…», «Buscando en AniList…»); vacío si nada.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWorking))]
    public partial string Busy { get; private set; } = "";

    public bool IsWorking => Busy.Length > 0;

    /// <summary>Series en Listas (el enlace de arriba solo se ve si hay alguna).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasReady), nameof(ReadyText))]
    public partial int ReadyCount { get; private set; }

    public bool HasReady => !IsReady && ReadyCount > 0;
    public string ReadyText => $"Listas · {MangaFormat.Number(ReadyCount)}";

    /// <summary>
    /// Todo lo que está en la carpeta tiene ficha: si alguna vez se apagó la creación de fichas para lo copiado a mano, se
    /// vuelve a encender (y se crean las que faltan). También trae cuántas series hay en Listas.
    /// </summary>
    private async Task PrepareLibraryAsync()
    {
        if (!_prepared)
        {
            _prepared = true;
            if (!(await Library.GetLibraryOptionsAsync()).AutoLocalSeries) await Library.SetLibraryOptionsAsync(new MangaLibraryOptions(true));
        }
        ReadyCount = (await Library.GetOverviewAsync()).ReadySeries;
    }

    [RelayCommand]
    private Task AddFolderAsync() =>
        Dialogs.PickFolder("Agregar a tu biblioteca (se copia con todo lo que tiene)") is { } folder ? AddPathsAsync([folder]) : Task.CompletedTask;

    [RelayCommand]
    private Task AddComicsAsync()
    {
        var files = Dialogs.PickFiles("Agregar cómics a tu biblioteca", ComicFilter);
        return files.Count == 0 ? Task.CompletedTask : AddPathsAsync(files);
    }

    /// <summary>Copia a la biblioteca lo elegido o lo que se soltó encima; el módulo lo indexa y crea sus fichas.</summary>
    public async Task AddPathsAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0 || IsWorking || IsReady) return;
        Busy = "Copiando…";
        try
        {
            var progress = new Progress<string>(name => Busy = $"Copiando «{name}»…");
            LibraryFilesAdded? result = null;
            if (!await TryAsync(async () => result = await Context.Files.AddAsync(paths, progress))) return;
            if (result!.Added.Count > 0)
                Toasts.Show(result.Added.Count == 1
                    ? $"Agregado «{System.IO.Path.GetFileName(result.Added[0])}». Su carátula se busca en AniList."
                    : $"Agregados {result.Added.Count} elementos. Sus carátulas se buscan en AniList.");
            if (result.Skipped.Count > 0)
                await Dialogs.MessageAsync("Algunos no se agregaron", string.Join("\n", result.Skipped.Take(12)), DialogKind.Warning);
        }
        finally { Busy = ""; }
    }

    [RelayCommand]
    private void ShowInExplorer() => Context.Files.ShowInExplorer();

    /// <summary>Un cómic de cualquier lugar, en el lector (no se agrega).</summary>
    [RelayCommand]
    private async Task OpenOtherFileAsync()
    {
        if (Dialogs.PickFile("Abrir en el lector", ComicFilter) is { } path) await TryAsync(() => Context.Reader.OpenAsync(ReadRequest.ForFile(path, null)));
    }

    [RelayCommand]
    private void GoToReady() => Context.Navigation.NavigateTo(MangaViews.ReadyKey);

    /// <summary>«Buscar carátulas en AniList»: las series que nunca se buscaron, al ritmo de AniList.</summary>
    [RelayCommand]
    private async Task FillAniListAsync()
    {
        if (IsWorking) return;
        _fillingAniList = true;
        Busy = "Buscando en AniList…";
        try
        {
            MangaMetadataBatch? r = null;
            if (!await TryAsync(async () => r = await Tools.FillMetadataAsync())) return;
            if (r!.Done == 0) Toasts.Show("Todas las series ya tienen sus datos de AniList.");
            else Toasts.Show($"AniList: {MangaFormat.Plural(r.Found, "serie encontrada", "series encontradas")}"
                             + (r.NotFound > 0 ? $", {MangaFormat.Plural(r.NotFound, "sin encontrar", "sin encontrar")}" : "")
                             + (r.Stopped ? ". Se detuvo por problemas de red; vuelve a intentarlo más tarde." : "."));
            await ReloadAsync();
        }
        finally
        {
            _fillingAniList = false;
            Busy = "";
        }
    }
}
