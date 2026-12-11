using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts.Manga;
using Koma.UI.Services;

namespace Koma.Manga.Views.ViewModels;

/// <summary>
/// «Fusionar fuentes de una serie»: las fuentes que aportan
/// capítulos a la serie, su prioridad y las candidatas por parecido del título. La serie base reúne todo en su carpeta.
/// </summary>
public sealed partial class MergeDialogViewModel(MangaViewsContext context, int seriesId, string title) : DialogViewModel
{
    public override string DialogTitle => "Fusionar fuentes de una serie";
    public override string? DialogSubtitle => title;
    public override double DialogWidth => 760;

    public ObservableCollection<MangaMergeMember> Members { get; } = [];
    public ObservableCollection<MangaMergeCandidate> Candidates { get; } = [];

    [ObservableProperty]
    public partial string Search { get; set; } = "";

    [ObservableProperty]
    public partial bool AutoReady { get; set; }

    [ObservableProperty]
    public partial string Summary { get; private set; } = "";

    /// <summary>La serie que reúne los capítulos (la propia, si todavía no está fusionada).</summary>
    public int BaseId { get; private set; }

    private bool _loading;

    public bool HasMembers => Members.Count > 1;

    public async Task LoadAsync()
    {
        IsBusy = true;
        ErrorMessage = null;
        try
        {
            var merge = await context.Tools.GetMergeAsync(seriesId);
            _loading = true;
            Members.Clear();
            BaseId = seriesId;
            if (merge is not null)
            {
                BaseId = merge.BaseId;
                foreach (var m in merge.Members.OrderBy(m => m.Order)) Members.Add(m);
                AutoReady = merge.AutoReady;
                var missing = merge.Chapters.Count(c => c.State is MangaMergeChapterState.ToDownload);
                var gaps = merge.Chapters.Count(c => c.State is MangaMergeChapterState.Missing);
                Summary = $"{MangaFormat.Plural(merge.Chapters.Count, "capítulo", "capítulos")} entre todas las fuentes · {missing} por descargar · {gaps} que no tiene ninguna";
            }
            else Summary = "Esta serie todavía no tiene otras fuentes. Elige abajo una serie de otra fuente con la misma obra.";
            _loading = false;
            OnPropertyChanged(nameof(HasMembers));
            await SearchCandidatesAsync();
        }
        catch (Exception e) { ErrorMessage = e.Message; }
        finally
        {
            _loading = false;
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SearchCandidatesAsync()
    {
        try
        {
            var list = await context.Tools.GetMergeCandidatesAsync(BaseId, string.IsNullOrWhiteSpace(Search) ? null : Search.Trim());
            Candidates.Clear();
            foreach (var c in list.Where(c => Members.All(m => m.SeriesId != c.SeriesId))) Candidates.Add(c);
        }
        catch (Exception e) { ErrorMessage = e.Message; }
    }

    [RelayCommand]
    private async Task AddAsync(MangaMergeCandidate? candidate)
    {
        if (candidate is null) return;
        if (!await context.Dialogs.ConfirmAsync("Fusionar fuentes",
                $"«{candidate.Title}» ({candidate.SourceId}) aportará a «{title}» los capítulos que le falten. Sus archivos se reúnen en la carpeta de la serie base.",
                "Fusionar", danger: false)) return;
        if (await Run(() => context.Tools.AddToMergeAsync(BaseId, candidate.SeriesId))) await LoadAsync();
    }

    [RelayCommand]
    private async Task RemoveAsync(MangaMergeMember? member)
    {
        if (member is null || member.IsBase) return;
        if (!await context.Dialogs.ConfirmAsync("Separar la fuente", $"«{member.Title}» deja de aportar capítulos. Lo ya descargado no se borra.", "Separar"))
            return;
        if (await Run(() => context.Tools.RemoveFromMergeAsync(member.SeriesId))) await LoadAsync();
    }

    [RelayCommand]
    private async Task MoveUpAsync(MangaMergeMember? member)
    {
        if (member is not null && await Run(() => context.Tools.MoveInMergeAsync(member.SeriesId, -1))) await LoadAsync();
    }

    [RelayCommand]
    private async Task MoveDownAsync(MangaMergeMember? member)
    {
        if (member is not null && await Run(() => context.Tools.MoveInMergeAsync(member.SeriesId, 1))) await LoadAsync();
    }

    [RelayCommand]
    private async Task DownloadMissingAsync()
    {
        MangaDiskJobResult? r = null;
        if (await Run(async () => r = await context.Tools.DownloadMergeMissingAsync(BaseId)))
            context.Toasts.Show(r!.Added > 0 ? $"{MangaFormat.Plural(r.Added, "capítulo", "capítulos")} a la cola desde la fuente que toca" : "No falta nada que alguna fuente tenga.");
    }

    partial void OnAutoReadyChanged(bool value)
    {
        if (!_loading) _ = Run(() => context.Tools.SetMergeAutoReadyAsync(BaseId, value));
    }

    [RelayCommand]
    private void Done() => Close(true);

    private async Task<bool> Run(Func<Task> action)
    {
        try
        {
            ErrorMessage = null;
            await action();
            return true;
        }
        catch (Exception e)
        {
            ErrorMessage = e.Message;
            return false;
        }
    }
}
