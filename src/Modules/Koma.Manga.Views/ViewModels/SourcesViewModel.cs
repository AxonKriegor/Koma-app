using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts;
using Koma.Contracts.Manga;
using Koma.UI.Services;

namespace Koma.Manga.Views.ViewModels;

/// <summary>Una fuente en Ajustes › Fuentes: activa o no, su dominio (si se puede cambiar) y su salud.</summary>
public sealed partial class SourceRow(MangaSourceDto source, Func<SourceRow, bool, Task> setEnabled) : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HealthText), nameof(HealthKind), nameof(IsBlocked), nameof(Detail))]
    public partial MangaSourceDto Source { get; set; } = source;

    // El valor inicial va directo al campo: no se avisa al módulo hasta que el usuario lo cambie.
    [ObservableProperty]
    public partial bool Enabled { get; set; } = source.Enabled;

    [ObservableProperty]
    public partial string Domain { get; set; } = source.Domain;

    public string Name => Source.Name;
    public bool IsBlocked => Source.Blocked;
    public bool CanEditDomain => Source.DomainEditable;
    public bool IsMadara => Source.IsMadara;

    public string HealthText => Source.Blocked ? "Bloqueada" : Source.Health switch
    {
        MangaSourceHealth.Ok => "Bien", MangaSourceHealth.Warning => "Con avisos", _ => "Bloqueada",
    };

    public string HealthKind => Source.Blocked ? "bad" : Source.Health switch { MangaSourceHealth.Ok => "good", MangaSourceHealth.Warning => "warn", _ => "bad" };

    public string Detail => string.Join(" · ", new[] { Source.Family, Source.Rate, Source.Images, Source.HealthDetail }.Where(s => !string.IsNullOrWhiteSpace(s)));

    partial void OnEnabledChanged(bool value) => _ = setEnabled(this, value);
}

/// <summary>
/// Ajustes › Fuentes: activar o desactivar, cambiar el dominio de
/// una fuente que se muda, probarla (si responde se levanta su bloqueo), levantar a mano el bloqueo tras pasar la
/// verificación en el navegador, y los sitios WordPress Madara propios.
/// </summary>
public sealed partial class SourcesViewModel(MangaViewsContext context) : MangaPageViewModel(context)
{
    public ObservableCollection<SourceRow> Sources { get; } = [];

    [ObservableProperty]
    public partial string MadaraName { get; set; } = "";

    [ObservableProperty]
    public partial string MadaraUrl { get; set; } = "";

    protected override async Task OnLoadAsync(object? parameter) => await ReloadAsync();

    private async Task ReloadAsync()
    {
        var list = await Discover.GetSourcesAsync();
        Sources.Clear();
        foreach (var s in list) Sources.Add(new SourceRow(s, SetEnabledAsync));
    }

    private async Task SetEnabledAsync(SourceRow row, bool enabled)
    {
        if (!await TryAsync(() => Discover.SetSourceEnabledAsync(row.Source.Id, enabled))) return;
        Toasts.Show(enabled ? $"{row.Name} activada" : $"{row.Name} desactivada: no aparece en Explorar ni se buscan novedades en ella");
    }

    [RelayCommand]
    private async Task SaveDomainAsync(SourceRow? row)
    {
        if (row is null) return;
        var domain = string.IsNullOrWhiteSpace(row.Domain) || row.Domain.Trim() == row.Source.DefaultDomain ? null : row.Domain.Trim();
        string? error = null;
        if (!await TryAsync(async () => error = await Discover.SetSourceDomainAsync(row.Source.Id, domain))) return;
        if (error is not null) Toasts.ShowError(error);
        else Toasts.Show($"{row.Name}: dominio guardado");
    }

    [RelayCommand]
    private async Task TestAsync(SourceRow? row)
    {
        if (row is null) return;
        MangaSourceTest? test = null;
        if (!await TryAsync(async () => test = await Discover.TestSourceAsync(row.Source.Id))) return;
        Toasts.Show($"{row.Name}: {test!.Message}", test.Health switch { MangaSourceHealth.Ok => ToastKind.Success, MangaSourceHealth.Warning => ToastKind.Warning, _ => ToastKind.Error });
        await TryAsync(ReloadAsync);
    }

    [RelayCommand]
    private async Task ClearBlockAsync(SourceRow? row)
    {
        if (row is null) return;
        if (!await Dialogs.ConfirmAsync("Levantar el bloqueo",
                $"Hazlo solo si ya pasaste la verificación de {row.Name} en el navegador. Si el sitio la vuelve a pedir, la fuente se bloquea otra vez.",
                "Levantar", danger: false)) return;
        if (await TryAsync(() => Discover.ClearSourceBlockAsync(row.Source.Id))) await TryAsync(ReloadAsync);
    }

    [RelayCommand]
    private async Task AddMadaraAsync()
    {
        if (string.IsNullOrWhiteSpace(MadaraName) || string.IsNullOrWhiteSpace(MadaraUrl))
        {
            Toasts.ShowError("Escribe el nombre y la dirección del sitio Madara.");
            return;
        }
        string? error = null;
        if (!await TryAsync(async () => error = await Discover.AddMadaraSiteAsync(MadaraName.Trim(), MadaraUrl.Trim()))) return;
        if (error is not null)
        {
            Toasts.ShowError(error);
            return;
        }
        Toasts.Show($"{MadaraName.Trim()} añadida");
        MadaraName = "";
        MadaraUrl = "";
        await TryAsync(ReloadAsync);
    }

    [RelayCommand]
    private async Task RemoveMadaraAsync(SourceRow? row)
    {
        if (row is null || !row.IsMadara) return;
        if (!await Dialogs.ConfirmAsync("Quitar el sitio", $"Se quita {row.Name}. Las series que ya descargaste de ahí se conservan.", "Quitar")) return;
        if (await TryAsync(() => Discover.RemoveMadaraSiteAsync(row.Source.Id))) await TryAsync(ReloadAsync);
    }

    protected override void OnProgress(ProgressNotification n)
    {
        if (n.Operation == MangaOperations.SourceBlock && IsVisible) _ = TryAsync(ReloadAsync);
    }
}
