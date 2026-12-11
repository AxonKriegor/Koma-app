using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Koma.Contracts.Series;
using Koma.Player.Engine;

namespace Koma.Player.ViewModels;

/// <summary>
/// El reproductor de Koma (D-17): abre el episodio donde se dejó, guarda la posición (cada 10 s, al pausar y al cerrar),
/// marca visto al pasar el 90 % (lo decide el módulo) y ofrece el siguiente al terminar. El tiempo lo lleva la ventana
/// llamando a <see cref="Tick"/> una vez por segundo; así las pruebas no esperan.
/// </summary>
public sealed partial class PlayerViewModel : ObservableObject, IDisposable
{
    public const int SaveEverySeconds = 10;
    public const int NextCountdownSeconds = 10;
    public const int NoticeSeconds = 6;
    public const long SeekStepMs = 10_000;
    public const int VolumeStep = 5;

    /// <summary>La pista «sin subtítulos» de la lista.</summary>
    public static readonly MediaTrack NoSubtitles = new(-1, "Sin subtítulos");

    private readonly IMediaEngine _engine;
    private readonly IPlayerLibrary _library;
    private readonly Action<Action> _dispatch;
    private bool _fromEngine;
    private bool _syncingTracks;
    private int _ticks;
    private int _noticeLeft;
    private bool _ended;

    public PlayerViewModel(IMediaEngine engine, IPlayerLibrary library, Action<Action>? dispatch = null)
    {
        _engine = engine;
        _library = library;
        _dispatch = dispatch ?? DispatchToUi;
        _engine.TimeChanged += (_, _) => _dispatch(OnTime);
        _engine.LengthChanged += (_, _) => _dispatch(OnLength);
        _engine.PlayingChanged += (_, _) => _dispatch(OnPlayingChanged);
        _engine.TracksChanged += (_, _) => _dispatch(RefreshTracks);
        _engine.EndReached += (_, _) => _dispatch(() => _ = OnEndAsync());
        _engine.Failed += (_, message) => _dispatch(() => Error = message);
    }

    public IMediaEngine Engine => _engine;

    /// <summary>El episodio abierto.</summary>
    public EpisodePlayback? Current { get; private set; }

    [ObservableProperty]
    public partial string Title { get; private set; } = "Koma";

    [ObservableProperty]
    public partial string SeriesTitle { get; private set; } = "";

    /// <summary>«T1E5 · El regreso».</summary>
    [ObservableProperty]
    public partial string EpisodeText { get; private set; } = "";

    [ObservableProperty]
    public partial bool IsPlaying { get; private set; }

    /// <summary>Posición de la barra de tiempo, en segundos (la mueve el motor o el usuario).</summary>
    [ObservableProperty]
    public partial double SliderValue { get; set; }

    [ObservableProperty]
    public partial double SliderMaximum { get; private set; } = 1;

    /// <summary>El usuario arrastra la barra: no se busca hasta soltarla.</summary>
    [ObservableProperty]
    public partial bool IsSeeking { get; set; }

    [ObservableProperty]
    public partial string TimeText { get; private set; } = "0:00";

    [ObservableProperty]
    public partial string LengthText { get; private set; } = "0:00";

    [ObservableProperty]
    public partial int Volume { get; set; } = 100;

    [ObservableProperty]
    public partial bool IsMuted { get; private set; }

    public ObservableCollection<MediaTrack> AudioTracks { get; } = [];
    public ObservableCollection<MediaTrack> SubtitleTracks { get; } = [];

    [ObservableProperty]
    public partial MediaTrack? SelectedAudio { get; set; }

    [ObservableProperty]
    public partial MediaTrack? SelectedSubtitle { get; set; }

    public bool HasAudioChoice => AudioTracks.Count > 1;
    public bool HasSubtitles => SubtitleTracks.Count > 1;

    /// <summary>Aviso breve («Continuando desde 12:34», «Marcado como visto»).</summary>
    [ObservableProperty]
    public partial string? Notice { get; private set; }

    /// <summary>El aviso de «Continuando desde…» lleva el botón «Empezar desde el principio».</summary>
    [ObservableProperty]
    public partial bool CanStartOver { get; private set; }

    /// <summary>Segundos para pasar al siguiente episodio; null sin tarjeta.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NextCountdownText))]
    public partial int? NextCountdown { get; private set; }

    public string NextCountdownText => NextCountdown is { } n ? $"Siguiente episodio en {n} s" : "";

    /// <summary>«T1E6 · La grieta».</summary>
    public string NextText => Current?.Next is { } n ? $"{n.Code} · {n.Title}" : "";

    public bool HasNext => Current?.Next is { HasFile: true };

    [ObservableProperty]
    public partial string? Error { get; private set; }

    // ------------------------------------------------------------ abrir y guardar

    /// <summary>Abre el episodio; si tiene una posición guardada válida, sigue desde ahí.</summary>
    public async Task<bool> OpenAsync(int episodeId)
    {
        Error = null;
        NextCountdown = null;
        _ended = false;
        EpisodePlayback playback;
        try { playback = await _library.GetAsync(episodeId); }
        catch (Exception e) when (e is InvalidOperationException or IOException or TimeoutException)
        {
            Error = e.Message;
            return false;
        }

        Current = playback;
        SeriesTitle = playback.SeriesTitle;
        EpisodeText = string.IsNullOrWhiteSpace(playback.EpisodeTitle) ? playback.Code : $"{playback.Code} · {playback.EpisodeTitle}";
        Title = $"{playback.SeriesTitle} · {EpisodeText}";
        OnPropertyChanged(nameof(NextText));
        OnPropertyChanged(nameof(HasNext));
        SetLength((playback.DurationSeconds ?? 0) * 1000L);
        AudioTracks.Clear();
        SubtitleTracks.Clear();

        var resume = !playback.IsWatched && PlaybackRules.CanResume(playback.PositionSeconds, playback.DurationSeconds);
        var start = resume ? playback.PositionSeconds!.Value * 1000L : 0;
        SetTime(start);
        _engine.Volume = Volume;
        _engine.Open(playback.FilePath, start);
        if (resume) ShowNotice($"Continuando desde {Format(start)}", startOver: true);
        else HideNotice();
        return true;
    }

    /// <summary>Guarda la posición en series.db (por el módulo). Al terminar, cuenta como el final del vídeo.</summary>
    public async Task SaveAsync(bool ended = false)
    {
        if (Current is not { } current) return;
        var length = _engine.LengthMs;
        if (length <= 0) return;
        var position = ended ? length : _engine.TimeMs;
        try
        {
            var result = await _library.SavePositionAsync(new PlaybackPosition(current.EpisodeId, (int)(position / 1000), (int)(length / 1000)));
            if (result.MarkedWatched && Current?.EpisodeId == current.EpisodeId) ShowNotice("Marcado como visto");
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or TimeoutException)
        {
            // Sin el módulo: se intenta de nuevo en el siguiente guardado.
        }
    }

    /// <summary>Al cerrar la ventana.</summary>
    public Task CloseAsync() => _ended ? Task.CompletedTask : SaveAsync();

    /// <summary>Una vez por segundo: guardado periódico, avisos que se van solos y la cuenta atrás del siguiente.</summary>
    public void Tick()
    {
        _ticks++;
        if (IsPlaying && _ticks % SaveEverySeconds == 0) _ = SaveAsync();
        if (_noticeLeft > 0 && --_noticeLeft == 0) HideNotice();
        if (NextCountdown is { } n)
        {
            if (n <= 1) _ = PlayNextAsync();
            else NextCountdown = n - 1;
        }
    }

    // ------------------------------------------------------------ mandos

    [RelayCommand]
    private void TogglePlay()
    {
        if (Current is null) return;
        if (_engine.IsPlaying)
        {
            _engine.Pause();
            _ = SaveAsync();
        }
        else if (_ended)
        {
            _ended = false;
            NextCountdown = null;
            _engine.Open(Current.FilePath, 0);
        }
        else _engine.Play();
    }

    [RelayCommand]
    private void SeekForward() => SeekBy(SeekStepMs);

    [RelayCommand]
    private void SeekBack() => SeekBy(-SeekStepMs);

    private void SeekBy(long deltaMs)
    {
        if (Current is null) return;
        var target = Math.Max(0, _engine.TimeMs + deltaMs);
        if (_engine.LengthMs > 0) target = Math.Min(target, _engine.LengthMs);
        _engine.Seek(target);
        SetTime(target);
    }

    [RelayCommand]
    private void VolumeUp() => Volume = Math.Min(100, Volume + VolumeStep);

    [RelayCommand]
    private void VolumeDown() => Volume = Math.Max(0, Volume - VolumeStep);

    [RelayCommand]
    private void ToggleMute()
    {
        _engine.Muted = !_engine.Muted;
        IsMuted = _engine.Muted;
    }

    [RelayCommand]
    private void StartOver()
    {
        _engine.Seek(0);
        SetTime(0);
        HideNotice();
    }

    /// <summary>Pasa al siguiente episodio (tecla N o al acabar la cuenta atrás).</summary>
    [RelayCommand]
    private async Task PlayNextAsync()
    {
        NextCountdown = null;
        if (Current?.Next is not { } next) return;
        if (!next.HasFile)
        {
            ShowNotice($"{next.Code} no tiene archivo asociado.");
            return;
        }
        if (!_ended) await SaveAsync();
        await OpenAsync(next.EpisodeId);
    }

    [RelayCommand]
    private void CancelNext() => NextCountdown = null;

    /// <summary>Al soltar la barra de tiempo.</summary>
    public void CommitSeek()
    {
        IsSeeking = false;
        _engine.Seek((long)(SliderValue * 1000));
    }

    partial void OnSliderValueChanged(double value)
    {
        TimeText = Format((long)(value * 1000));
        // Un clic en la barra busca enseguida; al arrastrar, al soltar (CommitSeek).
        if (!_fromEngine && !IsSeeking && Current is not null) _engine.Seek((long)(value * 1000));
    }

    partial void OnVolumeChanged(int value)
    {
        _engine.Volume = value;
        if (value > 0 && _engine.Muted)
        {
            _engine.Muted = false;
            IsMuted = false;
        }
    }

    partial void OnSelectedAudioChanged(MediaTrack? value)
    {
        if (!_syncingTracks && value is not null) _engine.SetAudioTrack(value.Id);
    }

    partial void OnSelectedSubtitleChanged(MediaTrack? value)
    {
        if (!_syncingTracks && value is not null) _engine.SetSubtitleTrack(value.Id);
    }

    // ------------------------------------------------------------ eventos del motor

    private void OnTime()
    {
        if (!IsSeeking) SetTime(_engine.TimeMs);
    }

    private void OnLength() => SetLength(_engine.LengthMs);

    private void OnPlayingChanged()
    {
        IsPlaying = _engine.IsPlaying;
        if (IsPlaying) RefreshTracks();
    }

    private async Task OnEndAsync()
    {
        IsPlaying = false;
        _ended = true;
        SetTime(_engine.LengthMs);
        await SaveAsync(ended: true);
        if (HasNext) NextCountdown = NextCountdownSeconds;
        else if (Current?.Next is { } next) ShowNotice($"{next.Code} no tiene archivo asociado.");
        else ShowNotice("Era el último episodio.");
    }

    private void RefreshTracks()
    {
        _syncingTracks = true;
        try
        {
            AudioTracks.Clear();
            foreach (var t in _engine.AudioTracks) AudioTracks.Add(t);
            SelectedAudio = AudioTracks.FirstOrDefault(t => t.Id == _engine.AudioTrack);

            SubtitleTracks.Clear();
            SubtitleTracks.Add(NoSubtitles);
            foreach (var t in _engine.SubtitleTracks) SubtitleTracks.Add(t);
            SelectedSubtitle = SubtitleTracks.FirstOrDefault(t => t.Id == _engine.SubtitleTrack) ?? NoSubtitles;
        }
        finally { _syncingTracks = false; }
        OnPropertyChanged(nameof(HasAudioChoice));
        OnPropertyChanged(nameof(HasSubtitles));
    }

    // ------------------------------------------------------------ ayudantes

    private void SetTime(long ms)
    {
        _fromEngine = true;
        try { SliderValue = ms / 1000.0; }
        finally { _fromEngine = false; }
    }

    private void SetLength(long ms)
    {
        if (ms <= 0) return;
        SliderMaximum = ms / 1000.0;
        LengthText = Format(ms);
    }

    private void ShowNotice(string text, bool startOver = false)
    {
        Notice = text;
        CanStartOver = startOver;
        _noticeLeft = NoticeSeconds;
    }

    private void HideNotice()
    {
        Notice = null;
        CanStartOver = false;
        _noticeLeft = 0;
    }

    /// <summary>«4:05» o, con una hora o más, «1:04:05».</summary>
    public static string Format(long ms)
    {
        var t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return t.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{t.Minutes}:{t.Seconds:00}");
    }

    private static void DispatchToUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(action);
    }

    public void Dispose() => _engine.Dispose();
}
