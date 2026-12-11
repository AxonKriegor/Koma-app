using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts;
using Koma.Contracts.Series;
using Koma.UI.Services;

namespace Koma.Series.Views.ViewModels;

public sealed class FolderItemViewModel(FolderInfo folder)
{
    public FolderInfo Folder { get; } = folder;
    public int Id => Folder.Id;
    public string Path => Folder.Path;
    public string Label => Folder.Label;
    public bool IsConfigured => Folder.IsConfigured;
    public bool CanRemove => !Folder.IsConfigured;

    public string StateText => !Folder.IsEnabled ? "deshabilitada" : Folder.IsAccessible ? "disponible" : "sin conexión";
    public string StateKind => !Folder.IsEnabled ? "mute" : Folder.IsAccessible ? "good" : "warn";

    public string Detail => string.Join(" · ", new[]
    {
        Folder.IsConfigured ? "Ajustes › Rutas" : null,
        $"{Folder.FileCount} vídeos",
        Folder.TotalBytes > 0 ? SeriesFormat.Size(Folder.TotalBytes) : null,
    }.Where(s => s is not null));
}

/// <summary>Un archivo pendiente de revisar: aceptar la propuesta, elegir otro episodio o ignorarlo.</summary>
public sealed partial class ReviewFileViewModel(LibraryViewModel owner, MediaFileRow file) : ObservableObject
{
    public MediaFileRow File { get; } = file;
    public int Id => File.Id;
    public string FileName => File.FileName;
    public string FolderText => System.IO.Path.GetDirectoryName(File.RelativePath) is { Length: > 0 } dir ? dir : File.FolderPath;
    public bool HasSuggestion => File.Suggested is not null;

    public string SuggestionText => File.Suggested is { } s ? $"{s.SeriesTitle} · {SeriesFormat.Code(s.Season, s.Number)}" : "Sin propuesta";

    public ObservableCollection<FileSuggestion> Options { get; } = [];

    [ObservableProperty]
    public partial FileSuggestion? SelectedOption { get; set; }

    [ObservableProperty]
    public partial bool OptionsLoaded { get; private set; }

    [RelayCommand]
    private Task AcceptAsync() => File.Suggested is { } s ? owner.AssociateAsync(this, s.EpisodeId) : Task.CompletedTask;

    [RelayCommand]
    private async Task LoadOptionsAsync()
    {
        var options = await owner.SuggestAsync(this);
        Options.Clear();
        foreach (var o in options) Options.Add(o);
        SelectedOption = Options.FirstOrDefault();
        OptionsLoaded = true;
    }

    [RelayCommand]
    private Task AssignAsync() => SelectedOption is { } o ? owner.AssociateAsync(this, o.Episode.EpisodeId) : Task.CompletedTask;

    [RelayCommand]
    private Task IgnoreAsync() => owner.IgnoreAsync(this);
}

/// <summary>Serie propuesta a partir de una carpeta: título y año editables antes de aceptar.</summary>
public sealed partial class ProposalViewModel(LibraryViewModel owner, FolderProposal proposal) : ObservableObject
{
    public FolderProposal Proposal { get; } = proposal;

    [ObservableProperty]
    public partial string Title { get; set; } = proposal.ExistingTitle ?? proposal.SuggestedTitle;

    [ObservableProperty]
    public partial string YearText { get; set; } = proposal.Year?.ToString() ?? "";

    public bool ExtendsExisting => Proposal.ExistingSeriesId is not null;

    public string Summary => (ExtendsExisting ? $"Completa «{Proposal.ExistingTitle}» · " : "Serie nueva · ")
        + string.Join(", ", Proposal.Seasons.Select(s => s.Season == 0 ? $"especiales: {s.EpisodeCount}" : $"T{s.Season}: {s.EpisodeCount} ep."))
        + $" · {Proposal.FileIds.Count} archivos";

    public string Sample => Proposal.SampleFile;

    [RelayCommand]
    private Task AcceptAsync() => owner.AcceptProposalAsync(this);
}

/// <summary>
/// Biblioteca de video (biblioteca y escaneo): carpetas autorizadas (las de Ajustes › Rutas y las añadidas
/// aquí), escaneo con progreso en vivo (llega por notificaciones del módulo), archivos para revisar y series propuestas
/// a partir de carpetas. Koma nunca mueve, renombra ni borra los vídeos.
/// </summary>
public sealed partial class LibraryViewModel : SeriesPageViewModel
{
    public const int MaxLog = 200;

    public LibraryViewModel(SeriesViewsContext context) : base(context)
    {
        Context.Progress.Received += OnProgress;
    }

    public ObservableCollection<FolderItemViewModel> Folders { get; } = [];
    public ObservableCollection<ReviewFileViewModel> Review { get; } = [];
    public ObservableCollection<ProposalViewModel> Proposals { get; } = [];

    /// <summary>Hechos del escaneo en curso («Movido: …», «No disponible: …»), el último arriba.</summary>
    public ObservableCollection<string> ScanLog { get; } = [];

    [ObservableProperty]
    public partial bool IsScanning { get; private set; }

    [ObservableProperty]
    public partial string ScanStatus { get; private set; } = "";

    [ObservableProperty]
    public partial long ScanExamined { get; private set; }

    [ObservableProperty]
    public partial ScanSummary? LastSummary { get; private set; }

    [ObservableProperty]
    public partial string LastScanText { get; private set; } = "Nunca se ha escaneado.";

    [ObservableProperty]
    public partial string RulesText { get; private set; } = "";

    public bool HasReview => Review.Count > 0;
    public bool HasProposals => Proposals.Count > 0;

    protected override async Task OnLoadAsync(object? parameter)
    {
        await LoadFoldersAsync();
        await LoadPendingAsync();
        var settings = await Service.GetScanSettingsAsync();
        RulesText = $"Extensiones: {string.Join(", ", settings.Extensions)}"
                    + (settings.IgnorePatterns.Count > 0 ? $" · se ignoran «{string.Join("», «", settings.IgnorePatterns)}»" : "")
                    + (settings.Recursive ? "" : " · sin subcarpetas");
        IsScanning = await Service.IsScanRunningAsync();
        if (await Service.GetLastScanAsync() is { } last)
            LastScanText = $"Último escaneo: {SeriesFormat.Ago(last.StartedAt, DateTime.UtcNow)} · {last.FilesExamined} archivos examinados, "
                           + $"{last.FilesAdded} nuevos, {last.FilesNeedingReview} para revisar"
                           + (last.Outcome == ScanOutcome.Canceled ? " (cancelado)" : last.Outcome == ScanOutcome.Failed ? " (falló)" : "");
        await LoadPlaybackAsync();
    }

    // ===================== Reproducción =====================

    /// <summary>Reproducir con Koma (por defecto) o con el reproductor externo.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UseExternalPlayer))]
    public partial bool UseKomaPlayer { get; set; } = true;

    public bool UseExternalPlayer
    {
        get => !UseKomaPlayer;
        set { if (value) UseKomaPlayer = false; }
    }

    /// <summary>La ruta del reproductor externo o que no se encontró ninguno.</summary>
    [ObservableProperty]
    public partial string ExternalPlayerText { get; private set; } = "";

    private bool _loadingPlayback;

    private async Task LoadPlaybackAsync()
    {
        _loadingPlayback = true;
        try
        {
            UseKomaPlayer = await Service.GetPlaybackModeAsync() == PlaybackMode.Koma;
            var player = await Service.GetPlayerAsync();
            ExternalPlayerText = player.Effective is { } p ? $"Reproductor externo: {p.ExecutablePath}" : "No se encontró un reproductor externo compatible en este equipo.";
        }
        finally { _loadingPlayback = false; }
    }

    partial void OnUseKomaPlayerChanged(bool value)
    {
        if (_loadingPlayback) return;
        _ = TryAsync(() => Service.SavePlaybackModeAsync(value ? PlaybackMode.Koma : PlaybackMode.External));
    }

    private async Task LoadFoldersAsync()
    {
        var folders = await Service.GetFoldersAsync();
        Folders.Clear();
        foreach (var f in folders.OrderByDescending(f => f.IsConfigured).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase)) Folders.Add(new FolderItemViewModel(f));
    }

    private async Task LoadPendingAsync()
    {
        var proposals = await Service.GetProposalsAsync();
        Proposals.Clear();
        foreach (var p in proposals) Proposals.Add(new ProposalViewModel(this, p));

        // Los archivos que ya van en una propuesta se resuelven al aceptarla: no se listan uno por uno.
        var inProposal = proposals.SelectMany(p => p.FileIds).ToHashSet();
        var files = await Service.GetFilesAsync();
        var pending = files.Where(f => f.Status == FileStatus.Present && f.Episode is null && f.ReviewState != ReviewState.None && !inProposal.Contains(f.Id))
            .OrderBy(f => f.ReviewState == ReviewState.NeedsReview ? 0 : 1).ThenBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
        Review.Clear();
        foreach (var f in pending.Take(MaxReview)) Review.Add(new ReviewFileViewModel(this, f));
        ReviewMoreText = pending.Count > MaxReview ? $"y {pending.Count - MaxReview} más: se muestran al resolver estos." : null;
        OnPropertyChanged(nameof(HasReview));
        OnPropertyChanged(nameof(HasProposals));
        OnPropertyChanged(nameof(ProposalsText));
    }

    /// <summary>Cuántos archivos para revisar se listan a la vez (la lista no es virtual).</summary>
    public const int MaxReview = 100;

    [ObservableProperty]
    public partial string? ReviewMoreText { get; private set; }

    [ObservableProperty]
    public partial bool IsCreatingAll { get; private set; }

    [ObservableProperty]
    public partial string CreateAllText { get; private set; } = "";

    public string ProposalsText => Proposals.Count == 1 ? "1 serie encontrada en tus carpetas" : $"{Proposals.Count} series encontradas en tus carpetas";

    // ===================== Carpetas =====================

    [RelayCommand]
    private async Task AddFolderAsync()
    {
        var path = Context.Dialogs.PickFolder("Autorizar una carpeta de vídeos");
        if (path is null) return;
        if (await TryAsync(() => Service.AddFolderAsync(path)))
        {
            Context.Toasts.Show("Carpeta autorizada. Escanéala para registrar sus vídeos.");
            await LoadFoldersAsync();
        }
    }

    [RelayCommand]
    private async Task RemoveFolderAsync(FolderItemViewModel? folder)
    {
        if (folder is null) return;
        if (!await Context.Dialogs.ConfirmAsync("Quitar la carpeta",
                $"Koma dejará de escanear {folder.Path}. Los vídeos no se tocan y, si tenía archivos registrados, se conservan sus asociaciones.", "Quitar")) return;
        if (await TryAsync(() => Service.RemoveFolderAsync(folder.Id))) await LoadFoldersAsync();
    }

    [RelayCommand]
    private async Task ReloadPathsAsync()
    {
        if (await TryAsync(() => Service.ReloadConfiguredFoldersAsync())) await LoadFoldersAsync();
    }

    // ===================== Escaneo =====================

    [RelayCommand]
    private async Task ScanAsync()
    {
        if (IsScanning) return;
        IsScanning = true;
        ScanLog.Clear();
        ScanExamined = 0;
        ScanStatus = "Empezando…";
        try
        {
            var summary = await Service.ScanAsync(new ScanRequest());
            LastSummary = summary;
            ScanStatus = summary.Outcome == ScanOutcome.Canceled ? "Escaneo cancelado: no se ha cambiado nada." : "Escaneo completado";
            LastScanText = summary.Outcome == ScanOutcome.Canceled ? LastScanText
                : $"Último escaneo: ahora · {summary.Examined} archivos examinados, {summary.Added} nuevos, {summary.NeedsReview + summary.Unmatched} para revisar";
            if (summary.Outcome == ScanOutcome.Completed)
                Context.Toasts.Show($"{summary.Videos} vídeos: {summary.AutoAssociated} asociados solos, {summary.NeedsReview} para revisar, {summary.Unmatched} sin asociar");
        }
        catch (Exception e)
        {
            ScanStatus = e.Message;
            Context.Toasts.ShowError(e.Message);
        }
        finally
        {
            IsScanning = false;
        }
        await TryAsync(async () =>
        {
            await LoadFoldersAsync();
            await LoadPendingAsync();
        });
    }

    [RelayCommand]
    private Task CancelScanAsync() => TryAsync(() => Service.CancelScanAsync());

    private void OnProgress(object? sender, ProgressNotification n)
    {
        switch (n.Operation)
        {
            case SeriesOperations.Scan:
                IsScanning = true;
                ScanExamined = n.Done;
                ScanStatus = $"{n.Message} · {n.Done} archivos examinados";
                break;
            case SeriesOperations.ScanEvent when n.Message is { } ev:
                ScanLog.Insert(0, ev);
                while (ScanLog.Count > MaxLog) ScanLog.RemoveAt(ScanLog.Count - 1);
                break;
            case SeriesOperations.ScanFinished:
                ScanStatus = n.Message ?? "Escaneo terminado";
                break;
        }
    }

    // ===================== Revisión y propuestas =====================

    internal async Task<IReadOnlyList<FileSuggestion>> SuggestAsync(ReviewFileViewModel file)
    {
        IReadOnlyList<FileSuggestion> result = [];
        await TryAsync(async () => result = await Service.SuggestEpisodesAsync(file.Id, 5));
        if (result.Count == 0) Context.Toasts.Show("No hay ningún episodio parecido en el catálogo. Crea la serie o acepta una propuesta.", ToastKind.Info);
        return result;
    }

    internal async Task AssociateAsync(ReviewFileViewModel file, int episodeId)
    {
        if (!await TryAsync(() => Service.AssociateFileAsync(file.Id, episodeId))) return;
        Review.Remove(file);
        OnPropertyChanged(nameof(HasReview));
        Context.Toasts.Show($"{file.FileName} asociado");
    }

    internal async Task IgnoreAsync(ReviewFileViewModel file)
    {
        if (!await TryAsync(() => Service.IgnoreFileAsync(file.Id))) return;
        Review.Remove(file);
        OnPropertyChanged(nameof(HasReview));
        Context.Toasts.ShowWithAction($"{file.FileName} ignorado", "Deshacer", async () =>
        {
            await Service.RestoreIgnoredFileAsync(file.Id);
            await LoadPendingAsync();
        });
    }

    internal async Task AcceptProposalAsync(ProposalViewModel proposal)
    {
        if (!TryYear(proposal, out var year)) { Context.Toasts.ShowError("El año no es válido."); return; }
        ProposalResult? result = null;
        if (!await TryAsync(async () => result = await Service.AcceptProposalAsync(proposal.Proposal.Key, proposal.Title, year))) return;
        Context.Toasts.Show(result!.Created
            ? $"Serie «{proposal.Title}» creada: {result.EpisodesAdded} episodios, {result.FilesAssociated} archivos asociados"
            : $"«{proposal.Title}»: {result.EpisodesAdded} episodios nuevos, {result.FilesAssociated} archivos asociados");
        // La carátula se busca en AniList en segundo plano.
        if (result.Created) Context.Covers.Enqueue([(result.SeriesId, null)]);
        await TryAsync(LoadPendingAsync);
    }

    /// <summary>Acepta todas las propuestas con el título y el año que tengan; las que fallan (año mal escrito, serie repetida) quedan en la lista.</summary>
    [RelayCommand]
    private async Task AcceptAllProposalsAsync()
    {
        if (IsCreatingAll || Proposals.Count == 0) return;
        if (!await Context.Dialogs.ConfirmAsync("Crear todas las series",
                $"Se crearán {Proposals.Count} series con sus episodios y se les asociarán los vídeos. Los vídeos no se tocan.", "Crear todas")) return;
        IsCreatingAll = true;
        int created = 0, completed = 0, failed = 0, files = 0;
        var all = Proposals.ToList();
        var newSeries = new List<int>();
        try
        {
            for (var i = 0; i < all.Count; i++)
            {
                var proposal = all[i];
                CreateAllText = $"Creando {i + 1} de {all.Count}: {proposal.Title}";
                if (!TryYear(proposal, out var year)) { failed++; continue; }
                try
                {
                    var result = await Service.AcceptProposalAsync(proposal.Proposal.Key, proposal.Title, year);
                    if (result.Created) { created++; newSeries.Add(result.SeriesId); } else completed++;
                    files += result.FilesAssociated;
                    Proposals.Remove(proposal);
                }
                catch (Exception)
                {
                    failed++;
                }
            }
        }
        finally
        {
            IsCreatingAll = false;
            CreateAllText = "";
        }
        var text = $"{created} series creadas" + (completed > 0 ? $", {completed} completadas" : "") + $" · {files} vídeos asociados";
        if (failed > 0) Context.Toasts.ShowError($"{text}. {failed} no se pudieron crear: revisa su título o año.");
        else Context.Toasts.Show(text);
        // Las carátulas se buscan después, en segundo plano: no frenan la creación.
        Context.Covers.Enqueue(newSeries.Select(id => (id, (int?)null)));
        await TryAsync(async () =>
        {
            await LoadFoldersAsync();
            await LoadPendingAsync();
        });
    }

    private static bool TryYear(ProposalViewModel proposal, out int? year)
    {
        year = null;
        if (proposal.YearText.Trim() is not { Length: > 0 } text) return true;
        if (!int.TryParse(text, out var y)) return false;
        year = y;
        return true;
    }
}
