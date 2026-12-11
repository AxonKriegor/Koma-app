using Microsoft.Extensions.DependencyInjection;

namespace Koma.Manga.Services;

/// <summary>
/// Servicios de la biblioteca personal: etiquetas, datos propios, búsqueda global y estadísticas. Los metadatos (AniList y
/// MangaDex sobre Koma.Metadata) se registran en <see cref="MangaServices"/> junto con sus redes.
/// </summary>
public static class LibraryExtrasRegistration
{
    public static IServiceCollection AddLibraryExtras(this IServiceCollection services)
    {
        services.AddSingleton<TagService>();
        services.AddSingleton<PersonalDataService>();
        services.AddSingleton<LibrarySearchService>();
        services.AddSingleton<LibraryStatsService>();
        return services;
    }
}