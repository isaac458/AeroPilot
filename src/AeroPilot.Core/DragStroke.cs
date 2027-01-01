namespace AeroPilot.Core;

/// <summary>
/// v74 drag-stroke plan + segment evidence. Live v73 failure:
/// pencil thickness 6 selected, drags inside the canvas, yet the
/// screenshot showed no new lines — only the old blobs. Audit of
/// NativeInput.DragPath found the root: button down/up went
/// through SendInput, but every MOVE was SetCursorPos. That
/// teleports the cursor without injecting a mouse-move input
/// event, so pointer-event apps (Paint 3D) see press...release
/// with no stroke in between and paint nothing (or one dot).
/// The virtual-pointer glide is NOT the culprit: ArrowOverlay is
/// a click-through layered window (WS_EX_TRANSPARENT|NOACTIVATE)
/// that never moves the real cursor.
///
/// Fix: the whole stroke is one injected input stream —
/// absolute move to start, settle, LEFTDOWN, hold, densified
/// MOVE|ABSOLUTE|VIRTUALDESK events (max ~4px apart) while held,
/// settle, LEFTUP — each event sent individually with its own
/// delay, never batched, never SetCursorPos. This class is the
/// pure plan so tests can pin order/flags/spacing/timing; the
/// host only executes it.
/// </summary>
public static class DragStroke
{
    public const uint FlagMove = 0x0001;
    public const uint FlagLeftDown = 0x0002;
    public const uint FlagLeftUp = 0x0004;
    public const uint FlagVirtualDesk = 0x4000;
    public const uint FlagAbsolute = 0x8000;

    public enum Kind { Move, Down, Up }

    public sealed record Event(Kind Kind, int X, int Y,
        int DelayAfterMs)
    {
        public uint Flags => Kind switch
        {
            Kind.Down => FlagMove | FlagLeftDown |
                FlagAbsolute | FlagVirtualDesk,
            Kind.Up => FlagMove | FlagLeftUp |
                FlagAbsolute | FlagVirtualDesk,
            _ => FlagMove | FlagAbsolute | FlagVirtualDesk,
        };
    }

    public const int SettleMs = 60;
    public const int HoldMs = 90;
    public const int MaxStepPx = 4;

    /// <summary>Stroke plan for absolute pixel points. Empty for
    /// fewer than 2 distinct points. Move delay derives from the
    /// caller's per-point delay (house passes 7ms per ~10px
    /// point): densified to 4px steps at ~half that delay, so
    /// stroke speed stays similar while Paint receives a dense
    /// held-move stream instead of teleports.</summary>
    public static IReadOnlyList<Event> Plan(
        IReadOnlyList<(int X, int Y)> points, int delayMs = 12)
    {
        var pts = new List<(int X, int Y)>();
        foreach (var p in points)
            if (pts.Count == 0 || pts[^1] != p) pts.Add(p);
        if (pts.Count < 2) return Array.Empty<Event>();
        var moveDelay = Math.Clamp(delayMs / 2, 2, 6);
        var events = new List<Event>
        {
            new(Kind.Move, pts[0].X, pts[0].Y, SettleMs),
            new(Kind.Down, pts[0].X, pts[0].Y, HoldMs),
        };
        for (var i = 0; i + 1 < pts.Count; i++)
        {
            var (sx, sy) = pts[i];
            var (ex, ey) = pts[i + 1];
            var dist = Math.Sqrt((ex - sx) * (ex - sx) +
                (ey - sy) * (ey - sy));
            var steps = Math.Max(1,
                (int)Math.Ceiling(dist / MaxStepPx));
            for (var j = 1; j <= steps; j++)
            {
                var x = sx + (int)Math.Round(
                    (double)(ex - sx) * j / steps);
                var y = sy + (int)Math.Round(
                    (double)(ey - sy) * j / steps);
                var last = i + 2 == pts.Count && j == steps;
                events.Add(new Event(Kind.Move, x, y,
                    last ? SettleMs : moveDelay));
            }
        }
        events.Add(new Event(Kind.Up, pts[^1].X, pts[^1].Y,
            SettleMs));
        return events;
    }

    /// <summary>Pixel -> SendInput absolute coordinate
    /// (0..65535 across the virtual desktop).</summary>
    public static int NormalizeAbsolute(int value, int origin,
        int size)
    {
        if (size <= 1) return 0;
        var frac = (double)(value - origin) / (size - 1);
        return (int)Math.Round(
            Math.Clamp(frac, 0.0, 1.0) * 65535.0);
    }

    public sealed record SegmentEvidence(int Samples, int Changed,
        double Coverage, int AlreadyColored = 0)
    {
        // v97: the old Samples>=8 floor made small-part probes
        // mathematically unpassable. ProbeSegment guarantees only
        // a 40px segment for a narrow part (e.g. a 53px head),
        // and sampling every ~8px yields exactly 6 samples — so
        // live samples=6 changed=6 coverage=1.00 still read
        // verified=False and the edit aborted. The floor must
        // scale with the segment, not demand a long one: at
        // least 5 samples (~32px, so a single press dot of
        // brush width cannot span it), at least 4 changed
        // samples along it, and the same 60% coverage. A dot
        // hits 1-2 samples and fails both counts; a real stroke
        // over a 40px segment hits 6/6 and passes.
        public bool Verified => Samples >= 5 &&
            Changed + AlreadyColored >= 4 && Coverage >= 0.6;

        // v101: probe segment already in the target colour
        // (recolour retry: first pass painted the centre, old
        // fringe remains). Stroking it changes no pixels, so
        // change-evidence can never verify — skip the probe
        // stroke instead of aborting a working edit. Final
        // per-part + old-colour verify still gates done, so a
        // broken tool still fails honestly there.
        public double AlreadyCoverage => Samples == 0 ? 0
            : (double)AlreadyColored / Samples;
        public bool SkipProbe => Samples >= 5 &&
            AlreadyColored >= 4 && AlreadyCoverage >= 0.6;
    }

    /// <summary>v101 pre-probe check: how much of the segment
    /// already carries the target colour in the before frame?
    /// Same sampling/neighbourhood as AnalyzeSegment.</summary>
    public static SegmentEvidence SegmentAlreadyColored(
        IReadOnlyList<DrawCanvas.Rgb> before,
        int width, int height, int step,
        (int X, int Y) from, (int X, int Y) to, string canon)
    {
        var dist = Math.Sqrt((to.X - from.X) * (to.X - from.X) +
            (to.Y - from.Y) * (to.Y - from.Y));
        var samples = Math.Max(2, (int)(dist / 8) + 1);
        var already = 0;
        for (var i = 0; i < samples; i++)
        {
            var t = samples == 1 ? 0 : (double)i / (samples - 1);
            var x = (int)Math.Round(
                from.X + (to.X - from.X) * t) / Math.Max(1, step);
            var y = (int)Math.Round(
                from.Y + (to.Y - from.Y) * t) / Math.Max(1, step);
            if (x < 0 || y < 0 || x >= width || y >= height)
                continue;
            var r = Math.Max(1, 6 / Math.Max(1, step));
            var hit = false;
            for (var yy = Math.Max(0, y - r);
                 yy <= Math.Min(height - 1, y + r) && !hit; yy++)
                for (var xx = Math.Max(0, x - r);
                     xx <= Math.Min(width - 1, x + r); xx++)
                    if (DrawCanvas.IsColorPixel(canon,
                            before[yy * width + xx]))
                    { hit = true; break; }
            if (hit) already++;
        }
        return new SegmentEvidence(samples, 0,
            samples == 0 ? 0 : (double)already / samples,
            already);
    }

    /// <summary>Did pixels actually change ALONG this segment?
    /// Samples the segment every ~8px; a sample counts when its
    /// neighbourhood gained the stroke colour (or darkened
    /// strongly) vs the before frame. Old blobs elsewhere, a
    /// single dot, or an unchanged canvas all fail — this is the
    /// probe gate before drawing the whole house.</summary>
    public static SegmentEvidence AnalyzeSegment(
        IReadOnlyList<DrawCanvas.Rgb> before,
        IReadOnlyList<DrawCanvas.Rgb> after,
        int width, int height, int step,
        (int X, int Y) from, (int X, int Y) to, string canon)
    {
        var dist = Math.Sqrt((to.X - from.X) * (to.X - from.X) +
            (to.Y - from.Y) * (to.Y - from.Y));
        var samples = Math.Max(2, (int)(dist / 8) + 1);
        var changed = 0;
        var already = 0;
        var covered = 0;
        bool Hit(int sx, int sy)
        {
            var r = Math.Max(1, 6 / Math.Max(1, step));
            for (var y = Math.Max(0, sy - r);
                 y <= Math.Min(height - 1, sy + r); y++)
                for (var x = Math.Max(0, sx - r);
                     x <= Math.Min(width - 1, sx + r); x++)
                {
                    var b = before[y * width + x];
                    var a = after[y * width + x];
                    if (DrawCanvas.IsColorPixel(canon, a) &&
                        !DrawCanvas.IsColorPixel(canon, b))
                        return true;
                    var lumB = b.R + b.G + b.B;
                    var lumA = a.R + a.G + a.B;
                    if (lumB - lumA > 240) return true;
                    // v88: pale/textured brush colours (oil
                    // yellow on white/green) change hue far
                    // more than luminance. Any strong channel
                    // shift along the segment = stroke landed;
                    // exact colour is verified later per part.
                    var shift = Math.Abs(a.R - b.R) +
                        Math.Abs(a.G - b.G) +
                        Math.Abs(a.B - b.B);
                    if (shift > 170) return true;
                }
            return false;
        }
        for (var i = 0; i < samples; i++)
        {
            var t = samples == 1 ? 0 : (double)i / (samples - 1);
            var x = (int)Math.Round(
                from.X + (to.X - from.X) * t) / Math.Max(1, step);
            var y = (int)Math.Round(
                from.Y + (to.Y - from.Y) * t) / Math.Max(1, step);
            if (x < 0 || y < 0 || x >= width || y >= height)
                continue;
            // v101 union evidence: a sample already in the
            // target colour counts as covered even though the
            // stroke cannot change it; changed samples count
            // as before. Half-already + half-painted verifies.
            var r = Math.Max(1, 6 / Math.Max(1, step));
            var wasColored = false;
            for (var yy = Math.Max(0, y - r);
                 yy <= Math.Min(height - 1, y + r) && !wasColored;
                 yy++)
                for (var xx = Math.Max(0, x - r);
                     xx <= Math.Min(width - 1, x + r); xx++)
                    if (DrawCanvas.IsColorPixel(canon,
                            before[yy * width + xx]))
                    { wasColored = true; break; }
            var hit = Hit(x, y);
            if (wasColored) already++;
            if (hit) changed++;
            if (hit || wasColored) covered++;
        }
        return new SegmentEvidence(samples, changed,
            samples == 0 ? 0 : (double)covered / samples,
            already);
    }
}
