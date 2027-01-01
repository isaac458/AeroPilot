using System.Text.Json;
using System.Text.RegularExpressions;

namespace AeroPilot.Core;

public enum CoachMode { Explain, Coach }

/// <summary>One visual guidance / coaching step chosen by the model.
/// The model picks both which element to highlight AND how to present it
/// (shape, card style, accent color) so overlays stay tailored instead of
/// looking identical every time.</summary>
public sealed record CoachStep(
    int Number,
    string Title,
    string Body,
    string TargetLabel = "",
    int ElementId = 0,
    string Shape = "rounded_rect",   // circle | rect | rounded_rect | arrow | spotlight | bracket | underline
    string CardStyle = "glass",      // glass | callout | badge | pill | floating
    string AccentHex = "",           // optional hex override chosen by model
    int X = 0,                       // pixel rect (resolved) OR 0 when unresolved
    int Y = 0,
    int Width = 0,
    int Height = 0,
    int NormX = -1,                  // fallback normalized 0..1000 center
    int NormY = -1,
    int NormW = 0,
    int NormH = 0)
{
    public bool HasBounds => Width > 0 && Height > 0;

    public bool Contains(int px, int py, int pad = 12) =>
        HasBounds &&
        px >= X - pad && px <= X + Width + pad &&
        py >= Y - pad && py <= Y + Height + pad;
}

public sealed record CoachPlan(
    CoachMode Mode,
    string Heading,
    IReadOnlyList<CoachStep> Steps,
    string Summary = "");

public sealed record CoachIntentResult(CoachMode Mode, string Query);

/// <summary>Pure-logic parser, intent detector, prompt builder, and step
/// progression state machine for AeroPilot's Explain &amp; Interactive Coach
/// desktop overlay system.</summary>
public static class CoachGuide
{
    public static readonly string[] ValidShapes =
        { "circle", "rect", "rounded_rect", "arrow", "spotlight", "bracket", "underline" };

    public static readonly string[] ValidCardStyles =
        { "glass", "paper", "callout", "badge", "pill" };

    private static readonly string[] ExplainPhrases =
    {
        "ماذا يفعل", "شو بيسوي", "ايش يسوي", "وش يسوي", "ما وظيفة", "ما فائدة",
        "اشرح لي زر", "اشرح الزر", "اشرح لي هذا", "اشرح هذا", "عرفني على", "ما هذا الزر",
        "what does this button do", "what does the button", "what does this do",
        "what is this button", "explain this button", "explain the", "what does",
        "que fait ce bouton", "que hace este boton",
    };

    private static readonly string[] CoachPhrases =
    {
        "علمني كيف", "قل لي كيف", "وريني كيف", "كيف اسوي", "كيف اعمل", "كيف اكبر",
        "كيف اصغر", "كيف احفظ", "كيف اغير", "كيف اضيف", "كيف افتح", "كيف اعدل",
        "كيف استخدم", "ساعدني خطوة بخطوة", "خطوة بخطوة", "دلني كيف", "فرجيني كيف",
        "teach me how", "show me how", "walk me through", "guide me to",
        "how do i", "how can i", "step by step", "coach me",
        "montre moi comment", "ensename como",
    };

    public static CoachIntentResult? TryDetect(string? utterance)
    {
        if (string.IsNullOrWhiteSpace(utterance)) return null;
        var raw = utterance.Trim();
        var n = FastCommands.Normalize(raw);

        if (CoachPhrases.Any(p => n.Contains(FastCommands.Normalize(p))))
            return new CoachIntentResult(CoachMode.Coach, raw);

        if (ExplainPhrases.Any(p => n.Contains(FastCommands.Normalize(p))))
            return new CoachIntentResult(CoachMode.Explain, raw);

        return null;
    }

    public static string NormalizeShape(string? raw)
    {
        var s = (raw ?? "").Trim().ToLowerInvariant().Replace('-', '_').Replace(' ', '_');
        return ValidShapes.Contains(s) ? s : "rounded_rect";
    }

    public static string NormalizeCardStyle(string? raw)
    {
        var s = (raw ?? "").Trim().ToLowerInvariant().Replace('-', '_').Replace(' ', '_');
        return ValidCardStyles.Contains(s) ? s : "glass";
    }

    public static string NormalizeHex(string? raw, string fallback = "#3B9EFF")
    {
        var s = (raw ?? "").Trim();
        if (Regex.IsMatch(s, "^#[0-9a-fA-F]{6}$")) return s.ToUpperInvariant();
        return fallback;
    }

    public static string BuildPrompt(CoachMode mode, string query, string elementsText,
        string languageHint = "auto")
    {
        var langRule = languageHint switch
        {
            "ar" => "Write heading, title, body, and summary in clear, concise Arabic.",
            "en" => "Write heading, title, body, and summary in clear, concise English.",
            _ => "Match the user's language (Arabic if the question is Arabic, English if English).",
        };

        var modeBlock = mode == CoachMode.Explain
            ? "MODE: explain (return EXACTLY 1 step pointing at the specific button/control the user asked about, explaining clearly what it does and when to use it)."
            : "MODE: coach (return 1 to 6 ORDERED, numbered interactive steps teaching the user how to accomplish the task themselves — e.g., Step 1 open menu/tab, Step 2 click dropdown, Step 3 choose size. Do NOT say 'done' yet; only describe what the user should click on each step).";

        return
            "You are AeroPilot's interactive desktop guide & coach. Reply with ONE JSON object ONLY (no markdown fences, no prose).\n" +
            modeBlock + "\n" +
            langRule + "\n" +
            "DESIGN VARIETY: Keep the aesthetic restrained, neutral, and editorial — like macOS Tips, Linear, or Figma (NO neon blue glow!). Vary shape, card_style, and accent naturally per element:\n" +
            "- shape: circle (small round icon/button), rect (sharp selection frame), rounded_rect (standard button/input), arrow (sleek thin pointer), spotlight (gentle charcoal dim around key control), bracket (architectural L-corners around menu/panel), underline (clean bar under text tab/link).\n" +
            "- card_style: glass (smoked charcoal #18181B), paper (crisp light ivory #F7F7F5 with dark ink — great contrast on dark apps), callout (compact directional pointer popover), badge (minimal numbered index card), pill (sleek single-line ribbon).\n" +
            "- accent: subtle tasteful hex (e.g. #F4F4F5 neutral chalk, #D4D4D8 silver, #E0B27A warm sand, #34D399 muted sage, #93C5FD soft sky, #FDA4AF soft coral).\n" +
            "TARGETING: Prefer exact element_id from the numbered list below whenever visible. Also include target_label and fallback normalized bounds (x, y, w, h in 0..1000) in case the element is visual-only or appears after an earlier step opens a menu.\n" +
            "JSON SCHEMA:\n" +
            "{\"mode\":\"explain|coach\",\"heading\":\"short heading\",\"summary\":\"one brief sentence\",\"steps\":[{\"number\":1,\"title\":\"short bold action title (2-6 words)\",\"body\":\"clear concise explanation (1-2 sentences)\",\"element_id\":0,\"target_label\":\"visible label\",\"shape\":\"circle|rect|rounded_rect|arrow|spotlight|bracket|underline\",\"card_style\":\"glass|paper|callout|badge|pill\",\"accent\":\"#F4F4F5\",\"x\":0,\"y\":0,\"w\":0,\"h\":0}]}\n\n" +
            $"USER QUESTION: {query}\n\n" +
            $"ON-SCREEN ELEMENTS:\n{elementsText}";
    }

    public static CoachPlan? ParsePlanJson(string? rawReply, CoachMode defaultMode)
    {
        if (string.IsNullOrWhiteSpace(rawReply)) return null;
        var text = rawReply.Trim();
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        text = text[start..(end + 1)];

        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            var modeStr = Str(root, "mode").ToLowerInvariant();
            var mode = modeStr switch
            {
                "explain" => CoachMode.Explain,
                "coach" or "teach" or "guide" => CoachMode.Coach,
                _ => defaultMode,
            };
            var heading = Str(root, "heading");
            var summary = Str(root, "summary");
            var steps = new List<CoachStep>();

            if (root.TryGetProperty("steps", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                var idx = 1;
                foreach (var el in arr.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.Object) continue;
                    var title = Str(el, "title");
                    var body = Str(el, "body");
                    if (title.Length == 0 && body.Length == 0) continue;
                    var num = Int(el, "number", idx);
                    if (num <= 0) num = idx;
                    var nx = Int(el, "x", -1);
                    var ny = Int(el, "y", -1);
                    var nw = Int(el, "w", 0);
                    var nh = Int(el, "h", 0);
                    steps.Add(new CoachStep(
                        Number: num,
                        Title: title.Length > 0 ? title : body,
                        Body: body,
                        TargetLabel: Str(el, "target_label"),
                        ElementId: Int(el, "element_id", 0),
                        Shape: NormalizeShape(Str(el, "shape")),
                        CardStyle: NormalizeCardStyle(Str(el, "card_style")),
                        AccentHex: NormalizeHex(Str(el, "accent"), ""),
                        NormX: Math.Clamp(nx, -1, 1000),
                        NormY: Math.Clamp(ny, -1, 1000),
                        NormW: Math.Clamp(nw, 0, 1000),
                        NormH: Math.Clamp(nh, 0, 1000)));
                    idx++;
                    if (mode == CoachMode.Explain && steps.Count >= 1) break;
                    if (steps.Count >= 8) break;
                }
            }

            if (steps.Count == 0) return null;
            return new CoachPlan(mode, heading, steps, summary);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static CoachStep ResolveBounds(CoachStep step, int screenW, int screenH,
        int? uiaX = null, int? uiaY = null, int? uiaW = null, int? uiaH = null)
    {
        if (uiaX is int ux && uiaY is int uy && uiaW is int uw && uiaH is int uh &&
            uw > 0 && uh > 0)
        {
            return step with { X = ux, Y = uy, Width = uw, Height = uh };
        }
        if (step.NormX >= 0 && step.NormY >= 0 && screenW > 0 && screenH > 0)
        {
            var bw = step.NormW > 0 ? Math.Max(28, (int)Math.Round(step.NormW * screenW / 1000.0)) : 84;
            var bh = step.NormH > 0 ? Math.Max(24, (int)Math.Round(step.NormH * screenH / 1000.0)) : 40;
            var cx = (int)Math.Round(step.NormX * screenW / 1000.0);
            var cy = (int)Math.Round(step.NormY * screenH / 1000.0);
            var left = Math.Clamp(step.NormW > 0 ? cx : cx - bw / 2, 0, Math.Max(0, screenW - bw));
            var top = Math.Clamp(step.NormH > 0 ? cy : cy - bh / 2, 0, Math.Max(0, screenH - bh));
            return step with { X = left, Y = top, Width = bw, Height = bh };
        }
        return step;
    }

    private static string Str(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return "";
        return v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : "";
    }

    private static int Int(JsonElement el, string prop, int fallback)
    {
        if (!el.TryGetProperty(prop, out var v)) return fallback;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)) return n;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return (int)Math.Round(d);
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var sn)) return sn;
        return fallback;
    }
}

/// <summary>Tracks live progression through an interactive Coach plan
/// (Step 1 -> user clicks target -> Step 2 -> ... -> completed).</summary>
public sealed class CoachSession
{
    private readonly List<CoachStep> _steps;
    public CoachMode Mode { get; }
    public string Heading { get; }
    public int Index { get; private set; }
    public bool IsCompleted { get; private set; }
    public bool IsDismissed { get; private set; }
    public bool IsActive => !IsCompleted && !IsDismissed && _steps.Count > 0;
    public int TotalSteps => _steps.Count;
    public CoachStep? Current => IsActive && Index >= 0 && Index < _steps.Count ? _steps[Index] : null;

    public CoachSession(CoachPlan plan)
    {
        Mode = plan.Mode;
        Heading = plan.Heading;
        _steps = plan.Steps.ToList();
        if (_steps.Count == 0) IsCompleted = true;
    }

    public void UpdateCurrentBounds(CoachStep updated)
    {
        if (IsActive && Index >= 0 && Index < _steps.Count)
            _steps[Index] = updated;
    }

    /// <summary>Advances the coaching session when the user clicks inside
    /// the active step's highlighted region. Returns true when advanced or
    /// completed.</summary>
    public bool HandleClick(int x, int y, int pad = 16)
    {
        if (!IsActive || Current is not { } cur) return false;
        if (Mode == CoachMode.Explain)
        {
            IsDismissed = true;
            return true;
        }
        if (!cur.HasBounds || !cur.Contains(x, y, pad)) return false;
        return Advance();
    }

    public bool Advance()
    {
        if (!IsActive) return false;
        if (Index + 1 < _steps.Count)
        {
            Index++;
            return true;
        }
        IsCompleted = true;
        return true;
    }

    public void Dismiss() => IsDismissed = true;
}
