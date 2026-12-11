using CommunityToolkit.Mvvm.ComponentModel;
using Koma.Contracts.Manga;

namespace Koma.Manga.Views.ViewModels;

/// <summary>Una obra del catálogo de Explorar con su portada, que llega después (<see cref="CoverPath"/>).</summary>
public sealed partial class ExploreCard(MangaExploreItem item) : ObservableObject
{
    public MangaExploreItem Item { get; } = item;
    public string Title => Item.Title;
    public string Url => Item.Url;
    public int? SeriesId => Item.SeriesId;
    public bool Mature => Item.Mature;

    /// <summary>Para el estilo «AdultCover» (portada difuminada según Ajustes, como en la biblioteca).</summary>
    public bool IsAdult => Item.Mature;

    /// <summary>«Manga · 12 caps. · ★ 8.1» (lo que haya).</summary>
    public string Subtitle => string.Join(" · ", new[]
    {
        Item.Type, Item.Chapters is { } n ? $"{n} caps." : null, Item.Score is { Length: > 0 } s ? $"★ {s}" : null,
    }.Where(x => !string.IsNullOrWhiteSpace(x)));

    /// <summary>La portada en la caché del módulo; null mientras carga o si no se pudo (queda el marcador con el título).</summary>
    [ObservableProperty]
    public partial string? CoverPath { get; set; }
}

/// <summary>
/// Pide portadas remotas al módulo Manga (que las baja por la red de cada fuente y las deja en su caché) de a pocas: así
/// una página de 30 obras no se come el ritmo de la fuente de golpe, y las de una búsqueda vieja se cancelan. Un fallo no
/// avisa: la tarjeta se queda con su marcador.
/// </summary>
public sealed class RemoteCoverLoader(IMangaDiscoverService discover, int parallel = 4)
{
    private readonly SemaphoreSlim _gate = new(parallel, parallel);

    public async Task<string?> LoadAsync(string sourceId, string? coverUrl, string? referer, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(coverUrl)) return null;
        try
        {
            await _gate.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        try
        {
            return await discover.GetCoverAsync(sourceId, coverUrl, referer, ct);
        }
        catch (Exception)
        {
            // Cancelada, sin conexión con el módulo o servidor no permitido: queda el marcador.
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }
}
