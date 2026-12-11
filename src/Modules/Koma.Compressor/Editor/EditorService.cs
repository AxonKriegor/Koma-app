using Koma.Cbz;
using Koma.Contracts.Compressor;

namespace Koma.Compressor.Editor;

/// <summary>
/// El editor de CBZ del lado del módulo: abrir (solo el índice y el ComicInfo.xml), dar las páginas reducidas para las
/// miniaturas y la vista grande, y guardar los cambios que hizo la vista (renombrados, borrados, portada, renumerado y
/// datos) con <see cref="CbzArchive.SaveAsync"/>: en .part, comprobado, y solo entonces reemplaza el original.
/// </summary>
/// <remarks>
/// La ventana del editor solo tiene nombres y tamaños, y
/// las páginas se leen por streaming cuando se muestran (<see cref="CbzReader"/>).
/// </remarks>
public static class EditorService
{
    public const string ManifestWarning =
        "Este CBZ es un capítulo de la biblioteca de manga (tiene chapter.json, que anota las páginas por su nombre). Si cambias o borras páginas aquí, " +
        "la biblioteca de manga puede verlo incompleto. Para editarlo mejor usa «Editar capítulo» en Manga. ¿Seguir igual?";

    public static CbzDocumentDto Open(string path)
    {
        var fi = new FileInfo(path);
        if (!fi.Exists) throw new FileNotFoundException("No existe: " + Path.GetFileName(path), path);
        using var reader = CbzReader.Open(path);
        var entries = reader.Entries.Select(e => new CbzEntryDto(e.Name, e.Length, e.IsImage)).ToList();
        var hasManifest = reader.Find(ChapterManifest.FileName) is not null;
        return new CbzDocumentDto(path, fi.Length, fi.LastWriteTimeUtc, entries, ToDto(reader.ReadMetadata()), hasManifest,
            hasManifest ? ManifestWarning : null);
    }

    public static PageImageDto? PageImage(string path, string entryName, int maxWidth, int maxHeight)
    {
        using var reader = CbzReader.Open(path);
        if (reader.Find(entryName) is not { } entry) return null;
        var data = reader.ReadEntry(entry);
        var size = CbzArchive.Size(data);
        var jpeg = CbzArchive.Preview(data, Math.Clamp(maxWidth, 16, 4000), Math.Clamp(maxHeight, 16, 6000));
        return jpeg is null ? null : new PageImageDto(jpeg, size?.Width ?? 0, size?.Height ?? 0);
    }

    public static async Task<SaveCbzResult> SaveAsync(SaveCbzRequest r, CancellationToken ct)
    {
        var fi = new FileInfo(r.Path);
        if (!fi.Exists) return Failed("Ya no está: " + Path.GetFileName(r.Path));
        if (r.ExpectedModified is { } expected && Math.Abs((fi.LastWriteTimeUtc - expected.ToUniversalTime()).TotalSeconds) > 2)
            return Failed("El CBZ cambió desde que se abrió (¿otro programa?). Vuelve a abrirlo antes de guardar.");
        var items = await Task.Run(() => CbzArchive.Read(r.Path), ct);
        var byName = items.GroupBy(i => i.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var kept = new List<CbzItem>(r.Entries.Count);
        foreach (var edit in r.Entries)
        {
            if (!byName.Remove(edit.OriginalName, out var item)) return Failed("No está en el CBZ: " + edit.OriginalName);
            var name = edit.NewName.Trim();
            if (name != item.Name)
            {
                if (CbzArchive.CheckName(name, r.Entries.Where(e => e != edit).Select(e => e.NewName)) is { } problem) return Failed(problem + " (" + name + ")");
                item = item with { Name = name };
            }
            kept.Add(item);
        }
        if (kept.Select(i => i.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != kept.Count) return Failed("Dos archivos quedarían con el mismo nombre.");
        if (!kept.Any(i => i.IsImage)) return Failed("El CBZ se quedaría sin páginas.");
        ComicMetadata? metadata = null;
        if (r.Metadata is { } dto)
        {
            var current = CbzArchive.Metadata(items);
            metadata = Apply(current, dto);
            if (metadata.Problem() is { } problem) return Failed(problem);
        }
        try
        {
            await CbzArchive.SaveAsync(r.Path, kept, CompressionMode.Best, metadata, ct);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        {
            return Failed("No se pudo guardar: " + e.Message);
        }
        fi.Refresh();
        return new SaveCbzResult(true, null, fi.Length, fi.LastWriteTimeUtc);
    }

    /// <summary>Los datos de la serie (<see cref="ComicMetadata.SeriesFields"/>) a otros CBZ, sin tocar sus páginas.</summary>
    public static async Task<PropagateResult> PropagateAsync(PropagateRequest r, CancellationToken ct)
    {
        var values = Apply(new ComicMetadata(), r.Data);
        int done = 0, failed = 0;
        foreach (var target in r.Targets.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await CbzArchive.SetMetadataAsync(target, values, ComicMetadata.SeriesFields, ct);
                done++;
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                failed++;
            }
        }
        return new PropagateResult(done, failed, $"Datos de la serie pasados a {done} CBZ" + (failed > 0 ? $" ({failed} no se pudieron abrir)" : "") + ".");
    }

    public static ComicInfoDto Guess(string fileName)
    {
        var g = ComicInfo.Guess(Path.GetFileNameWithoutExtension(fileName), null);
        return new ComicInfoDto { Series = g.Series, Number = g.Number, Volume = g.Volume };
    }

    private static SaveCbzResult Failed(string error) => new(false, error, 0, default);

    // ------------------------------------------------------------ ComicMetadata ↔ DTO

    public static ComicInfoDto ToDto(ComicMetadata m) => new()
    {
        Series = m.Series, Title = m.Title, Number = m.Number, Volume = m.Volume, Year = m.Year, Writer = m.Writer, Penciller = m.Penciller,
        Publisher = m.Publisher, Genre = m.Genre, Tags = m.Tags, LanguageISO = m.LanguageISO, Manga = m.Manga, Web = m.Web, Summary = m.Summary,
    };

    /// <summary>Los datos del editor sobre los que ya tenía (los que el editor no muestra, como el scan, quedan).</summary>
    public static ComicMetadata Apply(ComicMetadata current, ComicInfoDto d) => current with
    {
        Series = d.Series.Trim(), Title = d.Title.Trim(), Number = d.Number.Trim(), Volume = d.Volume.Trim(), Year = d.Year.Trim(), Writer = d.Writer.Trim(),
        Penciller = d.Penciller.Trim(), Publisher = d.Publisher.Trim(), Genre = d.Genre.Trim(), Tags = d.Tags.Trim(), LanguageISO = d.LanguageISO.Trim(),
        Manga = d.Manga.Trim(), Web = d.Web.Trim(), Summary = d.Summary.Trim(),
    };
}
