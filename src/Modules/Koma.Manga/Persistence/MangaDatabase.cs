using Koma.Core.Text;
using Koma.Data;
using Koma.Manga.Domain;
using Koma.Manga.Sources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Koma.Manga.Persistence;

/// <summary>
/// Prepara manga.db al arrancar el proceso Manga (único escritor): <see cref="DatabaseInitializer{TContext}"/> de Koma.Data
/// (copia antes de migrar, migraciones, WAL, claves foráneas) más lo propio del módulo: una fila de estado por fuente
/// integrada y el marcado +18 de las series ya guardadas.
/// </summary>
public sealed class MangaDatabase(
    DatabaseInitializer<MangaDbContext> initializer,
    IDbContextFactory<MangaDbContext> contextFactory,
    ILogger<MangaDatabase> logger)
{
    /// <summary>Tablas que tiene que tener una copia de manga.db para reconocerla (restaurar e importar).</summary>
    public static readonly IReadOnlyList<string> RequiredTables = ["Series", "Chapters", "LocalChapters", "Queues", "Settings"];

    /// <param name="markAdult">Marcar las series +18 por géneros y texto ahora (el módulo lo hace después, en segundo plano).</param>
    public DatabaseStatus Initialize(bool markAdult = true)
    {
        var status = initializer.Initialize();
        using var db = contextFactory.CreateDbContext();
        EnsureSources(db);
        RecalculateTitleKeys(db);
        if (markAdult) MarkAdultByGenres(db);
        return status;
    }

    /// <summary>Settings: versión de las claves de título (<see cref="TitleNormalizer.Normalize"/>) con que se calcularon.</summary>
    public const string TitleKeysSetting = "koma.titleKeys";

    /// <summary>
    /// Las claves de búsqueda de los títulos (Series.TitleNormalized) se recalculan con el TitleNormalizer de Koma, que
    /// quita los apóstrofos sin separar («Grey's» → «greys», antes «grey s»). Se hace una vez por base (una copiada
    /// o importada) y se recuerda en Settings.
    /// </summary>
    public int RecalculateTitleKeys(MangaDbContext db, bool force = false)
    {
        const string version = "\"1\"";
        var row = db.Settings.FirstOrDefault(s => s.Key == TitleKeysSetting);
        if (!force && row?.Value == version) return 0;
        var changed = 0;
        foreach (var s in db.Series.ToList())
        {
            var key = TitleNormalizer.Normalize(s.Title);
            if (key == s.TitleNormalized) continue;
            s.TitleNormalized = key;
            changed++;
        }
        if (row is null) db.Settings.Add(new Setting { Key = TitleKeysSetting, Value = version });
        else row.Value = version;
        db.SaveChanges();
        if (changed > 0) logger.LogInformation("{Count} claves de título recalculadas con el normalizador de Koma", changed);
        return changed;
    }

    /// <summary>Marcado +18 de las series ya guardadas (géneros y texto), fuera del arranque.</summary>
    public void MarkAdult()
    {
        using var db = contextFactory.CreateDbContext();
        MarkAdultByGenres(db);
    }

    /// <summary>
    /// Series +18 por sus géneros («+18», «Adulto», «Erótico», «Smut»…) o por su texto: las importadas o guardadas antes de
    /// que existiera la marca. Solo marca (nunca desmarca) y respeta lo que el usuario decidió a mano.
    /// </summary>
    private void MarkAdultByGenres(MangaDbContext db)
    {
        var manual = AdultOverrides.Read(db);
        var keepClear = manual.Where(kv => !kv.Value).Select(kv => kv.Key).ToList();
        var adultGenres = db.Genres.AsNoTracking().Select(g => new { g.Id, g.Name }).ToList()
            .Where(g => AdultContent.IsAdultGenre(g.Name)).Select(g => g.Id).ToList();
        var marked = adultGenres.Count == 0 ? 0 : db.Series.Where(s => !s.IsAdult && !keepClear.Contains(s.Id) && s.Genres.Any(g => adultGenres.Contains(g.GenreId)))
            .ExecuteUpdate(s => s.SetProperty(x => x.IsAdult, true));
        var byText = db.Series.AsNoTracking().Where(s => !s.IsAdult).Select(s => new { s.Id, s.Title, s.Synopsis }).ToList()
            .Where(s => !keepClear.Contains(s.Id) && AdultContent.LooksAdult(s.Title, s.Synopsis)).Select(s => s.Id).ToList();
        if (byText.Count > 0) marked += db.Series.Where(s => byText.Contains(s.Id)).ExecuteUpdate(s => s.SetProperty(x => x.IsAdult, true));
        if (marked > 0) logger.LogInformation("{Count} series marcadas como +18 por sus géneros o su texto", marked);
    }

    /// <summary>Una fila de estado por cada fuente integrada (las nuevas de una versión posterior se añaden solas).</summary>
    private static void EnsureSources(MangaDbContext db)
    {
        var existing = db.Sources.Select(s => s.Id).ToHashSet();
        foreach (var s in SourceCatalog.BuiltIn.Where(s => !existing.Contains(s.Id)))
            db.Sources.Add(new SourceState { Id = s.Id, Enabled = true, Health = SourceHealth.Ok });
        db.SaveChanges();
    }
}
