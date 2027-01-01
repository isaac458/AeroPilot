namespace AeroPilot.Core;

/// <summary>
/// v85 generic drawing planner. Unknown/weird subject («تنين»,
/// dragon, robot cat...) has no template: the deep model returns
/// a PARTS PLAN as JSON — name, shape
/// (rectangle|circle|triangle|line|polygon), colour, relative
/// box and/or relative points (0..1 of the canvas) — and code
/// renders it deterministically inside the detected canvas with
/// the same filled strokes + per-part colour/fill verification
/// as templates. The rendered part map is stored, so a later
/// edit («غيّر لون الجناح للأزرق») redraws that part's region in
/// the new colour instead of guessing where the wing is.
/// </summary>
public sealed record PlanPart(string Name, string Shape,
    string Color, double X, double Y, double W, double H,
    IReadOnlyList<(double X, double Y)> Points)
{
    public DrawPart ToDrawPart(bool arabic) => new(Name, Color,
        Color.Length == 0 ? "" :
            DrawTaskState.ColorLabelFor(Color, arabic), Shape);
}

public static class DrawPlanner
{
    private static readonly string[] Shapes =
        { "rectangle", "circle", "triangle", "line", "polygon" };

    public static string Prompt(string request) =>
        "You plan a simple filled drawing. Reply ONE JSON object only:\n" +
        "{\"parts\":[{\"name\":\"body\",\"shape\":\"polygon\"," +
        "\"color\":\"green\",\"x\":0.25,\"y\":0.45,\"w\":0.45,\"h\":0.25," +
        "\"points\":[[0.25,0.65],[0.45,0.45],[0.7,0.55],[0.65,0.7]]}]}\n" +
        "4-10 parts, back-to-front order (wings/tail before body, " +
        "head/eye last). shape: rectangle|circle|triangle|line|polygon. " +
        "color: one of red blue green black white yellow orange purple " +
        "pink brown gray. x,y,w,h and points are 0..1 relative to the " +
        "canvas; polygon/line need >=2 points inside their box. Make it " +
        "recognisable: distinct silhouette parts (body, head, wings, " +
        "tail, legs, eye...) with sensible proportions, all inside " +
        "eye/pupil parts MUST be black, never white. " +
        "0.05..0.95. Honour colours the user named.\n" +
        $"Draw: {request}";

    private static double Clamp01(double v) =>
        double.IsFinite(v) ? Math.Clamp(v, 0, 1) : 0;

    private static double Num(JsonElement e, string name,
        double fallback)
    {
        if (e.TryGetProperty(name, out var v))
        {
            if (v.ValueKind == JsonValueKind.Number &&
                v.TryGetDouble(out var d)) return d;
            if (v.ValueKind == JsonValueKind.String &&
                double.TryParse(v.GetString(),
                    NumberStyles.Any,
                    CultureInfo.InvariantCulture, out var s))
                return s;
        }
        return fallback;
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? "").Trim() : "";

    /// <summary>Parse + validate a model plan. Invalid parts are
    /// dropped, boxes clamped inside the canvas, unknown colours
    /// become "" (black at render), duplicate names suffixed so
    /// geometry lookup by name stays exact. Null when &lt;2 usable
    /// parts — caller falls back / fails honestly.</summary>
    public static IReadOnlyList<PlanPart>? Parse(string? json) =>
        ParseInternal(json, minParts: 2);

    private static IReadOnlyList<PlanPart>? ParseInternal(
        string? json, int minParts)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        var start = json.IndexOf('{');
        var end = json.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json[start..(end + 1)]); }
        catch { return null; }
        using (doc)
        {
            if (!doc.RootElement.TryGetProperty("parts", out var arr) ||
                arr.ValueKind != JsonValueKind.Array) return null;
            var parts = new List<PlanPart>();
            var names = new HashSet<string>(
                StringComparer.OrdinalIgnoreCase);
            foreach (var e in arr.EnumerateArray())
            {
                if (parts.Count >= 12) break;
                if (e.ValueKind != JsonValueKind.Object) continue;
                var name = Str(e, "name");
                if (name.Length == 0) name = $"part{parts.Count + 1}";
                if (name.Length > 40) name = name[..40];
                var baseName = name;
                for (var i = 2; !names.Add(name); i++)
                    name = $"{baseName}{i}";
                var shape = Str(e, "shape").ToLowerInvariant() switch
                {
                    "rect" or "square" => "rectangle",
                    "ellipse" or "oval" => "circle",
                    var s when Shapes.Contains(s) => s,
                    _ => "polygon",
                };
                var color = DrawTaskState.CanonicalColorForLabel(
                    Str(e, "color")) ?? "";
                var points = new List<(double, double)>();
                if (e.TryGetProperty("points", out var pts) &&
                    pts.ValueKind == JsonValueKind.Array)
                    foreach (var p in pts.EnumerateArray())
                    {
                        if (points.Count >= 24) break;
                        if (p.ValueKind == JsonValueKind.Array &&
                            p.GetArrayLength() >= 2 &&
                            p[0].TryGetDouble(out var px) &&
                            p[1].TryGetDouble(out var py))
                            points.Add((Clamp01(px), Clamp01(py)));
                        else if (p.ValueKind == JsonValueKind.Object)
                            points.Add((Clamp01(Num(p, "x", 0)),
                                Clamp01(Num(p, "y", 0))));
                    }
                double x, y, w, h;
                if (points.Count >= 2)
                {
                    x = points.Min(p => p.Item1);
                    y = points.Min(p => p.Item2);
                    w = points.Max(p => p.Item1) - x;
                    h = points.Max(p => p.Item2) - y;
                }
                else
                {
                    x = Clamp01(Num(e, "x", 0.3));
                    y = Clamp01(Num(e, "y", 0.3));
                    w = Clamp01(Num(e, "w", 0.3));
                    h = Clamp01(Num(e, "h", 0.3));
                    if (shape is "polygon" or "line")
                        shape = "rectangle"; // no points, no polygon
                }
                if (w < 0.03 || h < 0.03) continue; // invisible part
                x = Math.Min(x, 0.97 - w);
                y = Math.Min(y, 0.97 - h);
                parts.Add(new PlanPart(name, shape, color,
                    Math.Max(0.02, x), Math.Max(0.02, y), w, h,
                    points));
            }
            return parts.Count >= minParts ? NormalizePlan(parts) : null;
        }
    }

    /// <summary>v91: an eye/pupil planned white (or uncoloured)
    /// is invisible on the white canvas and its presence count
    /// is always zero, so every later preserve check called the
    /// canvas a mismatch. Eyes default black, in Parse (model
    /// plans AND stored maps) and on save.</summary>
    public static IReadOnlyList<PlanPart> NormalizePlan(
        IReadOnlyList<PlanPart> plan) => plan.Select(p =>
    {
        var n = p.Name.ToLowerInvariant();
        var eye = n.Contains("eye") || n.Contains("pupil");
        return eye && p.Color is "" or "white"
            ? p with { Color = "black" } : p;
    }).ToList();

    /// <summary>v91 preserve gate over the LATEST plan: every
    /// part (left_wing AND right_wing, each in its stored
    /// colour) must be present; returns missing part names.</summary>
    public static IReadOnlyList<string> MissingParts(
        IReadOnlyList<PlanPart> plan,
        IReadOnlyDictionary<string, int> counts,
        IReadOnlyDictionary<string, int> floors) =>
        NormalizePlan(plan).Where(x => x.Color.Length > 0 &&
            counts.GetValueOrDefault(x.Name) <
                floors.GetValueOrDefault(x.Name))
            .Select(x => x.Name).ToList();

    /// <summary>Deterministic geometry inside the canvas (inset
    /// so strokes never touch the edge). Circles squared.</summary>
    public static IReadOnlyList<DrawCanvas.PartGeometry> Geometry(
        DrawCanvas.Rect canvas, IReadOnlyList<PlanPart> plan)
    {
        var c = canvas.Inset(Math.Max(6,
            Math.Min(canvas.Width, canvas.Height) / 40));
        (int, int) Scale((double X, double Y) p) => (
            c.X + (int)(c.Width * p.X),
            c.Y + (int)(c.Height * p.Y));
        return plan.Select(p =>
        {
            var box = new DrawCanvas.Rect(
                c.X + (int)(c.Width * p.X),
                c.Y + (int)(c.Height * p.Y),
                Math.Max(10, (int)(c.Width * p.W)),
                Math.Max(10, (int)(c.Height * p.H)));
            if (p.Shape == "circle")
            {
                var side = Math.Min(box.Width, box.Height);
                box = new DrawCanvas.Rect(
                    box.X + (box.Width - side) / 2,
                    box.Y + (box.Height - side) / 2, side, side);
            }
            var pts = p.Points.Select(Scale).ToList();
            return new DrawCanvas.PartGeometry(p.Name, p.Shape,
                box, pts.Count >= 2 ? pts : null);
        }).ToList();
    }

    /// <summary>Known-shape fallback when the model plan fails
    /// for a dragon — body/wings/tail/head/eye, still rendered
    /// and verified by the same code path.</summary>
    public static IReadOnlyList<PlanPart>? Fallback(string request)
    {
        var n = FastCommands.Normalize(request);
        if (!n.Contains("dragon") &&
            !n.Contains(FastCommands.Normalize("تنين")))
            return null;
        PlanPart P(string name, string shape, string color,
            params (double, double)[] pts) => new(name, shape,
            color, pts.Min(p => p.Item1), pts.Min(p => p.Item2),
            pts.Max(p => p.Item1) - pts.Min(p => p.Item1),
            pts.Max(p => p.Item2) - pts.Min(p => p.Item2), pts);
        return new[]
        {
            P("tail", "polygon", "green",
                (0.08, 0.72), (0.30, 0.58), (0.34, 0.72),
                (0.16, 0.84)),
            P("wing", "polygon", "purple",
                (0.42, 0.48), (0.30, 0.12), (0.58, 0.18),
                (0.62, 0.44)),
            P("body", "polygon", "green",
                (0.28, 0.62), (0.48, 0.42), (0.72, 0.48),
                (0.70, 0.72), (0.42, 0.80)),
            P("head", "polygon", "green",
                (0.68, 0.50), (0.82, 0.30), (0.94, 0.38),
                (0.88, 0.56), (0.74, 0.62)),
            new PlanPart("eye", "circle", "black",
                0.82, 0.38, 0.05, 0.09,
                Array.Empty<(double, double)>()),
        };
    }

    // ---- stored part map + recolour edit ----

    public static string SerializeMap(string subject,
        IReadOnlyList<PlanPart> plan) => JsonSerializer.Serialize(
        new
        {
            subject,
            parts = NormalizePlan(plan).Select(p => new
            {
                name = p.Name, shape = p.Shape, color = p.Color,
                x = p.X, y = p.Y, w = p.W, h = p.H,
                points = p.Points.Select(q => new[] { q.X, q.Y }),
            }),
        });

    /// v94: stored map may shrink to 1 (or 0) parts after
    /// erasing; a model plan still needs >=2.
    public static IReadOnlyList<PlanPart>? ParseMap(string? json) =>
        ParseInternal(json, minParts: 0);

    // Part-name aliases so «الجناح» finds plan part "wing".
    private static readonly (string Canon, string[] Aliases)[] PartAliases =
    {
        ("wing", new[] { "wing", "wings", "جناح", "الجناح", "اجنحة", "أجنحة" }),
        ("body", new[] { "body", "جسم", "الجسم", "جسد" }),
        ("head", new[] { "head", "رأس", "الرأس", "راس" }),
        ("tail", new[] { "tail", "ذيل", "الذيل" }),
        ("eye", new[] { "eye", "عين", "العين" }),
        ("roof", new[] { "roof", "سقف", "السقف" }),
        ("door", new[] { "door", "باب", "الباب" }),
        ("foliage", new[] { "foliage", "leaves", "أوراق", "الأوراق" }),
        ("trunk", new[] { "trunk", "جذع", "الجذع" }),
    };

    public static PlanPart? FindPart(
        IReadOnlyList<PlanPart> plan, string request)
    {
        var n = " " + FastCommands.Normalize(request) + " ";
        foreach (var p in plan)
            if (n.Contains(" " +
                    FastCommands.Normalize(p.Name) + " ") ||
                n.Contains(FastCommands.Normalize(p.Name)))
                return p;
        foreach (var (canon, aliases) in PartAliases)
            if (aliases.Any(a => n.Contains(
                    FastCommands.Normalize(a))) &&
                plan.FirstOrDefault(p =>
                    FastCommands.Normalize(p.Name)
                        .Contains(canon)) is { } hit)
                return hit;
        return null;
    }

    /// <summary>«غيّر لون الجناح للأزرق» / "change the wing to
    /// blue": edit verb + stored part + colour. Null otherwise
    /// (a fresh draw request is not an edit).</summary>
    public static (PlanPart Part, string Color)? ParseRecolor(
        string request, IReadOnlyList<PlanPart> plan)
    {
        var n = FastCommands.Normalize(request);
        var edit = new[] { "غير", "غيّر", "بدل", "عدل", "عدّل",
                "change", "recolor", "recolour", "paint the",
                "لون" }
            .Any(w => n.Contains(FastCommands.Normalize(w)));
        if (!edit) return null;
        var color = DrawTaskState.CanonicalColorForLabel(request);
        var part = FindPart(plan, request);
        return color is not null && part is not null &&
            color != part.Color
            ? (part, color) : null;
    }

    /// <summary>One compound-edit step: recolour a stored part,
    /// or switch the Paint tool (applies to following steps).</summary>
    public sealed record DrawEditStep(string Kind, PlanPart? Part,
        string Color, string Tool, int Position);

    // Tool phrases in an edit request -> canonical tool.
    private static readonly (string Canon, string[] Phrases)[] ToolPhrases =
    {
        ("oil_brush", new[] { "فرشاة ألوان زيتية",
            "فرشاة الوان زيتية", "oil brush" }),
        ("watercolor", new[] { "ألوان مائية", "الوان مائية",
            "watercolor", "watercolour" }),
        ("pencil", new[] { "قلم رصاص", "pencil" }),
        ("marker", new[] { "قلم تحديد", "marker" }),
        ("calligraphy", new[] { "قلم الكتابة اليدوية",
            "calligraphy" }),
        ("pixel_pen", new[] { "قلم بتنسيق البكسل", "pixel pen" }),
        ("crayon", new[] { "كريون", "crayon" }),
        ("spray", new[] { "علبة رش", "spray can" }),
        ("fill", new[] { "أداة التعبئة", "fill tool" }),
        ("eraser", new[] { "الممحاة", "eraser" }),
    };

    /// <summary>v87 compound edit: EVERY step in order —
    /// «غيّر الجسم لبنفسجي وبدّل القلم لفرشاة ألوان زيتية ولون
    /// الرأس أصفر» = recolour body purple, switch oil brush,
    /// recolour head yellow (with the brush). Each colour pairs
    /// with the nearest part named before it (or just after it:
    /// «بنفسجي للجسم»); a tool step applies to the recolours
    /// after it. Empty when no edit verb / fresh draw.</summary>
    public static IReadOnlyList<DrawEditStep> ParseEdits(
        string request, IReadOnlyList<PlanPart> plan)
    {
        var n = FastCommands.Normalize(request);
        var eraseVerbs = new[] { "احذف", "امسح", "شيل", "ازل",
                "أزل", "حذف", "delete", "erase", "remove" };
        var editVerb = new[] { "غير", "بدل", "عدل", "استعمل",
                "استخدم", "change", "recolor", "recolour",
                "switch", "use", "paint the", "لون" }
            .Concat(eraseVerbs)
            .Any(w => n.Contains(FastCommands.Normalize(w)));
        if (!editVerb) return Array.Empty<DrawEditStep>();
        // Part mentions (plan names + aliases), with positions.
        var partHits = new List<(PlanPart Part, int Pos, int Len)>();
        void ScanPart(PlanPart part, string alias)
        {
            var a = FastCommands.Normalize(alias);
            if (a.Length == 0) return;
            for (var i = n.IndexOf(a, StringComparison.Ordinal);
                 i >= 0;
                 i = n.IndexOf(a, i + 1, StringComparison.Ordinal))
                partHits.Add((part, i, a.Length));
        }
        foreach (var part in plan)
        {
            ScanPart(part, part.Name);
            foreach (var (canon, aliases) in PartAliases)
                if (FastCommands.Normalize(part.Name)
                        .Contains(canon))
                    foreach (var a in aliases) ScanPart(part, a);
        }
        // Longest mention wins on overlap (الرأس over رأس).
        var parts = new List<(PlanPart, int, int)>();
        foreach (var h in partHits
                     .OrderByDescending(x => x.Len)
                     .ThenBy(x => x.Pos))
            if (!parts.Any(k => h.Pos < k.Item2 + k.Item3 &&
                    k.Item2 < h.Pos + h.Len))
                parts.Add((h.Part, h.Pos, h.Len));
        parts.Sort((a, b) => a.Item2.CompareTo(b.Item2));

        var steps = new List<DrawEditStep>();
        // v94 erase a stored part with the eraser («احذف
        // الذيل», "delete the tail"), NOT by drawing over it.
        // Parts named in the erase clause (until the next edit
        // verb) are targets; generic wing = both wings.
        var boundaryWords = new[] { "غير", "بدل", "عدل", "لون",
                "استعمل", "استخدم", "change", "recolor",
                "switch", "use" }.Concat(eraseVerbs)
            .Select(FastCommands.Normalize).ToList();
        var boundaries = new List<int>();
        foreach (var w in boundaryWords)
            for (var i = n.IndexOf(w, StringComparison.Ordinal);
                 i >= 0;
                 i = n.IndexOf(w, i + 1, StringComparison.Ordinal))
                boundaries.Add(i);
        var eraseSeen = new HashSet<string>();
        foreach (var verb in eraseVerbs)
        {
            var v = FastCommands.Normalize(verb);
            for (var i = n.IndexOf(v, StringComparison.Ordinal);
                 i >= 0;
                 i = n.IndexOf(v, i + 1, StringComparison.Ordinal))
            {
                var end = i + v.Length;
                var clauseEnd = boundaries
                    .Where(b => b >= end)
                    .DefaultIfEmpty(n.Length).Min();
                var hits = parts.Where(x => x.Item2 >= end &&
                        x.Item2 < Math.Min(clauseEnd, end + 80))
                    .ToList();
                if (hits.Count == 0)
                {
                    var clauseStart = boundaries
                        .Where(b => b < i)
                        .DefaultIfEmpty(0).Max();
                    var before = parts.Where(x =>
                            x.Item2 + x.Item3 <= i &&
                            x.Item2 >= clauseStart &&
                            i - (x.Item2 + x.Item3) <= 32)
                        .OrderByDescending(x => x.Item2)
                        .FirstOrDefault();
                    if (before.Item1 is not null)
                        hits.Add(before);
                }
                foreach (var hit in hits)
                    foreach (var member in
                             WingFamily(plan, hit.Item1, n))
                        if (eraseSeen.Add(member.Name))
                            steps.Add(new DrawEditStep("erase",
                                member, member.Color, "eraser",
                                Math.Min(i, hit.Item2)));
            }
        }
        var eraseTargets = steps.Where(x => x.Kind == "erase")
            .Select(x => x.Part!.Name).ToHashSet();
        var paired = new HashSet<string>();
        foreach (var (canon, pos, len) in
                 DrawTaskState.ColorMentions(request))
        {
            // Nearest part BEFORE the colour; else a part named
            // right after it («بنفسجي للجسم»).
            var before = parts.Where(x => x.Item2 + x.Item3 <= pos)
                .OrderByDescending(x => x.Item2).FirstOrDefault();
            var after = parts.Where(x =>
                    x.Item2 >= pos + len && x.Item2 - (pos + len) <= 24)
                .OrderBy(x => x.Item2).FirstOrDefault();
            var hit = before.Item1 is not null ? before : after;
            if (hit.Item1 is null) continue;
            // v91: generic «الجناحين/جناح» over a plan with
            // left_wing+right_wing recolours BOTH; a side named
            // in the request (left/right/يسار/يمين) stays single.
            var family = WingFamily(plan, hit.Item1, n);
            foreach (var member in family)
            {
                // «احذف الجناح الأحمر»: red describes the part
                // to erase, it is not a recolour instruction.
                if (eraseTargets.Contains(member.Name)) continue;
                if (!paired.Add(member.Name + "|" + canon))
                    continue;
                steps.Add(new DrawEditStep("recolor", member,
                    canon, "", Math.Min(hit.Item2, pos)));
            }
        }
        // v99: «احذف الذيل بالممحاة» — بالممحاة names the
        // INSTRUMENT of the erase, it is not a separate
        // tool-switch step. An erase step already selects
        // and verifies the eraser itself, so never emit a
        // redundant tool:eraser step beside it.
        foreach (var (canon, phrases) in ToolPhrases
                     .Where(t => eraseTargets.Count == 0 ||
                         t.Canon != "eraser"))
            foreach (var phrase in phrases)
            {
                var a = FastCommands.Normalize(phrase);
                var i = n.IndexOf(a, StringComparison.Ordinal);
                if (i >= 0 && !steps.Any(s =>
                        s.Kind == "tool" && s.Tool == canon))
                    steps.Add(new DrawEditStep("tool", null, "",
                        canon, i));
            }
        return steps.OrderBy(s => s.Position).ToList();
    }

    private static IReadOnlyList<PlanPart> WingFamily(
        IReadOnlyList<PlanPart> plan, PlanPart hit, string n)
    {
        if (!hit.Name.ToLowerInvariant().Contains("wing"))
            return new[] { hit };
        var sideNamed = new[] { "left", "right", "يسار", "يمين",
                "الايسر", "الايمن", "الأيسر", "الأيمن" }
            .Any(w => n.Contains(FastCommands.Normalize(w)));
        if (sideNamed) return new[] { hit };
        var wings = plan.Where(x => x.Name.ToLowerInvariant()
            .Contains("wing")).ToList();
        return wings.Count > 1 ? wings : new[] { hit };
    }

    /// v94: map after erasing a part — removed, so later
    /// preserve checks never demand the deleted part back.
    public static IReadOnlyList<PlanPart> Removed(
        IReadOnlyList<PlanPart> plan, string name) =>
        plan.Where(p => p.Name != name).ToList();

    public static IReadOnlyList<PlanPart> Recolored(
        IReadOnlyList<PlanPart> plan, string name, string color) =>
        plan.Select(p => p.Name == name
            ? p with { Color = color } : p).ToList();

    /// v95: map state the moment edit strokes have landed,
    /// BEFORE verification. Strokes already changed the
    /// canvas, so the stored map must follow even when
    /// verify then fails (old-colour fringe / partial
    /// erase) — otherwise the next edit's preserve check
    /// compares against the pre-edit colour / deleted part
    /// and aborts as canvas mismatch. color null = erased.
    /// Idempotent: a second pass yields the same map.
    public static IReadOnlyList<PlanPart> AfterEditStrokes(
        IReadOnlyList<PlanPart> plan, string name,
        string? color) =>
        color is null ? Removed(plan, name)
            : Recolored(plan, name, color);
}
