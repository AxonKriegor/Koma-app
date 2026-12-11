using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Koma.Contracts.Compressor;

namespace Koma.Compressor.Views.ViewModels;

/// <summary>Una línea del registro en vivo: una página, un CBZ terminado o un mensaje de la cola.</summary>
/// <param name="Tone">good, same, pdf, cbz, error, skipped o info (decide el color en la vista).</param>
public sealed record LiveRow(string Time, string Badge, string Title, string Sub, string Sizes, string Change, string Tone);

/// <summary>
/// Panel «En vivo»: lo que se está comprimiendo, página por página (KPI, gráfico de velocidad y registro). El
/// recuento lo hace el módulo y aquí solo se pinta la foto que devuelve
/// <see cref="ICompressorService.GetLiveAsync"/> (con el número del último registro visto, así solo llega lo nuevo).
/// </summary>
public sealed partial class LiveViewModel : ObservableObject
{
    /// <summary>Segundos que muestra el gráfico de velocidad.</summary>
    public const int Seconds = 60;
    private const int MaxRows = 60;

    public ObservableCollection<LiveRow> Rows { get; } = [];

    /// <summary>El último número de registro recibido.</summary>
    public long LastSequence { get; private set; }

    /// <summary>Hay una tanda en marcha.</summary>
    [ObservableProperty] public partial bool Active { get; private set; }
    /// <summary>Ya pasó al menos una página (si no, se muestra la explicación).</summary>
    [ObservableProperty] public partial bool HasData { get; private set; }
    [ObservableProperty] public partial string State { get; private set; } = "Esperando";

    [ObservableProperty] public partial string Saved { get; private set; } = "0 B";
    [ObservableProperty] public partial string SavedPercent { get; private set; } = "";
    [ObservableProperty] public partial string Before { get; private set; } = "";
    [ObservableProperty] public partial string After { get; private set; } = "";
    /// <summary>Lo que queda respecto de lo original (0 a 1): la barra de «Después».</summary>
    [ObservableProperty] public partial double Ratio { get; private set; }

    [ObservableProperty] public partial string Pages { get; private set; } = "0";
    [ObservableProperty] public partial string PagesSub { get; private set; } = "";
    [ObservableProperty] public partial string Speed { get; private set; } = "–";
    [ObservableProperty] public partial string SpeedSub { get; private set; } = "";
    [ObservableProperty] public partial string Cbz { get; private set; } = "–";
    [ObservableProperty] public partial string CbzSub { get; private set; } = "";
    [ObservableProperty] public partial string Time { get; private set; } = "00:00";
    [ObservableProperty] public partial string TimeSub { get; private set; } = "";
    /// <summary>Páginas por segundo, una por segundo (las últimas <see cref="Seconds"/>).</summary>
    [ObservableProperty] public partial IReadOnlyList<double> RateHistory { get; private set; } = [];

    [ObservableProperty] public partial string PreviewCbz { get; private set; } = "";
    [ObservableProperty] public partial string PreviewName { get; private set; } = "";
    [ObservableProperty] public partial string PreviewFrom { get; private set; } = "";
    [ObservableProperty] public partial string PreviewTo { get; private set; } = "";
    [ObservableProperty] public partial string PreviewChange { get; private set; } = "";
    [ObservableProperty] public partial string PreviewTone { get; private set; } = "same";

    /// <summary>Pinta la foto del módulo.</summary>
    public void Apply(LiveSnapshot snapshot)
    {
        var s = snapshot.Stats;
        // Registro: lo nuevo arriba (llega del más viejo al más nuevo).
        foreach (var e in snapshot.Log.Where(e => e.Sequence > LastSequence)) Push(Row(e));
        LastSequence = Math.Max(LastSequence, snapshot.LastSequence);

        Active = s.Active;
        HasData = s.Pages > 0 || s.CbzDone > 0;
        Saved = Format.Bytes(s.SavedBytes);
        SavedPercent = s.InputBytes > 0 ? Format.Percent(s.InputBytes, s.OutputBytes) : "";
        Before = s.InputBytes > 0 ? Format.Bytes(s.InputBytes) : "";
        After = s.InputBytes > 0 ? Format.Bytes(s.OutputBytes) : "";
        Ratio = s.InputBytes > 0 ? Math.Clamp((double)s.OutputBytes / s.InputBytes, 0, 1) : 0;
        Pages = s.Pages.ToString("N0");
        PagesSub = string.Join(" · ", new[] { s.WebpPages > 0 ? $"{s.WebpPages:N0} a WebP" : "", s.PdfPages > 0 ? $"{s.PdfPages:N0} de PDF" : "" }
            .Where(x => x.Length > 0));
        Speed = s.RateHistory.Count > 0 ? $"{s.PagesPerSecond:0}/s" : "–";
        SpeedSub = s.BytesPerSecond > 0 ? Format.Bytes((long)s.BytesPerSecond) + "/s" : "";
        if (!RateHistory.SequenceEqual(s.RateHistory)) RateHistory = s.RateHistory.ToArray();
        Cbz = $"{s.CbzDone}/{s.CbzTotal}";
        CbzSub = s.Running > 0 ? $"{s.Running} en curso" : "";
        var elapsed = TimeSpan.FromSeconds(s.ElapsedSeconds);
        Time = Format.Clock(elapsed);
        if (s.Active)
        {
            State = s.Running > 0 ? $"Comprimiendo {s.Running} CBZ a la vez" : "Preparando…";
            TimeSub = s.RemainingSeconds is { } r ? "quedan ~" + Format.Clock(TimeSpan.FromSeconds(r)) : "";
        }
        else
        {
            State = s.CbzTotal > 0 ? $"Terminado en {Format.Clock(elapsed)}" : "Esperando";
            TimeSub = "";
        }
        ShowLatest(s.Latest);
    }

    /// <summary>La última página: nombre, formato y peso antes y después (sin imagen).</summary>
    private void ShowLatest(LivePage? p)
    {
        if (p is null) return;
        PreviewCbz = p.Cbz;
        PreviewName = p.Name;
        PreviewFrom = p.FromBytes > 0 ? $"{Kind(p.From)} · {Format.Bytes(p.FromBytes)}" : "Página del PDF";
        PreviewTo = $"{Kind(p.To)} · {Format.Bytes(p.ToBytes)}";
        PreviewChange = p.FromBytes > 0 ? Format.Percent(p.FromBytes, p.ToBytes) : "dibujada";
        PreviewTone = p.From == "pdf" ? "pdf" : p.ToBytes < p.FromBytes * 0.995 ? "good" : "same";
    }

    private void Push(LiveRow row)
    {
        Rows.Insert(0, row);
        while (Rows.Count > MaxRows) Rows.RemoveAt(Rows.Count - 1);
    }

    private static LiveRow Row(LiveLogEntry e) => new(e.Time.ToLocalTime().ToString("HH:mm:ss"), e.Badge, e.Title, e.Sub, e.Sizes, e.Change,
        e.Tone.ToString().ToLowerInvariant());

    private static string Kind(string format) => format switch
    {
        "webp" => "WebP",
        "jpeg" => "JPG",
        "" => "?",
        _ => format.ToUpperInvariant(),
    };
}
