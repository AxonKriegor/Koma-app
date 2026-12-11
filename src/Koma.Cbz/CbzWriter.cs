using System.IO.Compression;

namespace Koma.Cbz;

/// <summary>
/// La única escritura atómica de CBZ de Koma: el ZIP se escribe en un «.part» junto al destino (hasta el disco), se
/// comprueba (se abre con el lector de .NET, tiene todas las entradas y cada una da su CRC) y solo entonces toma su
/// nombre final. Si algo falla, el .part se borra y el original queda como estaba.
/// </summary>
/// <remarks>
/// Al reemplazar avisa con «¿está abierto en otro programa?»; cada entrada se comprueba por CRC y el .part lleva un
/// sufijo propio, para que dos escrituras
/// al mismo destino no se pisen. Todos terminan en «.part», como los que ya ignoraban el índice y el vigilante.
/// </remarks>
public static class CbzWriter
{
    /// <summary>Escribe el ZIP en un .part, lo comprueba y solo entonces reemplaza <paramref name="final"/>.</summary>
    /// <param name="comment">Comentario del ZIP (null: sin comentario).</param>
    public static void WriteVerified(string final, IReadOnlyList<ZipEntryData> entries, string? comment = null, Action? beforeReplace = null) =>
        FinishPart(WritePart(final, entries, comment), final, entries, beforeReplace);

    /// <summary>
    /// Escribe el ZIP en un .part junto a <paramref name="final"/> (hasta el disco) y devuelve su ruta. Separado de
    /// <see cref="FinishPart"/> para soltar el turno de disco (DiskGate) antes de comprobar.
    /// </summary>
    public static string WritePart(string final, IReadOnlyList<ZipEntryData> entries, string? comment = null)
    {
        var dupe = entries.GroupBy(e => e.Name, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (dupe is not null) throw new InvalidOperationException("Dos entradas con el mismo nombre: " + dupe.Key);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(final))!);
        TryDelete(final + ".part"); // el de una escritura cortada con el nombre fijo de antes
        var tmp = final + "." + Guid.NewGuid().ToString("N")[..8] + ".part";
        try
        {
            using var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20);
            using var zip = new ZipWriter(fs) { Comment = comment };
            foreach (var e in entries) zip.Add(e);
            zip.Finish();
            fs.Flush(flushToDisk: true);
            return tmp;
        }
        catch
        {
            TryDelete(tmp);
            throw;
        }
    }

    /// <summary>Comprueba el .part y lo deja con su nombre final; si algo falla, lo borra.</summary>
    /// <param name="beforeReplace">Lo que se hace con el archivo anterior justo antes de reemplazarlo (ya comprobado el nuevo).</param>
    public static void FinishPart(string part, string final, IReadOnlyList<ZipEntryData> entries, Action? beforeReplace = null)
    {
        try
        {
            Verify(part, entries);
            beforeReplace?.Invoke();
            try
            {
                File.Move(part, final, overwrite: true);
            }
            catch (IOException e)
            {
                throw new IOException($"No se pudo reemplazar {Path.GetFileName(final)} (¿está abierto en otro programa?): {e.Message}", e);
            }
        }
        catch
        {
            TryDelete(part);
            throw;
        }
    }

    /// <summary>El ZIP se abre con el lector de .NET, tiene todas las entradas y cada una da el CRC esperado.</summary>
    public static void Verify(string file, IReadOnlyList<ZipEntryData> expected)
    {
        try
        {
            using var zip = ZipFile.OpenRead(file);
            if (zip.Entries.Count != expected.Count)
            {
                throw new IOException("El CBZ generado no tiene todas las páginas: " + Path.GetFileName(file));
            }
            var byName = expected.ToDictionary(e => e.Name, StringComparer.Ordinal);
            var buffer = new byte[1 << 16];
            foreach (var entry in zip.Entries)
            {
                if (!byName.TryGetValue(entry.FullName, out var e) || entry.Length != e.Size)
                {
                    throw new IOException("El CBZ generado no coincide: " + entry.FullName);
                }
                using var s = entry.Open();
                uint crc = 0;
                int n;
                while ((n = s.Read(buffer)) > 0) crc = Crc32.Append(crc, buffer.AsSpan(0, n));
                if (crc != e.Crc)
                {
                    throw new IOException("Página dañada al guardar: " + entry.FullName);
                }
            }
        }
        catch (InvalidDataException e)
        {
            throw new IOException("El CBZ generado no es válido: " + Path.GetFileName(file), e);
        }
    }

    /// <summary>«Nombre (2).cbz» si ya existe.</summary>
    public static string Unique(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var i = 2; ; i++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
    }

    /// <summary>Cambia la fecha de la carpeta: el índice de la biblioteca la relee.</summary>
    public static void Touch(string dir)
    {
        try { Directory.SetLastWriteTimeUtc(dir, DateTime.UtcNow); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    internal static void TryDelete(string file)
    {
        try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
