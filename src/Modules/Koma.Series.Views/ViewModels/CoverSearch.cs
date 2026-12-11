using CommunityToolkit.Mvvm.ComponentModel;
using Koma.Contracts.Series;
using Koma.UI.Services;

namespace Koma.Series.Views.ViewModels;

/// <summary>
/// Busca en AniList, una tras otra, las carátulas de las series que no tienen (las recién creadas desde «Series
/// propuestas» o todas desde el Catálogo). Corre en segundo plano sin bloquear ninguna pantalla; el módulo respeta el
/// cupo de AniList. Los enlaces nuevos se guardan en core.db como los de «Enlazar con AniList».
/// </summary>
public sealed partial class CoverSearch(SeriesViewsContext context) : ObservableObject
{
    private readonly Queue<(int SeriesId, int? AniListId)> _queue = new();
    private readonly HashSet<int> _queued = [];
    private CancellationTokenSource? _cts;
    private int _found;

    [ObservableProperty]
    public partial bool IsRunning { get; private set; }

    [ObservableProperty]
    public partial int Done { get; private set; }

    [ObservableProperty]
    public partial int Total { get; private set; }

    public string StatusText => $"Buscando carátulas: {Done} de {Total}";

    /// <summary>Una serie ya tiene su carátula (para refrescar la tarjeta o la ficha).</summary>
    public event Action<int>? CoverFound;

    /// <summary>Terminó (o se canceló) la tanda.</summary>
    public event Action? Finished;

    partial void OnDoneChanged(int value) => OnPropertyChanged(nameof(StatusText));
    partial void OnTotalChanged(int value) => OnPropertyChanged(nameof(StatusText));

    /// <summary>Añade series a la cola (las repetidas se ignoran) y arranca si no estaba en marcha.</summary>
    public void Enqueue(IEnumerable<(int SeriesId, int? AniListId)> series)
    {
        foreach (var s in series)
        {
            if (!_queued.Add(s.SeriesId)) continue;
            _queue.Enqueue(s);
            Total++;
        }
        if (!IsRunning && _queue.Count > 0) _ = RunAsync();
    }

    public void Cancel() => _cts?.Cancel();

    /// <summary>Tarea en curso (las pruebas la esperan).</summary>
    public Task Completion { get; private set; } = Task.CompletedTask;

    private Task RunAsync() => Completion = RunCoreAsync();

    private async Task RunCoreAsync()
    {
        IsRunning = true;
        _found = 0;
        using var cts = new CancellationTokenSource();
        _cts = cts;
        string? stopped = null;
        try
        {
            while (_queue.TryDequeue(out var next))
            {
                if (cts.IsCancellationRequested) { stopped = "cancelada"; break; }
                Done++;
                var result = await context.Service.FindAniListCoverAsync(next.SeriesId, next.AniListId, cts.Token);
                if (result.ExternalId is { } link) await context.ExternalIds.SaveAsync(link);
                if (result.Outcome == CoverSearchOutcome.Found)
                {
                    _found++;
                    CoverFound?.Invoke(next.SeriesId);
                }
                else if (result.Outcome == CoverSearchOutcome.Unavailable)
                {
                    stopped = result.Error ?? "AniList no responde";
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            stopped = "cancelada";
        }
        catch (Exception e)
        {
            stopped = e.Message;
        }
        finally
        {
            var total = Total;
            _cts = null;
            _queue.Clear();
            _queued.Clear();
            Done = 0;
            Total = 0;
            IsRunning = false;
            var text = $"Carátulas de AniList: {_found} de {total}";
            if (stopped is null) context.Toasts.Show(text);
            else if (stopped == "cancelada") context.Toasts.Show($"{text} (búsqueda cancelada)", ToastKind.Info);
            else context.Toasts.ShowError($"{text}. Se detuvo: {stopped}");
            Finished?.Invoke();
        }
    }
}
