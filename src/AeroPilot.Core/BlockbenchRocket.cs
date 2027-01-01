namespace AeroPilot.Core;

/// <summary>One cuboid of the deterministic rocket (v76).
/// Position is Blockbench's min corner (live evidence: a 2x2x2
/// cube at Position -1,0,-1 is centred on X/Z with its base at
/// Y=0), Size is the extent on each axis.</summary>
public sealed record RocketPart(string Name,
    IReadOnlyList<double> Size, IReadOnlyList<double> Position);

/// <summary>
/// Complete multi-part rocket design (v76). Isaac's challenge
/// 2026-12-31: the old "rocket" was one enlarged cube named
/// rocket (32x8x32) — not a designed rocket. A design request
/// (صمّم صاروخ كامل / design a complete rocket) now builds five
/// named cuboids in code — body, nose, two fins, window — each
/// with an exact Size and Position, verified per part from the
/// outliner row + TRANSFORM field readback while that part is
/// selected. Screen change / model "done" never counts.
/// </summary>
public static class BlockbenchRocket
{
    // Names carry no underscore: IsChrome treats underscore
    // tokens as icon-font chrome and would hide the rows from
    // OutlinerCandidates. "rocket body" exact-token matches a
    // glyph-joined row the same way "rocket" does (v56).
    public static readonly IReadOnlyList<RocketPart> Parts =
        new[]
        {
            // Body: Y 4..20, centred on X/Z.
            new RocketPart("rocket body",
                new double[] { 8, 16, 8 },
                new double[] { -4, 4, -4 }),
            // Nose: stepped cap on top of the body, Y 20..26.
            new RocketPart("rocket nose",
                new double[] { 6, 6, 6 },
                new double[] { -3, 20, -3 }),
            // Fins: touch the body sides (X -6..-4 / 4..6),
            // base at Y=0, below the body bottom (Y=4).
            new RocketPart("rocket fin left",
                new double[] { 2, 8, 6 },
                new double[] { -6, 0, -3 }),
            new RocketPart("rocket fin right",
                new double[] { 2, 8, 6 },
                new double[] { 4, 0, -3 }),
            // Window: thin slab on the front face (Z 4..5),
            // upper body Y 14..18.
            new RocketPart("rocket window",
                new double[] { 4, 4, 1 },
                new double[] { -2, 14, 4 }),
        };

    /// <summary>True only for a DESIGN request for a rocket.
    /// Deliberately narrow, three ways:
    ///  - a web search about rockets/Blockbench is not a design;
    ///  - the old single-cube test («زيد مكعب وسميه rocket
    ///    وكبره») is a rename/resize, never a design — a cube +
    ///    rename request without كامل/complete/parts words
    ///    stays on the v57 path;
    ///  - merely mentioning صاروخ/rocket with no design verb
    ///    (open/delete/ask about it) is not a design.</summary>
    public static bool IsDesignRequest(string? request)
    {
        var n = FastCommands.Normalize(request ?? "");
        if (n.Length == 0) return false;
        bool Has(params string[] words) => words.Any(w =>
            n.Contains(FastCommands.Normalize(w)));
        var rocket = Has("صاروخ", "rocket");
        if (!rocket) return false;
        var design = Has("صمم", "تصميم", "design", "ابني", "بناء",
            "اصنع", "صنع", "اعمل", "سوي", "سوّي", "make", "build",
            "create", "كامل", "complete", "full", "اجزاء",
            "أجزاء", "parts", "multipart", "multi part");
        if (!design) return false;
        var search = Has("ابحث", "بحث", "search", "google",
            "جوجل", "youtube", "يوتيوب", "chrome", "كروم");
        var complete = Has("كامل", "complete", "full", "اجزاء",
            "أجزاء", "parts", "multipart", "multi part");
        if (search && !complete) return false;
        // Single-cube rename/resize mentioning rocket: only a
        // completeness word promotes it to a design.
        var singleCube = Has("مكعب", "cube") &&
            Has("سميه", "سمي", "rename", "named", "كبره", "كبر",
                "resize", "bigger");
        if (singleCube && !complete) return false;
        return true;
    }

    /// <summary>The outliner row carrying this exact part name
    /// (non-mesh, outliner zone, on-screen) or null.</summary>
    public static BbElement? FindPartRow(
        IReadOnlyList<BbElement> elements, string partName,
        int screenWidth = 0, int screenHeight = 0) =>
        BlockbenchWorkflow.OutlinerCandidates(elements, partName,
                screenWidth, screenHeight)
            .FirstOrDefault(e =>
                !BlockbenchWorkflow.IsMeshRow(e) &&
                BlockbenchWorkflow.HasExactToken(e.Name, partName));

    /// <summary>All five part names present on DISTINCT outliner
    /// rows. One row cannot satisfy two parts, and a mesh row
    /// named like a part never counts (no Size/Position).</summary>
    public static bool NamesVerified(
        IReadOnlyList<BbElement> elements,
        int screenWidth = 0, int screenHeight = 0) =>
        MissingParts(elements, screenWidth, screenHeight)
            .Count == 0;

    public static IReadOnlyList<RocketPart> MissingParts(
        IReadOnlyList<BbElement> elements,
        int screenWidth = 0, int screenHeight = 0)
    {
        var used = new HashSet<int>();
        var missing = new List<RocketPart>();
        foreach (var part in Parts)
        {
            var row = BlockbenchWorkflow.OutlinerCandidates(
                    elements, part.Name, screenWidth, screenHeight)
                .FirstOrDefault(e => !used.Contains(e.Id) &&
                    !BlockbenchWorkflow.IsMeshRow(e) &&
                    BlockbenchWorkflow.HasExactToken(e.Name,
                        part.Name));
            if (row is null) missing.Add(part);
            else used.Add(row.Id);
        }
        return missing;
    }

    /// <summary>Exact transform readback for the SELECTED part:
    /// all three Size and all three Position values equal the
    /// part spec. Partial (the v55 4x2x4 lesson) never counts.</summary>
    public static bool TransformVerified(RocketPart part,
        IReadOnlyList<double> sizeValues,
        IReadOnlyList<double> positionValues) =>
        sizeValues.Count >= 3 && positionValues.Count >= 3 &&
        part.Size.SequenceEqual(sizeValues.Take(3)) &&
        part.Position.SequenceEqual(positionValues.Take(3));

    public static string Describe(RocketPart part) =>
        $"{part.Name} size={string.Join("x", part.Size)} " +
        $"pos={string.Join(",", part.Position)}";

    public static string DescribeAll() =>
        string.Join("; ", Parts.Select(Describe));
}
