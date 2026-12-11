using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts.Compressor;
using Koma.Contracts.Manga;
using Koma.UI.Services;

namespace Koma.Manga.Views.ViewModels;

/// <summary>
/// Tomos de la ficha: «Organizar tomos» (el editor) y el CBZ de cada tomo, que hace el Compresor juntando los capítulos en
/// disco en orden («Serie - Tomo 01.cbz», cada capítulo en su carpeta, con ComicInfo.xml). Los capítulos no se tocan.
/// </summary>
public sealed partial class SeriesDetailViewModel
{
    /// <summary>Cada cuánto se mira cómo va el CBZ de un tomo en la cola del Compresor.</summary>
    internal TimeSpan BuildPollInterval { get; set; } = TimeSpan.FromMilliseconds(400);

    /// <summary>Dónde quedan los CBZ de los tomos de esta serie (por defecto, «Tomos» dentro de su carpeta).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VolumesFolderText))]
    public partial string? VolumesFolder { get; set; }

    private string? _defaultVolumesFolder;
    private int _volumesFolderSeries;

    public string VolumesFolderText => VolumesFolder ?? "la carpeta de la serie";

    public bool HasCompressor => Context.Compressor is not null;

    public bool CanBuildVolumes => HasCompressor && Groups.Any(g => g.CanBuild);

    [RelayCommand]
    private async Task OrganizeVolumesAsync()
    {
        if (Detail is null) return;
        var dialog = new VolumeEditorDialogViewModel(Context, SeriesId, Title);
        _ = dialog.LoadAsync();
        if (await Dialogs.ShowAsync<bool>(dialog) != true) return;
        await TryAsync(ReloadGroupsAsync);
        Toasts.Show("Tomos guardados");
    }

    /// <summary>Vuelve a pedir el catálogo y rehace los grupos (los tomos cambiaron aunque los capítulos sean los mismos).</summary>
    internal async Task ReloadGroupsAsync()
    {
        if (SeriesId <= 0) return;
        Catalog = await Library.GetCatalogAsync(SeriesId, 0, WhereNext.CatalogPage);
        BuildChips();
    }

    [RelayCommand]
    private void PickVolumesFolder()
    {
        if (Dialogs.PickFolder("Carpeta para los CBZ de los tomos", VolumesFolder ?? _defaultVolumesFolder) is { } folder) VolumesFolder = folder;
    }

    [RelayCommand]
    private Task BuildVolumeAsync(ChapterGroupViewModel? group) =>
        group?.VolumeNumber is { } n ? BuildVolumesAsync([group], n) : Task.CompletedTask;

    [RelayCommand]
    private Task BuildAllVolumesAsync() => BuildVolumesAsync(Groups.Where(g => g.CanBuild).ToList(), null);

    /// <summary>
    /// Pide al módulo los capítulos en disco de los tomos, avisa de los que faltan y de los CBZ que ya existen, los pone en
    /// la cola del Compresor y sigue cada uno hasta que termina.
    /// </summary>
    private async Task BuildVolumesAsync(IReadOnlyList<ChapterGroupViewModel> groups, int? only)
    {
        if (Context.Compressor is not { } compressor || groups.Count == 0) return;
        MangaVolumeBuildInfo? info = null;
        if (!await TryAsync(async () => info = await Library.GetVolumeFilesAsync(SeriesId, only)) || info is null) return;
        var wanted = groups.Select(g => g.VolumeNumber).ToHashSet();
        var volumes = info.Volumes.Where(v => wanted.Contains(v.Number) && v.OnDisk.Count > 0).ToList();
        if (volumes.Count == 0)
        {
            Toasts.Show("Ese tomo no tiene capítulos en disco.", ToastKind.Info);
            return;
        }
        var folder = await FolderForAsync(info);
        if (folder is null) return;

        // Capítulos que faltan en disco: se avisa una vez y se puede crear igual con los que hay.
        var incomplete = volumes.Where(v => v.Missing.Count > 0).ToList();
        if (incomplete.Count > 0)
        {
            var detail = string.Join("; ", incomplete.Take(4).Select(v => $"{v.Title}: {Short(v.Missing)}")) + (incomplete.Count > 4 ? "…" : "");
            if (!await Dialogs.ConfirmAsync("Faltan capítulos en disco", $"Faltan {detail}. ¿Crear igual con los que hay?", "Crear igual", danger: false))
                return;
        }

        // CBZ que ya existen: reemplazar, conservar los dos o saltarlos.
        var outputs = volumes.ToDictionary(v => v.Number, v => Path.Combine(folder, FileName(info.SeriesTitle, v.Number)));
        var existing = ExistingFileMode.Replace;
        var already = volumes.Where(v => File.Exists(outputs[v.Number])).ToList();
        if (already.Count > 0)
        {
            var text = already.Count == 1 ? $"Ya hay un {Path.GetFileName(outputs[already[0].Number])}." : $"Ya hay {already.Count} CBZ de estos tomos.";
            var choice = await Dialogs.ChooseAsync("El CBZ ya existe", text, ["Reemplazar", "Conservar los dos", "Cancelar"]);
            if (choice is < 0 or 2) return;
            existing = choice == 0 ? ExistingFileMode.Replace : ExistingFileMode.KeepBoth;
        }

        var jobs = new List<(ChapterGroupViewModel Group, string JobId)>();
        foreach (var v in volumes)
        {
            var group = groups.First(g => g.VolumeNumber == v.Number);
            var request = new VolumeBuildRequest(outputs[v.Number], v.OnDisk.Select(c => new VolumePartDto(c.Path, ChapterFolder(c.Number))).ToList(),
                new ComicInfoDto
                {
                    Series = info.SeriesTitle, Volume = v.Number.ToString(CultureInfo.InvariantCulture), Number = v.Number.ToString(CultureInfo.InvariantCulture),
                    Title = v.Label ?? $"Tomo {v.Number}", Writer = info.Writer ?? "", Genre = info.Genre ?? "",
                    Manga = info.RightToLeft ? "YesAndRightToLeft" : "Yes",
                }, existing);
            EnqueueResult? result = null;
            if (!await TryAsync(async () => result = await compressor.EnqueueVolumeAsync(request))) continue;
            if (result!.Jobs.FirstOrDefault() is { } job)
            {
                group.BuildStatus = "En la cola del Compresor…";
                jobs.Add((group, job.Id));
            }
            else Toasts.Show($"{v.Title}: su CBZ ya se está creando.", ToastKind.Info);
        }
        if (jobs.Count > 0) await FollowAsync(compressor, jobs);
    }

    /// <summary>Sigue los trabajos en la cola del Compresor (página a página) hasta que terminan y avisa el resultado.</summary>
    private async Task FollowAsync(ICompressorService compressor, List<(ChapterGroupViewModel Group, string JobId)> jobs)
    {
        var pending = jobs.ToDictionary(j => j.JobId, j => j.Group);
        int done = 0, failed = 0;
        string? lastOutput = null;
        while (pending.Count > 0)
        {
            CompressorQueueDto queue;
            try { queue = await compressor.GetQueueAsync(); }
            catch (Exception e)
            {
                foreach (var g in pending.Values) g.BuildStatus = null;
                Toasts.ShowError(e.Message);
                return;
            }
            foreach (var job in queue.Jobs.Where(j => pending.ContainsKey(j.Id)))
            {
                var group = pending[job.Id];
                switch (job.State)
                {
                    case CompressJobState.Done or CompressJobState.Skipped:
                        group.BuildStatus = "CBZ listo";
                        lastOutput = job.Output;
                        done++;
                        pending.Remove(job.Id);
                        break;
                    case CompressJobState.Failed or CompressJobState.Canceled:
                        group.BuildStatus = job.State == CompressJobState.Canceled ? "Cancelado" : "No se pudo crear";
                        if (job.State == CompressJobState.Failed) Toasts.ShowError($"{group.Label}: {job.Summary ?? "no se pudo crear el CBZ."}");
                        failed++;
                        pending.Remove(job.Id);
                        break;
                    default:
                        group.BuildStatus = job.PagesTotal > 0 ? $"Creando el CBZ… {job.PagesDone * 100 / job.PagesTotal} %" : job.Stage;
                        break;
                }
            }
            // Un trabajo que ya no está en la cola (alguien la limpió): se da por terminado sin más.
            foreach (var id in pending.Keys.Where(id => queue.Jobs.All(j => j.Id != id)).ToList())
            {
                pending[id].BuildStatus = null;
                pending.Remove(id);
            }
            if (pending.Count > 0) await Task.Delay(BuildPollInterval);
        }
        if (done > 0)
            Toasts.Show(done == 1 && lastOutput is not null ? $"CBZ creado: {Path.GetFileName(lastOutput)}" : $"{MangaFormat.Plural(done, "CBZ de tomo creado", "CBZ de tomos creados")}"
                + (failed > 0 ? $" · {failed} con problemas" : ""));
    }

    /// <summary>La carpeta de destino: la elegida o «Tomos» dentro de la carpeta de la serie; si no hay ninguna, se pregunta.</summary>
    private Task<string?> FolderForAsync(MangaVolumeBuildInfo info)
    {
        if (_volumesFolderSeries != SeriesId)
        {
            _volumesFolderSeries = SeriesId;
            VolumesFolder = null;
        }
        _defaultVolumesFolder = info.DefaultFolder;
        var folder = VolumesFolder ?? info.DefaultFolder ?? Dialogs.PickFolder("Carpeta para los CBZ de los tomos");
        if (folder is not null) VolumesFolder ??= folder;
        return Task.FromResult(folder);
    }

    /// <summary>«One Punch Man - Tomo 01.cbz» (sin caracteres que no valen en un nombre de archivo).</summary>
    internal static string FileName(string series, int volume)
    {
        var bad = Path.GetInvalidFileNameChars();
        var clean = new string(series.Select(c => bad.Contains(c) ? ' ' : c).ToArray()).Trim().TrimEnd('.');
        return $"{(clean.Length == 0 ? "Serie" : clean)} - Tomo {volume:00}.cbz";
    }

    /// <summary>La carpeta de un capítulo dentro del CBZ: «Capítulo 007», «Capítulo 012.5».</summary>
    internal static string ChapterFolder(string number)
    {
        var dot = number.IndexOf('.', StringComparison.Ordinal);
        var whole = dot < 0 ? number : number[..dot];
        return "Capítulo " + whole.PadLeft(3, '0') + (dot < 0 ? "" : number[dot..]);
    }

    private static string Short(IReadOnlyList<string> numbers) =>
        "caps. " + string.Join(", ", numbers.Take(6)) + (numbers.Count > 6 ? "…" : "");
}
