using System.Diagnostics;
using Koma.Compressor.Pipeline;
using Koma.Contracts.Compressor;

namespace Koma.Compressor.Engine;

/// <summary>
/// Lo que muestra el panel «En vivo», página por página. Las páginas llegan desde los hilos que comprimen (miles por
/// segundo si son livianas): se cuentan al momento y al registro van solo unas pocas por intervalo, así nada se satura.
/// La velocidad se muestrea una vez por segundo (las últimas 60). El recuento vive aquí, en el proceso del módulo, y la vista solo pide la foto (<see cref="Snapshot"/>).
/// </summary>
public sealed class LiveMonitor : IDisposable
{
    /// <summary>Segundos que guarda el gráfico de velocidad.</summary>
    public const int Seconds = 60;

    /// <summary>Líneas que se guardan del registro (el cliente pide las posteriores a la última que vio).</summary>
    public const int MaxLog = 300;

    /// <summary>Líneas que se devuelven como mucho en cada pedido.</summary>
    public const int MaxLogPerSnapshot = 60;

    // Páginas al registro: como mucho una cada tanto (las demás solo cuentan).
    private static readonly TimeSpan PageRowEvery = TimeSpan.FromMilliseconds(40);

    private readonly Lock _lock = new();
    private readonly LinkedList<LiveLogEntry> _log = new();
    private readonly List<double> _rates = [];
    private readonly Stopwatch _clock = new();
    private readonly TimeProvider _time;
    private Timer? _sampler;
    private long _sequence;
    // Contadores (se suman desde los hilos que comprimen). In/Out: solo páginas con peso original (no las de PDF dibujadas).
    private long _pages, _in, _out, _webp, _pdf;
    private long _sampledPages, _sampledIn;
    private TimeSpan _sampledAt, _lastPageRow = TimeSpan.MinValue;
    private double _rate, _bytesRate;
    private PageDone? _latest;
    private int _cbzTotal, _cbzDone, _running;
    private bool _active;

    public LiveMonitor(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    public bool Active
    {
        get { lock (_lock) return _active; }
    }

    /// <summary>Empieza una tanda de <paramref name="cbzTotal"/> CBZ.</summary>
    public void Begin(int cbzTotal)
    {
        lock (_lock)
        {
            Interlocked.Exchange(ref _pages, 0);
            Interlocked.Exchange(ref _in, 0);
            Interlocked.Exchange(ref _out, 0);
            Interlocked.Exchange(ref _webp, 0);
            Interlocked.Exchange(ref _pdf, 0);
            _sampledPages = _sampledIn = 0;
            _sampledAt = TimeSpan.Zero;
            _lastPageRow = TimeSpan.MinValue;
            _rate = _bytesRate = 0;
            _rates.Clear();
            _latest = null;
            _cbzTotal = cbzTotal;
            _cbzDone = _running = 0;
            _active = true;
            _clock.Restart();
        }
        _sampler ??= new Timer(_ => Sample(), null, Timeout.Infinite, Timeout.Infinite);
        _sampler.Change(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    /// <summary>Llegaron más trabajos a la tanda en curso.</summary>
    public void AddTotal(int count)
    {
        lock (_lock) _cbzTotal += count;
    }

    /// <summary>Una página lista (desde cualquier hilo): cuenta y, cada tanto, deja una línea en el registro.</summary>
    public void OnPage(PageDone p)
    {
        Interlocked.Increment(ref _pages);
        if (p.FromBytes > 0)
        {
            Interlocked.Add(ref _in, p.FromBytes);
            Interlocked.Add(ref _out, p.ToBytes);
        }
        if (p.To == "webp" && p.From != "webp") Interlocked.Increment(ref _webp);
        if (p.From == "pdf") Interlocked.Increment(ref _pdf);
        Volatile.Write(ref _latest, p);
        var now = _clock.Elapsed;
        lock (_lock)
        {
            if (_lastPageRow != TimeSpan.MinValue && now - _lastPageRow < PageRowEvery) return;
            _lastPageRow = now;
            Push(PageRow(p));
        }
    }

    public void CbzStarted()
    {
        lock (_lock) _running++;
    }

    /// <summary>Un CBZ terminó (listo, saltado, con error o cancelado).</summary>
    public void CbzFinished(CompressJobDto job)
    {
        lock (_lock)
        {
            _running = Math.Max(0, _running - 1);
            if (job.State == CompressJobState.Canceled) return;
            _cbzDone++;
            Push(job.State switch
            {
                CompressJobState.Done => Row(LiveTone.Cbz, "CBZ", job.Name + ".cbz", $"{job.PagesTotal} págs.",
                    $"{Format.Bytes(job.InputBytes)} → {Format.Bytes(job.OutputBytes)}", Format.Percent(job.InputBytes, job.OutputBytes)),
                CompressJobState.Skipped => Row(LiveTone.Skipped, "CBZ", job.Name + ".cbz", "Saltado: ya existía", "", ""),
                _ => Row(LiveTone.Error, "Error", job.Name, job.Error ?? job.Summary ?? "", "", ""),
            });
        }
    }

    /// <summary>Un mensaje de la cola («Inicio: 4 trabajos…»).</summary>
    public void Info(string text)
    {
        lock (_lock) Push(Row(LiveTone.Info, "Cola", text, "", "", ""));
    }

    /// <summary>Terminó la tanda: quedan las cifras a la vista.</summary>
    public void End()
    {
        Sample();
        lock (_lock)
        {
            _clock.Stop();
            _active = false;
            _running = 0;
        }
        _sampler?.Change(Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>Velocidad: una muestra por segundo.</summary>
    private void Sample()
    {
        lock (_lock)
        {
            var elapsed = _clock.Elapsed;
            var span = (elapsed - _sampledAt).TotalSeconds;
            if (span < 0.5) return;
            long pages = Interlocked.Read(ref _pages), input = Interlocked.Read(ref _in);
            _rate = (pages - _sampledPages) / span;
            _bytesRate = (input - _sampledIn) / span;
            _rates.Add(_rate);
            if (_rates.Count > Seconds) _rates.RemoveAt(0);
            _sampledPages = pages;
            _sampledIn = input;
            _sampledAt = elapsed;
        }
    }

    /// <summary>Las cifras y lo del registro posterior a <paramref name="afterSequence"/> (lo más nuevo, como mucho <see cref="MaxLogPerSnapshot"/>).</summary>
    public (LiveStats Stats, IReadOnlyList<LiveLogEntry> Log, long Last) Snapshot(long afterSequence)
    {
        lock (_lock)
        {
            var log = _log.Where(e => e.Sequence > afterSequence).TakeLast(MaxLogPerSnapshot).ToList();
            var elapsed = _clock.Elapsed;
            double? remaining = _active && _cbzDone > 0 && _cbzDone < _cbzTotal && elapsed.TotalSeconds > 3
                ? elapsed.TotalSeconds * (_cbzTotal - _cbzDone) / _cbzDone : null;
            var latest = Volatile.Read(ref _latest);
            var stats = new LiveStats(_active, _cbzTotal, _cbzDone, _running, Interlocked.Read(ref _pages), Interlocked.Read(ref _webp),
                Interlocked.Read(ref _pdf), Interlocked.Read(ref _in), Interlocked.Read(ref _out), _rate, _bytesRate, elapsed.TotalSeconds, remaining,
                _rates.ToArray(), latest is null ? null : new LivePage(latest.Cbz, latest.Name, latest.From, latest.FromBytes, latest.To, latest.ToBytes, latest.Parts));
            return (stats, log, _sequence);
        }
    }

    private LiveLogEntry Row(LiveTone tone, string badge, string title, string sub, string sizes, string change) =>
        new(++_sequence, _time.GetLocalNow(), tone, badge, title, sub, sizes, change);

    private LiveLogEntry PageRow(PageDone p) => Row(
        p.From == "pdf" ? LiveTone.Pdf : p.ToBytes < p.FromBytes * 0.995 ? LiveTone.Good : LiveTone.Same,
        p.From == p.To ? Format.Kind(p.To) : $"{Format.Kind(p.From)} → {Format.Kind(p.To)}", p.Name, p.Cbz,
        p.FromBytes > 0 ? $"{Format.Bytes(p.FromBytes)} → {Format.Bytes(p.ToBytes)}" : Format.Bytes(p.ToBytes),
        p.FromBytes > 0 ? Format.Percent(p.FromBytes, p.ToBytes) : p.Parts > 1 ? $"{p.Parts} partes" : "dibujada");

    private void Push(LiveLogEntry entry)
    {
        _log.AddLast(entry);
        while (_log.Count > MaxLog) _log.RemoveFirst();
    }

    public void Dispose() => _sampler?.Dispose();
}

/// <summary>Textos de tamaños y porcentajes.</summary>
public static class Format
{
    public static string Bytes(long b) => b switch
    {
        >= 1L << 30 => (b / (double)(1L << 30)).ToString("0.00") + " GB",
        >= 1L << 20 => (b / (double)(1L << 20)).ToString("0.0") + " MB",
        >= 1L << 10 => (b / 1024.0).ToString("0") + " KB",
        _ => b + " B",
    };

    /// <summary>«−66 %», «+2 %» o «igual».</summary>
    public static string Percent(long before, long after)
    {
        if (before <= 0) return "";
        var saving = 1 - (double)after / before;
        return saving >= 0.005 ? $"−{saving:P0}" : saving <= -0.005 ? $"+{-saving:P0}" : "igual";
    }

    public static string Kind(string format) => format switch
    {
        "webp" => "WebP",
        "jpeg" => "JPG",
        "" => "?",
        _ => format.ToUpperInvariant(),
    };
}
