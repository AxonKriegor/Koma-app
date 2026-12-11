using System.Text.Json;
using System.Text.RegularExpressions;

namespace Koma.App.Updates;

/// <summary>Una versión publicada: su número, sus notas y el instalador que se descarga.</summary>
/// <param name="Sha256">Huella del instalador que da GitHub (en minúsculas), si la da.</param>
internal sealed record UpdateRelease(string Version, string Notes, Uri Page, Uri Download, string FileName, long Size, string? Sha256);

/// <summary>Ajustes › Acerca de › Actualizaciones, en <c>core.db › Settings["updates"]</c>.</summary>
/// <param name="Ignored">Versión que el usuario pidió no volver a avisar al iniciar.</param>
internal sealed record UpdateSettings(bool CheckAtStartup = true, DateTimeOffset? LastCheck = null, string? Ignored = null)
{
    public const string Key = "updates";
}

/// <summary>
/// De dónde salen las versiones: las «Releases» del repositorio público de versiones (el código está en otro, privado).
/// Cada versión es una etiqueta <c>vX.Y.Z</c> con un adjunto <c>Koma-X.Y.Z-setup.exe</c>; las notas son las del CHANGELOG.
/// Lo publica <c>scripts\publish.ps1 -Release</c>.
/// </summary>
internal static partial class UpdateFeed
{
    public const string Repository = "AxonKriegor/Koma-releases";

    public static Uri LatestApi { get; } = new($"https://api.github.com/repos/{Repository}/releases/latest");

    public static Uri ReleasesPage { get; } = new($"https://github.com/{Repository}/releases");

    /// <summary>La respuesta de <c>releases/latest</c>; null si no es una versión de Koma utilizable (borrador, sin instalador…).</summary>
    public static UpdateRelease? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (Flag(root, "draft") || Flag(root, "prerelease")) return null;
            var tag = Text(root, "tag_name");
            if (tag is null || TagPattern().Match(tag) is not { Success: true } t) return null;
            var version = t.Groups[1].Value;
            if (!Uri.TryCreate(Text(root, "html_url"), UriKind.Absolute, out var page)) page = ReleasesPage;
            if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;
            foreach (var asset in assets.EnumerateArray())
            {
                var name = Text(asset, "name");
                if (!string.Equals(name, $"Koma-{version}-setup.exe", StringComparison.OrdinalIgnoreCase)) continue;
                if (!Uri.TryCreate(Text(asset, "browser_download_url"), UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps) return null;
                var size = asset.TryGetProperty("size", out var s) && s.TryGetInt64(out var n) ? n : 0;
                var digest = Text(asset, "digest");
                var sha = digest is not null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? digest[7..].ToLowerInvariant() : null;
                return new UpdateRelease(version, (Text(root, "body") ?? "").Trim(), page, url, name!, size, sha);
            }
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>¿<paramref name="candidate"/> es posterior a <paramref name="current"/>? (x.y.z; lo que no se entiende, no).</summary>
    public static bool IsNewer(string candidate, string current) =>
        System.Version.TryParse(candidate, out var a) && System.Version.TryParse(current.Split('-', '+')[0], out var b) && a > b;

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool Flag(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    [GeneratedRegex(@"^v?(\d+\.\d+\.\d+)$")]
    private static partial Regex TagPattern();
}
