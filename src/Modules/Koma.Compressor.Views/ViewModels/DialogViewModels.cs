using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts.Compressor;
using Koma.UI.Services;

namespace Koma.Compressor.Views.ViewModels;

/// <summary>Lo que se eligió en «Datos del CBZ».</summary>
/// <param name="ApplyToOthers">Pasar los datos de la serie (no el título, el número ni el tomo) a los otros CBZ de la carpeta.</param>
public sealed record MetadataAnswer(ComicInfoDto Data, bool ApplyToOthers);

/// <summary>
/// «Datos del CBZ» (su ComicInfo.xml): serie, título, número, tomo, autores, géneros… Es un diálogo
/// de la capa del shell (<see cref="IDialogService.ShowAsync{T}"/>).
/// </summary>
public sealed partial class MetadataDialogViewModel : DialogViewModel
{
    private readonly ICompressorService _service;
    private readonly string _path;

    public MetadataDialogViewModel(ICompressorService service, ComicInfoDto m, string cbzPath, int others)
    {
        _service = service;
        _path = cbzPath;
        FileName = Path.GetFileName(cbzPath);
        OthersCount = others;
        Series = m.Series;
        Title = m.Title;
        Number = m.Number;
        Volume = m.Volume;
        Year = m.Year;
        Writer = m.Writer;
        Penciller = m.Penciller;
        Publisher = m.Publisher;
        Genre = m.Genre;
        Tags = m.Tags;
        LanguageISO = m.LanguageISO;
        Web = m.Web;
        Summary = m.Summary;
        // Un valor que no está en la lista (escrito por otro programa) se conserva tal cual.
        var known = Readings.FirstOrDefault(r => string.Equals(r.Value, m.Manga, StringComparison.OrdinalIgnoreCase));
        if (known is null)
        {
            known = new Choice<string>(m.Manga, m.Manga);
            Readings = [.. Readings, known];
        }
        Reading = known;
    }

    public override string DialogTitle => "Datos del CBZ";
    public override string? DialogSubtitle => FileName + " · ComicInfo.xml (se respeta el orden de los campos y se conservan los que Koma no conoce)";
    public override double DialogWidth => 720;

    public string FileName { get; }
    public int OthersCount { get; }
    public bool HasOthers => OthersCount > 0;
    public string OthersText => OthersCount == 1 ? "Pasar los datos de la serie al otro CBZ de esta carpeta" : $"Pasar los datos de la serie a los otros {OthersCount} CBZ de esta carpeta";

    /// <summary>Valores de «Manga» en ComicInfo.xml.</summary>
    public IReadOnlyList<Choice<string>> Readings { get; } =
    [
        new("", "Sin indicar"), new("YesAndRightToLeft", "Manga: de derecha a izquierda"), new("Yes", "Manga (sin indicar el sentido)"),
        new("No", "De izquierda a derecha (cómic)"),
    ];

    [ObservableProperty] public partial string Series { get; set; }
    [ObservableProperty] public partial string Title { get; set; }
    [ObservableProperty] public partial string Number { get; set; }
    [ObservableProperty] public partial string Volume { get; set; }
    [ObservableProperty] public partial string Year { get; set; }
    [ObservableProperty] public partial string Writer { get; set; }
    [ObservableProperty] public partial string Penciller { get; set; }
    [ObservableProperty] public partial string Publisher { get; set; }
    [ObservableProperty] public partial string Genre { get; set; }
    [ObservableProperty] public partial string Tags { get; set; }
    [ObservableProperty] public partial string LanguageISO { get; set; }
    [ObservableProperty] public partial string Web { get; set; }
    [ObservableProperty] public partial string Summary { get; set; }
    [ObservableProperty] public partial Choice<string> Reading { get; set; }
    [ObservableProperty] public partial bool ApplyToOthers { get; set; }

    public ComicInfoDto ToMetadata() => new()
    {
        Series = Series.Trim(), Title = Title.Trim(), Number = Number.Trim(), Volume = Volume.Trim(), Year = Year.Trim(), Writer = Writer.Trim(),
        Penciller = Penciller.Trim(), Publisher = Publisher.Trim(), Genre = Genre.Trim(), Tags = Tags.Trim(), LanguageISO = LanguageISO.Trim(),
        Manga = Reading.Value, Web = Web.Trim(), Summary = Summary.Trim(),
    };

    /// <summary>Los datos si sirven; si no, el motivo en <see cref="DialogViewModel.ErrorMessage"/>.</summary>
    public ComicInfoDto? Validate()
    {
        var m = ToMetadata();
        ErrorMessage = m.Problem();
        return ErrorMessage is null ? m : null;
    }

    /// <summary>Serie, número y tomo según el nombre del archivo; solo lo que está vacío.</summary>
    [RelayCommand]
    private async Task Guess()
    {
        try
        {
            var g = await _service.GuessInfoAsync(Path.GetFileName(_path));
            if (g.Series.Length == 0 && g.Number.Length == 0 && g.Volume.Length == 0)
            {
                ErrorMessage = "El nombre no trae número ni tomo («Serie - Cap 12», «Serie Tomo 3»…).";
                return;
            }
            ErrorMessage = null;
            if (Series.Trim().Length == 0) Series = g.Series;
            if (Number.Trim().Length == 0) Number = g.Number;
            if (Volume.Trim().Length == 0) Volume = g.Volume;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            ErrorMessage = Format.Error(e);
        }
    }

    [RelayCommand]
    private void Accept()
    {
        if (Validate() is not { } data) return;
        Close(new MetadataAnswer(data, ApplyToOthers && HasOthers));
    }
}

/// <summary>
/// «Cómo comprimir»: lo que llega del menú del Explorador no empieza solo con las opciones de la última vez. Muestra las
/// principales (carpetas, nombres, WebP, compresión, dónde guardar, originales) enlazadas a la pantalla Comprimir, así que
/// lo elegido queda para la próxima. Devuelve true con «Comprimir»; al cancelar, lo agregado queda en la lista.
/// </summary>
public sealed partial class CompressOptionsDialogViewModel(CompressViewModel options) : DialogViewModel
{
    public override string DialogTitle => "¿Cómo lo comprimo?";
    public override string? DialogSubtitle => Options.PlannedCount switch
    {
        0 => "Elige las opciones y pulsa «Comprimir».",
        1 => "Sale 1 CBZ. Elige las opciones y pulsa «Comprimir».",
        var n => $"Salen {n} CBZ. Elige las opciones y pulsa «Comprimir».",
    };
    public override double DialogWidth => 640;

    /// <summary>Las opciones de la pantalla Comprimir (el diálogo las cambia ahí mismo).</summary>
    public CompressViewModel Options { get; } = options;

    [RelayCommand]
    private void Accept()
    {
        if (Options.Destination.Value == CompressDestination.Folder && Options.OutputFolder.Length == 0)
        {
            ErrorMessage = "Elige la carpeta de salida.";
            return;
        }
        Close(true);
    }
}

/// <summary>Qué se eligió en «Ya existe en Listos».</summary>
public sealed record ConflictAnswer(ConflictResolution Choice, string? NewName = null);

/// <summary>Un lado de la comparación: portada, primeras páginas y datos.</summary>
public sealed partial class ConflictSide(string heading, CbzSummaryDto summary, IReadOnlyList<string> pages) : ObservableObject
{
    public string Heading { get; } = heading;
    public CbzSummaryDto Summary { get; } = summary;
    public string Name => Path.GetFileName(Summary.Path);
    public IReadOnlyList<string> PageNames { get; } = pages;
    public ObservableCollection<ImageSource> Pages { get; } = [];

    [ObservableProperty] public partial ImageSource? Cover { get; set; }
    [ObservableProperty] public partial string SizeText { get; set; } = "";
    [ObservableProperty] public partial string PagesText { get; set; } = "";
    [ObservableProperty] public partial string ChaptersText { get; set; } = "";
    [ObservableProperty] public partial string DateText { get; set; } = "";

    /// <summary>Datos con la diferencia frente al otro («+12 págs.», «más nuevo»).</summary>
    public void Describe(CbzSummaryDto other)
    {
        var s = Summary;
        SizeText = Format.Bytes(s.Size) + (other.Size == s.Size ? "" : s.Size > other.Size ? "  (más grande)" : "  (más chico)");
        PagesText = s.Pages + (other.Pages == s.Pages ? "" : $"  ({(s.Pages > other.Pages ? "+" : "")}{s.Pages - other.Pages})");
        ChaptersText = s.Chapters == 0 ? "sin carpetas" : s.Chapters.ToString();
        DateText = s.Modified.ToLocalTime().ToString("dd-MM-yyyy HH:mm") + (other.Modified == s.Modified ? "" : s.Modified > other.Modified ? "  (más nuevo)" : "  (más viejo)");
    }

    public async Task LoadAsync(ICompressorService service)
    {
        try
        {
            for (var i = 0; i < PageNames.Count; i++)
            {
                var big = i == 0;
                var page = await service.GetPageImageAsync(Summary.Path, PageNames[i], big ? 520 : 150, big ? 740 : 210);
                var image = await Task.Run(() => Images.FromJpeg(page?.Jpeg));
                if (image is null) continue;
                if (big) Cover = image;
                else Pages.Add(image);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // sin imágenes: quedan los datos
        }
    }
}

/// <summary>
/// En «Listos» ya hay un CBZ con el mismo nombre: los dos lado a lado (portada, primeras páginas, tamaño, páginas,
/// capítulos, fecha) y la decisión: omitir, reemplazar el de Listos o moverlo con otro nombre.
/// </summary>
public sealed partial class ConflictDialogViewModel : DialogViewModel
{
    private readonly IDialogService _dialogs;

    public ConflictDialogViewModel(ConflictInfo info, ICompressorService service, IDialogService dialogs)
    {
        _dialogs = dialogs;
        Incoming = new ConflictSide("EL QUE ESTÁS REVISANDO", info.Incoming, info.IncomingPages);
        Existing = new ConflictSide("EL QUE YA ESTÁ EN LISTOS", info.Existing, info.ExistingPages);
        Incoming.Describe(info.Existing);
        Existing.Describe(info.Incoming);
        FileName = Path.GetFileName(info.Existing.Path);
        NewName = info.SuggestedName;
        Loading = Task.WhenAll(Incoming.LoadAsync(service), Existing.LoadAsync(service));
    }

    public override string DialogTitle => "Ya existe en Listos";
    public override string? DialogSubtitle => $"«{FileName}» ya está en Listos: compáralos y elige.";
    public override double DialogWidth => 900;

    public ConflictSide Incoming { get; }
    public ConflictSide Existing { get; }
    public string FileName { get; }

    /// <summary>Termina cuando llegaron las imágenes de los dos.</summary>
    public Task Loading { get; }

    [ObservableProperty] public partial string NewName { get; set; }

    partial void OnNewNameChanged(string value) => ErrorMessage = null;

    /// <summary>El nombre nuevo (con .cbz) si sirve; si no, deja el motivo en el error del diálogo.</summary>
    public string? Validate()
    {
        var name = NewName.Trim();
        if (!name.EndsWith(".cbz", StringComparison.OrdinalIgnoreCase)) name += ".cbz";
        if (name.Length <= 4 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            ErrorMessage = "Escribe un nombre válido (sin \\ / : * ? \" < > |).";
            return null;
        }
        if (string.Equals(name, FileName, StringComparison.OrdinalIgnoreCase))
        {
            ErrorMessage = "En Listos ya hay uno con ese nombre: elige otro.";
            return null;
        }
        return name;
    }

    [RelayCommand]
    private void Skip() => Close(new ConflictAnswer(ConflictResolution.Skip));

    [RelayCommand]
    private async Task Replace()
    {
        if (!await _dialogs.ConfirmAsync("Reemplazar", $"¿Reemplazar «{FileName}» de Listos? El que está ahí va a la papelera.", "Reemplazar")) return;
        Close(new ConflictAnswer(ConflictResolution.Replace));
    }

    [RelayCommand]
    private void Rename()
    {
        if (Validate() is not { } name) return;
        Close(new ConflictAnswer(ConflictResolution.Rename, name));
    }
}
