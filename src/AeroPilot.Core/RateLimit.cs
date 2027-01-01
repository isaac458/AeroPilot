using System.Text.RegularExpressions;

namespace AeroPilot.Core;

/// <summary>Gemini 429 handling: the free tier is 15 requests/min, so
/// a type-loop burned the whole quota and every later deep command
/// failed instantly. Parse the server's own retry delay
/// ("retryDelay": "39s" / "Please retry in 39.15s") and wait it out
/// ONCE, capped, instead of failing the task.</summary>
public static class RateLimitRetry
{
    public const int MaxWaitMs = 45_000;

    /// <summary>Wait in ms from a 429 body, or null when the body
    /// carries no usable delay (caller then fails honestly).</summary>
    public static int? ParseDelayMs(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        var m = Regex.Match(body,
            "\"retryDelay\"\\s*:\\s*\"([0-9]+(?:\\.[0-9]+)?)s\"");
        if (!m.Success)
            m = Regex.Match(body,
                "retry in ([0-9]+(?:\\.[0-9]+)?)s",
                RegexOptions.IgnoreCase);
        if (!m.Success ||
            !double.TryParse(m.Groups[1].Value,
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out var seconds) || seconds <= 0)
            return null;
        // +1s slack so the retry lands after the window resets.
        return Math.Min(MaxWaitMs, (int)(seconds * 1000) + 1000);
    }
}
