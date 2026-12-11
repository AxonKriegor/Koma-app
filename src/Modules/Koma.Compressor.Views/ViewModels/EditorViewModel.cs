using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts.Compressor;
using Koma.UI.Services;

namespace Koma.Compressor.Views.ViewModels;

/// <summary>Un archivo del CBZ en el editor. La miniatura se pide al módulo la primera vez que se muestra.</summary>
public sealed partial class EntryItem(CbzEntryDto entry, EditorViewModel owner) : ObservableObject
{
    private bool _thumbRequested;

    /// <summary>El nombre que tiene en el archivo guardado (con el que se le piden las imágenes al módulo).</summary>
    public string OriginalName { get; } = entry.Name;
    public long Bytes { get; } = entry.Size;
    public string Size => Format.Bytes(Bytes);
    public bool IsImage => IsImageName(Name);
    /// <summary>Carpeta (capítulo) dentro del CBZ; vacío si va suelta.</summary>
    public string Chapter => Name.LastIndexOf('/') is var i and >= 0 ? Name[..i] : "";
    public string FileName => Name[(Name.LastIndexOf('/') + 1)..];
    public string ChapterLabel => Chapter.Length == 0 ? "Páginas sueltas" : Chapter;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsImage), nameof(Chapter), nameof(FileName), nameof(ChapterLabel))]
    public partial string Name { get; set; } = entry.Name;

    [ObservableProperty] public partial bool IsCover { get; set; }
    [ObservableProperty] public partial int Number { get; set; }
    [ObservableProperty] public partial string Dimensions { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Thumb))] public partial ImageSource? ThumbImage { get; set; }

    /// <summary>Miniatura: se pide (en segundo plano) cuando la lista la muestra por primera vez.</summary>
    public ImageSource? Thumb
    {
        get
        {
            if (!_thumbRequested && IsImage)
            {
                _thumbRequested = true;
                owner.RequestThumb(this);
            }
            return ThumbImage;
        }
    }

    internal static bool IsImageName(string name) => Path.GetExtension(name).ToLowerInvariant() is
        ".jpg" or ".jpeg" or ".png" or ".webp" or ".gif" or ".avif" or ".bmp" or ".jxl" or ".heic" or ".heif" or ".tif" or ".tiff";
}

/// <summary>Un capítulo (carpeta) del CBZ.</summary>
public sealed class ChapterItem(string name, int pages)
{
    public string Name { get; } = name;
    public string Label => Name.Length == 0 ? "Páginas sueltas" : Name;
    public bool CanRename => Name.Length > 0;
    public int Pages { get; } = pages;
}

/// <summary>
/// Ver y editar un CBZ: páginas en una tira con miniaturas (por capítulo) y la página en grande, o en cuadrícula;
/// renombrar páginas y capítulos, eliminar, elegir la portada, renumerar y editar el ComicInfo.xml. Los cambios se quedan
/// aquí hasta «Guardar», que manda al módulo los nombres que quedan (y los datos) y él reescribe el CBZ comprobado antes de
/// reemplazar el original. Las páginas no están en memoria en la
/// ventana: se piden reducidas al módulo cuando se ven.
/// </summary>
public sealed partial class EditorViewModel : ObservableObject, INavigationAware
{
    private readonly CompressorContext _context;
    private readonly IDialogService _dialogs;
    private readonly IToastService? _toasts;
    private List<EntryItem> _selection = [];
    private CancellationTokenSource _life = new();
    private readonly SemaphoreSlim _thumbGate = new(4);
    private readonly Dictionary<EntryItem, ImageSource> _big = [];
    private readonly LinkedList<EntryItem> _bigOrder = new();
    private int _previewVersion;
    private DateTime _modified;
    private bool _metadataChanged;
    private bool _manifestAccepted;

    public EditorViewModel(CompressorContext context, IDialogService dialogs, IToastService? toasts = null)
    {
        _context = context;
        _dialogs = dialogs;
        _toasts = toasts;
    }

    private ICompressorService Service => _context.Service;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(Title), nameof(HasFile))] public partial string Path { get; set; } = "";
    public string Title => Path.Length == 0 ? "Editor de CBZ" : System.IO.Path.GetFileName(Path);
    public bool HasFile => Path.Length > 0;

    public ObservableCollection<EntryItem> Entries { get; } = [];
    public ObservableCollection<EntryItem> Pages { get; } = [];
    public ObservableCollection<EntryItem> Others { get; } = [];
    public ObservableCollection<ChapterItem> Chapters { get; } = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(PageText))] public partial EntryItem? Current { get; set; }
    [ObservableProperty] public partial ImageSource? Preview { get; private set; }
    [ObservableProperty] public partial string RenameText { get; set; } = "";
    [ObservableProperty] public partial bool Dirty { get; private set; }
    [ObservableProperty] public partial string Status { get; private set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Idle))] public partial bool Busy { get; private set; }
    /// <summary>Es un capítulo descargado por Koma: su chapter.json usa los nombres de las páginas.</summary>
    [ObservableProperty] public partial bool HasManifest { get; private set; }
    [ObservableProperty] public partial string ManifestWarning { get; private set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DeleteText))] public partial int SelectedCount { get; private set; }
    [ObservableProperty] public partial string Error { get; private set; } = "";
    [ObservableProperty] public partial bool GridMode { get; set; }
    [ObservableProperty] public partial double GridSize { get; set; } = 150;
    /// <summary>Los datos del CBZ (ComicInfo.xml): serie, número, autores…</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(InfoText), nameof(HasInfo))] public partial ComicInfoDto Metadata { get; private set; } = new();

    public bool Idle => !Busy;
    public bool HasInfo => !Metadata.IsEmpty;

    /// <summary>Lo principal de los datos en una línea: «One Piece · nº 1050 · tomo 3 · Eiichiro Oda».</summary>
    public string InfoText
    {
        get
        {
            var m = Metadata;
            if (m.IsEmpty) return "Sin datos: los lectores usan el nombre del archivo.";
            var parts = new List<string>();
            if (m.Series.Length > 0) parts.Add(m.Series);
            if (m.Number.Length > 0) parts.Add("nº " + m.Number);
            if (m.Volume.Length > 0) parts.Add("tomo " + m.Volume);
            if (m.Writer.Length > 0) parts.Add(m.Writer);
            if (parts.Count == 0 && m.Title.Length > 0) parts.Add(m.Title);
            if (m.Manga == "YesAndRightToLeft") parts.Add("de derecha a izquierda");
            return parts.Count > 0 ? string.Join(" · ", parts) : "Con datos (sin serie ni número)";
        }
    }

    public string PageText => Current is { IsImage: true } c ? $"{c.Number} / {Pages.Count}" : $"— / {Pages.Count}";
    public string DeleteText => SelectedCount > 1 ? $"Eliminar {SelectedCount} páginas" : "Eliminar página";

    /// <summary>Cuántos CBZ más hay donde se lo revisa (para ofrecer pasarles los datos de la serie); null fuera de Revisar.</summary>
    public Func<int>? OthersCount { get; set; }

    /// <summary>Pasar los datos de la serie a los otros CBZ (lo hace la revisión).</summary>
    public event Action<ComicInfoDto>? ApplyInfoToOthers;

    /// <summary>Lo visto cambió de orden: la vista vuelve a marcar estos elementos.</summary>
    public event Action<IReadOnlyList<EntryItem>>? SelectionRestored;

    /// <summary>Se guardó el CBZ.</summary>
    public event Action? Saved;

    // ------------------------------------------------------------ abrir

    [RelayCommand]
    private async Task OpenFile()
    {
        if (Dirty && !await _dialogs.ConfirmAsync("Editor de CBZ", "Hay cambios sin guardar. ¿Descartarlos y abrir otro?", "Descartar")) return;
        if (_dialogs.PickFile("CBZ para ver o editar", "CBZ y ZIP|*.cbz;*.zip|Todos|*.*") is { } file) await OpenAsync(file);
    }

    public async Task OpenAsync(string path)
    {
        Path = path;
        await LoadAsync();
    }

    public async Task LoadAsync()
    {
        if (Path.Length == 0) return;
        Busy = true;
        Error = "";
        Status = "Abriendo…";
        var keep = Current?.Name;
        try
        {
            var doc = await Service.OpenAsync(Path);
            Restart();
            Entries.Clear();
            foreach (var e in doc.Entries) Entries.Add(new EntryItem(e, this));
            HasManifest = doc.HasManifest;
            ManifestWarning = doc.ManifestWarning ?? "";
            Metadata = doc.Metadata;
            _modified = doc.Modified;
            _metadataChanged = false;
            _manifestAccepted = false;
            Dirty = false;
            Rebuild();
            Current = Pages.FirstOrDefault(p => p.Name == keep) ?? Pages.FirstOrDefault();
            SelectionRestored?.Invoke(Current is null ? [] : [Current]);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Error = "No se pudo abrir: " + Format.Error(e);
            Status = "";
        }
        finally
        {
            Busy = false;
        }
    }

    /// <summary>Deja de pedir imágenes (se cerró o se cambió de CBZ).</summary>
    public void Close() => _life.Cancel();

    private void Restart()
    {
        _life.Cancel();
        _life = new CancellationTokenSource();
        _big.Clear();
        _bigOrder.Clear();
        Preview = null;
    }

    // ------------------------------------------------------------ imágenes

    internal async void RequestThumb(EntryItem e)
    {
        var token = _life.Token;
        try
        {
            await _thumbGate.WaitAsync(token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        try
        {
            if (token.IsCancellationRequested) return;
            var page = await Service.GetPageImageAsync(Path, e.OriginalName, 240, 340, token);
            var image = await Task.Run(() => Images.FromJpeg(page?.Jpeg), token);
            e.ThumbImage = image;
            e.Dimensions = page is { Width: > 0 } p ? $"{p.Width}×{p.Height}" : "no se puede leer";
        }
        catch (Exception x) when (x is not OutOfMemoryException)
        {
            // sin miniatura (cancelado, o el módulo no pudo leerla)
        }
        finally
        {
            _thumbGate.Release();
        }
    }

    partial void OnCurrentChanged(EntryItem? value)
    {
        RenameText = value?.FileName ?? "";
        _ = ShowPreviewAsync(value);
    }

    /// <summary>La página en grande (en caché las últimas) y se preparan las vecinas.</summary>
    private async Task ShowPreviewAsync(EntryItem? item)
    {
        var version = ++_previewVersion;
        if (item is null || !item.IsImage)
        {
            Preview = null;
            return;
        }
        if (!_big.TryGetValue(item, out var image))
        {
            Preview = item.ThumbImage; // mientras tanto, la miniatura
            image = await BigAsync(item);
        }
        if (version != _previewVersion) return;
        Preview = image ?? item.ThumbImage;
        var i = Pages.IndexOf(item);
        foreach (var n in new[] { i + 1, i - 1 })
        {
            if (n >= 0 && n < Pages.Count && !_big.ContainsKey(Pages[n])) _ = BigAsync(Pages[n]);
        }
    }

    private async Task<ImageSource?> BigAsync(EntryItem item)
    {
        try
        {
            var page = await Service.GetPageImageAsync(Path, item.OriginalName, 1800, 2600, _life.Token);
            var image = await Task.Run(() => Images.FromJpeg(page?.Jpeg));
            if (image is null) return null;
            _big[item] = image;
            _bigOrder.Remove(item);
            _bigOrder.AddFirst(item);
            while (_bigOrder.Count > 8)
            {
                _big.Remove(_bigOrder.Last!.Value);
                _bigOrder.RemoveLast();
            }
            return image;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------ selección y navegación

    /// <summary>Selección de la lista (varias con Ctrl/Mayús); la última elegida se ve en grande.</summary>
    public void SetSelection(IEnumerable<EntryItem> items, EntryItem? current)
    {
        _selection = items.ToList();
        SelectedCount = _selection.Count;
        if (current is not null) Current = current;
    }

    [RelayCommand]
    private void Next() => Go((Current is null ? -1 : Pages.IndexOf(Current)) + 1);

    [RelayCommand]
    private void Previous() => Go((Current is null ? 1 : Pages.IndexOf(Current)) - 1);

    [RelayCommand]
    private void First() => Go(0);

    [RelayCommand]
    private void Last() => Go(Pages.Count - 1);

    private void Go(int index)
    {
        if (Pages.Count == 0) return;
        index = Math.Clamp(index, 0, Pages.Count - 1);
        Current = Pages[index];
        SelectionRestored?.Invoke([Current]);
    }

    [RelayCommand]
    private void ToggleGrid() => GridMode = !GridMode;

    /// <summary>Ver una página de la cuadrícula en grande.</summary>
    [RelayCommand]
    private void OpenEntry(EntryItem? e)
    {
        if (e is null) return;
        GridMode = false;
        Current = e;
        SelectionRestored?.Invoke([e]);
    }

    // ------------------------------------------------------------ cambios

    /// <summary>Renombra la página (o archivo) actual; queda en su capítulo.</summary>
    [RelayCommand]
    private async Task Rename()
    {
        if (Current is not { } e) return;
        var file = RenameText.Trim();
        if (file.Length == 0 || file == e.FileName) return;
        if (file.Contains('/') || file.Contains('\\'))
        {
            Error = "El nombre de la página no lleva carpetas: para cambiar el capítulo, renombra el capítulo.";
            return;
        }
        // Sin extensión, se conserva la que tenía.
        if (System.IO.Path.GetExtension(file).Length == 0 && e.IsImage) file += System.IO.Path.GetExtension(e.Name);
        var name = e.Chapter.Length == 0 ? file : e.Chapter + "/" + file;
        if (CheckName(name, Entries.Where(x => x != e).Select(x => x.Name)) is { } problem)
        {
            Error = problem;
            return;
        }
        if (e.IsImage && !EntryItem.IsImageName(name)
            && !await _dialogs.ConfirmAsync("Renombrar", $"«{file}» no tiene extensión de imagen: los lectores dejarán de mostrarla como página. ¿Seguir?", "Renombrar"))
        {
            return;
        }
        if (!await ConfirmManifestAsync()) return;
        e.Name = name;
        Changed();
    }

    /// <summary>Cambia el nombre de un capítulo (la carpeta de sus páginas dentro del CBZ).</summary>
    public async Task<bool> RenameChapterAsync(ChapterItem chapter, string newName)
    {
        newName = newName.Trim().Trim('/');
        if (chapter.Name.Length == 0 || newName.Length == 0 || newName == chapter.Name) return false;
        if (newName.Contains('/') || newName.Contains('\\') || CheckName(newName, []) is not null)
        {
            Error = "El nombre del capítulo no puede llevar \\ / : * ? \" < > |.";
            return false;
        }
        if (Chapters.Any(c => c != chapter && string.Equals(c.Name, newName, StringComparison.OrdinalIgnoreCase)))
        {
            Error = "Ya hay otro capítulo con ese nombre.";
            return false;
        }
        if (!await ConfirmManifestAsync()) return false;
        var prefix = chapter.Name + "/";
        foreach (var e in Entries.Where(e => e.Name.StartsWith(prefix, StringComparison.Ordinal)).ToList()) e.Name = newName + "/" + e.Name[prefix.Length..];
        Changed();
        return true;
    }

    [RelayCommand]
    private async Task Delete()
    {
        var targets = _selection.Count > 0 ? _selection : Current is null ? [] : [Current];
        if (targets.Count == 0) return;
        var what = targets.Count == 1 ? $"«{targets[0].Name}»" : $"{targets.Count} archivos";
        if (!await _dialogs.ConfirmAsync("Eliminar", $"¿Eliminar {what} del CBZ? (Se aplica al guardar; hasta entonces puedes descartar los cambios.)", "Eliminar")) return;
        if (!await ConfirmManifestAsync()) return;
        var first = Pages.IndexOf(targets[0]);
        var next = Pages.Except(targets).SkipWhile(p => Pages.IndexOf(p) < first).FirstOrDefault() ?? Pages.Except(targets).LastOrDefault();
        foreach (var e in targets) Entries.Remove(e);
        _selection = [];
        SelectedCount = 0;
        Changed();
        Current = next;
        SelectionRestored?.Invoke(next is null ? [] : [next]);
    }

    /// <summary>La página actual pasa a ser la primera (portada) y se renumera todo en ese orden.</summary>
    [RelayCommand]
    private async Task SetCover()
    {
        if (Current is not { IsImage: true } cover) return;
        if (!await ConfirmManifestAsync()) return;
        var order = Pages.ToList();
        order.Remove(cover);
        order.Insert(0, cover);
        // La portada va suelta delante de todo; el resto, numerado dentro de su capítulo.
        RenumberAll(order, coverFirst: cover);
    }

    /// <summary>Las páginas se numeran 001, 002… en el orden en que se ven (dentro de cada capítulo).</summary>
    [RelayCommand]
    private async Task Renumber()
    {
        if (!await ConfirmManifestAsync()) return;
        RenumberAll(Pages.ToList(), coverFirst: null);
    }

    private void RenumberAll(List<EntryItem> order, EntryItem? coverFirst)
    {
        var tomo = order.Select(p => p.Chapter).Distinct().Count() > 1 || order.Any(p => p.Chapter.Length > 0) && coverFirst is not null;
        foreach (var group in order.Where(p => p != coverFirst).GroupBy(p => p.Chapter))
        {
            var list = group.ToList();
            var padding = Math.Max(3, list.Count.ToString().Length);
            for (var i = 0; i < list.Count; i++)
            {
                var number = (i + 1).ToString().PadLeft(padding, '0');
                var stem = group.Key.Length == 0 ? (tomo ? "000_" + number : number) : group.Key + "/" + number;
                list[i].Name = stem + System.IO.Path.GetExtension(list[i].Name).ToLowerInvariant();
            }
        }
        if (coverFirst is not null)
        {
            // «000_000» queda delante de cualquier otra página, suelta o en capítulo.
            coverFirst.Name = (tomo ? "000_000" : "000") + System.IO.Path.GetExtension(coverFirst.Name).ToLowerInvariant();
        }
        Changed();
    }

    /// <summary>«Datos del CBZ»: los cambios se escriben al guardar (y, si se pide, se pasan a los otros CBZ ya mismo).</summary>
    [RelayCommand]
    private async Task EditInfo()
    {
        if (Busy || Path.Length == 0) return;
        var answer = await _dialogs.ShowAsync<MetadataAnswer>(new MetadataDialogViewModel(Service, Metadata, Path, OthersCount?.Invoke() ?? 0));
        if (answer is null) return;
        if (answer.Data != Metadata)
        {
            Metadata = answer.Data;
            _metadataChanged = true;
            Changed();
        }
        if (answer.ApplyToOthers) ApplyInfoToOthers?.Invoke(answer.Data);
    }

    /// <summary>Un capítulo con chapter.json se avisa una vez, antes del primer cambio.</summary>
    private async Task<bool> ConfirmManifestAsync()
    {
        if (!HasManifest || Dirty || _manifestAccepted) return true;
        _manifestAccepted = await _dialogs.ConfirmAsync("Capítulo de la biblioteca", ManifestWarning, "Seguir igual");
        return _manifestAccepted;
    }

    private void Changed()
    {
        Error = "";
        Dirty = true;
        var keep = _selection.ToList();
        Rebuild();
        SelectionRestored?.Invoke(keep.Count > 0 ? keep : Current is null ? [] : [Current]);
        OnPropertyChanged(nameof(PageText));
    }

    /// <summary>Páginas en el orden del CBZ, capítulos, portada y números.</summary>
    private void Rebuild()
    {
        var pages = Entries.Where(e => e.IsImage).OrderBy(e => e.Chapter.Length == 0 ? 0 : 1)
            .ThenBy(e => e.Chapter, Natural.Instance).ThenBy(e => e.FileName, Natural.Instance).ToList();
        Pages.Clear();
        for (var i = 0; i < pages.Count; i++)
        {
            pages[i].Number = i + 1;
            pages[i].IsCover = i == 0;
            Pages.Add(pages[i]);
        }
        Others.Clear();
        foreach (var o in Entries.Where(e => !e.IsImage).OrderBy(e => e.Name, Natural.Instance)) Others.Add(o);
        Chapters.Clear();
        foreach (var g in pages.GroupBy(p => p.Chapter)) Chapters.Add(new ChapterItem(g.Key, g.Count()));
        Status = $"{pages.Count} páginas" + (Chapters.Count > 1 || Chapters.Any(c => c.Name.Length > 0) ? $" · {Chapters.Count(c => c.Name.Length > 0)} capítulos" : "") +
                 $" · {Format.Bytes(Entries.Sum(e => e.Bytes))}" + (Dirty ? " · cambios sin guardar" : "");
    }

    [RelayCommand]
    public async Task SaveAsync()
    {
        if (!Dirty || Busy) return;
        if (!Entries.Any(e => e.IsImage))
        {
            Error = "El CBZ se quedaría sin páginas.";
            return;
        }
        Busy = true;
        Status = "Guardando…";
        try
        {
            // Editados una vez, los datos van siempre.
            var request = new SaveCbzRequest(Path, Entries.Select(e => new CbzEntryEdit(e.OriginalName, e.Name)).ToList(), _metadataChanged ? Metadata : null, _modified);
            var result = await Service.SaveAsync(request);
            if (!result.Saved)
            {
                Error = result.Error ?? "No se pudo guardar.";
                Rebuild();
                return;
            }
            Dirty = false;
            Busy = false;
            await LoadAsync(); // los nombres de ahora pasan a ser los del archivo
            Status += $" · guardado ({Format.Bytes(result.Size)})";
            _toasts?.Show("CBZ guardado y comprobado.");
            Saved?.Invoke();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Error = "No se pudo guardar: " + Format.Error(e);
            Rebuild();
        }
        finally
        {
            Busy = false;
        }
    }

    [RelayCommand]
    private async Task Revert()
    {
        if (Dirty && !await _dialogs.ConfirmAsync("Descartar", "¿Descartar los cambios sin guardar?", "Descartar")) return;
        await LoadAsync();
    }

    [RelayCommand]
    private void ShowInFolder()
    {
        if (Path.Length > 0) _context.Show(Path);
    }

    /// <summary>Se ofrece «Abrir en el lector» (el shell da el lector).</summary>
    public bool CanOpenInReader => _context.CanRead;

    /// <summary>Abre el CBZ en el lector de Koma, tal como está guardado en disco.</summary>
    [RelayCommand]
    private void OpenInReader()
    {
        if (Path.Length > 0) _context.Read?.Invoke(Path);
    }

    /// <summary>Nombre válido dentro del CBZ, o el motivo por el que no lo es (la regla de <c>CbzArchive.CheckName</c>).</summary>
    internal static string? CheckName(string name, IEnumerable<string> others)
    {
        name = name.Trim();
        if (name.Length == 0) return "El nombre no puede quedar vacío.";
        if (name.Length > 200) return "El nombre es demasiado largo.";
        if (name.IndexOfAny(['\\', ':', '*', '?', '"', '<', '>', '|', '\0']) >= 0 || name.StartsWith('/') || name.Split('/').Any(p => p is "" or "." or ".."))
        {
            return "El nombre no puede llevar \\ : * ? \" < > | ni rutas raras.";
        }
        if (others.Contains(name, StringComparer.OrdinalIgnoreCase)) return "Ya hay otro archivo con ese nombre.";
        return null;
    }

    public async void OnNavigatedTo(object? parameter)
    {
        if (parameter is string path && !string.Equals(path, Path, StringComparison.OrdinalIgnoreCase))
        {
            if (Dirty && !await _dialogs.ConfirmAsync("Editor de CBZ", $"«{Title}» tiene cambios sin guardar. ¿Descartarlos y abrir «{System.IO.Path.GetFileName(path)}»?", "Descartar"))
                return;
            await OpenAsync(path);
        }
    }

    public void OnNavigatedFrom()
    {
    }
}

/// <summary>Orden natural de nombres («2» antes que «10»; sin distinguir mayúsculas): la copia exacta de <c>NaturalComparer</c> de Koma.Core (las vistas no lo referencian), para que el editor muestre el mismo orden con que el módulo guarda.</summary>
internal sealed partial class Natural : IComparer<string?>
{
    public static readonly Natural Instance = new();

    [System.Text.RegularExpressions.GeneratedRegex(@"\d+|\D+")]
    private static partial System.Text.RegularExpressions.Regex Chunks();

    public int Compare(string? a, string? b)
    {
        var x = Chunks().Matches(a ?? "");
        var y = Chunks().Matches(b ?? "");
        for (var i = 0; i < Math.Min(x.Count, y.Count); i++)
        {
            var p = x[i].Value;
            var q = y[i].Value;
            int c;
            if (char.IsDigit(p[0]) && char.IsDigit(q[0]))
            {
                var pn = p.TrimStart('0');
                var qn = q.TrimStart('0');
                c = pn.Length != qn.Length ? pn.Length.CompareTo(qn.Length) : string.CompareOrdinal(pn, qn);
                if (c == 0) c = p.Length.CompareTo(q.Length); // «01» y «1»: estable
            }
            else
            {
                c = string.Compare(p, q, StringComparison.CurrentCultureIgnoreCase);
            }
            if (c != 0) return c;
        }
        return x.Count.CompareTo(y.Count);
    }
}