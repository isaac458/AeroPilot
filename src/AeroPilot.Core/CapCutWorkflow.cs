namespace AeroPilot.Core;

/// <summary>v59 deterministic CapCut add-text workflow decisions.
/// Live screenshot: project created, Text panel open, "Add text"
/// button top-left, "Default text" tile, timeline empty. The model
/// clicked the tile and typed, nothing was added: typing with no
/// text element/edit field is a no-op. Code therefore does the
/// mechanical sequence itself. v60 live: "Add text" is only a panel
/// header (click does nothing) and OCR splits the tile label into
/// "Default"+"text" so exact-phrase grounding fails; dragging the
/// tile to the timeline is what adds it. So: drag tile -> timeline
/// first, verify, then edit in the RIGHT panel. v61 live: element
/// in player+timeline, right panel Basic edit box holds "Default
/// text" at x~85% y~20%; clicking the player does not focus it.
/// Pure helpers here; DeepAgent owns clicks/OCR.</summary>
public static class CapCutWorkflow
{
    public static readonly string[] AddTextLabels =
        { "Add text", "إضافة نص", "اضافة نص", "Add Text" };
    public static readonly string[] DefaultTextLabels =
        { "Default text", "النص الافتراضي", "نص افتراضي" };

    private static string N(string? s) =>
        FastCommands.Normalize(s ?? "");

    public static bool IsAddTextLabel(string? name) =>
        AddTextLabels.Any(l => N(name) == N(l));

    public static bool IsDefaultTextLabel(string? name) =>
        DefaultTextLabels.Any(l => N(name) == N(l));

    /// <summary>One OCR word box, physical pixels.</summary>
    public readonly record struct OcrWord(
        string Text, int X, int Y, int Width, int Height)
    {
        public int CenterX => X + Width / 2;
        public int CenterY => Y + Height / 2;
    }

    /// <summary>v60: tile centre from OCR split words: "Default"
    /// with "text" adjacent (right or below) inside the left panel
    /// (x &lt; 35% width, y &lt; 45% height). Exact phrase OCR fails
    /// because the words land on separate lines/boxes.</summary>
    public static (int X, int Y)? FindDefaultTextTile(
        IReadOnlyList<OcrWord> words, int screenW, int screenH)
    {
        foreach (var d in words.Where(w => N(w.Text) == "default" &&
                     w.CenterX < screenW * 0.35 &&
                     w.CenterY < screenH * 0.45))
        {
            var t = words.FirstOrDefault(w => N(w.Text) == "text" &&
                Math.Abs(w.CenterY - d.CenterY) <=
                    Math.Max(24, d.Height * 2) &&
                w.CenterX > d.CenterX &&
                w.CenterX - d.CenterX < screenW * 0.15 ||
                N(w.Text) == "text" &&
                Math.Abs(w.CenterX - d.CenterX) <=
                    Math.Max(40, d.Width) &&
                w.CenterY > d.CenterY &&
                w.CenterY - d.CenterY < screenH * 0.08);
            if (t.Text is not null)
                return ((d.CenterX + t.CenterX) / 2,
                        (d.CenterY + t.CenterY) / 2);
        }
        return null;
    }

    /// <summary>Geometry fallback from live screenshot (1366x768:
    /// tile ~170,140), scaled to the actual screen.</summary>
    public static (int X, int Y) TileGeometryPoint(int sw, int sh) =>
        ((int)(sw * 170.0 / 1366), (int)(sh * 140.0 / 768));

    public static (int X, int Y) TimelinePoint(int sw, int sh) =>
        ((int)(sw * 0.40), (int)(sh * 0.82));

    public static (int X, int Y) PlayerPoint(int sw, int sh) =>
        (sw / 2, (int)(sh * 0.35));

    /// <summary>Text element present OUTSIDE the left panel (the
    /// tile itself reads "Default text" there and must not count):
    /// OCR word Default/target in player or timeline region.</summary>
    public static bool TextAppearedOutsidePanel(
        IReadOnlyList<OcrWord> words, string target, int screenW)
    {
        var wanted = N(target);
        return words.Any(w => w.CenterX > screenW * 0.25 &&
            (N(w.Text) == "default" ||
             (wanted.Length > 0 && N(w.Text).Contains(wanted))));
    }

    /// <summary>v61: right-panel Basic edit box geometry from live
    /// screenshot (x~85%, y~20%).</summary>
    public static (int X, int Y) RightPanelEditPoint(int sw, int sh) =>
        ((int)(sw * 0.85), (int)(sh * 0.20));

    /// <summary>v61: OCR "Default text" (phrase or split words) in
    /// the RIGHT third, upper half = Basic edit box. Player/timeline
    /// copies (centre/bottom) and the left tile must not match.</summary>
    public static (int X, int Y)? FindRightPanelEditBox(
        IReadOnlyList<OcrWord> words, int screenW, int screenH)
    {
        bool InBox(OcrWord w) => w.CenterX > screenW * 2 / 3 &&
            w.CenterY > screenH * 0.05 &&
            w.CenterY < screenH * 0.50;
        foreach (var w in words.Where(InBox))
            if (IsDefaultTextLabel(w.Text))
                return (w.CenterX, w.CenterY);
        foreach (var d in words.Where(w => InBox(w) &&
                     N(w.Text) == "default"))
        {
            var t = words.FirstOrDefault(w => InBox(w) &&
                N(w.Text) == "text" &&
                Math.Abs(w.CenterY - d.CenterY) <=
                    Math.Max(24, d.Height * 2) &&
                w.CenterX > d.CenterX &&
                w.CenterX - d.CenterX < screenW * 0.15);
            if (t.Text is not null)
                return ((d.CenterX + t.CenterX) / 2,
                        (d.CenterY + t.CenterY) / 2);
        }
        return null;
    }

    /// <summary>A text element/edit field exists: an Edit whose
    /// name/value mentions text/default text/the target, or any
    /// element carrying the exact target text.</summary>
    public static BbElement? FindTextEditField(
        IReadOnlyList<BbElement> elements, string target,
        int screenW = 0)
    {
        var wanted = N(target);
        var candidates = elements.Where(e =>
            e.Role.Contains("Edit", StringComparison.OrdinalIgnoreCase) &&
            (N(e.Name).Contains("text") ||
             N(e.Value).Contains(N("Default text")) ||
             (wanted.Length > 0 &&
              (N(e.Name).Contains(wanted) ||
               N(e.Value).Contains(wanted)))));
        // v61: Basic edit box is in the right panel; prefer it over
        // any other text-ish Edit (search boxes etc.).
        if (screenW > 0)
            return candidates
                .OrderByDescending(e => e.CenterX > screenW * 2 / 3)
                .ThenByDescending(e =>
                    N(e.Value).Contains(N("Default text")))
                .FirstOrDefault();
        return candidates.FirstOrDefault();
    }

    public static bool TextElementAppeared(
        IReadOnlyList<BbElement> elements, string target,
        IEnumerable<string>? ocrTexts = null)
    {
        if (FindTextEditField(elements, target) is not null)
            return true;
        // Timeline clip / preview placeholder read by OCR.
        return (ocrTexts ?? Enumerable.Empty<string>()).Any(t =>
            IsDefaultTextLabel(t) ||
            (target.Length > 0 && N(t).Contains(N(target))));
    }

    /// <summary>Final evidence: exact target read back from UIA
    /// name/value or OCR text. The "Default text" placeholder alone
    /// never verifies a different requested text.</summary>
    public static bool TextVerified(
        IReadOnlyList<BbElement> elements, string target,
        IEnumerable<string>? ocrTexts = null)
    {
        if (target.Length == 0) return false;
        var wanted = N(target);
        if (elements.Any(e => N(e.Name).Contains(wanted) ||
                              N(e.Value).Contains(wanted)))
            return true;
        return (ocrTexts ?? Enumerable.Empty<string>())
            .Any(t => N(t).Contains(wanted));
    }
}

/// <summary>v59 Chrome search-result completion: "search X and click
/// the first result" is done in code once a click on the search page
/// navigates the title away from search results. The model kept
/// wandering the destination site (17 rounds, deadline) because
/// nothing told it the task ended at navigation.</summary>
public static class SearchResultPolicy
{
    public static bool FirstResultAsked(string? request)
    {
        var n = FastCommands.Normalize(request ?? "");
        var first = n.Contains(FastCommands.Normalize("اول نتيجة")) ||
            n.Contains(FastCommands.Normalize("أول نتيجة")) ||
            n.Contains("first result") ||
            n.Contains(FastCommands.Normalize("اول رابط")) ||
            n.Contains("first link");
        var click = n.Contains(FastCommands.Normalize("اضغط")) ||
            n.Contains(FastCommands.Normalize("افتح")) ||
            n.Contains("click") || n.Contains("open");
        return first && click;
    }

    public static bool IsSearchTitle(string? title)
    {
        var n = FastCommands.Normalize(title ?? "");
        return n.Contains(FastCommands.Normalize("بحث Google")) ||
            n.Contains("google search") ||
            n.Contains("- بحث") ||
            n.Contains("search results") ||
            n.Contains(FastCommands.Normalize("نتائج البحث"));
    }

    /// <summary>v61: a first-result click must land on the first
    /// ORGANIC result title link. Live failure: model clicked a
    /// download/WPS entry, a zip downloaded, title stayed on
    /// search and it wandered. Download/install/ad/file labels are
    /// never the organic result.</summary>
    public static bool IsDownloadOrAdLabel(string? label)
    {
        var n = FastCommands.Normalize(label ?? "");
        if (n.Length == 0) return false;
        string[] bad = { "download", "installer", "setup.exe",
            ".zip", ".exe", ".msi", ".dmg", ".apk", ".rar",
            "sponsored", "advertisement", "wps office download" };
        if (bad.Any(b => n.Contains(b))) return true;
        string[] badAr = { "تنزيل", "تحميل", "تثبيت", "إعلان",
            "اعلان", "ممول" };
        if (badAr.Any(b => n.Contains(FastCommands.Normalize(b))))
            return true;
        // Standalone ad marker, not a substring of a real title.
        return n == "ad" || n.StartsWith("ad ") ||
               n.EndsWith(" ad");
    }

    /// <summary>Gate feedback for a forbidden first-result click,
    /// else null. Checks the model label and the resolved UIA
    /// element name/value (hrefs surface there).</summary>
    public static string? ValidateClick(string? request,
        string? beforeTitle, string? label,
        string? elementName = null, string? elementValue = null)
    {
        if (!FirstResultAsked(request) ||
            !IsSearchTitle(beforeTitle)) return null;
        if (IsDownloadOrAdLabel(label) ||
            IsDownloadOrAdLabel(elementName) ||
            IsDownloadOrAdLabel(elementValue))
            return "blocked:search_result_download_or_ad that " +
                "click is a download/install/ad entry, not the " +
                "first organic result; click the first organic " +
                "result TITLE link instead, never a Download " +
                "button, sponsored/ad entry, or file link";
        return null;
    }

    public static string PromptNote(string? request) =>
        FirstResultAsked(request)
            ? "SEARCH RESULT: click the first ORGANIC result " +
              "title link ONCE. Never click Download/install " +
              "buttons, sponsored/ad entries, or file (.zip/.exe) " +
              "links. The task ends when the page title leaves " +
              "the search results. "
            : "";

    /// <summary>Terminate only when we were ON a search page, a click
    /// executed OK, and the title is now a different non-search page.
    /// Same title, still-search, or no click = keep working.</summary>
    public static bool ShouldTerminate(string? request,
        string? beforeTitle, string? afterTitle, bool clickOk)
    {
        if (!clickOk || !FirstResultAsked(request)) return false;
        if (!IsSearchTitle(beforeTitle)) return false;
        if (string.IsNullOrWhiteSpace(afterTitle)) return false;
        if (IsSearchTitle(afterTitle)) return false;
        return FastCommands.Normalize(beforeTitle) !=
               FastCommands.Normalize(afterTitle);
    }
}
