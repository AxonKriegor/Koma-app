using System.Text.RegularExpressions;
using Koma.Core.Text;
using Koma.Manga.Domain;
using Koma.Manga.Services;

namespace Koma.Manga.Library;

/// <summary>
/// Series «de tu biblioteca»: las que no vienen de ninguna fuente, una por carpeta de manga que no tenía ficha (copiada a
/// mano, de otro programa). Usan la fuente <see cref="SourceId"/> con una clave y una URL propias por carpeta (la URL no
/// puede quedar vacía: el indexador asocia por URL y los CBZ sin chapter.json no traen ninguna). No se actualizan ni se
/// descargan; se pueden unir a otra serie («Asociar…»), y entonces sus capítulos pasan a ella.
/// </summary>
public static partial class LocalSeries
{
    /// <summary>La «fuente» de las series de la biblioteca.</summary>
    public const string SourceId = "local";

    /// <summary>Nombre que ve el usuario en lugar del de una fuente.</summary>
    public const string SourceName = "Tu biblioteca";

    public static bool IsLocal(string? sourceId) => string.Equals(sourceId, SourceId, StringComparison.Ordinal);

    public static string Key(LibraryRoot root, string folder) => $"{root}:{folder.ToLowerInvariant()}";

    /// <summary>La raíz de una serie de la biblioteca, según su clave («Ready:…» es Listas).</summary>
    public static LibraryRoot RootOf(string sourceKey) =>
        Enum.TryParse<LibraryRoot>(sourceKey.Split(':', 2)[0], out var root) ? root : LibraryRoot.Downloads;

    public static string Url(LibraryRoot root, string folder) => $"local://{root}/{Uri.EscapeDataString(folder)}";

    // «Tomo 3», «Vol. 2», «Volumen 01», «Capítulo 12», «T03», «12»: carpetas de tomo o capítulo dentro de una serie.
    [GeneratedRegex(@"^(?:(?:tomo|vol(?:umen|ume)?|t|cap[ií]tulo|cap|chapter|ch)\.?\s*#?\s*\d+.*|\d+(?:[.,]\d+)?)$", RegexOptions.IgnoreCase)]
    private static partial Regex Container();

    /// <summary>
    /// La carpeta de la serie de un capítulo (relativa a la raíz, con «/»): la carpeta que lo contiene sin las de tomo o
    /// capítulo de en medio. «Mangas/One Piece/Tomo 1/Cap 1.cbz» → «Mangas/One Piece»; «Berserk/Cap 3.cbz» → «Berserk».
    /// null si el capítulo está suelto en la raíz.
    /// </summary>
    public static string? FolderOf(string relativePath)
    {
        var dirs = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries).SkipLast(1).ToList();
        while (dirs.Count > 1 && Container().IsMatch(dirs[^1].Trim())) dirs.RemoveAt(dirs.Count - 1);
        return dirs.Count == 0 ? null : string.Join('/', dirs);
    }

    /// <summary>Una serie nueva de la biblioteca para esa carpeta (el título es el nombre de la carpeta).</summary>
    public static Series Create(LibraryRoot root, string folder, DateTime now)
    {
        var name = folder.Split('/')[^1].Trim();
        var title = MetadataText.SplitYear(name).Title is { Length: > 0 } t ? t : name;
        return new Series
        {
            SourceId = SourceId,
            SourceKey = Key(root, folder),
            Url = Url(root, folder),
            Title = title,
            TitleNormalized = TitleNormalizer.Normalize(title),
            FolderName = folder,
            Root = root,
            AddedAt = now,
            UpdatedAt = now,
        };
    }
}

/// <summary>Opciones de la biblioteca (manga.db › Settings["library"]).</summary>
/// <param name="AutoLocalSeries">Cada carpeta de manga sin ficha recibe una («de tu biblioteca») al indexarse.</param>
public sealed record LibraryOptions(bool AutoLocalSeries = true)
{
    public const string Key = "library";
}

/// <summary>Lee y guarda <see cref="LibraryOptions"/> (con caché: el indexador la consulta en cada carpeta).</summary>
public sealed class LibraryOptionsService(SettingsService settings)
{
    private LibraryOptions? _current;

    public async Task<LibraryOptions> GetAsync(CancellationToken ct = default) =>
        _current ??= await settings.GetAsync<LibraryOptions>(LibraryOptions.Key, ct) ?? new LibraryOptions();

    public async Task SetAsync(LibraryOptions options, CancellationToken ct = default)
    {
        await settings.SetAsync(LibraryOptions.Key, options, ct);
        _current = options;
    }
}
