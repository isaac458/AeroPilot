namespace AeroPilot.Core;

/// <summary>Semantic version parsing and SHA-256 manifest lookup for
/// AeroPilot's in-app GitHub Releases updater.</summary>
public static class VersionCheck
{
    public static Version Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return new Version(0, 0, 0);
        var s = raw.Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase)) s = s[1..];
        var dash = s.IndexOfAny(new[] { '-', '+' });
        if (dash >= 0) s = s[..dash];
        var parts = s.Split('.', StringSplitOptions.RemoveEmptyEntries);
        int maj = 0, min = 0, pat = 0;
        if (parts.Length >= 1) int.TryParse(parts[0], out maj);
        if (parts.Length >= 2) int.TryParse(parts[1], out min);
        if (parts.Length >= 3) int.TryParse(parts[2], out pat);
        return new Version(Math.Max(0, maj), Math.Max(0, min), Math.Max(0, pat));
    }

    public static string NormalizeDisplay(string? raw)
    {
        var v = Parse(raw);
        return $"{v.Major}.{v.Minor}.{v.Build}";
    }

    public static bool IsNewer(string? current, string? latest) =>
        Parse(latest) > Parse(current);

    /// <summary>Finds the expected lowercase SHA-256 hex digest for an
    /// asset name inside a standard SHA256SUMS.txt file.</summary>
    public static string? ExtractSha256(string? sumsText, string assetName)
    {
        if (string.IsNullOrWhiteSpace(sumsText) || string.IsNullOrWhiteSpace(assetName))
            return null;
        foreach (var rawLine in sumsText.Split('\n'))
        {
            var line = rawLine.Trim().Trim('\uFEFF');
            if (line.Length < 65) continue;
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            var hash = parts[0].ToLowerInvariant();
            var name = parts[^1].TrimStart('*');
            if (hash.Length == 64 && hash.All(Uri.IsHexDigit) &&
                string.Equals(Path.GetFileName(name), assetName, StringComparison.OrdinalIgnoreCase))
                return hash;
        }
        return null;
    }
}
