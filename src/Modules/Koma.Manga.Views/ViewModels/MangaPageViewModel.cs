using CommunityToolkit.Mvvm.ComponentModel;
using Koma.Contracts;
using Koma.Contracts.Manga;
using Koma.UI.Services;

namespace Koma.Manga.Views.ViewModels;

/// <summary>
/// Base de las pantallas de Manga: carga al mostrarse, convierte los errores del módulo (llegan por IPC con un mensaje
/// para el usuario) en un aviso y recibe las notificaciones de progreso. No llama nunca a <c>MessageBox</c> ni a los
/// selectores de Windows: todo pasa por <see cref="IDialogService"/> e <see cref="IToastService"/>.
/// </summary>
public abstract partial class MangaPageViewModel : ObservableObject, INavigationAware
{
    protected MangaPageViewModel(MangaViewsContext context)
    {
        Context = context;
        Context.Progress.Received += (_, n) => OnProgress(n);
    }

    protected MangaViewsContext Context { get; }
    protected IMangaService Library => Context.Library;
    protected IMangaDownloadsService Downloads => Context.Downloads;
    protected IMangaDiscoverService Discover => Context.Discover;
    protected IMangaToolsService Tools => Context.Tools;
    protected IDialogService Dialogs => Context.Dialogs;
    protected IToastService Toasts => Context.Toasts;

    [ObservableProperty]
    public partial bool IsBusy { get; protected set; }

    /// <summary>Error de la última carga (la pantalla lo muestra en lugar del contenido).</summary>
    [ObservableProperty]
    public partial string? LoadError { get; protected set; }

    /// <summary>La pantalla está a la vista (las ocultas no releen con cada notificación).</summary>
    protected bool IsVisible => Context.IsCurrent(this);

    public virtual void OnNavigatedTo(object? parameter) => _ = LoadAsync(parameter);

    public virtual void OnNavigatedFrom() { }

    /// <summary>Carga los datos de la pantalla.</summary>
    public async Task LoadAsync(object? parameter = null)
    {
        IsBusy = true;
        LoadError = null;
        try { await OnLoadAsync(parameter); }
        catch (Exception e) { LoadError = e.Message; }
        finally { IsBusy = false; }
    }

    protected abstract Task OnLoadAsync(object? parameter);

    /// <summary>Notificación del módulo Manga, ya en el hilo de la interfaz.</summary>
    protected virtual void OnProgress(ProgressNotification notification) { }

    /// <summary>Ejecuta una acción del usuario; si falla, muestra el mensaje del módulo. Devuelve si salió bien.</summary>
    protected async Task<bool> TryAsync(Func<Task> action)
    {
        try
        {
            await action();
            return true;
        }
        catch (Exception e)
        {
            Toasts.ShowError(e.Message);
            return false;
        }
    }

    protected void OpenSeries(int seriesId) => Context.Navigation.NavigateTo(MangaViews.DetailKey, seriesId);

    /// <summary>Abre un capítulo de la biblioteca en el lector (otro proceso: <c>Koma.exe --reader serie:capítulo[:página]</c>).</summary>
    protected Task OpenChapterAsync(int seriesId, string number, int? page = null) =>
        TryAsync(() => Context.Reader.OpenAsync(ReadRequest.ForChapter(seriesId.ToString(System.Globalization.CultureInfo.InvariantCulture), number, page)));

    /// <summary>«Continuar» de una serie: el capítulo a medias, el siguiente sin leer o el primero.</summary>
    protected async Task ContinueSeriesAsync(int seriesId)
    {
        MangaReadTarget? target = null;
        if (!await TryAsync(async () => target = await Library.ResolveContinueAsync(seriesId))) return;
        if (target is null)
        {
            Toasts.Show("Esta serie todavía no tiene capítulos en disco.", ToastKind.Info);
            return;
        }
        await OpenTargetAsync(target);
    }

    protected Task OpenTargetAsync(MangaReadTarget target) => target.Number is { } number && target.SeriesId is { } id
        ? OpenChapterAsync(id, number, target.StartPage > 1 ? target.StartPage : null)
        : TryAsync(() => Context.Reader.OpenAsync(ReadRequest.ForFile(target.Path, target.StartPage > 1 ? target.StartPage : null)));

    /// <summary>
    /// Pone en cola los capítulos descargables de un rango (scan preferido si lo tiene). Devuelve el resultado, o null si
    /// no había nada que poner o falló (ya se avisó).
    /// </summary>
    protected async Task<MangaEnqueueResult?> EnqueueRangeAsync(int seriesId, string title, decimal from, decimal to, string? preferredGroup,
        IReadOnlyList<MangaChapterDto>? chapters = null)
    {
        MangaEnqueueResult? result = null;
        await TryAsync(async () =>
        {
            var list = chapters ?? await ChapterPicker.LoadAllAsync(Library, seriesId);
            var versions = ChapterPicker.PickRange(list, from, to, preferredGroup);
            if (versions.Count == 0)
            {
                Toasts.Show($"No hay capítulos para descargar entre el {MangaFormat.ChapterText(Math.Min(from, to))} y el {MangaFormat.ChapterText(Math.Max(from, to))}: ya están en disco, en cola o la fuente no los tiene.",
                    ToastKind.Warning);
                return;
            }
            result = await Downloads.EnqueueAsync(seriesId, versions);
            ShowEnqueued(result, title);
        });
        return result;
    }

    /// <summary>Aviso con el resultado de poner capítulos en cola.</summary>
    protected void ShowEnqueued(MangaEnqueueResult result, string title)
    {
        if (result.Added > 0)
        {
            var extra = result.AlreadyDownloaded + result.AlreadyQueued + result.SkippedByRules > 0
                ? $" ({MangaFormat.Skipped(result)})" : "";
            Toasts.Show($"{MangaFormat.Plural(result.Added, "capítulo", "capítulos")} de «{title}» a la cola{extra}");
        }
        else Toasts.Show($"No hay capítulos nuevos para descargar de «{title}» ({MangaFormat.Skipped(result)}).", ToastKind.Warning);
    }
}
