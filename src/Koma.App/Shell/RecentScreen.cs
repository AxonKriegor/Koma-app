using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts;
using Koma.Contracts.Manga;
using Koma.Reader.Library;
using Koma.UI.Services;
using Microsoft.Extensions.Logging;

namespace Koma.App.Shell;

/// <summary>Un capítulo de la biblioteca leído hace poco.</summary>
internal sealed record RecentChapter(MangaReadingEntry Entry)
{
    public string Series => Entry.Series;
    public string Label => Entry.Label;
    public string State => Entry.Finished ? "Leído" : $"Pág. {Entry.Page} de {Entry.Pages}";
    public string When => RecentScreen.Ago(Entry.ViewedAt);
    public double Fraction => Entry.Finished ? 1 : Entry.Pages <= 0 ? 0 : Math.Clamp((double)Entry.Page / Entry.Pages, 0, 1);
}

/// <summary>Un archivo suelto (fuera de la biblioteca) abierto con el lector.</summary>
internal sealed record RecentFile(string Path, string Title, int Page, int PageCount, bool Finished, DateTime UpdatedAt)
{
    public string Name => string.IsNullOrWhiteSpace(Title) ? System.IO.Path.GetFileName(Path.TrimEnd('\\', '/')) : Title;
    public string State => Finished ? "Leído" : PageCount > 0 ? $"Pág. {Page + 1} de {PageCount}" : "";
    public string When => RecentScreen.Ago(UpdatedAt.ToLocalTime());
    public bool Exists => File.Exists(Path) || Directory.Exists(Path);
}

/// <summary>
/// Lector › Recientes: lo último que leíste, junto. Los capítulos salen del historial de lectura de manga.db (por IPC del
/// módulo Manga) y siguen donde los dejaste; los archivos sueltos, de <c>Reader\reading.json</c> (lo escriben los
/// lectores; aquí solo se lee).
/// </summary>
internal sealed partial class RecentScreen(IMangaService manga, IReaderLauncher reader, Func<string, Task<bool>> openFile, string readingFile,
    IToastService toasts, ILogger log) : ObservableObject, INavigationAware
{
    public const int Take = 30;

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };

    public ObservableCollection<RecentChapter> Chapters { get; } = [];
    public ObservableCollection<RecentFile> Files { get; } = [];

    [ObservableProperty]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    public partial string? ChaptersError { get; private set; }

    public bool HasChapters => Chapters.Count > 0;
    public bool HasFiles => Files.Count > 0;

    public void OnNavigatedTo(object? parameter) => _ = LoadAsync();

    public void OnNavigatedFrom() { }

    public async Task LoadAsync()
    {
        IsBusy = true;
        try
        {
            var files = await Task.Run(() => ReadFiles(readingFile));
            Files.Clear();
            foreach (var f in files) Files.Add(f);
            OnPropertyChanged(nameof(HasFiles));
            try
            {
                var overview = await manga.GetReadingOverviewAsync(Take, 1);
                Chapters.Clear();
                foreach (var e in overview.Recent.Take(Take)) Chapters.Add(new RecentChapter(e));
                ChaptersError = null;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogInformation(e, "Recientes: el módulo Manga no respondió");
                ChaptersError = "El módulo Manga no respondió: los capítulos vuelven al recargar.";
            }
            OnPropertyChanged(nameof(HasChapters));
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private Task Refresh() => LoadAsync();

    /// <summary>Sigue con el capítulo: en su página si estaba a medias; desde el principio si ya se leyó.</summary>
    [RelayCommand]
    private async Task OpenChapterAsync(RecentChapter? item)
    {
        if (item is null) return;
        try
        {
            var target = await manga.ResolveChapterAsync(item.Entry.LocalChapterId);
            int? page = item.Entry.Finished ? null : target.StartPage > 1 ? target.StartPage : null;
            var request = target.SeriesId is { } id
                ? ReadRequest.ForChapter(id.ToString(CultureInfo.InvariantCulture), Reader.MangaReaderLibrary.ChapterKey(target), page)
                : ReadRequest.ForFile(target.Path, page);
            await reader.OpenAsync(request);
            toasts.Show($"Abriendo «{item.Series}» · {item.Label}", ToastKind.Info);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            toasts.ShowError(e.Message);
        }
    }

    [RelayCommand]
    private async Task OpenFileAsync(RecentFile? item)
    {
        if (item is not null) await openFile(item.Path);
    }

    /// <summary>Los archivos sueltos de <c>reading.json</c> (no los capítulos «c:…»), lo último primero.</summary>
    internal static IReadOnlyList<RecentFile> ReadFiles(string file, int take = Take)
    {
        try
        {
            if (!File.Exists(file)) return [];
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var all = JsonSerializer.Deserialize<Dictionary<string, ReadingRecord>>(fs, Json) ?? [];
            return [.. all.Where(kv => !kv.Key.StartsWith("c:", StringComparison.Ordinal) && kv.Value.Path is { Length: > 0 })
                .OrderByDescending(kv => kv.Value.UpdatedAt)
                .Select(kv => new RecentFile(kv.Value.Path!, kv.Value.Title ?? "", kv.Value.Page, kv.Value.PageCount, kv.Value.Finished, kv.Value.UpdatedAt))
                .DistinctBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
                .Take(take)];
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>«hace 5 min», «ayer», «12 oct».</summary>
    internal static string Ago(DateTime when)
    {
        var local = when.Kind == DateTimeKind.Utc ? when.ToLocalTime() : when;
        var span = DateTime.Now - local;
        if (span < TimeSpan.FromMinutes(1)) return "ahora";
        if (span < TimeSpan.FromHours(1)) return $"hace {(int)span.TotalMinutes} min";
        if (local.Date == DateTime.Today) return $"hoy, {local:HH:mm}";
        if (local.Date == DateTime.Today.AddDays(-1)) return $"ayer, {local:HH:mm}";
        return local.ToString("d MMM", CultureInfo.CurrentCulture);
    }
}
