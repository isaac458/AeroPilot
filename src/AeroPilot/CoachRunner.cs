using System.Text.Json;
using AeroPilot.Core;

namespace AeroPilot;

/// <summary>Runs AeroPilot's Explain &amp; Interactive Step-by-Step Coach
/// modes against the real live desktop: reads UIA + JPEG, lets the model
/// pick target elements AND dynamic card/shape styles, resolves exact
/// pixel bounds, and displays the interactive CoachOverlay.</summary>
public sealed class CoachRunner
{
    private readonly AppSettings _settings;
    private readonly StageLog _log;
    private readonly CoachOverlay _overlay;

    public CoachRunner(AppSettings settings, StageLog log, CoachOverlay overlay)
    {
        _settings = settings;
        _log = log;
        _overlay = overlay;
    }

    public async Task<string> RunAsync(CoachMode mode, string query, CancellationToken ct = default)
    {
        var key = ModelClient.VisionKey(_settings);
        if (string.IsNullOrWhiteSpace(key))
            return "failed: add your API key in Settings -> AI & Models first";

        var snap = UiaTree.ReadSnapshot(forceFresh: true);
        var screen = ScreenCapture.PrimarySize;
        var cap = ScreenCapture.Capture(0, _settings.JpegQuality, "fullscreen", Array.Empty<MarkItem>());
        var elementsText = FormatElements(snap, 80);
        var prompt = CoachGuide.BuildPrompt(mode, query, elementsText, _settings.Language);

        var geminiPayload = JsonSerializer.Serialize(new
        {
            contents = new[]
            {
                new
                {
                    role = "user",
                    parts = new object[]
                    {
                        new { text = prompt },
                        new { inlineData = new { mimeType = "image/jpeg", data = Convert.ToBase64String(cap.Marked) } },
                    }
                }
            },
            generationConfig = new { temperature = 0.45, maxOutputTokens = 1024 }
        });

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
            using var req = ModelClient.Request(_settings, key, geminiPayload);
            using var resp = await http.SendAsync(req, ct);
            var rawBody = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return $"failed: model HTTP {(int)resp.StatusCode}";

            var normalized = ModelClient.Reply(_settings, rawBody);
            var replyText = ExtractCandidateText(normalized);
            var plan = CoachGuide.ParsePlanJson(replyText, mode);
            if (plan is null)
                return "failed: could not parse guidance plan from model reply";

            var resolved = plan.Steps
                .Select(s => ResolveFromSnapshot(s, snap, screen.Item1, screen.Item2))
                .ToList();
            var finalPlan = plan with { Steps = resolved };

            _overlay.ShowPlan(finalPlan, async next =>
            {
                var fresh = UiaTree.ReadSnapshot(forceFresh: true);
                return ResolveFromSnapshot(next, fresh, screen.Item1, screen.Item2);
            });

            var first = resolved[0];
            _log.Line("coach_plan", $"mode={finalPlan.Mode} steps={resolved.Count} shape={first.Shape} style={first.CardStyle}");
            return finalPlan.Mode == CoachMode.Explain
                ? $"done: showing explanation card for \"{first.Title}\" ({first.Shape}/{first.CardStyle})"
                : $"done: started {resolved.Count}-step interactive guide ({first.Title})";
        }
        catch (Exception ex)
        {
            _log.Line("coach_error", ex.Message);
            return "failed: " + ex.Message;
        }
    }

    public void Dismiss() => _overlay.Dismiss();

    private static CoachStep ResolveFromSnapshot(CoachStep step, UiaSnapshot snap, int screenW, int screenH)
    {
        UiaElement? match = null;
        if (step.ElementId > 0)
            match = snap.ById(step.ElementId);
        if (match is null && !string.IsNullOrWhiteSpace(step.TargetLabel))
        {
            var want = FastCommands.Normalize(step.TargetLabel);
            match = snap.Elements.FirstOrDefault(e =>
                FastCommands.Normalize(e.Name) == want)
                ?? snap.Elements.FirstOrDefault(e =>
                    FastCommands.Normalize(e.Name).Contains(want, StringComparison.Ordinal));
        }
        if (match is { Width: > 0, Height: > 0 })
        {
            return CoachGuide.ResolveBounds(step, screenW, screenH,
                match.X, match.Y, match.Width, match.Height);
        }
        return CoachGuide.ResolveBounds(step, screenW, screenH);
    }

    private static string FormatElements(UiaSnapshot snap, int limit) =>
        string.Join("\n", snap.Elements.Take(limit).Select(e =>
            $"[{e.Id}] {e.Role} \"{e.Name}\" ({e.X},{e.Y},{e.Width}x{e.Height})"));

    private static string ExtractCandidateText(string body)
    {
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("candidates", out var cands) && cands.GetArrayLength() > 0)
        {
            var content = cands[0].GetProperty("content");
            if (content.TryGetProperty("parts", out var parts) && parts.GetArrayLength() > 0)
                return parts[0].TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
        }
        return "";
    }
}
