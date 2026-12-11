using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts.Compressor;
using Koma.UI.Services;

namespace Koma.Compressor.Views.ViewModels;

/// <summary>Un CBZ de la carpeta «Por revisar». La portada se pide al módulo cuando se muestra.</summary>
public sealed partial class ReviewFile(ReviewFileDto dto, ICompressorService service) : ObservableObject
{
    private bool _coverRequested;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Name))] public partial string Path { get; set; } = dto.Path;
    public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);

    /// <summary>Carpeta dentro de «Por revisar» («Naruto», «Prison School\Volumen 27»); vacío si está suelto.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(FolderLabel), nameof(TopFolder), nameof(SubFolder))]
    public partial string Folder { get; set; } = dto.Folder;
    public string FolderLabel => Folder.Length == 0 ? "Sin carpeta" : Folder;

    /// <summary>La carpeta de primer nivel («Prison School»); vacío si está suelto. La lista se despliega por carpetas.</summary>
    public string TopFolder => TopOf(Folder);

    /// <summary>Lo que sigue dentro de la carpeta de primer nivel («Volumen 27»); vacío si está directamente en ella.</summary>
    public string SubFolder => Folder.Split('\\', 2) is [_, var rest] ? rest : "";

    public static string TopOf(string folder) => folder.Split('\\', 2)[0];
    [ObservableProperty] public partial string Info { get; set; } = Describe(dto);
    /// <summary>En «Listos», en la misma carpeta, ya hay uno con ese nombre.</summary>
    [ObservableProperty] public partial bool ExistsInDone { get; set; } = dto.ExistsInDone;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Cover))] public partial ImageSource? CoverImage { get; set; }

    public ImageSource? Cover
    {
        get
        {
            if (!_coverRequested)
            {
                _coverRequested = true;
                _ = LoadCoverAsync();
            }
            return CoverImage;
        }
    }

    public void Update(ReviewFileDto d)
    {
        Folder = d.Folder;
        Info = Describe(d);
        ExistsInDone = d.ExistsInDone;
    }

    /// <summary>Vuelve a pedir la portada (después de guardar el CBZ).</summary>
    public void Refresh(ReviewFileDto? d = null)
    {
        if (d is not null) Update(d);
        _coverRequested = false;
        OnPropertyChanged(nameof(Cover));
    }

    private async Task LoadCoverAsync()
    {
        try
        {
            var doc = await service.GetSummaryAsync(Path);
            if (doc.CoverName is not { } cover) return;
            var page = await service.GetPageImageAsync(Path, cover, 96, 136);
            CoverImage = await Task.Run(() => Images.FromJpeg(page?.Jpeg));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            CoverImage = null;
        }
    }

    private static string Describe(ReviewFileDto d) => d.Error ?? $"{d.Pages} págs." + (d.Chapters > 0 ? $" · {d.Chapters} caps." : "") + " · " + Format.Bytes(d.Size);
}

/// <summary>
/// Revisar: los CBZ de la carpeta «Por revisar» (también los de sus subcarpetas, agrupados por carpeta), uno por uno, en
/// el editor. «Listo» lo mueve a «Listos», a la misma carpeta en la que estaba; si ya hay uno con ese nombre, se comparan y
/// se elige (omitir, reemplazar o renombrar). Los datos de la serie se pueden pasar a los demás CBZ de la misma carpeta.
/// Los archivos los mueve el módulo y las preguntas van por
/// <see cref="IDialogService"/>.
/// </summary>
public sealed partial class ReviewViewModel : ObservableObject, INavigationAware
{
    private readonly CompressorContext _context;
    private readonly IDialogService _dialogs;
    private readonly IToastService? _toasts;
    private double _gridSize = 150;

    public ReviewViewModel(CompressorContext context, IDialogService dialogs, IToastService? toasts = null)
    {
        _context = context;
        _dialogs = dialogs;
        _toasts = toasts;
    }

    private ICompressorService Service => _context.Service;

    public ObservableCollection<ReviewFile> Files { get; } = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasFolders))] public partial string? ReviewFolder { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasFolders))] public partial string? DoneFolder { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SelectedFolderText))] public partial ReviewFile? Selected { get; private set; }
    /// <summary>Hay CBZ en subcarpetas: la lista se agrupa por carpeta.</summary>
    [ObservableProperty] public partial bool HasSubfolders { get; private set; }
    [ObservableProperty] public partial EditorViewModel? Editor { get; private set; }
    [ObservableProperty] public partial string CbzName { get; set; } = "";
    [ObservableProperty] public partial string Summary { get; private set; } = "";
    [ObservableProperty] public partial int ReviewCount { get; private set; }
    [ObservableProperty] public partial int DoneCount { get; private set; }
    [ObservableProperty] public partial string Search { get; set; } = "";
    [ObservableProperty] public partial string Message { get; private set; } = "";
    [ObservableProperty] public partial bool Busy { get; private set; }

    public bool HasFolders => ReviewFolder is not null && DoneFolder is not null;

    /// <summary>Carpetas de la lista que el usuario cerró («Naruto», «Prison School\Volumen 27»): siguen cerradas al releer.</summary>
    public HashSet<string> CollapsedFolders { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>La carpeta del abierto y adónde irá en Listos (vacío si está suelto).</summary>
    public string SelectedFolderText => Selected is { Folder.Length: > 0 } f ? f.Folder : "";

    partial void OnSearchChanged(string value) => _ = RefreshAsync();

    [RelayCommand]
    private void OpenReviewFolder()
    {
        if (ReviewFolder is { } d) _context.Show(d);
    }

    [RelayCommand]
    private void OpenDoneFolder()
    {
        if (DoneFolder is { } d) _context.Show(d);
    }

    /// <summary>Vuelve a leer la carpeta «Por revisar» (conserva el elegido si sigue ahí).</summary>
    [RelayCommand]
    public async Task RefreshAsync()
    {
        ReviewListing listing;
        try
        {
            listing = await Service.ListAsync(ReviewArea.Review, _context.CurrentFolders, Search.Trim());
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Message = "No se pudo leer «Por revisar»: " + Format.Error(e);
            return;
        }
        ReviewFolder = listing.ReviewFolder;
        DoneFolder = listing.DoneFolder;
        var keep = Selected?.Path;
        var existing = Files.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
        Files.Clear();
        // En el orden en que se ven las carpetas desplegables (Siguiente y Anterior las recorren igual). El módulo ya los da
        // en orden natural: solo se juntan los de cada carpeta de primer nivel, donde aparece la primera vez.
        var firstSeen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in listing.Files) firstSeen.TryAdd(ReviewFile.TopOf(d.Folder), firstSeen.Count);
        foreach (var d in listing.Files.OrderBy(f => firstSeen[ReviewFile.TopOf(f.Folder)]))
        {
            if (existing.TryGetValue(d.Path, out var file)) file.Update(d);
            else file = new ReviewFile(d, Service);
            Files.Add(file);
        }
        HasSubfolders = listing.Files.Any(f => f.Folder.Length > 0);
        ReviewCount = listing.Files.Count;
        DoneCount = listing.OtherCount;
        var folders = listing.Files.Select(x => x.Folder).Where(f => f.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        Summary = ReviewFolder is null
            ? "Falta la carpeta «Por revisar» (Ajustes › Rutas)."
            : $"{listing.Files.Count} por revisar" + (folders == 1 ? " en 1 carpeta" : folders > 1 ? $" en {folders} carpetas" : "")
              + (Search.Trim().Length > 0 ? " (filtrados)" : "") + $" · {listing.OtherCount} en Listos";
        // Con cambios sin guardar, el abierto sigue abierto aunque el filtro lo esconda.
        if (Selected is null || (!Files.Contains(Selected) && Editor is not { Dirty: true }))
        {
            Select(Files.FirstOrDefault(f => string.Equals(f.Path, keep, StringComparison.OrdinalIgnoreCase)) ?? Files.FirstOrDefault());
        }
    }

    /// <summary>Al cambiar de CBZ: si el abierto tiene cambios, se pregunta antes (guardar, descartar o quedarse).</summary>
    public async Task<bool> CanLeaveAsync()
    {
        if (Editor is not { Dirty: true } e) return true;
        var answer = await _dialogs.ChooseAsync("Revisar", $"«{e.Title}» tiene cambios sin guardar.", ["Guardar", "Descartar", "Seguir editando"]);
        if (answer is 2 or -1) return false;
        if (answer == 1) return true;
        await e.SaveAsync();
        return !e.Dirty;
    }

    /// <summary>Elegir otro CBZ de la lista (antes, lo del abierto). false si el usuario se quedó en el actual.</summary>
    public async Task<bool> SelectAsync(ReviewFile? file)
    {
        if (file == Selected) return true;
        if (!await CanLeaveAsync()) return false;
        // El nombre escrito arriba y no aplicado se aplica antes de pasar a otro (si no se puede, se queda).
        if (NamePending)
        {
            await RenameCbz();
            if (NamePending) return false;
        }
        Select(file);
        return true;
    }

    [RelayCommand]
    private Task Open(ReviewFile? file) => SelectAsync(file);

    private void Select(ReviewFile? value)
    {
        if (Editor is { } old)
        {
            _gridSize = old.GridSize;
            old.Close();
        }
        Selected = value;
        Message = "";
        if (value is null)
        {
            Editor = null;
            CbzName = "";
            return;
        }
        CbzName = value.Name;
        // Al revisar se empieza por la cuadrícula (con el tamaño de miniatura que se venía usando).
        // Los datos de la serie se pasan a los de su misma carpeta (con subcarpetas, cada una suele ser una serie).
        var editor = new EditorViewModel(_context, _dialogs, _toasts) { GridMode = true, GridSize = _gridSize, OthersCount = () => SameFolderAs(value).Count };
        editor.Saved += () => value.Refresh();
        editor.ApplyInfoToOthers += data => _ = ApplyInfoToOthersAsync(value, data);
        Editor = editor;
        _ = editor.OpenAsync(value.Path);
    }

    /// <summary>Los otros CBZ de la lista que están en la misma carpeta.</summary>
    private List<ReviewFile> SameFolderAs(ReviewFile file) =>
        Files.Where(f => f != file && string.Equals(f.Folder, file.Folder, StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>Los datos de la serie pasan a los demás CBZ de la misma carpeta (el módulo los reescribe uno por uno, comprobados).</summary>
    public async Task ApplyInfoToOthersAsync(ReviewFile current, ComicInfoDto data)
    {
        var targets = SameFolderAs(current);
        if (targets.Count == 0 || Busy) return;
        Busy = true;
        Message = $"Pasando los datos de la serie a {targets.Count} CBZ…";
        try
        {
            var result = await Service.PropagateSeriesInfoAsync(new PropagateRequest(data, targets.Select(t => t.Path).ToList()));
            Message = result.Message;
            foreach (var t in targets) t.Refresh();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Message = "No se pudieron pasar los datos: " + Format.Error(e);
        }
        finally
        {
            Busy = false;
        }
    }

    [RelayCommand]
    private Task NextFile() => Step(1);

    [RelayCommand]
    private Task PreviousFile() => Step(-1);

    private async Task Step(int step)
    {
        if (Files.Count == 0) return;
        var i = Selected is null ? -1 : Files.IndexOf(Selected);
        await SelectAsync(Files[Math.Clamp(i + step, 0, Files.Count - 1)]);
    }

    // ------------------------------------------------------------ renombrar el CBZ

    /// <summary>El nombre escrito arriba, sin «.cbz».</summary>
    private string Typed
    {
        get
        {
            var name = CbzName.Trim();
            return name.EndsWith(".cbz", StringComparison.OrdinalIgnoreCase) ? name[..^4].TrimEnd() : name;
        }
    }

    /// <summary>Se escribió otro nombre arriba y todavía no se aplicó.</summary>
    private bool NamePending => Selected is { } file && Typed.Length > 0 && Typed != file.Name;

    /// <summary>El nombre escrito arriba si sirve para un archivo; si no, null y el motivo en <see cref="Message"/>.</summary>
    private string? ValidName()
    {
        var name = Typed;
        if (name.Length == 0)
        {
            Message = "Escribe el nombre del CBZ.";
            return null;
        }
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            Message = "El nombre no puede llevar \\ / : * ? \" < > |.";
            return null;
        }
        return name;
    }

    [RelayCommand]
    private async Task RenameCbz()
    {
        if (Selected is not { } file || Editor is not { } editor) return;
        if (Typed == file.Name || ValidName() is not { } name) return;
        if (editor.Dirty)
        {
            await editor.SaveAsync();
            if (editor.Dirty) return;
        }
        try
        {
            editor.Close();
            var target = await Service.RenameAsync(file.Path, name);
            file.Path = target;
            editor.Path = target;
            CbzName = file.Name;
            Message = "";
            await editor.LoadAsync();
            await RefreshAsync();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Message = "No se pudo renombrar: " + Format.Error(e);
        }
    }

    // ------------------------------------------------------------ listo → a «Listos»

    /// <summary>El CBZ está revisado: se mueve a «Listos» (si ya hay uno con su nombre, se comparan y se elige).</summary>
    [RelayCommand]
    private async Task MarkReady()
    {
        if (Selected is not { } file || Editor is not { } editor || Busy) return;
        if (DoneFolder is null)
        {
            Message = "Falta la carpeta «Listos» (Ajustes › Rutas).";
            return;
        }
        if (editor.Dirty)
        {
            var answer = await _dialogs.ChooseAsync("Listo", "Tiene cambios sin guardar.", ["Guardar y mover", "Mover sin guardar", "Cancelar"]);
            if (answer is 2 or -1) return;
            if (answer == 0)
            {
                await editor.SaveAsync();
                if (editor.Dirty) return;
            }
        }
        // Llega a Listos con el nombre escrito arriba (aunque no se haya apretado Intro), en la misma carpeta que tenía.
        if (ValidName() is not { } name) return;
        Busy = true;
        var index = Files.IndexOf(file);
        try
        {
            editor.Close();
            var request = new MarkReadyRequest(file.Path, _context.CurrentFolders, name);
            var result = await Service.MarkReadyAsync(request);
            if (result.Status == MarkReadyStatus.Conflict && result.Conflict is { } conflict)
            {
                Busy = false;
                var choice = await _dialogs.ShowAsync<ConflictAnswer>(new ConflictDialogViewModel(conflict, Service, _dialogs)) ?? new ConflictAnswer(ConflictResolution.Skip);
                Busy = true;
                result = await Service.MarkReadyAsync(request with { OnConflict = choice.Choice, RenameTo = choice.NewName });
            }
            Message = result.Message;
            if (result.Status != MarkReadyStatus.Moved)
            {
                await editor.LoadAsync(); // sigue en Por revisar: vuelve a verse
                return;
            }
            Files.Remove(file);
            Selected = null;
            Select(Files.Count == 0 ? null : Files[Math.Min(index, Files.Count - 1)]);
            await RefreshAsync();
            // Después de abrir el siguiente (que limpia el aviso).
            Message = result.Message;
            _toasts?.Show(result.Message);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Message = "No se pudo mover: " + Format.Error(e);
        }
        finally
        {
            Busy = false;
        }
    }

    public void OnNavigatedTo(object? parameter) => _ = RefreshAsync();

    public void OnNavigatedFrom()
    {
    }
}
