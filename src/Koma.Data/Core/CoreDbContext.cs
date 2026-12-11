using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Koma.Data.Core;

/// <summary>
/// core.db: ajustes de toda la app (clave → JSON), preferencias del lector, marcadores y recientes de archivos externos,
/// identificadores externos y tramos de adaptación. Solo la escribe el proceso del shell.
/// </summary>
public sealed class CoreDbContext(DbContextOptions<CoreDbContext> options) : DbContext(options)
{
    public DbSet<Setting> Settings => Set<Setting>();
    public DbSet<ReaderPreference> ReaderPreferences => Set<ReaderPreference>();
    public DbSet<Bookmark> Bookmarks => Set<Bookmark>();
    public DbSet<RecentItem> RecentItems => Set<RecentItem>();
    public DbSet<ExternalIdLink> ExternalIds => Set<ExternalIdLink>();
    public DbSet<AdaptationRange> AdaptationRanges => Set<AdaptationRange>();

    private const int ModuleLength = 24;
    private const int ProviderLength = 24;
    private const int PathLength = 2048;

    protected override void ConfigureConventions(ModelConfigurationBuilder builder) => builder.UseKomaConventions();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.MapSettings();

        b.Entity<ReaderPreference>(e =>
        {
            e.ToTable("ReaderPreferences", t => t.HasCheckConstraint("CK_ReaderPreferences_Target",
                "(\"Scope\" = 'File' AND \"FilePath\" IS NOT NULL AND \"Module\" IS NULL AND \"SeriesId\" IS NULL) OR " +
                "(\"Scope\" = 'Series' AND \"FilePath\" IS NULL AND \"Module\" IS NOT NULL AND \"SeriesId\" IS NOT NULL)"));
            e.Property(x => x.Module).HasMaxLength(ModuleLength);
            e.Property(x => x.FilePath).HasMaxLength(PathLength).UseCollation("NOCASE");
            e.Property(x => x.Mode).HasMaxLength(16);
            e.Property(x => x.Direction).HasMaxLength(8);
            e.Property(x => x.Fit).HasMaxLength(16);
            e.HasIndex(x => x.FilePath).IsUnique().HasFilter("\"FilePath\" IS NOT NULL");
            e.HasIndex(x => new { x.Module, x.SeriesId }).IsUnique().HasFilter("\"SeriesId\" IS NOT NULL");
        });

        b.Entity<Bookmark>(e =>
        {
            e.ToTable("Bookmarks", t =>
            {
                t.HasCheckConstraint("CK_Bookmarks_Target", TargetCheck);
                t.HasCheckConstraint("CK_Bookmarks_Page", "\"Page\" >= 1");
            });
            e.Property(x => x.Module).HasMaxLength(ModuleLength);
            e.Property(x => x.FilePath).HasMaxLength(PathLength).UseCollation("NOCASE");
            e.Property(x => x.Note).HasMaxLength(Bookmark.MaxNote);
            e.HasIndex(x => new { x.FilePath, x.Page }).IsUnique().HasFilter("\"FilePath\" IS NOT NULL");
            e.HasIndex(x => new { x.Module, x.ChapterId, x.Page }).IsUnique().HasFilter("\"ChapterId\" IS NOT NULL");
            e.HasIndex(x => new { x.Module, x.SeriesId });
        });

        b.Entity<RecentItem>(e =>
        {
            e.ToTable("RecentItems", t => t.HasCheckConstraint("CK_RecentItems_Target", TargetCheck));
            e.Property(x => x.Module).HasMaxLength(ModuleLength);
            e.Property(x => x.FilePath).HasMaxLength(PathLength).UseCollation("NOCASE");
            e.Property(x => x.Title).HasMaxLength(500);
            e.HasIndex(x => x.FilePath).IsUnique().HasFilter("\"FilePath\" IS NOT NULL");
            e.HasIndex(x => new { x.Module, x.ChapterId }).IsUnique().HasFilter("\"ChapterId\" IS NOT NULL");
            e.HasIndex(x => x.OpenedAt);
        });

        b.Entity<ExternalIdLink>(e =>
        {
            e.ToTable("ExternalIds");
            e.Property(x => x.Module).HasMaxLength(ModuleLength);
            e.Property(x => x.Provider).HasMaxLength(ProviderLength);
            e.Property(x => x.Value).HasColumnName("ExternalId").HasMaxLength(64);
            // Un ID por serie local y proveedor; la búsqueda inversa (qué series comparten un ID) va por el segundo índice.
            e.HasIndex(x => new { x.Module, x.LocalId, x.Provider }).IsUnique();
            e.HasIndex(x => new { x.Provider, x.Value });
        });

        b.Entity<AdaptationRange>(e =>
        {
            e.ToTable("AdaptationRanges", t => t.HasCheckConstraint("CK_AdaptationRanges_Chapters",
                "\"FromChapter\" >= 0 AND (\"ToChapter\" IS NULL OR \"ToChapter\" >= \"FromChapter\")"));
            e.Property(x => x.AnimeExternalId).HasMaxLength(64);
            e.Property(x => x.Entry).HasMaxLength(200);
            // Los valores que fija el documento de datos: «manual» o «importado».
            e.Property(x => x.Origin).HasConversion(new ValueConverter<AdaptationOrigin, string>(
                v => v == AdaptationOrigin.Imported ? "importado" : "manual",
                v => v == "importado" ? AdaptationOrigin.Imported : AdaptationOrigin.Manual)).HasMaxLength(16);
            e.HasIndex(x => new { x.AnimeExternalId, x.Entry }).IsUnique();
        });
    }

    // Archivo externo (ruta y nada de módulo) o capítulo de la biblioteca (módulo y capítulo, sin ruta).
    private const string TargetCheck =
        "(\"Kind\" = 'File' AND \"FilePath\" IS NOT NULL AND \"Module\" IS NULL AND \"ChapterId\" IS NULL AND \"SeriesId\" IS NULL) OR " +
        "(\"Kind\" = 'Chapter' AND \"FilePath\" IS NULL AND \"Module\" IS NOT NULL AND \"ChapterId\" IS NOT NULL)";
}
