using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Koma.Manga.Persistence;

/// <summary>Solo para las herramientas de migraciones (dotnet ef). No se usa en tiempo de ejecución.</summary>
internal sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<MangaDbContext>
{
    public MangaDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<MangaDbContext>()
            .UseSqlite("Data Source=design-time.db")
            .Options;
        return new MangaDbContext(options);
    }
}
