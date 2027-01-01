namespace AeroPilot.Core;

/// <summary>
/// Deterministic template drawing geometry (v69). Live failure:
/// the model dragged at 478,307 / 614,307 / 472,313 — mostly on
/// Paint's left grey panel — the canvas stayed blank, and
/// visible_change=false still ended in success. Template subjects
/// (house) must not use model coordinates at all: code detects
/// the actual white canvas rect (screenshot white-run cluster,
/// cross-checked against a large UIA canvas element), places
/// body/roof/door INSIDE it, and done requires the requested
/// colours' pixels inside that rect — never screen change.
/// </summary>
public static class DrawCanvas
{
    public sealed record Rgb(int R, int G, int B);
    public sealed record Rect(int X, int Y, int Width, int Height)
    {
        public int Right => X + Width;
        public int Bottom => Y + Height;
        public int Area => Width * Height;
        public bool Contains(int x, int y) =>
            x >= X && x < Right && y >= Y && y < Bottom;
        public Rect Inset(int m) => new(X + m, Y + m,
            Math.Max(1, Width - 2 * m), Math.Max(1, Height - 2 * m));
    }
    public sealed record PartGeometry(string Name, string Shape,
        Rect Box,
        IReadOnlyList<(int X, int Y)>? Points = null);

    public static bool IsWhite(Rgb p) =>
        p.R >= 232 && p.G >= 232 && p.B >= 232 &&
        Math.Max(p.R, Math.Max(p.G, p.B)) -
        Math.Min(p.R, Math.Min(p.G, p.B)) <= 20;

    /// <summary>Largest predominantly-white rectangle in a
    /// sampled screenshot (row-major pixels, sampled every
    /// <paramref name="step"/> screen px). v72: tolerant of
    /// coloured blobs already ON the canvas (the v70 oil-brush
    /// stamps): white runs in a row are bridged across non-white
    /// gaps up to ~1/4 of the width when white remains on both
    /// sides and the span stays mostly white, and a short band
    /// of fully-covered rows inside an established cluster does
    /// not split it. Median run edges keep a wider white toolbar
    /// row / panel button from stretching the rect, the grey
    /// tool panel alone never qualifies, and the final rect must
    /// still be >=42% white. Null when no rect covers at least
    /// ~20% of width and height.</summary>
    public static Rect? FindWhiteCanvas(IReadOnlyList<Rgb> pixels,
        int width, int height, int step = 1)
    {
        if (width <= 0 || height <= 0 ||
            pixels.Count < width * height) return null;
        var minRun = Math.Max(24, width / 5);
        var minSegment = Math.Max(6, width / 40);
        var bridgeGap = Math.Max(16, width / 4);
        var maxGapRows = Math.Max(4, height / 12);
        Rect? best = null;
        var cluster = new List<(int Y, int X1, int X2)>();
        var pendingGap = 0;
        void Flush()
        {
            if (cluster.Count == 0) return;
            var xs1 = cluster.Select(c => c.X1).OrderBy(v => v).ToList();
            var xs2 = cluster.Select(c => c.X2).OrderBy(v => v).ToList();
            var x1 = xs1[xs1.Count / 2];
            var x2 = xs2[xs2.Count / 2];
            var y1 = cluster[0].Y;
            var y2 = cluster[^1].Y + 1;
            var rect = new Rect(x1 * step, y1 * step,
                (x2 - x1) * step, (y2 - y1) * step);
            if (rect.Width >= width * step / 5 &&
                rect.Height >= height * step / 5)
            {
                long white = 0;
                for (var y = y1; y < y2; y++)
                    for (var x = x1; x < x2; x++)
                        if (IsWhite(pixels[y * width + x])) white++;
                var area = (long)(x2 - x1) * (y2 - y1);
                if (area > 0 && white * 100 >= area * 42 &&
                    (best is null || rect.Area > best.Area))
                    best = rect;
            }
            cluster.Clear();
            pendingGap = 0;
        }
        for (var y = 0; y < height; y++)
        {
            // White segments in this row, tiny specks dropped.
            var segments = new List<(int X1, int X2)>();
            var runStart = -1;
            for (var x = 0; x <= width; x++)
            {
                var white = x < width &&
                    IsWhite(pixels[y * width + x]);
                if (white && runStart < 0) runStart = x;
                if (!white && runStart >= 0)
                {
                    if (x - runStart >= minSegment)
                        segments.Add((runStart, x));
                    runStart = -1;
                }
            }
            // Bridge segments across a coloured blob: white on
            // both sides, gap bounded, span stays mostly white.
            var bestStart = -1; var bestEnd = -1; var bestWhite = 0;
            for (var i = 0; i < segments.Count; i++)
            {
                var x1 = segments[i].X1;
                var x2 = segments[i].X2;
                var whiteCount = x2 - x1;
                if (x2 - x1 >= minRun && whiteCount > bestWhite)
                {
                    bestWhite = whiteCount;
                    bestStart = x1; bestEnd = x2;
                }
                for (var j = i + 1; j < segments.Count; j++)
                {
                    if (segments[j].X1 - x2 > bridgeGap) break;
                    whiteCount += segments[j].X2 - segments[j].X1;
                    x2 = segments[j].X2;
                    if (x2 - x1 >= minRun &&
                        whiteCount * 100 >= (x2 - x1) * 45 &&
                        whiteCount > bestWhite)
                    {
                        bestWhite = whiteCount;
                        bestStart = x1; bestEnd = x2;
                    }
                }
            }
            if (bestStart < 0 || bestEnd - bestStart < minRun)
            {
                // A blob band covering the whole canvas width:
                // tolerate a short gap inside an established
                // cluster instead of splitting the canvas.
                if (cluster.Count >= Math.Max(8, height / 10) &&
                    pendingGap < maxGapRows)
                { pendingGap++; continue; }
                Flush();
                continue;
            }
            pendingGap = 0;
            if (cluster.Count > 0)
            {
                var prev = cluster[^1];
                var overlap = Math.Min(bestEnd, prev.X2) -
                    Math.Max(bestStart, prev.X1);
                var narrower = Math.Min(bestEnd - bestStart,
                    prev.X2 - prev.X1);
                if (overlap < narrower * 3 / 5) Flush();
            }
            cluster.Add((y, bestStart, bestEnd));
        }
        Flush();
        return best;
    }

    /// <summary>v80 canvas = bbox of the LARGEST white
    /// connected component, sidebar excluded. Live v79:
    /// rect 28,248,1220x372 swallowed Paint's left sidebar,
    /// blank canvas measured white_ratio=0.858 forever.
    /// Row-run bridging merged sidebar whites with the
    /// canvas; connected components cannot cross the grey
    /// gap. Pixels with screen x &lt; excludeLeftPx (the
    /// 260px tool sidebar) never join a component. Ratio =
    /// white share inside the component bbox: blank ~1.0,
    /// old strokes inside the bbox pull it under 0.98.</summary>
    public static (Rect? Rect, double Ratio) LargestWhiteComponent(
        IReadOnlyList<Rgb> pixels, int width, int height,
        int step = 4, int excludeLeftPx = 260)
    {
        if (width <= 0 || height <= 0 ||
            pixels.Count < width * height || step <= 0)
            return (null, 0);
        var minX = Math.Min(width,
            (excludeLeftPx + step - 1) / step);
        var seen = new bool[width * height];
        var stack = new Stack<int>();
        Rect? best = null;
        var bestCount = 0;
        for (var y = 0; y < height; y++)
        for (var x = minX; x < width; x++)
        {
            var start = y * width + x;
            if (seen[start] || !IsWhite(pixels[start])) continue;
            var count = 0;
            int x1 = x, x2 = x, y1 = y, y2 = y;
            seen[start] = true;
            stack.Push(start);
            while (stack.Count > 0)
            {
                var i = stack.Pop();
                var cx = i % width; var cy = i / width;
                count++;
                if (cx < x1) x1 = cx;
                if (cx > x2) x2 = cx;
                if (cy < y1) y1 = cy;
                if (cy > y2) y2 = cy;
                // 4-neighbours, never into the sidebar.
                if (cx > minX && !seen[i - 1] &&
                    IsWhite(pixels[i - 1]))
                { seen[i - 1] = true; stack.Push(i - 1); }
                if (cx + 1 < width && !seen[i + 1] &&
                    IsWhite(pixels[i + 1]))
                { seen[i + 1] = true; stack.Push(i + 1); }
                if (cy > 0 && !seen[i - width] &&
                    IsWhite(pixels[i - width]))
                { seen[i - width] = true; stack.Push(i - width); }
                if (cy + 1 < height && !seen[i + width] &&
                    IsWhite(pixels[i + width]))
                { seen[i + width] = true; stack.Push(i + width); }
            }
            // Canvas-sized only: >=20% of width and height.
            if (count > bestCount &&
                x2 - x1 + 1 >= width / 5 &&
                y2 - y1 + 1 >= height / 5)
            {
                bestCount = count;
                best = new Rect(x1 * step, y1 * step,
                    (x2 - x1 + 1) * step, (y2 - y1 + 1) * step);
            }
        }
        if (best is null) return (null, 0);
        long white = 0, total = 0;
        var bx1 = best.X / step; var bx2 = best.Right / step;
        var by1 = best.Y / step; var by2 = best.Bottom / step;
        for (var y = by1; y < by2 && y < height; y++)
            for (var x = bx1; x < bx2 && x < width; x++)
            {
                total++;
                if (IsWhite(pixels[y * width + x])) white++;
            }
        return (best, total == 0 ? 0 : (double)white / total);
    }

    /// <summary>Large UIA element that plausibly IS the canvas
    /// (named canvas/drawing/لوحة, or an unnamed Document/Pane/
    /// Custom/Image covering a big screen share). Whole-window
    /// elements and toolbar-height strips never qualify.</summary>
    public static Rect? FindCanvasElement(
        IReadOnlyList<BbElement> elements, int screenW, int screenH)
    {
        bool Named(BbElement e)
        {
            var n = FastCommands.Normalize(e.Name);
            return n.Contains("canvas") || n.Contains("drawing") ||
                n.Contains(FastCommands.Normalize("لوحة")) ||
                n.Contains(FastCommands.Normalize("رسم"));
        }
        return elements
            .Where(e => e.HasBounds && e.Enabled &&
                e.Width >= screenW / 4 && e.Height >= screenH / 4 &&
                e.Width < screenW * 98 / 100 &&
                e.X >= 0 && e.Y >= 0 &&
                e.X + e.Width <= screenW + 8 &&
                e.Y + e.Height <= screenH + 8 &&
                (Named(e) || e.Role is "Document" or "Pane" or
                    "Custom" or "Image" or "Group"))
            .OrderByDescending(Named)
            .ThenByDescending(e => (long)e.Width * e.Height)
            .Select(e => new Rect(e.X, e.Y, e.Width, e.Height))
            .FirstOrDefault();
    }

    /// <summary>White-rect ∩ UIA-canvas when they agree; otherwise
    /// whichever exists. Intersection keeps drags off both the
    /// grey panel and any white non-canvas chrome.</summary>
    public static Rect? Combine(Rect? white, Rect? uia)
    {
        if (white is null) return uia;
        if (uia is null) return white;
        var x = Math.Max(white.X, uia.X);
        var y = Math.Max(white.Y, uia.Y);
        var r = Math.Min(white.Right, uia.Right);
        var b = Math.Min(white.Bottom, uia.Bottom);
        if (r - x >= white.Width / 2 && b - y >= white.Height / 2)
            return new Rect(x, y, r - x, b - y);
        return white;
    }

    private static Rect Rel(Rect c, double x1, double y1,
        double x2, double y2) => new(
        c.X + (int)(c.Width * x1), c.Y + (int)(c.Height * y1),
        Math.Max(8, (int)(c.Width * (x2 - x1))),
        Math.Max(8, (int)(c.Height * (y2 - y1))));

    /// <summary>House parts inside the canvas: body rectangle,
    /// roof triangle sitting on the body, door rectangle inside
    /// the body — all strictly within an inset canvas.</summary>
    public static IReadOnlyList<PartGeometry> HouseGeometry(Rect canvas)
    {
        var c = canvas.Inset(Math.Max(6,
            Math.Min(canvas.Width, canvas.Height) / 40));
        return new[]
        {
            new PartGeometry("body", "rectangle",
                Rel(c, .30, .45, .70, .86)),
            new PartGeometry("roof", "triangle",
                Rel(c, .24, .18, .76, .45)),
            new PartGeometry("door", "rectangle",
                Rel(c, .45, .62, .57, .86)),
        };
    }

    /// <summary>v77 generalized template geometry: ANY parsed
    /// parts (tree/car/flower/sun/boat/rocket drawing, or a
    /// free multi-part request) get deterministic boxes inside
    /// the canvas — first part large centre, later parts nested
    /// /offset so the composition reads as one picture, never
    /// model coordinates. House keeps its exact geometry.</summary>
    public static IReadOnlyList<PartGeometry> GenericGeometry(
        Rect canvas, IReadOnlyList<DrawPart> parts)
    {
        // v78 tree: foliage circle on top, narrow trunk below
        // centre — generic slots put trunk as the big centre
        // box and foliage above it, reading reversed.
        if (parts.Count == 2 && parts[0].Name == "trunk" &&
            parts[1].Name == "foliage")
        {
            // v84: a tree, not a wide oval on a box. Foliage
            // is a SQUARE box (3 overlapping filled circles
            // inside it) sized by the smaller canvas axis;
            // trunk is narrow and filled, with branches.
            var tc = canvas.Inset(Math.Max(6,
                Math.Min(canvas.Width, canvas.Height) / 40));
            var d = (int)Math.Min(tc.Width * 0.52,
                tc.Height * 0.68);
            var cx = tc.X + tc.Width / 2;
            var fy = tc.Y + (int)(tc.Height * 0.02);
            var tw = Math.Max(18, d / 6);
            var ty = fy + (int)(d * 0.78);
            return new[]
            {
                new PartGeometry("trunk", "rectangle",
                    new Rect(cx - tw / 2, ty, tw,
                        tc.Bottom - ty - (int)(tc.Height * 0.03))),
                new PartGeometry("foliage", "circle",
                    new Rect(cx - d / 2, fy, d, d)),
            };
        }
        if (parts.Count == 3 && parts[0].Name == "body" &&
            parts[1].Name == "roof" && parts[2].Name == "door")
            return HouseGeometry(canvas);
        var c = canvas.Inset(Math.Max(6,
            Math.Min(canvas.Width, canvas.Height) / 40));
        // (x1,y1,x2,y2) slots: main, top, bottom-left,
        // bottom-right, centre-small, then a row.
        (double, double, double, double)[] slots =
        {
            (.28, .30, .72, .78), (.34, .08, .66, .38),
            (.12, .62, .40, .90), (.60, .62, .88, .90),
            (.42, .44, .58, .62), (.08, .10, .30, .34),
            (.70, .10, .92, .34), (.36, .80, .64, .95),
        };
        return parts.Select((p, i) =>
        {
            var s = slots[Math.Min(i, slots.Length - 1)];
            var shape = p.Shape.Length > 0 ? p.Shape : "rectangle";
            var box = Rel(c, s.Item1, s.Item2, s.Item3, s.Item4);
            // v84 aspect: a circle is a circle in every
            // template — square the box, centred in its slot,
            // never a wide oval stretched by a wide canvas.
            if (shape == "circle")
            {
                var side = Math.Min(box.Width, box.Height);
                box = new Rect(box.X + (box.Width - side) / 2,
                    box.Y + (box.Height - side) / 2, side, side);
            }
            return new PartGeometry(p.Name, shape, box);
        }).ToList();
    }

    private static bool IsNeutralGray(Rgb p) =>
        !IsWhite(p) &&
        Math.Max(p.R, Math.Max(p.G, p.B)) -
        Math.Min(p.R, Math.Min(p.G, p.B)) <= 20 &&
        p.R >= 80;

    /// <summary>v79 blank-canvas evidence: white share inside
    /// the detected canvas ONLY. Live v78: a genuinely blank
    /// canvas measured 0.849 because the detected rect had
    /// swallowed Paint's grey surround — the >=0.98 gate then
    /// failed forever and nothing drew. Fix: trim edge
    /// rows/cols that are mostly neutral grey (the surround)
    /// before measuring, capped at 1/3 per side. Saturated
    /// strokes (red roof, green tree) are never trimmed, so
    /// a dirty canvas still measures dirty.</summary>
    public static double WhiteRatio(IReadOnlyList<Rgb> pixels,
        int width, int height, Rect canvas, int step = 4)
    {
        if (width <= 0 || height <= 0 ||
            pixels.Count < width * height || step <= 0)
            return 0;
        // Canvas rect (screen px) -> sampled-pixel bounds.
        var x1 = Math.Clamp(canvas.X / step, 0, width);
        var x2 = Math.Clamp(canvas.Right / step, 0, width);
        var y1 = Math.Clamp(canvas.Y / step, 0, height);
        var y2 = Math.Clamp(canvas.Bottom / step, 0, height);
        if (x2 - x1 < 4 || y2 - y1 < 4) return 0;
        bool EdgeGrayRow(int y)
        {
            var gray = 0;
            for (var x = x1; x < x2; x++)
                if (IsNeutralGray(pixels[y * width + x]))
                    gray++;
            return gray * 2 > x2 - x1;
        }
        bool EdgeGrayCol(int x)
        {
            var gray = 0;
            for (var y = y1; y < y2; y++)
                if (IsNeutralGray(pixels[y * width + x]))
                    gray++;
            return gray * 2 > y2 - y1;
        }
        var maxTrimX = (x2 - x1) / 3;
        var maxTrimY = (y2 - y1) / 3;
        for (var t = 0; t < maxTrimY && y2 - y1 > 4 &&
             EdgeGrayRow(y1); t++) y1++;
        for (var t = 0; t < maxTrimY && y2 - y1 > 4 &&
             EdgeGrayRow(y2 - 1); t++) y2--;
        for (var t = 0; t < maxTrimX && x2 - x1 > 4 &&
             EdgeGrayCol(x1); t++) x1++;
        for (var t = 0; t < maxTrimX && x2 - x1 > 4 &&
             EdgeGrayCol(x2 - 1); t++) x2--;
        // Small inset inside the trimmed canvas core.
        var m = Math.Max(1, Math.Min(x2 - x1, y2 - y1) / 30);
        long white = 0, total = 0;
        for (var y = y1 + m; y < y2 - m; y++)
            for (var x = x1 + m; x < x2 - m; x++)
            {
                total++;
                if (IsWhite(pixels[y * width + x])) white++;
            }
        return total == 0 ? 0 : (double)white / total;
    }

    // v86: a thin old line (live dragon: green diagonal)
    // is <2% of the canvas, so ratio>=0.98 called it blank
    // and the new drawing layered over it. Blank now needs
    // ratio>=0.995, OR (ratio>=0.98 AND essentially zero
    // coloured pixels — genuine blank measured 0.989 from
    // neutral shadow/antialiasing, which is not coloured).
    public static bool IsBlankCanvas(double whiteRatio) =>
        whiteRatio >= 0.995;
    public static bool IsBlankCanvas(double whiteRatio,
        double coloredShare) =>
        coloredShare <= 0.0005 && whiteRatio >= 0.98;

    // v92: after Ctrl+N / menu New + discard, Paint may
    // expose a stable-looking canvas rect while the new
    // blank canvas is still replacing/fading in. A stable
    // rect (even with white<0.98) is NOT proof the old
    // picture survived. Poll until the canvas is actually
    // blank or a full 6s timeout, whichever comes first;
    // only then may clean be declared failed.
    public const int CleanSettleTimeoutMs = 6000;
    public const int CleanSettlePollMs = 400;

    public static bool ShouldKeepSettling(int elapsedMs,
        double whiteRatio, double coloredShare) =>
        elapsedMs < CleanSettleTimeoutMs &&
        !IsBlankCanvas(whiteRatio, coloredShare);

    public static int NextSettleDelayMs(int elapsedMs) =>
        Math.Clamp(CleanSettleTimeoutMs - elapsedMs,
            0, CleanSettlePollMs);

    /// <summary>Saturated or dark pixel (a stroke), as
    /// opposed to white canvas / neutral grey shadow.
    /// v96: live blank still measured white=0.989 with
    /// colored=0.0106 persistently — essentially every
    /// non-white sample (~1 full-width sampled row) was
    /// being counted. That is the signature of Paint's
    /// warm drop-shadow gradient, not a stroke: shadow
    /// pixels are only mildly warm (channel spread
    /// ~40-55), while real pen colours — even pale ones
    /// (light green 120,220,140; pale pink 255,180,200;
    /// beige 190,140,90) — spread >=75. Raise the
    /// saturation floor 40 -> 64 so warm shadow /
    /// antialiasing no longer counts; dark pixels
    /// (mx&lt;100, black/grey pencil) still count.</summary>
    public static bool IsColoredPixel(Rgb p)
    {
        var mx = Math.Max(p.R, Math.Max(p.G, p.B));
        var mn = Math.Min(p.R, Math.Min(p.G, p.B));
        return (mx - mn >= 64 && mx >= 80) || mx < 100;
    }

    /// <summary>v96 coloured-pixel probe with evidence:
    /// share inside the measured core, how many coloured
    /// samples were excluded in the extra bottom trim
    /// (the shadow band), and a location/RGB sample of
    /// the coloured pixels that DID count, so a false
    /// "dirty" verdict can be audited from the log
    /// instead of guessed at.</summary>
    public sealed record ColoredProbe(
        double Share, long Count, long Total,
        long BottomExcluded, string Sample);

    /// <summary>v99: footprint of AeroPilot's own virtual
    /// pointer around its target point — arrow + trail/ripple
    /// radius + the dark action-tag label to its lower right.
    /// A blank-canvas probe must never count our own overlay
    /// (live sample: dark label at canvas centre + red dot on
    /// an otherwise blank canvas).</summary>
    public static Rect PointerFootprint(int x, int y) =>
        new(x - 56, y - 56, 320, 176);

    /// <summary>v99: whiten sampled pixels inside overlay
    /// rects (screen coords) before any blank/canvas maths,
    /// returning how many sampled pixels were masked. Only
    /// AeroPilot's own UI rects are passed (capsule/settings
    /// windows + pointer footprint); real ink outside them
    /// still counts, so a drawn line stays dirty.</summary>
    public static long MaskOverlayRects(
        IList<Rgb> pixels, int width, int height,
        int step, IEnumerable<Rect> rects)
    {
        if (width <= 0 || height <= 0 || step <= 0 ||
            pixels.Count < width * height) return 0;
        long masked = 0;
        var white = new Rgb(255, 255, 255);
        foreach (var r in rects)
        {
            var x1 = Math.Clamp(r.X / step, 0, width);
            var x2 = Math.Clamp((r.Right + step - 1) / step,
                0, width);
            var y1 = Math.Clamp(r.Y / step, 0, height);
            var y2 = Math.Clamp((r.Bottom + step - 1) / step,
                0, height);
            for (var y = y1; y < y2; y++)
                for (var x = x1; x < x2; x++)
                {
                    if (pixels[y * width + x] == white)
                        continue;
                    pixels[y * width + x] = white;
                    masked++;
                }
        }
        return masked;
    }

    /// <summary>Share of coloured pixels inside a rect's
    /// CORE (sampled pixels). A thin diagonal line scores
    /// ~0.004 — far above the 0.0005 blank gate. v90: live
    /// blank after discard measured white=0.989 yet
    /// colored=0.0099 — essentially every non-white pixel
    /// sat in the canvas perimeter band (drop shadow /
    /// border antialiasing at the component bbox edge,
    /// classified dark/saturated), while a screenshot of
    /// the same canvas is uniformly white inside. The old
    /// 2-sample inset kept that band. Measure the core
    /// only: inset ~5% of the smaller side (min 3 samples
    /// = 12px at step 4), like WhiteRatio's core inset.
    /// A real stroke crosses the core; perimeter shadow
    /// does not.
    /// v96: colored=0.0106 persisted at white=0.989 even
    /// with that inset — ~one full-width sampled row of
    /// counted pixels, i.e. the bottom shadow band reaches
    /// deeper than the symmetric inset (Paint's canvas
    /// shadow falls BELOW the canvas, so the bottom edge
    /// gradient is far deeper than top/sides). Trim the
    /// bottom asymmetrically: ~1/8 of canvas height
    /// (44px on the live 372px canvas, vs 16px elsewhere),
    /// capped at 16 samples. A thin line crossing the
    /// core still counts; only ink confined to the bottom
    /// shadow strip is excluded, and the white-ratio gate
    /// still sees it. Excluded bottom samples are counted
    /// and logged, not silently dropped.</summary>
    public static ColoredProbe ProbeColored(
        IReadOnlyList<Rgb> pixels, int width, int height,
        Rect rect, int step = 4)
    {
        if (width <= 0 || height <= 0 ||
            pixels.Count < width * height || step <= 0)
            return new ColoredProbe(1, 0, 0, 0, "none");
        var rw = rect.Width / step;
        var rh = rect.Height / step;
        var inset = Math.Clamp(Math.Min(rw, rh) / 20, 3, 8);
        var bottomInset = Math.Min(
            Math.Clamp(rh / 8, inset * 2, 16),
            Math.Max(inset, rh / 3));
        var x1 = Math.Clamp(rect.X / step + inset, 0, width);
        var x2 = Math.Clamp(rect.Right / step - inset, 0, width);
        var y1 = Math.Clamp(rect.Y / step + inset, 0, height);
        var y2 = Math.Clamp(rect.Bottom / step - bottomInset,
            0, height);
        if (x2 - x1 < 4 || y2 - y1 < 4)
            return new ColoredProbe(1, 0, 0, 0, "none");
        long colored = 0, total = 0;
        var hits = new List<(int X, int Y, Rgb P)>();
        for (var y = y1; y < y2; y++)
            for (var x = x1; x < x2; x++)
            {
                total++;
                var p = pixels[y * width + x];
                if (!IsColoredPixel(p)) continue;
                colored++;
                hits.Add((x * step, y * step, p));
            }
        // Evidence for the excluded strip: coloured samples
        // between the core bottom and the old symmetric
        // inset — a shadow band shows up here in bulk.
        long bottomExcluded = 0;
        var stripEnd = Math.Clamp(
            rect.Bottom / step - inset, 0, height);
        for (var y = y2; y < stripEnd; y++)
            for (var x = x1; x < x2; x++)
                if (IsColoredPixel(pixels[y * width + x]))
                    bottomExcluded++;
        var sample = "none";
        if (hits.Count > 0)
        {
            // Up to 8 hits spread evenly over the hit list
            // (row-major), so the sample shows whether the
            // counted pixels form a band, a line or a blob,
            // with screen coords + RGB + channel spread.
            var picks = new List<string>();
            var n = Math.Min(8, hits.Count);
            for (var i = 0; i < n; i++)
            {
                var h = hits[n == 1 ? 0
                    : i * (hits.Count - 1) / (n - 1)];
                var spread = Math.Max(h.P.R,
                        Math.Max(h.P.G, h.P.B)) -
                    Math.Min(h.P.R, Math.Min(h.P.G, h.P.B));
                picks.Add($"{h.X},{h.Y}:{h.P.R},{h.P.G}," +
                          $"{h.P.B}/s{spread}");
            }
            sample = string.Join(";", picks);
        }
        return new ColoredProbe(
            total == 0 ? 1 : (double)colored / total,
            colored, total, bottomExcluded, sample);
    }

    public static double ColoredShare(
        IReadOnlyList<Rgb> pixels, int width, int height,
        Rect rect, int step = 4) =>
        ProbeColored(pixels, width, height, rect, step).Share;

    /// <summary>v86 recolour region: expand a part outward
    /// (box + polygon points scaled from centroid) so dense
    /// hatch covers the old colour's antialiased edge, which
    /// previously survived as a red fringe on blue wings.</summary>
    public static PartGeometry Expanded(PartGeometry part,
        int margin = 12)
    {
        var b = part.Box;
        var box = new Rect(b.X - margin, b.Y - margin,
            b.Width + 2 * margin, b.Height + 2 * margin);
        if (part.Points is not { Count: >= 2 } pts)
            return part with { Box = box };
        var cx = pts.Average(q => q.X);
        var cy = pts.Average(q => q.Y);
        var grown = pts.Select(q => (
            (int)Math.Round(cx + (q.X - cx) * 1.10 +
                Math.Sign(q.X - cx) * margin / 2),
            (int)Math.Round(cy + (q.Y - cy) * 1.10 +
                Math.Sign(q.Y - cy) * margin / 2))).ToList();
        return part with { Box = box, Points = grown };
    }

    /// <summary>v89 edit preservation. Sampled colour count a
    /// stored part must still show on canvas before an edit
    /// may touch it: a blank/reopened canvas (Paint restarted,
    /// wings/tail gone) fails here instead of receiving an
    /// isolated body+head redraw that looks like a clean.</summary>
    /// <summary>v93: presence floor scales with part area.
    /// Counts are sampled (step 2), so a filled part shows
    /// roughly area/4 samples; requiring area/40 is ~10% of
    /// that. The old flat minimum of 30 made a 10x10 eye
    /// (at most ~25 samples, live ~3-25) permanently
    /// "missing", aborting every edit as canvas mismatch.
    /// Small parts need only 3 sampled px; large parts keep
    /// the 350 cap. Lines/triangles fill only part of their
    /// box, so their floor scales down too.</summary>
    public static int PresenceFloor(Rect box, string shape = "")
    {
        var area = Math.Max(0, box.Width) *
            Math.Max(0, box.Height);
        var floor = shape switch
        {
            "line" => (box.Width + box.Height) / 4,
            "triangle" or "polygon" => area / 80,
            "circle" => area / 50,
            _ => area / 40,
        };
        return Math.Clamp(floor, 3, 350);
    }

    public static bool PartPresent(int sampledCount, Rect box,
        string shape = "") =>
        sampledCount >= PresenceFloor(box, shape);

    /// <summary>Non-target part survived an edit: at least
    /// 45% of its before-count remains (overlap with the
    /// recoloured neighbour may legitimately cover some).
    /// v93: the absolute floor scales down for small parts —
    /// an eye with 3 sampled px before and 3 after survived;
    /// 0 after is lost at any size.</summary>
    public static bool PreservationOk(int before, int after) =>
        before <= 0 ||
        (after >= Math.Min(3, before) &&
         after >= before * 0.45);

    /// <summary>v89: a recoloured part must come out FULL
    /// size — span/fill evidence, not a tiny pill (live head
    /// yellow was a probe-sized streak). Same gate as
    /// ShapeEvidence.Verified, named for the edit path.</summary>
    /// v94 erased part gone: sampled old-colour count inside
    /// the part near zero (absolute fringe allowance like
    /// recolour, or <=5% of before) AND fill collapsed.
    public static bool EraseGone(int before, int after,
        double fillAfter) =>
        fillAfter < 0.05 &&
        (after <= 40 || (before > 0 && after <= before * 0.05));

    public static bool FullSizeRecolor(ShapeEvidence ev) =>
        ev.Verified && ev.SpanX >= 0.65 && ev.SpanY >= 0.65;

    /// <summary>v101 old-colour fringe limit inside the part
    /// region (step-2 sampled count, as logged).</summary>
    public const int RecolorOldPixelLimit = 40;

    /// <summary>v101: a recolour gets ONE slower second pass
    /// not only when it landed tiny/partial (span), but also
    /// when the old colour still fringes the region
    /// (old_pixels &gt; 40) — previously that only failed the
    /// verify, wasting a full caller retry (whose probe then
    /// ran over the already-recoloured centre).</summary>
    public static bool RecolorNeedsSecondPass(bool fullSize,
        int oldPixels) =>
        !fullSize || oldPixels > RecolorOldPixelLimit;

    /// <summary>v98: a part this small has only a handful of
    /// step-2 interior samples, so fill is a coarse ratio
    /// (one sample can swing it by ~0.05-0.10).</summary>
    public static bool IsSmallPart(Rect box) =>
        box.Width <= 20 && box.Height <= 20;

    /// <summary>v98 repair verify, aligned with the scaled
    /// presence gate that decided the part was lost. Live:
    /// a redrawn 10x10 eye measured count=68 fill=0.10 and
    /// failed the generic fill>=0.20 gate, although its
    /// sampled count (68/4=17 at step 2) is far above the
    /// presence floor of 3 — repair could never verify the
    /// very part preservation asked it to restore. Repair
    /// of a SMALL part therefore verifies on presence-scale
    /// evidence: sampled count at/above PresenceFloor, the
    /// scaled RequiredCount, at least one coloured interior
    /// sample, and fill>=0.10. Large parts and the initial
    /// drawing/recolour paths keep the full generic gate;
    /// the caller still re-checks exact-box preservation
    /// counts after repair.</summary>
    public static bool RepairVerified(ShapeEvidence ev,
        Rect box, string shape = "")
    {
        if (ev.Verified) return true;
        if (!IsSmallPart(box)) return false;
        // AnalyzeShape evidence is step-2: Count is the
        // sampled count scaled by step*step=4, while
        // PresenceFloor is in sampled px (PartCounts).
        var sampled = ev.Count / 4;
        return sampled >= PresenceFloor(box, shape) &&
            ev.Count >= ev.RequiredCount &&
            ev.FillRatio >= 0.10 &&
            ev.InteriorColorSamples >= 1;
    }

    /// <summary>Stroke points for one part box (pixel coords).</summary>
    public static IReadOnlyList<(int X, int Y)> ShapePoints(
        PartGeometry part)
    {
        var b = part.Box;
        (int, int)[] corners = part.Points is { Count: >= 2 } pts
            ? (part.Shape == "polygon"
                ? pts.Concat(new[] { pts[0] }).ToArray()
                : pts.ToArray())
            : part.Shape switch
        {
            "triangle" => new[]
            {
                (b.X + b.Width / 2, b.Y), (b.X, b.Bottom),
                (b.Right, b.Bottom), (b.X + b.Width / 2, b.Y),
            },
            "circle" => Enumerable.Range(0, 49).Select(i =>
            {
                var t = 2 * Math.PI * i / 48;
                return (b.X + b.Width / 2 +
                        (int)(b.Width / 2 * Math.Cos(t)),
                    b.Y + b.Height / 2 +
                        (int)(b.Height / 2 * Math.Sin(t)));
            }).ToArray(),
            "line" => new[] { (b.X, b.Y + b.Height / 2),
                (b.Right, b.Y + b.Height / 2) },
            _ => new[]
            {
                (b.X, b.Y), (b.Right, b.Y), (b.Right, b.Bottom),
                (b.X, b.Bottom), (b.X, b.Y),
            },
        };
        var points = new List<(int, int)>();
        for (var i = 0; i + 1 < corners.Length; i++)
        {
            var (sx, sy) = corners[i];
            var (ex, ey) = corners[i + 1];
            var seg = Math.Max(4, (int)(Math.Sqrt(
                (ex - sx) * (ex - sx) + (ey - sy) * (ey - sy)) / 10));
            for (var j = i == 0 ? 0 : 1; j <= seg; j++)
                points.Add((sx + (ex - sx) * j / seg,
                    sy + (ey - sy) * j / seg));
        }
        return points;
    }


    /// <summary>v84 filled drawing strokes: outline PLUS
    /// serpentine hatch fill for every closed shape (fill
    /// tool equivalent that works in any paint app), tree
    /// foliage as 3 overlapping filled circles, trunk narrow
    /// filled with branches into the foliage. Each inner list
    /// is one continuous drag; strokes never jump.</summary>
    public static IReadOnlyList<IReadOnlyList<(int X, int Y)>>
        ShapeStrokes(PartGeometry part, bool dense = false)
    {
        var strokes = new List<IReadOnlyList<(int X, int Y)>>();
        List<(int X, int Y)> Densify(
            IEnumerable<(int X, int Y)> raw)
        {
            var pts = new List<(int X, int Y)>();
            (int X, int Y)? prev = null;
            foreach (var q in raw)
            {
                if (prev is { } a)
                {
                    var seg = Math.Max(1, (int)Math.Ceiling(
                        Math.Sqrt((q.X - a.X) * (q.X - a.X) +
                            (q.Y - a.Y) * (q.Y - a.Y)) / 8));
                    for (var j = 1; j <= seg; j++)
                        pts.Add((a.X + (q.X - a.X) * j / seg,
                            a.Y + (q.Y - a.Y) * j / seg));
                }
                else pts.Add(q);
                prev = q;
            }
            return pts;
        }
        // Serpentine hatch clipped to x-range function per row.
        List<(int X, int Y)> Hatch(Rect b,
            Func<int, (int X1, int X2)?> span)
        {
            var raw = new List<(int X, int Y)>();
            var leftToRight = true;
            for (var y = b.Y + (dense ? 1 : 4); y < b.Bottom - (dense ? 0 : 2); y += dense ? 3 : 8)
            {
                if (span(y) is not { } sp || sp.X2 - sp.X1 < 6)
                    continue;
                if (leftToRight)
                { raw.Add((sp.X1, y)); raw.Add((sp.X2, y)); }
                else
                { raw.Add((sp.X2, y)); raw.Add((sp.X1, y)); }
                leftToRight = !leftToRight;
            }
            return Densify(raw);
        }
        void FilledCircle(Rect b)
        {
            strokes.Add(ShapePoints(
                new PartGeometry(part.Name, "circle", b)));
            var cx = b.X + b.Width / 2.0;
            var cy = b.Y + b.Height / 2.0;
            var r = Math.Min(b.Width, b.Height) / 2.0 - 3;
            strokes.Add(Hatch(b, y =>
            {
                var dy = y - cy;
                if (Math.Abs(dy) >= r) return null;
                var dx = Math.Sqrt(r * r - dy * dy);
                return ((int)(cx - dx), (int)(cx + dx));
            }));
        }
        var box = part.Box;
        if (part.Name == "foliage")
        {
            var d = (int)(box.Width * 0.62);
            foreach (var (fx, fy) in new[]
                { (0.50, 0.34), (0.31, 0.64), (0.69, 0.64) })
                FilledCircle(new Rect(
                    box.X + (int)(box.Width * fx) - d / 2,
                    box.Y + (int)(box.Height * fy) - d / 2, d, d));
            return strokes;
        }
        if (part.Name == "trunk")
        {
            strokes.Add(ShapePoints(part));
            strokes.Add(Hatch(box, _ => dense
                ? (box.X, box.Right)
                : (box.X + 3, box.Right - 3)));
            var cx = box.X + box.Width / 2;
            foreach (var dir in new[] { -1, 1 })
                strokes.Add(Densify(new[]
                {
                    (cx, box.Y + box.Height / 4),
                    (cx + dir * box.Width * 2,
                        box.Y - box.Height / 2),
                }));
            return strokes;
        }
        strokes.Add(ShapePoints(part));
        if (part.Shape == "polygon" &&
            part.Points is { Count: >= 3 } poly)
        {
            // Scanline hatch clipped to the polygon interior.
            strokes.Add(Hatch(box, y =>
            {
                var xs = new List<int>();
                for (var i = 0; i < poly.Count; i++)
                {
                    var a = poly[i];
                    var b = poly[(i + 1) % poly.Count];
                    if ((a.Y <= y && b.Y > y) ||
                        (b.Y <= y && a.Y > y))
                        xs.Add(a.X + (y - a.Y) * (b.X - a.X) /
                            (b.Y - a.Y));
                }
                if (xs.Count < 2) return null;
                xs.Sort();
                return dense ? (xs[0], xs[^1]) : (xs[0] + 3, xs[^1] - 3);
            }));
            return strokes;
        }
        switch (part.Shape)
        {
            case "circle": FilledCircle(box); strokes.RemoveAt(0); break;
            case "rectangle":
                strokes.Add(Hatch(box, _ =>
                    (box.X + 3, box.Right - 3)));
                break;
            case "triangle":
                strokes.Add(Hatch(box, y =>
                {
                    var t = (double)(y - box.Y) /
                        Math.Max(1, box.Height);
                    var half = box.Width / 2.0 * t;
                    var cx = box.X + box.Width / 2.0;
                    return ((int)(cx - half) + 3,
                        (int)(cx + half) - 3);
                }));
                break;
        }
        return strokes;
    }

    /// <summary>Strong colour-pixel test per canonical colour.
    /// Blue is the whole cyan-blue family Paint may actually
    /// lay down: نيلي/dark navy (low B), indigo, pure blue,
    /// أزرق مائي/aqua, cyan and pale blue. The live door was
    /// visibly cyan while the old B&gt;110/R&lt;130 test missed
    /// enough of it for the blue count to fall. Red must be
    /// clearly the weak channel and B must stay near the
    /// strongest channel, so green, grey panel and white
    /// canvas still match nothing.</summary>
    public static bool IsColorPixel(string canon, Rgb p) =>
        canon switch
        {
            "red" => p.R > 150 && p.R - p.G > 70 && p.R - p.B > 50,
            "blue" => p.B >= 70 && p.B - p.R >= 35 &&
                p.B >= p.G - 85 && p.R <= p.B - 35 &&
                Math.Max(p.G, p.B) - p.R >= 45,
            "green" => p.G > 110 && p.G - p.R > 45 && p.G - p.B > 25,
            "black" => p.R < 70 && p.G < 70 && p.B < 70,
            // v88: oil-brush yellow is textured/pale
            // (255,240,150) — B<110 missed it entirely.
            // Yellow = R,G both far above B; white/grey
            // (no separation) and brown (G-B small) excluded.
            "yellow" => p.R > 170 && p.G > 140 &&
                p.R - p.B > 65 && p.G - p.B > 45,
            "orange" => p.R > 200 && p.G is > 80 and < 180 &&
                p.B < 90,
            "purple" => p.R > 90 && p.B > 110 && p.G < 110,
            "pink" => p.R > 200 && p.G is > 90 and < 190 &&
                p.B > 140,
            // v81: Paint's brown pencil lays light tan strokes
            // (anti-aliased, ~210,170,140) the old dark-only
            // range counted as 28px. Brown = warm hue ordering
            // R>G>B with real separation, excluding orange
            // (G much lower / R saturated) and pink (B high).
            "brown" => p.R is > 90 and < 240 &&
                p.G is > 45 and < 200 && p.B < 185 &&
                p.R - p.G >= 12 && p.G - p.B >= 8 &&
                p.R - p.B >= 35 && p.R < 245,
            _ => false,
        };

    public static int CountColor(IReadOnlyList<Rgb> pixels,
        int width, int height, Rect region, string canon,
        int step = 1)
    {
        var count = 0;
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                if (region.Contains(x * step, y * step) &&
                    IsColorPixel(canon, pixels[y * width + x]))
                    count++;
        return count;
    }


    // ---- v70 tool + thickness + shape distribution ----
    // Live screenshot: 3 blobs (black/red/cyan). Colour counts
    // passed, but the oil brush at thickness 50 stamped blobs
    // instead of lines. Tool/thickness are part of the task,
    // and verification is perimeter coverage, not counts.
    public const int TargetThickness = 5;

    /// <summary>v88: forcing EVERY tool to pencil thickness 5
    /// made the oil brush lay a faint dotted texture that the
    /// stroke probe / colour verify could not see (head yellow
    /// failed). Brushes need real width to cover; pencil stays
    /// thin for outlines.</summary>
    public static int ToolTargetThickness(string tool) => tool switch
    {
        "oil_brush" or "watercolor" => 20,
        "spray" or "eraser" => 25,
        "marker" or "calligraphy" or "crayon" => 12,
        _ => TargetThickness,
    };

    /// <summary>v88 probe segment INSIDE the part (centre row,
    /// middle half). The old probe ran along the box TOP edge:
    /// for a small circle head that is outside the shape on
    /// white, where pale yellow barely changes luminance.</summary>
    public static ((int X, int Y) From, (int X, int Y) To)
        ProbeSegment(PartGeometry part)
    {
        var b = part.Box;
        var y = part.Shape == "polygon" &&
                part.Points is { Count: >= 3 } poly
            ? (int)poly.Average(q => q.Y)
            : b.Y + b.Height / 2;
        var inset = Math.Max(8, b.Width / 4);
        return ((b.X + inset, y),
            (Math.Max(b.X + inset + 40, b.Right - inset), y));
    }

    private static string Norm(string s) => FastCommands.Normalize(s);

    /// <summary>Pencil tool element (Paint 3D Brushes panel /
    /// classic Paint). Exact/token pencil or قلم رصاص; oil /
    /// watercolour / marker brushes never qualify.</summary>
    public static BbElement? FindPencilTool(
        IReadOnlyList<BbElement> elements)
    {
        bool Bad(string n) =>
            n.Contains("oil") || n.Contains("water") ||
            n.Contains("marker") || n.Contains("brush") ||
            n.Contains(Norm("فرشاة")) || n.Contains(Norm("زيت"));
        int Score(BbElement e)
        {
            var n = Norm(e.Name);
            if (n == "pencil" || n == Norm("قلم رصاص")) return 0;
            if (n.Contains("pencil") ||
                n.Contains(Norm("قلم رصاص"))) return 1;
            if (n == Norm("قلم")) return 2;
            return int.MaxValue;
        }
        return elements
            .Where(e => e.Enabled && e.HasBounds &&
                e.Role is "Button" or "ListItem" or "RadioButton" or
                    "TabItem" or "CheckBox" or "MenuItem" &&
                !Bad(Norm(e.Name)) && Score(e) != int.MaxValue)
            .OrderBy(Score)
            .ThenBy(e => (long)e.Width * e.Height)
            .FirstOrDefault();
    }

    // v87 named Paint tools the user may ask to switch to.
    // Canonical -> exact UIA names (ar/en). Generic «فرشاة» is
    // NOT a tool (it is the Brushes panel opener).
    private static readonly (string Canon, string[] Names)[] Tools =
    {
        ("pencil", new[] { "قلم رصاص", "pencil" }),
        ("oil_brush", new[] { "فرشاة ألوان زيتية",
            "فرشاة الوان زيتية", "oil brush" }),
        ("watercolor", new[] { "ألوان مائية", "الوان مائية",
            "watercolor", "watercolour" }),
        ("marker", new[] { "قلم تحديد", "marker" }),
        ("calligraphy", new[] { "قلم كتابة يدوية",
            "قلم الكتابة اليدوية", "calligraphy pen" }),
        ("pixel_pen", new[] { "قلم بتنسيق البكسل", "pixel pen" }),
        ("crayon", new[] { "كريون", "crayon" }),
        ("spray", new[] { "علبة رش الألوان", "spray can" }),
        ("fill", new[] { "تعبئة", "fill" }),
        ("eraser", new[] { "الممحاة", "eraser" }),
    };

    public static IReadOnlyList<string> ToolNames(string canon) =>
        Tools.Where(t => t.Canon == canon)
            .SelectMany(t => t.Names).ToList();

    /// <summary>Exact named tool element (oil brush etc.), or
    /// null. Pencil keeps its dedicated finder.</summary>
    public static BbElement? FindTool(
        IReadOnlyList<BbElement> elements, string canon)
    {
        if (canon == "pencil") return FindPencilTool(elements);
        var names = new HashSet<string>(
            ToolNames(canon).Select(Norm));
        if (names.Count == 0) return null;
        return elements
            .Where(e => e.Enabled && e.HasBounds &&
                e.Role is "Button" or "ListItem" or "RadioButton" or
                    "TabItem" or "CheckBox" or "MenuItem" &&
                names.Contains(Norm(e.Name)))
            .OrderBy(e => (long)e.Width * e.Height)
            .FirstOrDefault();
    }

    /// <summary>Selected tool element among ALL known tools —
    /// verification reads its NAME («فرشاة ألوان زيتية» selected),
    /// never assumes the click landed.</summary>
    public static BbElement? SelectedTool(
        IReadOnlyList<BbElement> elements)
    {
        var names = new HashSet<string>(Tools
            .SelectMany(t => t.Names).Select(Norm));
        return elements.FirstOrDefault(e => e.Selected &&
            names.Contains(Norm(e.Name)));
    }

    public static string? ToolCanonForName(string name)
    {
        var n = Norm(name);
        return Tools.FirstOrDefault(t =>
            t.Names.Any(x => Norm(x) == n)).Canon;
    }

    /// <summary>Thickness slider/edit: named thickness/size/سمك,
    /// or an unnamed Slider beside a Thickness label (Paint 3D
    /// exposes label + slider as siblings).</summary>
    public static BbElement? FindThicknessControl(
        IReadOnlyList<BbElement> elements)
    {
        bool Named(string n) =>
            n.Contains("thickness") || n.Contains("brush size") ||
            n.Contains(Norm("سمك")) || n.Contains(Norm("السمك")) ||
            n == "size" || n == Norm("الحجم");
        var named = elements
            .Where(e => e.Enabled && e.HasBounds &&
                e.Role is "Slider" or "Edit" or "Spinner" &&
                Named(Norm(e.Name)))
            .OrderBy(e => e.Role == "Slider" ? 0 : 1)
            .FirstOrDefault();
        if (named is not null) return named;
        var label = elements.FirstOrDefault(e =>
            e.HasBounds && Named(Norm(e.Name)) &&
            e.Role is "Text" or "Group" or "Button");
        if (label is null) return null;
        return elements
            .Where(e => e.Enabled && e.HasBounds &&
                e.Role == "Slider" && e.Width >= 60 &&
                Math.Abs(e.CenterY - label.CenterY) <= 60 &&
                e.X >= label.X - 20)
            .OrderBy(e => Math.Abs(e.CenterY - label.CenterY))
            .FirstOrDefault();
    }

    public static double? ThicknessValue(BbElement? e)
    {
        if (e is null) return null;
        var raw = (e.Value.Length > 0 ? e.Value : e.Name)
            .Replace('٫', '.');
        var digits = new string(raw.Where(c =>
            char.IsDigit(c) || c == '.').ToArray());
        return double.TryParse(digits,
            System.Globalization.NumberStyles.Any,
            System.Globalization.CultureInfo.InvariantCulture,
            out var v) ? v : null;
    }

    public static bool ThicknessOk(BbElement? e,
        int target = TargetThickness) =>
        ThicknessValue(e) is { } v &&
        v >= Math.Max(1, target - 4) && v <= target + 6;

    /// <summary>Click point on a horizontal thickness slider for
    /// value ~5 on a 1..100 scale (fallback when RangeValue is
    /// unsupported). Inset from the track ends.</summary>
    public static (int X, int Y) ThicknessPoint(BbElement slider,
        int target = TargetThickness, int min = 1, int max = 100)
    {
        var frac = Math.Clamp(
            (double)(target - min) / Math.Max(1, max - min),
            0.0, 1.0);
        var inset = Math.Min(8, slider.Width / 10);
        var x = slider.X + inset + (int)((slider.Width - 2 * inset)
            * frac);
        return (x, slider.CenterY);
    }

    public sealed record ShapeEvidence(int Count, double Coverage,
        double SpanX, double SpanY, int Quadrants,
        double FillRatio = 1, int BoxArea = 0,
        int InteriorColorSamples = -1,
        int InteriorTotalSamples = -1)
    {
        /// <summary>v93: count floor scales with box area.
        /// Count is step-scaled px; a filled 10x10 eye is
        /// ~100, a 6x6 detail ~36 — the flat 80 rejected
        /// small filled parts no matter how solid. Unknown
        /// area (legacy callers) keeps 80.</summary>
        public int RequiredCount => BoxArea <= 0 ? 80 :
            Math.Clamp(BoxArea / 8, 12, 80);

        /// <summary>v93 small-part fill: with only a handful
        /// of interior samples the ratio is noisy, so also
        /// accept >=3 coloured interior samples at >=20%;
        /// zero interior samples is no evidence, not fill=1.</summary>
        public bool FillOk => InteriorTotalSamples == 0
            ? false
            : FillRatio >= 0.20 &&
              (InteriorTotalSamples < 0 ||
               InteriorTotalSamples >= 10 ||
               InteriorColorSamples >= 3);

        // v84: outline alone is not a drawing — closed shapes
        // must be filled (hatch/fill), verified by interior
        // colour share, not just perimeter coverage.
        public bool Verified => Count >= RequiredCount &&
            Coverage >= 0.55 &&
            SpanX >= 0.65 && SpanY >= 0.65 && Quadrants >= 3 &&
            FillOk;
    }

    /// <summary>Distribution of one part's colour vs its expected
    /// perimeter: fraction of perimeter points with the colour
    /// within ~7px, colour bbox span vs part box, quadrant
    /// occupancy. Three stamped blobs score low coverage/span
    /// even with thousands of colour pixels; a thin outline
    /// scores high. Pixels sampled every step px.</summary>
    public static ShapeEvidence AnalyzeShape(
        IReadOnlyList<Rgb> pixels, int width, int height, int step,
        PartGeometry part, string canon)
    {
        bool At(int sx, int sy)
        {
            var r = Math.Max(1, 7 / Math.Max(1, step));
            for (var y = Math.Max(0, sy - r);
                 y <= Math.Min(height - 1, sy + r); y++)
                for (var x = Math.Max(0, sx - r);
                     x <= Math.Min(width - 1, sx + r); x++)
                    if (IsColorPixel(canon, pixels[y * width + x]))
                        return true;
            return false;
        }
        var pts = ShapePoints(part);
        var hit = pts.Count(pt => At(pt.X / step, pt.Y / step));
        var coverage = pts.Count == 0 ? 0 : (double)hit / pts.Count;
        var box = part.Box.Inset(-12);
        int count = 0, minX = int.MaxValue, maxX = int.MinValue,
            minY = int.MaxValue, maxY = int.MinValue;
        var quad = new HashSet<int>();
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var sx = x * step; var sy = y * step;
                if (!box.Contains(sx, sy) ||
                    !IsColorPixel(canon, pixels[y * width + x]))
                    continue;
                count++;
                minX = Math.Min(minX, sx); maxX = Math.Max(maxX, sx);
                minY = Math.Min(minY, sy); maxY = Math.Max(maxY, sy);
                quad.Add((sx >= part.Box.X + part.Box.Width / 2
                    ? 1 : 0) + (sy >= part.Box.Y +
                    part.Box.Height / 2 ? 2 : 0));
            }
        var spanX = count == 0 ? 0 :
            (double)(maxX - minX) / Math.Max(1, part.Box.Width);
        var spanY = count == 0 ? 0 :
            (double)(maxY - minY) / Math.Max(1, part.Box.Height);
        // Interior fill share (v84). Foliage interior = union
        // of its 3 circles; trunk/circle/triangle/rect use
        // their own interiors; lines are exempt (fill=1).
        bool Inside(int sx, int sy)
        {
            var b = part.Box;
            if (part.Name == "foliage")
            {
                var d = b.Width * 0.62;
                return new[] { (0.50, 0.34), (0.31, 0.64),
                        (0.69, 0.64) }.Any(c =>
                    Math.Pow(sx - (b.X + b.Width * c.Item1), 2) +
                    Math.Pow(sy - (b.Y + b.Height * c.Item2), 2) <=
                    Math.Pow(d / 2 - 4, 2));
            }
            if (part.Shape == "polygon" &&
                part.Points is { Count: >= 3 } poly)
            {
                var inside = false;
                for (int i = 0, j = poly.Count - 1;
                     i < poly.Count; j = i++)
                    if ((poly[i].Y > sy) != (poly[j].Y > sy) &&
                        sx < (double)(poly[j].X - poly[i].X) *
                            (sy - poly[i].Y) /
                            (poly[j].Y - poly[i].Y) + poly[i].X)
                        inside = !inside;
                return inside;
            }
            return part.Shape switch
            {
                // v93: tiny circles (eye) get the full disc;
                // the 0.85 shrink left almost no interior
                // samples at step 2.
                "circle" => Math.Pow(
                        (sx - (b.X + b.Width / 2.0)) /
                        Math.Max(1, b.Width / 2.0), 2) +
                    Math.Pow((sy - (b.Y + b.Height / 2.0)) /
                        Math.Max(1, b.Height / 2.0), 2) <=
                    (Math.Min(b.Width, b.Height) <= 16
                        ? 1.0 : 0.85),
                "triangle" => sy >= b.Y && sy <= b.Bottom &&
                    Math.Abs(sx - (b.X + b.Width / 2.0)) <=
                    b.Width / 2.0 * (sy - b.Y) /
                    Math.Max(1, b.Height) - 3,
                "rectangle" => b.Inset(
                    Math.Min(b.Width, b.Height) <= 16 ? 1 : 4)
                    .Contains(sx, sy),
                _ => false,
            };
        }
        long inTotal = 0, inColor = 0;
        if (part.Shape != "line")
            for (var y = 0; y < height; y++)
                for (var x = 0; x < width; x++)
                {
                    var sx = x * step; var sy = y * step;
                    if (!part.Box.Inset(-4).Contains(sx, sy) ||
                        !Inside(sx, sy)) continue;
                    inTotal++;
                    if (IsColorPixel(canon,
                            pixels[y * width + x])) inColor++;
                }
        // v93: no interior samples = no fill evidence
        // (was fill=1, a free pass); lines stay exempt.
        var fill = part.Shape == "line" ? 1
            : inTotal == 0 ? 0 : (double)inColor / inTotal;
        return new ShapeEvidence(count * step * step, coverage,
            spanX, spanY, quad.Count, fill,
            Math.Max(0, part.Box.Width) *
                Math.Max(0, part.Box.Height),
            part.Shape == "line" ? -1 : (int)inColor,
            part.Shape == "line" ? -1 : (int)inTotal);
    }

    /// <summary>Done evidence: every requested colour gained real
    /// pixels INSIDE the canvas vs baseline (or already exceeds
    /// the floor when baseline was clean). visible_change=false
    /// with no colour pixels can never verify.</summary>
    public static bool ColorsVerified(
        IReadOnlyDictionary<string, int> baseline,
        IReadOnlyDictionary<string, int> after,
        IEnumerable<string> required, int floor = 60)
    {
        var req = required.Where(c => c.Length > 0)
            .Distinct().ToList();
        if (req.Count == 0) return false;
        return req.All(c =>
        {
            var b = baseline.GetValueOrDefault(c);
            var a = after.GetValueOrDefault(c);
            return a >= floor && a >= b + Math.Min(floor, 40);
        });
    }
}
