using System.Collections.ObjectModel;
using System.IO;
using System.IO.Compression;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts.Manga;
using Koma.UI.Services;

namespace Koma.Manga.Views.ViewModels;

/// <summary>
/// «Agregar desde el equipo» un capítulo: su número y un cómic (CBZ, CBR, 7z, PDF…) o una carpeta de imágenes. Se
/// copia a la carpeta de la serie (el original no se toca) y queda como cualquier capítulo en disco.
/// </summary>
public sealed partial class AddChapterDialogViewModel(MangaViewsContext context, int seriesId, string seriesTitle, string number) : DialogViewModel
{
    public const string ComicFilter = "Cómics y PDF|*.cbz;*.cbr;*.cb7;*.cbt;*.zip;*.rar;*.7z;*.tar;*.pdf|Todos|*.*";

    public override string DialogTitle => "Agregar un capítulo desde el equipo";
    public override string? DialogSubtitle => seriesTitle;
    public override double DialogWidth => 560;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddCommand))]
    public partial string Number { get; set; } = number;

    /// <summary>El cómic o la carpeta elegida.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SourceText), nameof(HasSource))]
    [NotifyCanExecuteChangedFor(nameof(AddCommand))]
    public partial string? Source { get; private set; }

    public bool HasSource => Source is not null;
    public string SourceText => Source is null ? "Todavía no elegiste nada." : Source;

    [RelayCommand]
    private void PickFile()
    {
        if (context.Dialogs.PickFile("El capítulo (un cómic)", ComicFilter) is { } file) Source = file;
    }

    [RelayCommand]
    private void PickFolder()
    {
        if (context.Dialogs.PickFolder("El capítulo (una carpeta con sus páginas)") is { } folder) Source = folder;
    }

    private bool CanAdd() => Source is not null && Number.Trim().Length > 0 && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanAdd))]
    private async Task AddAsync()
    {
        IsBusy = true;
        ErrorMessage = null;
        try
        {
            Close(await context.Tools.ImportChapterAsync(seriesId, Number.Trim(), Source!));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            ErrorMessage = e.Message;
        }
        finally { IsBusy = false; }
    }
}

/// <summary>Una página en el editor del capítulo: su miniatura (se lee del archivo cuando se ve) y si falta o está quitada.</summary>
public sealed partial class PageTileViewModel(MangaPageDto page, ChapterEditorDialogViewModel owner) : ObservableObject
{
    private bool _requested;

    public MangaPageDto Page { get; } = page;
    public int Index => Page.Index;
    public bool IsMissing => Page.Missing || Page.File is null;
    public bool IsExcluded => Page.Excluded;

    public string StateText => IsExcluded ? "Quitada" : IsMissing ? "Falta" : Page.Reason is { Length: > 0 } ? "Revisar" : "";
    public string Tip => $"Página {Index}" + (Page.Reason is { Length: > 0 } r ? $" · {r}" : "") + (Page.Bytes > 0 ? $" · {Page.Bytes / 1024} KB" : "");

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Thumb))]
    public partial ImageSource? ThumbImage { get; set; }

    /// <summary>La miniatura: se pide la primera vez que la lista la muestra.</summary>
    public ImageSource? Thumb
    {
        get
        {
            if (!_requested && !IsMissing)
            {
                _requested = true;
                owner.RequestThumb(this);
            }
            return ThumbImage;
        }
    }
}

/// <summary>
/// Editar un capítulo en disco (CBZ o carpeta): quitar páginas (publicidad, créditos; se pueden restaurar) o eliminarlas
/// del archivo, ponerle una imagen del equipo a una página que falta (o sustituirla), insertar páginas nuevas, moverlas,
/// darlo por completo y cambiar su número y su nombre. Cada cambio se aplica al momento: el módulo reescribe el capítulo en
/// un archivo aparte, lo comprueba y recién entonces reemplaza al original.
/// </summary>
public sealed partial class ChapterEditorDialogViewModel(MangaViewsContext context, int localChapterId, string seriesTitle) : DialogViewModel
{
    public const string ImageFilter = "Imágenes|*.jpg;*.jpeg;*.png;*.webp;*.gif;*.bmp;*.avif|Todos|*.*";

    private readonly SemaphoreSlim _thumbs = new(3);
    private string _path = "";
    private int _version;

    public override string DialogTitle => Heading;
    public override string? DialogSubtitle => seriesTitle;
    public override double DialogWidth => 960;

    public ObservableCollection<PageTileViewModel> Pages { get; } = [];

    /// <summary>Se cambió algo (la ficha vuelve a leer los capítulos al cerrar).</summary>
    public bool Changed { get; private set; }

    [ObservableProperty]
    public partial string Heading { get; private set; } = "Editar capítulo";

    [ObservableProperty]
    public partial string Number { get; set; } = "";

    [ObservableProperty]
    public partial string ChapterTitle { get; set; } = "";

    [ObservableProperty]
    public partial string Summary { get; private set; } = "";

    /// <summary>Lo último que se hizo («2 páginas quitadas»).</summary>
    [ObservableProperty]
    public partial string? Message { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanMarkComplete))]
    public partial int MissingCount { get; private set; }

    public bool CanMarkComplete => MissingCount > 0;

    private List<PageTileViewModel> Selection => [.. Pages.Where(p => p.IsSelected)];

    public async Task LoadAsync()
    {
        IsBusy = true;
        ErrorMessage = null;
        try
        {
            var pages = await context.Tools.GetChapterPagesAsync(localChapterId);
            _path = pages.Path;
            _version++;
            Heading = $"Capítulo {pages.Number}";
            Number = pages.Number ?? "";
            ChapterTitle = pages.Title ?? "";
            Pages.Clear();
            foreach (var p in pages.Pages) Pages.Add(new PageTileViewModel(p, this));
            MissingCount = pages.Pages.Count(p => (p.Missing || p.File is null) && !p.Excluded);
            var excluded = pages.Pages.Count(p => p.Excluded);
            Summary = MangaFormat.Plural(pages.Pages.Count, "página", "páginas")
                      + (excluded > 0 ? $" · {excluded} quitadas" : "") + (MissingCount > 0 ? $" · faltan {MissingCount}" : "");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            ErrorMessage = e.Message;
        }
        finally { IsBusy = false; }
    }

    /// <summary>Lee la imagen de la página del CBZ o de la carpeta y la reduce (de a tres a la vez, fuera de la interfaz).</summary>
    internal async void RequestThumb(PageTileViewModel tile)
    {
        var version = _version;
        var path = _path;
        await _thumbs.WaitAsync();
        try
        {
            if (version != _version) return;
            var image = await Task.Run(() => Thumbnail(path, tile.Page.File!));
            if (version == _version) tile.ThumbImage = image;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException or ArgumentException)
        {
            // sin miniatura: la página se ve igual con su número
        }
        finally { _thumbs.Release(); }
    }

    private static ImageSource? Thumbnail(string path, string file)
    {
        byte[] bytes;
        if (File.Exists(path))
        {
            using var zip = ZipFile.OpenRead(path);
            if (zip.GetEntry(file) is not { } entry) return null;
            using var s = entry.Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            bytes = ms.ToArray();
        }
        else bytes = File.ReadAllBytes(Path.Combine(path, Path.GetFileName(file)));
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.DecodePixelWidth = 150;
        bmp.StreamSource = new MemoryStream(bytes);
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    /// <summary>Hace un cambio en el módulo y vuelve a leer las páginas.</summary>
    private async Task ApplyAsync(Func<Task<string?>> change)
    {
        if (IsBusy) return;
        IsBusy = true;
        ErrorMessage = null;
        try
        {
            Message = await change();
            Changed = true;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            ErrorMessage = e.Message;
        }
        finally { IsBusy = false; }
        await LoadAsync();
    }

    private bool NeedsSelection(out List<PageTileViewModel> pages)
    {
        pages = Selection;
        if (pages.Count > 0) return true;
        ErrorMessage = "Elige primero una o más páginas (clic; con Ctrl o Mayús, varias).";
        return false;
    }

    /// <summary>Quitar: no se ven en el lector ni al exportar y no se vuelven a descargar (se pueden restaurar).</summary>
    [RelayCommand]
    private Task ExcludeAsync() => !NeedsSelection(out var pages) ? Task.CompletedTask
        : ApplyAsync(async () => Done(await context.Tools.UpdatePagesAsync(localChapterId, [.. pages.Select(p => p.Index)], MangaPageAction.Exclude), "quitada", "quitadas"));

    [RelayCommand]
    private Task RestoreAsync() => !NeedsSelection(out var pages) ? Task.CompletedTask
        : ApplyAsync(async () => Done(await context.Tools.UpdatePagesAsync(localChapterId, [.. pages.Select(p => p.Index)], MangaPageAction.Restore), "restaurada", "restauradas"));

    /// <summary>Eliminar: además se borran del archivo (no se deshace).</summary>
    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (!NeedsSelection(out var pages)) return;
        if (!await context.Dialogs.ConfirmAsync("Eliminar páginas",
                $"¿Eliminar {MangaFormat.Plural(pages.Count, "página", "páginas")} del archivo? No se puede deshacer; si solo quieres que no se vean, usa «Quitar».",
                "Eliminar")) return;
        await ApplyAsync(async () => Done(await context.Tools.UpdatePagesAsync(localChapterId, [.. pages.Select(p => p.Index)], MangaPageAction.Delete), "eliminada", "eliminadas"));
    }

    private static string Done(MangaPagesUpdate r, string one, string many) => r.Changed == 0 ? "No cambió nada." : $"{MangaFormat.Plural(r.Changed, "página", "páginas")} {(r.Changed == 1 ? one : many)}.";

    /// <summary>Poner una imagen del equipo en la página elegida (rellena la que falta o sustituye la que hay).</summary>
    [RelayCommand]
    private async Task PutImageAsync()
    {
        if (!NeedsSelection(out var pages)) return;
        if (pages.Count > 1)
        {
            ErrorMessage = "Para poner una imagen, elige una sola página.";
            return;
        }
        if (context.Dialogs.PickFile($"Imagen para la página {pages[0].Index}", ImageFilter) is not { } file) return;
        await ApplyAsync(async () =>
        {
            await context.Tools.PutPagesAsync(localChapterId, [new MangaPageFile(pages[0].Index, file)]);
            return $"Página {pages[0].Index} con la imagen nueva.";
        });
    }

    /// <summary>Insertar imágenes del equipo delante de la página elegida (sin elegir ninguna, al final).</summary>
    [RelayCommand]
    private async Task InsertAsync()
    {
        var before = Selection.FirstOrDefault()?.Index ?? Pages.Count + 1;
        var files = context.Dialogs.PickFiles(before > Pages.Count ? "Páginas para agregar al final" : $"Páginas para agregar antes de la {before}", ImageFilter);
        if (files.Count == 0) return;
        // En orden natural («2.jpg» antes que «10.jpg»), como las elige el usuario en la carpeta.
        var sorted = files.OrderBy(f => System.Text.RegularExpressions.Regex.Replace(Path.GetFileName(f), @"\d+", m => m.Value.PadLeft(10, '0')),
            StringComparer.OrdinalIgnoreCase).ToList();
        await ApplyAsync(async () =>
        {
            await context.Tools.InsertPagesAsync(localChapterId, before, sorted);
            return $"{MangaFormat.Plural(sorted.Count, "página agregada", "páginas agregadas")}.";
        });
    }

    [RelayCommand]
    private Task MoveLeftAsync() => MoveAsync(-1);

    [RelayCommand]
    private Task MoveRightAsync() => MoveAsync(1);

    private async Task MoveAsync(int delta)
    {
        if (!NeedsSelection(out var pages)) return;
        if (pages.Count > 1)
        {
            ErrorMessage = "Para mover, elige una sola página.";
            return;
        }
        var from = pages[0].Index;
        var to = from + delta;
        if (to < 1 || to > Pages.Count) return;
        var order = Enumerable.Range(1, Pages.Count).ToList();
        (order[from - 1], order[to - 1]) = (order[to - 1], order[from - 1]);
        await ApplyAsync(async () =>
        {
            await context.Tools.ReorderPagesAsync(localChapterId, order);
            return $"Página {from} movida al lugar {to}.";
        });
        if (to - 1 < Pages.Count) Pages[to - 1].IsSelected = true; // sigue elegida para moverla otra vez
    }

    /// <summary>Las páginas que faltan y el sitio ya no tiene pasan a quitadas: el capítulo cuenta como completo.</summary>
    [RelayCommand]
    private Task MarkCompleteAsync() => ApplyAsync(async () =>
    {
        await context.Tools.MarkChapterCompleteAsync(localChapterId);
        return "Capítulo dado por completo: las páginas que faltaban quedan quitadas.";
    });

    /// <summary>Número y nombre del capítulo (el archivo se renombra si cambia el número).</summary>
    [RelayCommand]
    private Task SaveInfoAsync() => ApplyAsync(async () =>
    {
        var r = await context.Tools.SetChapterInfoAsync(localChapterId, Number.Trim(), string.IsNullOrWhiteSpace(ChapterTitle) ? null : ChapterTitle.Trim());
        return r.Warning ?? "Número y nombre guardados.";
    });

    [RelayCommand]
    private void Done() => Close(Changed);
}
