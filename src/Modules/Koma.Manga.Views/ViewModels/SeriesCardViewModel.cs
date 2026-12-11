using CommunityToolkit.Mvvm.ComponentModel;
using Koma.Contracts.Manga;

namespace Koma.Manga.Views.ViewModels;

/// <summary>
/// Una tarjeta de Mis series o Listas (portada, progreso e insignias). Se actualiza en su sitio con <see cref="Update"/>
/// cuando la serie cambia (capítulo terminado, cola), sin recrear la cuadrícula.
/// </summary>
public sealed partial class SeriesCardViewModel(MangaSeriesCard card, bool hasAnime) : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(CoverPath), nameof(IsAdult), nameof(Subtitle), nameof(Percent), nameof(HasUnread), nameof(UnreadText),
        nameof(IsMerged), nameof(MergedText), nameof(QueueText), nameof(QueueKind), nameof(HasQueue), nameof(StatusText), nameof(StatusKind), nameof(AutomationName))]
    public partial MangaSeriesCard Card { get; private set; } = card;

    /// <summary>Tiene un anime enlazado (insignia «+anime», como en koma-demo.html).</summary>
    [ObservableProperty]
    public partial bool HasAnime { get; set; } = hasAnime;

    public int Id => Card.Id;
    public string Title => Card.Title;
    public string? CoverPath => Card.CoverPath;
    public bool IsAdult => Card.IsAdult;

    public string Subtitle => Card.Chapters == 0
        ? $"{MangaFormat.Plural(Card.Downloaded, "capítulo", "capítulos")} en disco"
        : $"{MangaFormat.Number(Card.Downloaded)}/{MangaFormat.Number(Card.Chapters)} caps." + (Card.LastRead is { } last ? $" · leído {last}" : "");

    /// <summary>Parte descargada (0–100).</summary>
    public double Percent => Card.Chapters == 0 ? (Card.Downloaded > 0 ? 100 : 0) : Math.Min(100, Card.Downloaded * 100.0 / Card.Chapters);

    public bool HasUnread => Card.Unread > 0;
    public string UnreadText => Card.Unread > 99 ? "99+" : Card.Unread.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Fusión de fuentes (antes «Unificada», riesgo R-11).</summary>
    public bool IsMerged => Card.Feeders > 0;
    public string MergedText => $"Fusionada · {Card.Feeders + 1} fuentes";

    public bool HasQueue => Card.QueueState is MangaQueueState.Running or MangaQueueState.Waiting or MangaQueueState.Paused || Card.Moving;
    public string QueueText => Card.Moving ? "Moviendo" : Card.QueueState switch
    {
        MangaQueueState.Running => $"Descargando {Card.QueueDone}/{Card.QueueTotal}",
        MangaQueueState.Waiting => "En cola",
        MangaQueueState.Paused => "En pausa",
        _ => "",
    };
    public string QueueKind => Card.QueueState == MangaQueueState.Paused ? "warn" : "info";

    public string StatusText => MangaFormat.ReadStatus(Card.ReadStatus);
    public string StatusKind => MangaFormat.ReadStatusKind(Card.ReadStatus);

    public string AutomationName => $"{Title}, {Subtitle}" + (HasUnread ? $", {Card.Unread} sin leer" : "") + (HasAnime ? ", con anime" : "");

    public void Update(MangaSeriesCard card) => Card = card;
}
