using System.Globalization;

namespace AeroPilot.Core;

/// <summary>Pure argument handling for the built-in app tools.</summary>
public static class AppTools
{
    /// <summary>Rows are lines, cells are separated by "|".</summary>
    public static List<string[]>? ParseRows(string text)
    {
        var rows = text.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(r => r.Split('|').Select(c => c.Trim()).ToArray()).ToList();
        if (rows.Count is 0 or > 200) return null;
        var width = rows.Max(r => r.Length);
        if (width > 30) return null;
        return rows.Select(r => r.Concat(Enumerable.Repeat("", width - r.Length)).ToArray()).ToList();
    }

    /// <summary>"90", "1:30" or "0:01:30.5" to seconds.</summary>
    public static double? Seconds(string time)
    {
        var parts = time.Trim().Split(':');
        if (parts.Length > 3) return null;
        double total = 0;
        foreach (var p in parts)
        {
            if (!double.TryParse(p, NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out var v)) return null;
            total = total * 60 + v;
        }
        return total;
    }

    private static string N(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>ffmpeg arguments: re-encodes so the cut lands on the exact
    /// time, and -n never overwrites a file.</summary>
    public static List<string> CutArgs(string input, double start, double end, string output) => new()
    {
        "-hide_banner", "-loglevel", "error", "-n", "-ss", N(start), "-to", N(end), "-i", input,
        "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", output,
    };

    /// <summary>Join two videos, fitting the second into the first's frame.</summary>
    public static List<string> JoinArgs(string first, string second, int width, int height,
        bool audio, string output)
    {
        width -= width % 2;
        height -= height % 2;
        var fit = $"scale={width}:{height}:force_original_aspect_ratio=decrease," +
                  $"pad={width}:{height}:(ow-iw)/2:(oh-ih)/2,setsar=1,fps=30,format=yuv420p";
        var graph = $"[0:v]{fit}[v0];[1:v]{fit}[v1];" + (audio
            ? "[v0][0:a][v1][1:a]concat=n=2:v=1:a=1[v][a]"
            : "[v0][v1]concat=n=2:v=1:a=0[v]");
        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "error", "-n", "-i", first, "-i", second,
            "-filter_complex", graph, "-map", "[v]",
        };
        if (audio) args.AddRange(new[] { "-map", "[a]", "-c:a", "aac" });
        args.AddRange(new[] { "-c:v", "libx264", output });
        return args;
    }
}
