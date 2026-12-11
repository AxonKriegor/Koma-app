using Koma.Data;
using Koma.Manga.Domain;
using Microsoft.EntityFrameworkCore;

namespace Koma.Manga.Persistence;

/// <summary>
/// manga.db: sus 7 migraciones originales intactas (una base copiada sigue
/// migrando desde donde estaba) más las tablas del catálogo de capítulos (D-10). Solo la escribe el proceso Manga.
/// </summary>
public class MangaDbContext(DbContextOptions<MangaDbContext> options) : DbContext(options)
{
    public DbSet<Series> Series => Set<Series>();
    public DbSet<Genre> Genres => Set<Genre>();
    public DbSet<SeriesGenre> SeriesGenres => Set<SeriesGenre>();
    public DbSet<Chapter> Chapters => Set<Chapter>();
    public DbSet<ChapterVersion> ChapterVersions => Set<ChapterVersion>();
    public DbSet<LocalChapter> LocalChapters => Set<LocalChapter>();
    public DbSet<LibraryFolder> LibraryFolders => Set<LibraryFolder>();
    public DbSet<ReadingPosition> ReadingPositions => Set<ReadingPosition>();
    public DbSet<SourceState> Sources => Set<SourceState>();
    public DbSet<MadaraSite> MadaraSites => Set<MadaraSite>();
    public DbSet<DownloadQueue> Queues => Set<DownloadQueue>();
    public DbSet<QueueItem> QueueItems => Set<QueueItem>();
    public DbSet<QueueLogEntry> QueueLog => Set<QueueLogEntry>();
    public DbSet<DownloadRecord> DownloadHistory => Set<DownloadRecord>();
    public DbSet<Alert> Alerts => Set<Alert>();
    public DbSet<NewsEntry> News => Set<NewsEntry>();
    public DbSet<Setting> Settings => Set<Setting>();
    public DbSet<ImportRun> ImportRuns => Set<ImportRun>();
    public DbSet<Bookcase> Bookcases => Set<Bookcase>();
    public DbSet<BookcaseSeries> BookcaseSeries => Set<BookcaseSeries>();
    public DbSet<Tag> Tags => Set<Tag>();
    public DbSet<SeriesTag> SeriesTags => Set<SeriesTag>();
    public DbSet<Bookmark> Bookmarks => Set<Bookmark>();
    public DbSet<ChapterCatalogEntry> ChapterCatalog => Set<ChapterCatalogEntry>();
    public DbSet<ChapterCatalogSync> ChapterCatalogSync => Set<ChapterCatalogSync>();

    // Fechas en UTC y enumerados como texto (24): las convenciones comunes.
    protected override void ConfigureConventions(ModelConfigurationBuilder builder) => builder.UseKomaConventions();

    protected override void OnModelCreating(ModelBuilder b)
    {
        // ---------- Biblioteca ----------
        b.Entity<Series>(e =>
        {
            e.Property(x => x.SourceId).HasMaxLength(40);
            e.Property(x => x.SourceKey).HasMaxLength(200);
            e.Property(x => x.Url).HasMaxLength(1000);
            e.Property(x => x.Title).HasMaxLength(400);
            e.Property(x => x.TitleNormalized).HasMaxLength(400);
            e.Property(x => x.FolderName).HasMaxLength(255).UseCollation("NOCASE");
            e.Property(x => x.ImportedFrom).HasMaxLength(100);
            e.Property(x => x.CustomCover).HasMaxLength(600);
            e.Property(x => x.UserNote).HasMaxLength(4000);
            e.Property(x => x.Rules).HasMaxLength(2000);
            e.Property(x => x.MetaCoverUrl).HasMaxLength(1000);
            e.Property(x => x.UserVolumes).HasMaxLength(20000);
            e.HasIndex(x => x.ReadStatus);
            // Una serie por fuente e identificador: agregar dos veces la misma no la duplica.
            e.HasIndex(x => new { x.SourceId, x.SourceKey }).IsUnique();
            e.HasIndex(x => x.TitleNormalized);
            e.HasIndex(x => x.ImportedFrom);
            // Si se borra la base de una unificación, las series que la alimentaban vuelven a ser independientes.
            e.HasOne<Series>().WithMany().HasForeignKey(x => x.UnifiedIntoId).OnDelete(DeleteBehavior.SetNull);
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

        // ---------- Etiquetas y marcadores ----------
        b.Entity<Tag>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(60).UseCollation("NOCASE");
            e.Property(x => x.Color).HasMaxLength(9);
            e.HasIndex(x => x.Name).IsUnique();
        });
        b.Entity<SeriesTag>(e =>
        {
            e.HasKey(x => new { x.SeriesId, x.TagId });
            e.HasOne(x => x.Series).WithMany(x => x.Tags).HasForeignKey(x => x.SeriesId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Tag).WithMany(x => x.Series).HasForeignKey(x => x.TagId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<Bookmark>(e =>
        {
            e.Property(x => x.Note).HasMaxLength(1000);
            // Si el capítulo desaparece del índice, sus marcadores también.
            e.HasOne(x => x.LocalChapter).WithMany().HasForeignKey(x => x.LocalChapterId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.LocalChapterId);
        });

        // ---------- Estantes personalizados ----------
        b.Entity<Bookcase>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(100);
            e.Property(x => x.Material).HasMaxLength(20);
            e.Property(x => x.LedColor).HasMaxLength(20);
        });
        b.Entity<BookcaseSeries>(e =>
        {
            e.HasKey(x => new { x.BookcaseId, x.SeriesId });
            e.HasOne(x => x.Bookcase).WithMany(x => x.Items).HasForeignKey(x => x.BookcaseId).OnDelete(DeleteBehavior.Cascade);
            // Quitar una serie de la biblioteca la quita también de los estantes.
            e.HasOne(x => x.Series).WithMany().HasForeignKey(x => x.SeriesId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<Chapter>(e =>
        {
            e.Property(x => x.Number).HasMaxLength(32);
            e.Property(x => x.Title).HasMaxLength(400);
            e.HasOne(x => x.Series).WithMany(x => x.Chapters).HasForeignKey(x => x.SeriesId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.SeriesId, x.Number }).IsUnique();
            e.HasIndex(x => new { x.SeriesId, x.SortKey });
            e.ToTable(t => t.HasCheckConstraint("CK_Chapter_SortKey", "\"SortKey\" >= 0"));
        });

        b.Entity<ChapterVersion>(e =>
        {
            e.Property(x => x.SourceChapterId).HasMaxLength(200);
            e.Property(x => x.Url).HasMaxLength(1000);
            e.Property(x => x.GroupName).HasMaxLength(200);
            e.HasOne(x => x.Chapter).WithMany(x => x.Versions).HasForeignKey(x => x.ChapterId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.ChapterId, x.SourceChapterId }).IsUnique();
            e.HasIndex(x => x.SourceChapterId);
        });

        b.Entity<LocalChapter>(e =>
        {
            e.Property(x => x.RelativePath).HasMaxLength(1024).UseCollation("NOCASE");
            e.Property(x => x.SourceId).HasMaxLength(40);
            e.Property(x => x.SourceChapterId).HasMaxLength(200);
            e.Property(x => x.ChapterNumber).HasMaxLength(32);
            e.Property(x => x.ExcludedPages).HasMaxLength(2000);
            // Quitar una serie de la biblioteca no borra sus archivos ni el índice del disco.
            e.HasOne(x => x.Series).WithMany().HasForeignKey(x => x.SeriesId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.ChapterVersion).WithMany().HasForeignKey(x => x.ChapterVersionId).OnDelete(DeleteBehavior.SetNull);
            e.HasIndex(x => new { x.Root, x.RelativePath }).IsUnique();
            e.HasIndex(x => new { x.SourceId, x.SourceChapterId });
            // Cubre la agregación de las tarjetas de Mis series (LibraryQueries.LocalStatsSql): con 100.000 capítulos, la mitad
            // de tiempo que leyendo la tabla. Empieza por SeriesId, así que también sirve de índice de la clave foránea.
            e.HasIndex(x => new { x.SeriesId, x.State, x.Root, x.ChapterVersionId, x.Bytes, x.ModifiedAt }).HasDatabaseName("IX_LocalChapters_Cards");
            e.ToTable(t =>
            {
                t.HasCheckConstraint("CK_LocalChapter_Pages", "\"PageCount\" >= 0 AND \"ValidPages\" >= 0 AND \"ValidPages\" <= \"PageCount\"");
                t.HasCheckConstraint("CK_LocalChapter_Bytes", "\"Bytes\" >= 0");
            });
        });

        b.Entity<LibraryFolder>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(255).UseCollation("NOCASE");
            e.Property(x => x.Location).HasMaxLength(1024);
            e.HasIndex(x => new { x.Root, x.Name }).IsUnique();
        });

        b.Entity<ReadingPosition>(e =>
        {
            e.HasKey(x => x.LocalChapterId);
            // La posición viaja con el capítulo (al mover a Listas solo cambia su ruta).
            e.HasOne(x => x.LocalChapter).WithOne().HasForeignKey<ReadingPosition>(x => x.LocalChapterId).OnDelete(DeleteBehavior.Cascade);
            e.ToTable(t => t.HasCheckConstraint("CK_ReadingPosition_Page", "\"Page\" >= 1 AND \"Pages\" >= 1 AND \"Page\" <= \"Pages\""));
        });

        // ---------- Fuentes ----------
        b.Entity<SourceState>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(40);
            e.Property(x => x.DomainOverride).HasMaxLength(255);
            e.Property(x => x.ApiOverride).HasMaxLength(500);
            e.Property(x => x.HealthDetail).HasMaxLength(500);
        });

        b.Entity<MadaraSite>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(100);
            e.Property(x => x.BaseUrl).HasMaxLength(500).UseCollation("NOCASE");
            e.HasIndex(x => x.BaseUrl).IsUnique();
        });

        // ---------- Colas e historial ----------
        b.Entity<DownloadQueue>(e =>
        {
            e.Property(x => x.Title).HasMaxLength(400);
            e.Property(x => x.LastError).HasMaxLength(2000);
            e.Property(x => x.ImportedFrom).HasMaxLength(100);
            e.HasOne(x => x.Series).WithMany().HasForeignKey(x => x.SeriesId).OnDelete(DeleteBehavior.SetNull);
            e.HasIndex(x => new { x.Lane, x.State, x.Position });
        });

        b.Entity<QueueItem>(e =>
        {
            e.Property(x => x.Label).HasMaxLength(200);
            e.Property(x => x.SourceId).HasMaxLength(40);
            e.Property(x => x.Url).HasMaxLength(1000);
            e.Property(x => x.ResultPath).HasMaxLength(1024);
            e.Property(x => x.Error).HasMaxLength(2000);
            e.HasOne(x => x.Queue).WithMany(x => x.Items).HasForeignKey(x => x.QueueId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.ChapterVersion).WithMany().HasForeignKey(x => x.ChapterVersionId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.LocalChapter).WithMany().HasForeignKey(x => x.LocalChapterId).OnDelete(DeleteBehavior.SetNull);
            e.HasIndex(x => new { x.QueueId, x.Order });
            e.ToTable(t => t.HasCheckConstraint("CK_QueueItem_Pages", "\"PagesDone\" >= 0 AND \"PagesTotal\" >= 0"));
        });

        b.Entity<QueueLogEntry>(e =>
        {
            e.Property(x => x.Message).HasMaxLength(2000);
            e.HasOne(x => x.Queue).WithMany().HasForeignKey(x => x.QueueId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.QueueId, x.At });
        });

        b.Entity<DownloadRecord>(e =>
        {
            e.Property(x => x.SourceId).HasMaxLength(40);
            e.Property(x => x.SourceChapterId).HasMaxLength(200);
            e.Property(x => x.Url).HasMaxLength(1000);
            e.Property(x => x.MangaTitle).HasMaxLength(400);
            e.Property(x => x.ChapterNumber).HasMaxLength(32);
            e.Property(x => x.ChapterTitle).HasMaxLength(400);
            e.Property(x => x.GroupName).HasMaxLength(200);
            e.Property(x => x.Path).HasMaxLength(1024);
            e.Property(x => x.Error).HasMaxLength(2000);
            e.Property(x => x.ImportedFrom).HasMaxLength(100);
            e.HasOne(x => x.Series).WithMany().HasForeignKey(x => x.SeriesId).OnDelete(DeleteBehavior.SetNull);
            e.HasIndex(x => x.StartedAt);
            e.HasIndex(x => x.Status);
            e.HasIndex(x => new { x.SourceId, x.SourceChapterId });
            e.HasIndex(x => x.ImportedFrom);
        });

        // ---------- Sistema ----------
        b.Entity<Alert>(e =>
        {
            e.Property(x => x.Title).HasMaxLength(400);
            e.Property(x => x.Detail).HasMaxLength(1000);
            e.Property(x => x.Target).HasMaxLength(200);
            e.HasIndex(x => x.At);
        });

        b.Entity<NewsEntry>(e =>
        {
            e.Property(x => x.Number).HasMaxLength(32);
            e.Property(x => x.SourceChapterId).HasMaxLength(200);
            e.Property(x => x.GroupName).HasMaxLength(200);
            e.HasOne(x => x.Series).WithMany().HasForeignKey(x => x.SeriesId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.SeriesId, x.Number, x.SourceChapterId }).IsUnique();
        });

        // Settings (clave → JSON): la entidad común de Koma.Data.
        b.MapSettings();

        // ---------- Catálogo de capítulos (D-10, migración «CatalogoCapitulos») ----------
        b.Entity<ChapterCatalogEntry>(e =>
        {
            e.ToTable("ChapterCatalog");
            e.HasKey(x => new { x.SeriesId, x.Provider, x.Number });
            e.Property(x => x.Provider).HasMaxLength(24);
            e.Property(x => x.Number).HasMaxLength(32);
            e.Property(x => x.Volume).HasMaxLength(32);
            e.HasOne(x => x.Series).WithMany().HasForeignKey(x => x.SeriesId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<ChapterCatalogSync>(e =>
        {
            e.ToTable("ChapterCatalogSync");
            e.HasKey(x => new { x.SeriesId, x.Provider });
            e.Property(x => x.Provider).HasMaxLength(24);
            e.Property(x => x.LatestNumber).HasMaxLength(32);
            e.Property(x => x.ExternalId).HasMaxLength(200);
            e.Property(x => x.Detail).HasMaxLength(500);
            e.HasOne(x => x.Series).WithMany().HasForeignKey(x => x.SeriesId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.LastSyncAt);
        });

        b.Entity<ImportRun>(e =>
        {
            e.Property(x => x.SourcePath).HasMaxLength(1024);
            e.HasIndex(x => x.StartedAt);
        });
    }
}
