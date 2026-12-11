using Koma.Data;
using Koma.Series.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Koma.Series.Persistence;

/// <summary>
/// series.db, con su migración <c>Inicial</c> intacta (las bases existentes se abren tal cual). Solo la escribe el
/// proceso del módulo Series.
/// <list type="bullet">
/// <item>Fechas en UTC con los convertidores de Koma.Data.</item>
/// <item>Los enumerados se quedan como números: la migración Inicial creó esas columnas INTEGER y las bases existentes
/// guardan números. La regla «enumerados como texto» de <see cref="ModelBuilderExtensions.UseKomaConventions"/> exigiría
/// una migración de datos, así que aquí no se aplica (lo vigila <c>HasPendingModelChanges</c> en las pruebas).</item>
/// <item>La tabla Settings es la de Koma.Data (<see cref="ModelBuilderExtensions.MapSettings"/>): mismo esquema que la
/// entidad <c>AppSetting</c> de la migración Inicial, sin migración nueva.</item>
/// </list>
/// </summary>
public class SeriesDbContext(DbContextOptions<SeriesDbContext> options) : DbContext(options)
{
    public DbSet<Show> Series => Set<Show>();
    public DbSet<Season> Seasons => Set<Season>();
    public DbSet<Episode> Episodes => Set<Episode>();
    public DbSet<Genre> Genres => Set<Genre>();
    public DbSet<SeriesGenre> SeriesGenres => Set<SeriesGenre>();
    public DbSet<SeriesTracking> SeriesTracking => Set<SeriesTracking>();
    public DbSet<EpisodeTracking> EpisodeTracking => Set<EpisodeTracking>();
    public DbSet<WatchEvent> WatchEvents => Set<WatchEvent>();
    public DbSet<PlaybackSession> PlaybackSessions => Set<PlaybackSession>();
    public DbSet<MediaFolder> MediaFolders => Set<MediaFolder>();
    public DbSet<MediaFile> MediaFiles => Set<MediaFile>();
    public DbSet<EpisodeFile> EpisodeFiles => Set<EpisodeFile>();
    public DbSet<ScanRun> ScanRuns => Set<ScanRun>();
    public DbSet<Setting> Settings => Set<Setting>();

    protected override void ConfigureConventions(ModelConfigurationBuilder builder)
    {
        // Todas las marcas de tiempo se guardan en UTC; SQLite no conserva DateTime.Kind.
        builder.Properties<DateTime>().HaveConversion<UtcDateTimeConverter>();
        builder.Properties<DateTime?>().HaveConversion<NullableUtcDateTimeConverter>();
    }

    protected override void OnModelCreating(ModelBuilder b)
    {
        // ---------- Catálogo ----------
        b.Entity<Show>(e =>
        {
            e.ToTable("Series");
            e.Property(x => x.Title).HasMaxLength(300);
            e.Property(x => x.OriginalTitle).HasMaxLength(300);
            e.Property(x => x.TitleNormalized).HasMaxLength(300);
            e.Property(x => x.LockedFields).HasMaxLength(500);
            e.HasIndex(x => x.TmdbId).IsUnique();
            // Sin identificador externo, el título normalizado y el año identifican la serie.
            e.HasIndex(x => new { x.TitleNormalized, x.FirstAirYear }).IsUnique().HasFilter("\"TmdbId\" IS NULL");
            e.ToTable(t => t.HasCheckConstraint("CK_Series_DefaultRuntime", "\"DefaultRuntimeMinutes\" IS NULL OR \"DefaultRuntimeMinutes\" > 0"));
        });

        b.Entity<Season>(e =>
        {
            e.HasOne(x => x.Series).WithMany(x => x.Seasons).HasForeignKey(x => x.SeriesId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.SeriesId, x.Number }).IsUnique();
            e.ToTable(t => t.HasCheckConstraint("CK_Season_Number", "\"Number\" >= 0"));
        });

        b.Entity<Episode>(e =>
        {
            e.Property(x => x.Title).HasMaxLength(300);
            e.HasOne(x => x.Season).WithMany(x => x.Episodes).HasForeignKey(x => x.SeasonId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.SeasonId, x.Number }).IsUnique();
            e.HasIndex(x => x.AirDate);
            e.ToTable(t =>
            {
                t.HasCheckConstraint("CK_Episode_Number", "\"Number\" >= 0");
                t.HasCheckConstraint("CK_Episode_Runtime", "\"RuntimeMinutes\" IS NULL OR \"RuntimeMinutes\" > 0");
            });
        });

        b.Entity<Genre>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(100).UseCollation("NOCASE");
            e.HasIndex(x => x.Name).IsUnique();
        });

        b.Entity<SeriesGenre>(e =>
        {
            e.HasKey(x => new { x.SeriesId, x.GenreId });
            e.HasOne(x => x.Series).WithMany(x => x.Genres).HasForeignKey(x => x.SeriesId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Genre).WithMany().HasForeignKey(x => x.GenreId).OnDelete(DeleteBehavior.Cascade);
        });

        // ---------- Seguimiento personal ----------
        b.Entity<SeriesTracking>(e =>
        {
            e.HasKey(x => x.SeriesId);
            e.HasOne(x => x.Series).WithOne(x => x.Tracking).HasForeignKey<SeriesTracking>(x => x.SeriesId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.Status);
            e.ToTable(t => t.HasCheckConstraint("CK_SeriesTracking_Rating", "\"Rating\" IS NULL OR (\"Rating\" BETWEEN 1 AND 10)"));
        });

        // El historial personal no se borra en cascada: eliminar un episodio con historial exige
        // una decisión explícita del usuario.
        b.Entity<EpisodeTracking>(e =>
        {
            e.HasKey(x => x.EpisodeId);
            e.HasOne(x => x.Episode).WithOne(x => x.Tracking).HasForeignKey<EpisodeTracking>(x => x.EpisodeId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.WatchedAt);
            e.HasIndex(x => x.PositionUpdatedAt);
        });

        b.Entity<WatchEvent>(e =>
        {
            e.HasOne(x => x.Episode).WithMany().HasForeignKey(x => x.EpisodeId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.OccurredAt);
            e.HasIndex(x => x.EpisodeId);
        });

        b.Entity<PlaybackSession>(e =>
        {
            e.Property(x => x.Player).HasMaxLength(100);
            e.HasOne(x => x.Episode).WithMany().HasForeignKey(x => x.EpisodeId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.MediaFile).WithMany().HasForeignKey(x => x.MediaFileId).OnDelete(DeleteBehavior.SetNull);
            e.HasIndex(x => x.StartedAt);
            e.HasIndex(x => x.EpisodeId);
        });

        // ---------- Biblioteca local ----------
        b.Entity<MediaFolder>(e =>
        {
            e.Property(x => x.CanonicalPath).HasMaxLength(1024).UseCollation("NOCASE");
            e.Property(x => x.Label).HasMaxLength(200);
            e.HasIndex(x => x.CanonicalPath).IsUnique();
        });

        b.Entity<MediaFile>(e =>
        {
            e.Property(x => x.RelativePath).HasMaxLength(2048).UseCollation("NOCASE");
            e.Property(x => x.Extension).HasMaxLength(16);
            e.Property(x => x.PartialHash).HasMaxLength(64);
            // Quitar una carpeta la deshabilita; sus archivos registrados se conservan.
            e.HasOne(x => x.Folder).WithMany(x => x.Files).HasForeignKey(x => x.FolderId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.SuggestedEpisode).WithMany().HasForeignKey(x => x.SuggestedEpisodeId).OnDelete(DeleteBehavior.SetNull);
            e.HasIndex(x => new { x.FolderId, x.RelativePath }).IsUnique();
            e.HasIndex(x => new { x.SizeBytes, x.PartialHash });
            e.HasIndex(x => x.Status);
            e.HasIndex(x => x.ReviewState);
        });

        b.Entity<EpisodeFile>(e =>
        {
            e.HasOne(x => x.Episode).WithMany(x => x.Files).HasForeignKey(x => x.EpisodeId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.MediaFile).WithOne(x => x.Association).HasForeignKey<EpisodeFile>(x => x.MediaFileId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.MediaFileId).IsUnique();
            // Como máximo un archivo principal por episodio.
            e.HasIndex(x => x.EpisodeId).IsUnique().HasFilter("\"IsPrimary\" = 1").HasDatabaseName("IX_EpisodeFiles_EpisodeId_Primary");
            e.ToTable(t => t.HasCheckConstraint("CK_EpisodeFile_Confidence", "\"Confidence\" BETWEEN 0 AND 1"));
        });

        b.Entity<ScanRun>(e => e.HasIndex(x => x.StartedAt));

        b.MapSettings();
    }
}

/// <summary>Solo para las herramientas de migraciones (dotnet ef). No se usa en tiempo de ejecución.</summary>
internal sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<SeriesDbContext>
{
    public SeriesDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<SeriesDbContext>().UseSqlite("Data Source=design-time.db").Options);
}

/// <summary>Opciones de series.db para Koma.Data (ruta, copias y tablas que identifican una copia válida).</summary>
public static class SeriesDatabase
{
    public const string FileName = "series.db";
    public const string BackupPrefix = "series";

    public static DatabaseOptions Options(string dataDirectory, string backupsDirectory) =>
        new(Path.Combine(dataDirectory, FileName), backupsDirectory, BackupPrefix, "la biblioteca de series",
            ["Series", "Seasons", "Episodes", "MediaFolders", "MediaFiles"]);
}
