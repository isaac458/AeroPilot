namespace AeroPilot.Core;

/// <summary>One UIA element as the Blockbench policy sees it (host maps
/// its snapshot; Core stays UI-free and unit-testable).</summary>
public sealed record BbElement(string Name, string Role,
    string Value = "", bool Focused = false, bool Enabled = true,
    int Id = 0, int X = 0, int Y = 0, int Width = 0, int Height = 0,
    bool Selected = false)
{
    public bool HasBounds => Width > 0 && Height > 0;
    public int CenterX => X + Width / 2;
    public int CenterY => Y + Height / 2;
}

/// <summary>
/// Blockbench cube rename/resize state (v26 root-cause fix). The hard
/// test failed three ways at once:
///  1. "Confirm" was OCR-clicked repeatedly with NO dialog open —
///     OCR found the word somewhere on screen and grounding treated
///     it as the button. A confirm click is now legal ONLY when an
///     exact, enabled UIA Button with that name exists in the
///     snapshot; OCR/vision confirm clicks are forbidden outright.
///  2. The new name was typed into the Document (the whole Electron
///     canvas is a Document, so TypeFocus picked it) and accepted
///     unverified on screen-change. Typing the target name/numbers
///     now requires a name/size field label, and done requires the
///     name read back from a UIA element (outliner entry, or the
///     Name field's value) — never screen-change alone.
///  3. Resize had no target and no readback. Target dimensions are
///     parsed from the request (16x16x16, "size 32", أكبر/أصغر) and
///     done requires the size fields' UIA values to match (or, for
///     bigger/smaller with no number, to differ from the baseline
///     captured before the task).
/// Rename route the prompt/state enforce: click the cube in the
/// outliner, double-click it (or F2) for inline rename — or click
/// the Name field — type, Enter, read the name back. Resize route:
/// the Size X/Y/Z fields in Element properties, set each, read back.
/// </summary>
public sealed class BlockbenchTaskState
{
    public bool IsEdit { get; }
    /// <summary>Target element name, "" when no rename asked.</summary>
    public string TargetName { get; } = "";
    /// <summary>Target size values (1-3), empty when only a
    /// bigger/smaller direction was asked.</summary>
    public IReadOnlyList<double> TargetSize { get; } =
        Array.Empty<double>();
    public bool ResizeAsked { get; }
    public bool RenameAsked => TargetName.Length > 0;
    /// <summary>v76: complete multi-part rocket design
    /// (body/nose/2 fins/window), built deterministically.
    /// Distinct from renaming one cube "rocket".</summary>
    public bool IsRocketDesign { get; }
    /// <summary>+1 bigger, -1 smaller, 0 = explicit size / none.
    /// Needed by the deterministic workflow: «وكبره» carries no
    /// number, so code must derive the new size from the baseline
    /// instead of asking the model to invent one.</summary>
    public int ResizeDirection { get; }

    private static readonly string[] ConfirmLabels =
        { "confirm", "تأكيد", "تاكيد", "موافق", "ok", "yes", "نعم",
          "apply", "تطبيق" };

    public BlockbenchTaskState(string? request)
    {
        var raw = (request ?? "").Trim();
        var n = FastCommands.Normalize(raw);
        if (n.Length == 0) return;
        var mentionsApp = n.Contains("blockbench") ||
            n.Contains(FastCommands.Normalize("بلوك بانش")) ||
            n.Contains(FastCommands.Normalize("بلوكبانش"));
        var renameVerb = new[]
            { "rename", "سمي", "سميه", "سمية", "غير اسم", "غيّر اسم",
              "بدل اسم", "اسمه", "named", "name it" }
            .Any(w => n.Contains(FastCommands.Normalize(w)));
        var resizeVerb = new[]
            { "resize", "size", "حجم", "المقاس", "مقاس", "كبر", "كبّر",
              "صغر", "صغّر", "bigger", "smaller", "enlarge", "shrink",
              "وسع", "ضيق" }
            .Any(w => n.Contains(FastCommands.Normalize(w)));
        var cube = n.Contains("cube") ||
            n.Contains(FastCommands.Normalize("مكعب"));
        // v58: a web search ABOUT Blockbench is not a Blockbench
        // edit. Test9 Chrome search opened the app, then BB policy
        // hijacked the task. Search context (browser/search verb)
        // with no cube edit verb = mention only, never policy.
        var searchContext = new[]
            { "ابحث", "بحث", "search", "google", "جوجل", "youtube",
              "يوتيوب", "chrome", "كروم", "browser", "متصفح" }
            .Any(w => n.Contains(FastCommands.Normalize(w)));
        IsRocketDesign = BlockbenchRocket.IsDesignRequest(raw);
        IsEdit = IsRocketDesign ||
            ((mentionsApp || cube) && (renameVerb || resizeVerb) &&
            !(searchContext && !cube));
        if (!IsEdit) return;
        // A rocket design is not a rename/resize of one cube:
        // TargetName/TargetSize stay empty so the single-cube
        // path can never claim it.
        if (IsRocketDesign) return;
        ResizeAsked = resizeVerb;
        if (renameVerb) TargetName = ParseTargetName(raw);
        if (resizeVerb) TargetSize = ParseTargetSize(raw);
        if (resizeVerb && TargetSize.Count == 0)
        {
            var bigger = new[] { "كبر", "كبّر", "bigger", "enlarge",
                    "وسع" }.Any(w =>
                n.Contains(FastCommands.Normalize(w)));
            var smaller = new[] { "صغر", "صغّر", "smaller",
                    "shrink", "ضيق" }.Any(w =>
                n.Contains(FastCommands.Normalize(w)));
            ResizeDirection = bigger && !smaller ? 1
                : smaller && !bigger ? -1 : 0;
        }
    }

    private static string ParseTargetName(string raw)
    {
        var words = raw.Split(new[] { ' ', '\t', '"', '\'', '«', '»' },
            StringSplitOptions.RemoveEmptyEntries);
        var markers = new[] { "to", "into", "named", "إلى", "الى",
            "اسمه", "سميه", "سمية", "سمي" }
            .Select(FastCommands.Normalize).ToHashSet();
        var stop = new[] { "و", "ثم", "and", "then", "resize", "size",
            "حجم", "كبر", "صغر", "bigger", "smaller", "وكبره", "وكبر",
            "وصغره", "وصغر", "كبره", "صغره" }
            .Select(FastCommands.Normalize).ToHashSet();
        // Compound Arabic attaches the conjunction: «وسميه rocket
        // وكبره» — the marker token is وسميه, never سميه, so the
        // rename target parsed empty while resize (substring)
        // matched. Strip leading و/ف from marker AND stop tokens.
        static string StripConj(string w)
        {
            var t = FastCommands.Normalize(w);
            while (t.Length > 2 && t[0] is 'و' or 'ف') t = t[1..];
            return t;
        }
        var skipObject = new[] { "the", "cube", "cuboid", "mesh", "block",
            "object", "element", "المكعب", "مكعب", "الشكل", "شكل", "العنصر", "عنصر" }
            .Select(FastCommands.Normalize).ToHashSet();
        for (var i = 0; i < words.Length - 1; i++)
        {
            if (!markers.Contains(StripConj(words[i])))
                continue;
            var name = new List<string>();
            for (var j = i + 1; j < words.Length && name.Count < 3; j++)
            {
                var w = words[j].Trim('.', ',', '،', '!', '?', '؟');
                if (w.Length == 0 ||
                    stop.Contains(StripConj(w)) ||
                    double.TryParse(w, out _))
                    break;
                if (name.Count == 0 && skipObject.Contains(FastCommands.Normalize(w)))
                    continue;
                name.Add(w);
            }
            if (name.Count > 0) return string.Join(' ', name);
        }
        return "";
    }

    private static IReadOnlyList<double> ParseTargetSize(string raw)
    {
        // 16x16x16 / 16×16×16 / 16,16,16 first, then a lone number
        // after a size word, then any lone number in the request.
        var cleaned = raw.Replace('×', 'x').Replace('✕', 'x');
        foreach (var token in cleaned.Split(
                     new[] { ' ', '\t', ';', '؛' },
                     StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = token.Trim('.', '(', ')')
                .Split(new[] { 'x', 'X', ',' },
                    StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length is >= 2 and <= 3 &&
                parts.All(p => double.TryParse(p,
                    System.Globalization.NumberStyles.Any,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out _)))
                return parts.Select(p => double.Parse(p,
                    System.Globalization.CultureInfo.InvariantCulture))
                    .ToList();
        }
        var words = cleaned.Split(' ',
            StringSplitOptions.RemoveEmptyEntries);
        var sizeWords = new[] { "size", "حجم", "المقاس", "مقاس", "to",
            "إلى", "الى" }.Select(FastCommands.Normalize).ToHashSet();
        double? lone = null;
        for (var i = 0; i < words.Length; i++)
        {
            var w = words[i].Trim('.', ',', '،');
            if (!double.TryParse(w,
                    System.Globalization.NumberStyles.Any,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var v))
                continue;
            lone ??= v;
            if (i > 0 && sizeWords.Contains(
                    FastCommands.Normalize(words[i - 1])))
                return new[] { v };
        }
        return lone is { } one ? new[] { one } : Array.Empty<double>();
    }

    // ---- Confirm guard ------------------------------------------------

    public static bool IsConfirmLabel(string? label) =>
        ConfirmLabels.Any(c => FastCommands.Normalize(c) ==
            FastCommands.Normalize(label ?? ""));

    /// <summary>An exact, enabled UIA Button with the confirm name.
    /// Exactly one: zero = no dialog (OCR must not invent it), more
    /// than one = ambiguous, never guess.</summary>
    public static BbElement? ConfirmButton(
        IEnumerable<BbElement> elements, string? label)
    {
        var wanted = FastCommands.Normalize(label ?? "");
        var hits = elements.Where(e => e.Enabled &&
            e.Role.Equals("Button", StringComparison.OrdinalIgnoreCase) &&
            FastCommands.Normalize(e.Name) == wanted).ToList();
        return hits.Count == 1 ? hits[0] : null;
    }

    // ---- verification ---------------------------------------------------

    /// <summary>Size field values in X order — the SAME finder the
    /// deterministic workflow writes through (geometry row in the
    /// right/bottom properties panel, then document order), so
    /// verification can never read a different row than the one
    /// that was set.</summary>
    public static IReadOnlyList<double> SizeFieldValues(
        IReadOnlyList<BbElement> elements) =>
        BlockbenchWorkflow.FindSizeFields(elements)
            .Select(e => BlockbenchWorkflow.NumericValue(e)
                ?? double.NaN)
            .Where(v => !double.IsNaN(v)).ToList();

    public bool NameVerified(IReadOnlyList<BbElement> elements,
        int screenWidth = 0, int screenHeight = 0)
    {
        if (!RenameAsked) return true;
        // v32: the new-project dialog's File Name field holds the
        // project name — typing/reading "rocket" there is not a
        // cube rename, and with the dialog open no cube exists
        // yet, so nothing here can verify.
        if (BlockbenchWorkflow.IsNewProjectDialog(elements,
                screenWidth, screenHeight))
            return false;
        var wanted = FastCommands.Normalize(TargetName);
        // Outliner entry: a non-input element carrying the target
        // as an EXACT token ("visibility rocket" yes,
        // "rocketrocket" — the v30 append — never).
        // v36: outliner-row evidence only. Any-element matching
        // let the project title/tab ("rocket - Blockbench")
        // verify the rename with no cube present, which silently
        // suppressed deterministic Add Cube.
        // v42: a mesh row named rocket is not the cuboid;
        // only a cuboid/exact non-mesh row verifies.
        if (BlockbenchWorkflow.RenameAlreadyExact(elements,
                TargetName, screenWidth, screenHeight))
            return true;
        // Name field readback (v43): exact field value counts
        // only with a real cuboid row present — a mesh named
        // rocket in ELEMENT never verifies a cuboid rename.
        _ = wanted;
        return BlockbenchWorkflow.RenameVerifiedAfterSetValue(
            elements, TargetName, screenWidth, screenHeight);
    }

    public bool SizeVerified(IReadOnlyList<BbElement> elements,
        IReadOnlyList<double>? baseline = null)
    {
        if (!ResizeAsked) return true;
        var values = SizeFieldValues(elements);
        if (TargetSize.Count > 0)
        {
            if (values.Count >= TargetSize.Count &&
                TargetSize.SequenceEqual(
                    values.Take(TargetSize.Count)))
                return true;
            // Fallback: the exact values among numeric edits, in
            // order (size inputs unnamed and no Size label captured).
            var numeric = elements
                .Where(BlockbenchWorkflow.IsNumericField)
                .Select(e => BlockbenchWorkflow.NumericValue(e)
                    ?? double.NaN)
                .Where(v => !double.IsNaN(v)).ToList();
            for (var i = 0; i + TargetSize.Count <= numeric.Count; i++)
                if (TargetSize.SequenceEqual(
                        numeric.Skip(i).Take(TargetSize.Count)))
                    return true;
            return false;
        }
        // Bigger/smaller with no number: EVERY field must have
        // moved in the asked direction from baseline. v55 log:
        // 4x2x4 from 2x2x2 counted verified on "differs" alone
        // while Y never changed. Partial resize is not done.
        if (baseline is not { Count: > 0 } ||
            values.Count < baseline.Count)
            return false;
        return ResizeDirection switch
        {
            > 0 => values.Take(baseline.Count)
                .Zip(baseline, (v, b) => v > b).All(x => x),
            < 0 => values.Take(baseline.Count)
                .Zip(baseline, (v, b) => v < b).All(x => x),
            _ => !values.SequenceEqual(baseline),
        };
    }

    // v56: screen dims threaded through — Verified/Missing
    // previously dropped them, so final verification judged
    // the exact row with different geometry than the workflow
    // that selected it.
    public bool Verified(IReadOnlyList<BbElement> elements,
        IReadOnlyList<double>? baseline = null,
        int screenWidth = 0, int screenHeight = 0) =>
        // v76 rocket: one snapshot shows only the SELECTED
        // part's transform, so names alone must never verify
        // here. The host loop verifies each part's Size +
        // Position while selected and returns Done itself.
        !IsRocketDesign &&
        NameVerified(elements, screenWidth, screenHeight) &&
        SizeVerified(elements, baseline);

    public string Missing(IReadOnlyList<BbElement> elements,
        IReadOnlyList<double>? baseline = null,
        int screenWidth = 0, int screenHeight = 0)
    {
        var missing = new List<string>();
        if (IsRocketDesign)
        {
            foreach (var part in BlockbenchRocket.MissingParts(
                         elements, screenWidth, screenHeight))
                missing.Add($"rocket part \"{part.Name}\" not " +
                            "in the outliner");
            if (missing.Count == 0)
                missing.Add("rocket part transforms not yet " +
                            "verified per selected part");
            return string.Join("; ", missing);
        }
        if (!NameVerified(elements, screenWidth, screenHeight))
            missing.Add($"name \"{TargetName}\" not read back from " +
                        "the outliner/Name field");
        if (!SizeVerified(elements, baseline))
            missing.Add(TargetSize.Count > 0
                ? $"size fields do not read " +
                  string.Join("x", TargetSize)
                : "size fields unchanged from baseline");
        return string.Join("; ", missing);
    }

    // ---- action gate ------------------------------------------------------

    /// <summary>Reject the actions that caused the hard-test failure:
    /// confirm clicks with no exact UIA button, and typing the name /
    /// size numbers anywhere but a name/size field. Null = allowed.</summary>
    public string? Validate(DesktopAction a,
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0)
    {
        if (!IsEdit) return null;
        var kind = a.Kind.Trim().ToLowerInvariant();
        // v57 (verified live): Ctrl+A in a Size field is
        // Blockbench's deselect-all shortcut (counter 0/3),
        // not field select-all -- Y never changed (8x2x8).
        // Rename still uses ctrl+a in the name field, so the
        // block applies only when no rename is pending.
        if (kind == "press" && ResizeAsked && !RenameAsked &&
            a.Keys.Replace(" ", "").ToLowerInvariant() == "ctrl+a")
            return "blocked:blockbench_resize never press ctrl+a " +
                   "for Size fields -- it deselects ALL elements " +
                   "(0/N). Click the Size field (value " +
                   "auto-selects), type the value, press enter; " +
                   "clear with home then shift+end if needed";
        // v76 rocket: same deselect-all trap in every
        // TRANSFORM field; code builds the parts, the model
        // is fallback only and must not lose the selection.
        if (kind == "press" && IsRocketDesign &&
            a.Keys.Replace(" ", "").ToLowerInvariant() == "ctrl+a")
            return "blocked:blockbench_rocket never press ctrl+a " +
                   "-- it deselects ALL elements (0/N). Click a " +
                   "field (value auto-selects), type, enter; " +
                   "clear with home then shift+end";
        // v31: no Tools/Sessions/Resources panels, no offscreen
        // element ids/coords — the model wandered there while the
        // properties panel was closed; code opens that panel.
        if (BlockbenchWorkflow.ForbiddenModelClick(a, elements,
                screenWidth, screenHeight) is { } forbidden)
            return forbidden;
        if (kind is "click" or "double" or "right" &&
            IsConfirmLabel(a.Label) &&
            ConfirmButton(elements, a.Label) is null)
            return "blocked:blockbench_confirm no exact UIA Button " +
                   $"\"{a.Label}\" in the snapshot — there is no " +
                   "dialog to confirm; OCR/vision confirm clicks " +
                   "are forbidden. Do the rename/resize step instead";
        if (kind == "type")
        {
            var label = FastCommands.Normalize(a.Label);
            var text = FastCommands.Normalize(a.Text);
            // "file name" contains "name" but names the project
            // file in the new-project dialog, never the cube.
            var nameField = !label.Contains("file name") &&
                !label.Contains("filename") &&
                (label.Contains("name") ||
                label.Contains(FastCommands.Normalize("اسم")) ||
                label.Contains("outliner"));
            var sizeField = label.Contains("size") ||
                label.Contains("width") || label.Contains("height") ||
                label.Contains("depth") || label.Contains("position") ||
                label.Contains(FastCommands.Normalize("حجم")) ||
                label.Contains(FastCommands.Normalize("موضع"));
            if (IsRocketDesign &&
                BlockbenchRocket.Parts.Any(p =>
                    text.Contains(FastCommands.Normalize(p.Name))) &&
                !BlockbenchRocket.Parts.Any(p =>
                    text == FastCommands.Normalize(p.Name) &&
                    nameField))
                return "blocked:blockbench_rocket type a part " +
                       "name exactly (" +
                       string.Join(", ", BlockbenchRocket.Parts
                           .Select(p => p.Name)) +
                       ") only into the inline rename/Name " +
                       "field with label=\"name\"";
            if (IsRocketDesign && a.Text.Any(char.IsDigit) &&
                a.Text.All(c => char.IsDigit(c) ||
                    c is '.' or '-' or ' ') && !sizeField)
                return "blocked:blockbench_rocket type numbers " +
                       "only into TRANSFORM Size/Position " +
                       "fields with label=\"size\"/\"position\"";
            if (RenameAsked &&
                text.Contains(FastCommands.Normalize(TargetName)) &&
                text != FastCommands.Normalize(TargetName))
                return "blocked:blockbench_rename type the exact " +
                       $"name \"{TargetName}\" only, after ctrl+a " +
                       "select-all in the rename/name field — " +
                       "appending to the existing text " +
                       "(rocketrocket) is not a rename";
            if (RenameAsked &&
                text.Contains(FastCommands.Normalize(TargetName)) &&
                !nameField)
                return "blocked:blockbench_rename type the name only " +
                       "into the inline rename (double-click the cube " +
                       "in the outliner, or F2) or the Name field — " +
                       "set label=\"name\"; typing into the Document/" +
                       "canvas does not rename anything";
            if (ResizeAsked && a.Text.Any(char.IsDigit) &&
                a.Text.All(c => char.IsDigit(c) || c is '.' or '-' or ' ') &&
                !sizeField)
                return "blocked:blockbench_resize type size numbers " +
                       "only into the Size X/Y/Z fields — set " +
                       "label=\"size\"; typing numbers into the " +
                       "canvas changes nothing";
        }
        return null;
    }

    public string PromptNote() => !IsEdit ? "" :
        IsRocketDesign
            ? "BLOCKBENCH_ROCKET complete multi-part design, " +
              "built and verified in code part by part: " +
              BlockbenchRocket.DescribeAll() + ". Each part is " +
              "a cuboid added via the outliner dropdown " +
              "(Adds a new cube, never Add Mesh), renamed " +
              "exactly, then Size + Position set in TRANSFORM " +
              "and read back while selected. NEVER press " +
              "ctrl+a (deselects all, 0/N); click a field, " +
              "type, enter. Done only when all five outliner " +
              "names and every part transform verify in code."
            : "BLOCKBENCH_EDIT " +
        (RenameAsked ? $"rename cube to \"{TargetName}\" " : "") +
        (ResizeAsked
            ? TargetSize.Count > 0
                ? $"resize to {string.Join("x", TargetSize)} "
                : "resize (bigger/smaller as asked) "
            : "") +
        ": click the cube in the outliner (bottom panel, " +
        "y>=400 only; never the top menu/mode-tab band y<120, " +
        "never the glyph Paint/Animate tabs), double-click it " +
        "(or press f2) for " +
        "inline rename, press ctrl+a FIRST, type the exact name " +
        "with label=\"name\", press enter; select the cube, then " +
        "set each Size field with label=\"size\": click the field " +
        "(its value auto-selects), type the value, press enter. " +
        "NEVER press ctrl+a in a Size field -- in Blockbench " +
        "that deselects ALL elements (counter 0/3) and the " +
        "value goes nowhere; if a value must be cleared use " +
        "home then shift+end. If the counter reads 0/N, click " +
        "the cube row to re-select it first. " +
        "NEVER click Tools/Sessions/Resources panels or any " +
        "element whose centre is offscreen (y beyond the screen " +
        "height is scrolled-out content, refused not clamped); " +
        "the Element/properties panel is opened in code. " +
        "Click Confirm ONLY if an exact Confirm button is in the UIA " +
        "list. Done is verified in code from the outliner name and " +
        "size field values — screen change alone never counts.";
}
