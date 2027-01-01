using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using AeroPilot.Core;
using FlaUI.UIA3;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Security.Cryptography;
using ManagedAutomationElement = System.Windows.Automation.AutomationElement;

namespace AeroPilot;

/// <summary>Which evidence produced a click point, strongest first.</summary>
public enum GroundSource { None, Uia, Ocr, Vision }

/// <summary>
/// One resolved (or refused) click target. X/Y are PHYSICAL pixels on the
/// primary screen, ready for NativeInput.ClickAt / ArrowOverlay.GlideTo;
/// X = Y = -1 means "no clickable point" (pattern-only UIA element with
/// empty bounds, or a refusal). Element is set only for the UIA source,
/// so callers can prefer Invoke/Select/Toggle patterns over the mouse.
/// </summary>
public sealed record GroundResult(
    bool Found, GroundSource Source, int X, int Y, string MatchedText,
    UiaElement? Element, bool Ambiguous, string Reason,
    string VerifiedName = "")
{
    public static GroundResult Refuse(string reason, bool ambiguous = false) =>
        new(false, GroundSource.None, -1, -1, "", null, ambiguous, reason);
}

/// <summary>
/// THE coordinate transform. Every click point in the grounding pipeline
/// passes through one instance of this class, and every conversion is
/// logged (grounding_transform / grounding_dpi).
///
/// The app is PerMonitorV2 DPI-aware (csproj ApplicationHighDpiMode), so
/// UIA bounding rectangles, Graphics.CopyFromScreen, OCR boxes taken from
/// that capture, SetCursorPos and the arrow overlay ALL already speak
/// physical pixels: the correct transform is identity for UIA/OCR and a
/// plain 0-1000 -> physical scale for vision. DPI is therefore logged
/// for diagnosis but NEVER divided out — dividing here is exactly the
/// double-scaling bug that makes clicks land at 125%/150% offsets.
/// The only real scale factors are the vision 0-1000 grid and a possible
/// OCR downscale to OcrEngine.MaxImageDimension, both handled below.
/// Primary screen only, matching ScreenCapture/NativeInput today.
/// </summary>
public sealed class CoordinateTransform
{
    private readonly StageLog _log;
    public int ScreenWidth { get; }
    public int ScreenHeight { get; }
    public int SystemDpi { get; }

    [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(Point p, uint flags);
    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType,
        out uint dpiX, out uint dpiY);
    private const uint MONITOR_DEFAULTTONEAREST = 2;

    public CoordinateTransform(StageLog log)
    {
        _log = log;
        (ScreenWidth, ScreenHeight) = ScreenCapture.PrimarySize;
        try { SystemDpi = (int)GetDpiForSystem(); } catch { SystemDpi = 96; }
        if (SystemDpi <= 0) SystemDpi = 96;
        _log.Line("grounding_dpi",
            $"screen={ScreenWidth}x{ScreenHeight} system_dpi={SystemDpi} " +
            $"scale={SystemDpi / 96.0:0.00} space=physical_px transform=identity");
    }

    /// <summary>Effective DPI of the monitor under a physical point
    /// (diagnostics only; see class remarks).</summary>
    public int DpiAt(int x, int y)
    {
        try
        {
            var monitor = MonitorFromPoint(new Point(x, y),
                MONITOR_DEFAULTTONEAREST);
            if (monitor != IntPtr.Zero &&
                GetDpiForMonitor(monitor, 0, out var dpiX, out _) == 0 &&
                dpiX > 0)
                return (int)dpiX;
        }
        catch { /* pre-Win8.1 shcore: fall through */ }
        return SystemDpi;
    }

    private (int X, int Y) Finish(string source, string input, double x, double y)
    {
        var px = Math.Clamp((int)Math.Round(x), 0, Math.Max(0, ScreenWidth - 1));
        var py = Math.Clamp((int)Math.Round(y), 0, Math.Max(0, ScreenHeight - 1));
        _log.Line("grounding_transform",
            $"source={source} in={input} out={px},{py} " +
            $"screen={ScreenWidth}x{ScreenHeight} dpi_at={DpiAt(px, py)}");
        return (px, py);
    }

    /// <summary>UIA element centre. Empty bounds (offscreen menu item kept
    /// for pattern activation) yield (-1,-1): pattern or nothing, never
    /// a click at 0,0.</summary>
    public (int X, int Y) FromUiaElement(UiaElement element)
    {
        if (element.Width <= 0 || element.Height <= 0)
        {
            _log.Line("grounding_transform",
                $"source=uia in=rect:{element.X},{element.Y}," +
                $"{element.Width}x{element.Height} out=none pattern_only=true");
            return (-1, -1);
        }
        return Finish("uia",
            $"rect:{element.X},{element.Y},{element.Width}x{element.Height}",
            element.X + element.Width / 2.0, element.Y + element.Height / 2.0);
    }

    /// <summary>OCR word/phrase box centre. The box is in OCR-input image
    /// pixels; imageW/imageH are that image's size, which equals the
    /// physical screen unless the capture was downscaled to
    /// OcrEngine.MaxImageDimension — the ratio below undoes exactly that
    /// one downscale and nothing else.</summary>
    public (int X, int Y) FromOcrBox(double boxX, double boxY,
        double boxW, double boxH, int imageW, int imageH) =>
        Finish("ocr", $"box:{boxX:0},{boxY:0},{boxW:0}x{boxH:0} img:{imageW}x{imageH}",
            (boxX + boxW / 2.0) * ScreenWidth / Math.Max(1, imageW),
            (boxY + boxH / 2.0) * ScreenHeight / Math.Max(1, imageH));

    /// <summary>Vision-model 0-1000 grid -> physical pixels.</summary>
    public (int X, int Y) FromVision1000(int x1000, int y1000) =>
        Finish("vision", $"{x1000},{y1000}",
            Math.Clamp(x1000, 0, 1000) * (double)ScreenWidth / 1000.0,
            Math.Clamp(y1000, 0, 1000) * (double)ScreenHeight / 1000.0);
}

/// <summary>
/// Click grounding pipeline, strongest evidence first — never guess:
///
///   1. UIA: element_id, then exact/unique label in the EXISTING snapshot
///      (no extra tree walk). Exact beats unique-contains; duplicates
///      are ambiguous, not a coin flip.
///   2. OCR (Windows.Media.Ocr, WinRT): only when a label is known and
///      UIA missed/ambiguous. Exact/unique normalized (Arabic/English)
///      word or phrase box from a native-resolution capture.
///   3. Vision coordinates (0-1000): last resort, and only after an
///      ElementFromPoint pre-click verification (FlaUI UIA3, managed
///      UIA fallback) confirms the element actually under the point
///      matches the expected label. Mismatch ABORTS the click.
///
/// Ambiguity at stage 1/2 falls through to stage 3 only when vision
/// coordinates exist, because stage 3's verification can then confirm
/// WHICH duplicate the model meant; without coordinates it refuses.
/// </summary>
public static class Grounding
{
    /// <summary>Label normalization for UIA names and OCR text alike:
    /// punctuation dropped, Arabic-Indic digits folded, then the shared
    /// FastCommands.Normalize (Arabic diacritics/tatweel, alef/ya/ta
    /// marbuta unification, Latin accent strip, case fold). So
    /// «اشترك!» = "اشترك", "Don't Save" = "dont save",
    /// "Sign-in" = "sign in".</summary>
    public static string NormalizeLabel(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (ch is >= '٠' and <= '٩') sb.Append((char)('0' + (ch - '٠')));
            else if (ch is '\'' or '’' or '‘') { /* dont, not don t */ }
            else if (char.IsLetterOrDigit(ch) || char.IsWhiteSpace(ch))
                sb.Append(ch);
            else sb.Append(' ');
        }
        return FastCommands.Normalize(sb.ToString());
    }

    private static bool HasArabic(string text) =>
        text.Any(ch => ch is >= '؀' and <= 'ۿ' or >= 'ݐ' and <= 'ݿ');

    public static async Task<GroundResult> ResolveAsync(
        StageLog log, UiaSnapshot? snapshot, string? label,
        int elementId = 0, (int X, int Y)? vision1000 = null,
        bool allowOcr = true, CancellationToken ct = default)
    {
        label = (label ?? "").Trim();
        var wanted = NormalizeLabel(label);
        var transform = new CoordinateTransform(log);
        var ambiguous = false;
        string? ocrNote = null;

        // ---- Stage 1: UIA, existing snapshot only. ----
        if (snapshot is not null)
        {
            if (elementId > 0)
            {
                var byId = snapshot.ById(elementId);
                if (byId is { Enabled: true })
                {
                    var (x, y) = transform.FromUiaElement(byId);
                    log.Line("grounding_uia",
                        $"match=element_id id={elementId} name={PointerTag.Short(byId.Name)}");
                    return new GroundResult(true, GroundSource.Uia, x, y,
                        byId.Name, byId, false, "uia element_id");
                }
                log.Line("grounding_uia",
                    $"match=none id={elementId} present={byId is not null} " +
                    $"enabled={byId?.Enabled}");
            }
            if (wanted.Length > 0)
            {
                var enabled = snapshot.Elements.Where(e => e.Enabled).ToList();
                var exact = PreferSized(enabled.Where(e =>
                    NormalizeLabel(e.Name) == wanted).ToList());
                if (exact.Count == 1)
                {
                    var (x, y) = transform.FromUiaElement(exact[0]);
                    log.Line("grounding_uia",
                        $"match=exact label={PointerTag.Short(label)} " +
                        $"name={PointerTag.Short(exact[0].Name)}");
                    return new GroundResult(true, GroundSource.Uia, x, y,
                        exact[0].Name, exact[0], false, "uia exact");
                }
                if (exact.Count > 1)
                {
                    ambiguous = true;
                    log.Line("grounding_uia",
                        $"match=ambiguous_exact label={PointerTag.Short(label)} " +
                        $"count={exact.Count}");
                }
                else if (wanted.Length >= 2)
                {
                    var contains = PreferSized(enabled.Where(e =>
                        NormalizeLabel(e.Name).Contains(wanted)).ToList());
                    if (contains.Count == 1)
                    {
                        var (x, y) = transform.FromUiaElement(contains[0]);
                        log.Line("grounding_uia",
                            $"match=unique_contains label={PointerTag.Short(label)} " +
                            $"name={PointerTag.Short(contains[0].Name)}");
                        return new GroundResult(true, GroundSource.Uia, x, y,
                            contains[0].Name, contains[0], false,
                            "uia unique contains");
                    }
                    if (contains.Count > 1)
                    {
                        ambiguous = true;
                        log.Line("grounding_uia",
                            $"match=ambiguous_contains label={PointerTag.Short(label)} " +
                            $"count={contains.Count}");
                    }
                }
            }
        }

        // ---- Stage 2: OCR words+boxes, exact/unique only. ----
        if (allowOcr && wanted.Length > 0)
        {
            var ocr = await OcrFindAsync(log, label, wanted, ct);
            if (ocr.Status == OcrStatus.Found)
            {
                var (x, y) = transform.FromOcrBox(
                    ocr.Box.X, ocr.Box.Y, ocr.Box.Width, ocr.Box.Height,
                    ocr.ImageWidth, ocr.ImageHeight);
                return new GroundResult(true, GroundSource.Ocr, x, y,
                    ocr.Text, null, false, $"ocr exact ({ocr.LanguageTag})");
            }
            if (ocr.Status == OcrStatus.Ambiguous) ambiguous = true;
            ocrNote = ocr.Note;
        }

        // ---- Stage 3: vision coordinates, verified before any click. ----
        if (vision1000 is { } vision)
        {
            var (px, py) = transform.FromVision1000(vision.X, vision.Y);
            // Snap to a snapshot element containing the point only when
            // it agrees with the label (or no label was given): that
            // restores pattern activation and exact bounds. A containing
            // element that DISAGREES is left to verification below,
            // which walks ancestors and aborts on a real mismatch.
            var hit = snapshot?.Elements
                .Where(e => e.Enabled && e.Width > 0 && e.Height > 0 &&
                            px >= e.X && px < e.X + e.Width &&
                            py >= e.Y && py < e.Y + e.Height)
                .OrderBy(e => (long)e.Width * e.Height)
                .FirstOrDefault();
            if (hit is not null &&
                (wanted.Length == 0 || LabelMatches(NormalizeLabel(hit.Name), wanted)))
            {
                var (x, y) = transform.FromUiaElement(hit);
                log.Line("grounding_vision",
                    $"snap=uia name={PointerTag.Short(hit.Name)}");
                return new GroundResult(true, GroundSource.Uia, x, y,
                    hit.Name, hit, false, "vision snapped to uia element",
                    hit.Name);
            }
            var verify = VerifyPoint(log, px, py, label, wanted);
            if (!verify.Ok)
                return GroundResult.Refuse(
                    $"vision point {vision.X},{vision.Y} rejected: {verify.Reason}");
            return new GroundResult(true, GroundSource.Vision, px, py,
                label, null, false, "vision verified", verify.Name);
        }

        // ---- Refuse, with the most useful reason available. ----
        if (ambiguous)
            return GroundResult.Refuse(
                $"several controls match \"{label}\"; ask the user which one",
                ambiguous: true);
        return GroundResult.Refuse(ocrNote is { Length: > 0 }
            ? $"no control labelled \"{label}\" on screen ({ocrNote})"
            : $"no control labelled \"{label}\" on screen");
    }

    /// <summary>Duplicates where exactly one has real bounds (the rest are
    /// offscreen/0-size copies) are not ambiguous: keep the sized one.</summary>
    private static List<UiaElement> PreferSized(List<UiaElement> matches)
    {
        if (matches.Count <= 1) return matches;
        var sized = matches.Where(e => e.Width > 0 && e.Height > 0).ToList();
        return sized.Count == 1 ? sized : matches;
    }

    private static bool LabelMatches(string normalizedName, string wanted) =>
        normalizedName.Length > 0 && wanted.Length > 0 &&
        (normalizedName == wanted ||
         normalizedName.Contains(wanted) ||
         (normalizedName.Length >= 2 && wanted.Contains(normalizedName)));

    // ------------------------------------------------------------------
    // Pre-click verification: what is ACTUALLY under the vision point?
    // ------------------------------------------------------------------

    private sealed record HitInfo(string Name, string AutomationId,
        string ControlType, Rectangle Bounds, bool Enabled);

    /// <summary>ElementFromPoint via FlaUI UIA3 (native
    /// IUIAutomation.ElementFromPoint), walking up to 8 ancestors: the
    /// leaf is often a text/image child of the labelled button. Falls
    /// back to managed UIA (System.Windows.Automation) if FlaUI throws.
    /// With a label, some ancestor's Name/AutomationId must match it
    /// (exact/contains either way, normalized); otherwise abort. With
    /// no label there is no expectation to mismatch, so only a missing
    /// or disabled element aborts.</summary>
    private static (bool Ok, string Name, string Reason) VerifyPoint(
        StageLog log, int px, int py, string label, string wanted)
    {
        List<HitInfo> chain;
        string via;
        try { chain = FlaUiChain(px, py); via = "flaui_uia3"; }
        catch (Exception ex)
        {
            log.Line("grounding_verify",
                $"via=flaui_uia3 error={ex.GetType().Name} fallback=managed_uia");
            try { chain = ManagedChain(px, py); via = "managed_uia"; }
            catch (Exception ex2)
            {
                log.Line("grounding_verify",
                    $"via=managed_uia error={ex2.GetType().Name} result=abort");
                return (false, "",
                    "could not inspect the element at the point " +
                    $"({ex2.GetType().Name}); click aborted");
            }
        }
        if (chain.Count == 0)
        {
            log.Line("grounding_verify",
                $"via={via} point={px},{py} result=abort reason=no_element");
            return (false, "", "no element at the point; click aborted");
        }
        var leaf = chain[0];
        if (!leaf.Enabled)
        {
            log.Line("grounding_verify",
                $"via={via} point={px},{py} name={PointerTag.Short(leaf.Name)} " +
                $"type={leaf.ControlType} result=abort reason=disabled");
            return (false, leaf.Name,
                $"element at the point (\"{leaf.Name}\") is disabled; click aborted");
        }
        if (leaf.Bounds.Width > 0 && leaf.Bounds.Height > 0 &&
            !leaf.Bounds.Contains(px, py))
        {
            log.Line("grounding_verify",
                $"via={via} point={px},{py} name={PointerTag.Short(leaf.Name)} " +
                $"bounds={leaf.Bounds} result=abort reason=point_outside_bounds");
            return (false, leaf.Name,
                "element at the point does not contain it (stale layout); " +
                "click aborted");
        }
        if (wanted.Length == 0)
        {
            log.Line("grounding_verify",
                $"via={via} point={px},{py} name={PointerTag.Short(leaf.Name)} " +
                $"type={leaf.ControlType} result=ok reason=no_label_expected");
            return (true, leaf.Name, "");
        }
        foreach (var hit in chain)
        {
            if (LabelMatches(NormalizeLabel(hit.Name), wanted) ||
                LabelMatches(NormalizeLabel(hit.AutomationId), wanted))
            {
                log.Line("grounding_verify",
                    $"via={via} point={px},{py} expected={PointerTag.Short(label)} " +
                    $"matched={PointerTag.Short(hit.Name)} type={hit.ControlType} result=ok");
                return (true, hit.Name, "");
            }
        }
        // v58: container-only hit (CapCut Window) = no specific
        // element to mismatch; accept vision point.
        if (VisionVerifyPolicy.IsContainerOnly(
                chain.Select(h => (h.Name, h.ControlType,
                    h.Bounds.Width, h.Bounds.Height)),
                ScreenCapture.PrimarySize.Width,
                ScreenCapture.PrimarySize.Height))
        {
            log.Line("grounding_verify",
                $"via={via} point={px},{py} expected={PointerTag.Short(label)} " +
                $"seen={PointerTag.Short(leaf.Name)} type={leaf.ControlType} " +
                "result=ok reason=container_only_no_specific_element");
            return (true, leaf.Name, "");
        }
        var seen = string.Join(" / ", chain
            .Select(h => h.Name).Where(n => n.Length > 0)
            .Distinct().Take(4));
        log.Line("grounding_verify",
            $"via={via} point={px},{py} expected={PointerTag.Short(label)} " +
            $"seen={PointerTag.Short(seen)} type={leaf.ControlType} " +
            "result=abort reason=mismatch");
        return (false, leaf.Name,
            $"element at the point is \"{(seen.Length > 0 ? seen : leaf.ControlType)}\", " +
            $"not \"{label}\"; click aborted");
    }

    private static List<HitInfo> FlaUiChain(int px, int py)
    {
        using var automation = new UIA3Automation();
        var chain = new List<HitInfo>();
        var element = automation.FromPoint(new Point(px, py));
        for (var depth = 0; element is not null && depth < 8; depth++)
        {
            var props = element.Properties;
            var enabled = !props.IsEnabled.TryGetValue(out var isEnabled) || isEnabled;
            chain.Add(new HitInfo(
                props.Name.ValueOrDefault ?? "",
                props.AutomationId.ValueOrDefault ?? "",
                props.ControlType.ValueOrDefault.ToString(),
                props.BoundingRectangle.ValueOrDefault,
                enabled));
            try { element = element.Parent; }
            catch { break; } // desktop root has no parent
        }
        return chain;
    }

    private static List<HitInfo> ManagedChain(int px, int py)
    {
        var chain = new List<HitInfo>();
        var element = ManagedAutomationElement.FromPoint(
            new System.Windows.Point(px, py));
        var walker = System.Windows.Automation.TreeWalker.ControlViewWalker;
        for (var depth = 0; element is not null && depth < 8; depth++)
        {
            var current = element.Current;
            var rect = current.BoundingRectangle;
            chain.Add(new HitInfo(
                current.Name ?? "",
                current.AutomationId ?? "",
                current.ControlType?.ProgrammaticName
                    .Replace("ControlType.", "") ?? "",
                rect.IsEmpty
                    ? Rectangle.Empty
                    : new Rectangle((int)rect.X, (int)rect.Y,
                        (int)rect.Width, (int)rect.Height),
                current.IsEnabled));
            try { element = walker.GetParent(element); }
            catch { break; }
        }
        return chain;
    }

    // ------------------------------------------------------------------
    // OCR fallback: Windows.Media.Ocr over a native-resolution capture.
    // ------------------------------------------------------------------

    private enum OcrStatus { Found, Ambiguous, NotFound, Unavailable }

    private sealed record OcrOutcome(OcrStatus Status, string Text,
        RectangleF Box, int ImageWidth, int ImageHeight,
        string LanguageTag, string Note);

    private sealed record OcrCandidate(string Text, RectangleF Box, string LanguageTag);

    /// <summary>Exact/unique normalized phrase match over OCR words+boxes.
    /// Graceful when no (or no Arabic) language pack is installed: logs
    /// ocr_langs, returns Unavailable with an install hint, never throws.
    /// At most 3 recognizers run (label script first, then the user
    /// profile language), so a machine with many packs stays fast.</summary>
    private static async Task<OcrOutcome> OcrFindAsync(
        StageLog log, string label, string wanted, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        IReadOnlyList<Language> available;
        try { available = OcrEngine.AvailableRecognizerLanguages; }
        catch (Exception ex)
        {
            log.Line("ocr_langs", $"available=error:{ex.GetType().Name}");
            return new OcrOutcome(OcrStatus.Unavailable, "", RectangleF.Empty,
                0, 0, "", "OCR unavailable: " + ex.GetType().Name);
        }
        var tags = available.Select(l => l.LanguageTag).ToList();
        var arabicLabel = HasArabic(label);
        log.Line("ocr_langs",
            $"available={(tags.Count == 0 ? "none" : string.Join(",", tags))} " +
            $"label_script={(arabicLabel ? "arabic" : "latin")}");
        if (available.Count == 0)
        {
            log.Line("ocr_unavailable", "reason=no_language_pack");
            return new OcrOutcome(OcrStatus.Unavailable, "", RectangleF.Empty,
                0, 0, "",
                "no OCR language pack installed; add one in Settings > " +
                "Time & language > Language & region");
        }
        var hasArabic = tags.Any(t =>
            t.StartsWith("ar", StringComparison.OrdinalIgnoreCase));
        if (arabicLabel && !hasArabic &&
            !label.Any(ch => ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z'))
        {
            // A purely Arabic label cannot be read by a non-Arabic
            // recognizer; skip the capture instead of burning time.
            log.Line("ocr_unavailable", "reason=no_arabic_pack");
            return new OcrOutcome(OcrStatus.Unavailable, "", RectangleF.Empty,
                0, 0, "",
                "no Arabic OCR language pack installed; add Arabic in " +
                "Settings > Time & language > Language & region");
        }

        // Order: label-script family, user-profile language, the rest.
        string? profileTag = null;
        try
        {
            profileTag = OcrEngine.TryCreateFromUserProfileLanguages()
                ?.RecognizerLanguage.LanguageTag;
        }
        catch { /* profile language has no OCR pack: ordering only */ }
        var scriptFamily = arabicLabel ? "ar" : "en";
        var ordered = available
            .OrderBy(l => Family(l.LanguageTag) == scriptFamily ? 0
                        : l.LanguageTag == profileTag ? 1 : 2)
            .Take(3)
            .ToList();

        var (screenW, screenH) = ScreenCapture.PrimarySize;
        using var capture = CaptureNative(screenW, screenH);
        var image = capture;
        Bitmap? scaled = null;
        var maxDimension = (int)OcrEngine.MaxImageDimension;
        if (maxDimension > 0 &&
            Math.Max(capture.Width, capture.Height) > maxDimension)
        {
            var ratio = (double)maxDimension /
                        Math.Max(capture.Width, capture.Height);
            scaled = new Bitmap(
                Math.Max(1, (int)Math.Round(capture.Width * ratio)),
                Math.Max(1, (int)Math.Round(capture.Height * ratio)),
                PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(scaled);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(capture, 0, 0, scaled.Width, scaled.Height);
            image = scaled;
        }
        try
        {
            using var softwareBitmap = ToSoftwareBitmap(image);
            var matches = new List<OcrCandidate>();
            var totalWords = 0;
            foreach (var language in ordered)
            {
                ct.ThrowIfCancellationRequested();
                OcrEngine? engine;
                try { engine = OcrEngine.TryCreateFromLanguage(language); }
                catch { engine = null; }
                if (engine is null) continue;
                OcrResult result;
                try { result = await engine.RecognizeAsync(softwareBitmap); }
                catch (Exception ex)
                {
                    log.Line("ocr_error",
                        $"lang={language.LanguageTag} error={ex.GetType().Name}");
                    continue;
                }
                totalWords += result.Lines.Sum(l => l.Words.Count);
                matches.AddRange(ExactMatches(result, wanted,
                    language.LanguageTag));
            }
            var distinct = Dedupe(matches);
            log.Line("ocr_result",
                $"label={PointerTag.Short(label)} langs_tried=" +
                $"{string.Join(",", ordered.Select(l => l.LanguageTag))} " +
                $"words={totalWords} exact_matches={distinct.Count} " +
                $"img={image.Width}x{image.Height}",
                clock.ElapsedMilliseconds);
            if (distinct.Count == 1)
                return new OcrOutcome(OcrStatus.Found, distinct[0].Text,
                    distinct[0].Box, image.Width, image.Height,
                    distinct[0].LanguageTag, "");
            if (distinct.Count > 1)
                return new OcrOutcome(OcrStatus.Ambiguous, "", RectangleF.Empty,
                    image.Width, image.Height, "",
                    $"OCR found {distinct.Count} exact matches");
            return new OcrOutcome(OcrStatus.NotFound, "", RectangleF.Empty,
                image.Width, image.Height, "",
                arabicLabel && !hasArabic
                    ? "no Arabic OCR language pack installed"
                    : "OCR found no exact match");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            log.Line("ocr_error", $"error={ex.GetType().Name}:{ex.Message}");
            return new OcrOutcome(OcrStatus.Unavailable, "", RectangleF.Empty,
                0, 0, "", "OCR failed: " + ex.GetType().Name);
        }
        finally { scaled?.Dispose(); }
    }

    /// <summary>v60: all OCR words (en + ar) with physical-pixel
    /// boxes, for split-label matching (CapCut "Default"+"text")
    /// where exact-phrase grounding cannot match.</summary>
    public static async Task<List<CapCutWorkflow.OcrWord>>
        OcrWordsAsync(StageLog log, CancellationToken ct = default)
    {
        var words = new List<CapCutWorkflow.OcrWord>();
        try
        {
            var (screenW, screenH) = ScreenCapture.PrimarySize;
            using var capture = CaptureNative(screenW, screenH);
            using var softwareBitmap = ToSoftwareBitmap(capture);
            foreach (var language in OcrEngine
                         .AvailableRecognizerLanguages.Take(3))
            {
                ct.ThrowIfCancellationRequested();
                OcrEngine? engine;
                try { engine = OcrEngine.TryCreateFromLanguage(language); }
                catch { engine = null; }
                if (engine is null) continue;
                OcrResult result;
                try { result = await engine.RecognizeAsync(softwareBitmap); }
                catch { continue; }
                foreach (var line in result.Lines)
                foreach (var w in line.Words)
                {
                    var r = w.BoundingRect;
                    words.Add(new CapCutWorkflow.OcrWord(w.Text,
                        (int)r.X, (int)r.Y, (int)r.Width, (int)r.Height));
                }
            }
            log.Line("ocr_words", $"count={words.Count}");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            log.Line("ocr_words", $"error={ex.GetType().Name}");
        }
        return words;
    }

    private static string Family(string languageTag) =>
        languageTag.Split('-')[0].ToLowerInvariant();

    private static Bitmap CaptureNative(int width, int height)
    {
        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bitmap);
        g.CopyFromScreen(0, 0, 0, 0, new Size(width, height),
            CopyPixelOperation.SourceCopy);
        return bitmap;
    }

    private static SoftwareBitmap ToSoftwareBitmap(Bitmap bitmap)
    {
        var width = bitmap.Width;
        var height = bitmap.Height;
        var bytes = new byte[width * height * 4];
        var data = bitmap.LockBits(new Rectangle(0, 0, width, height),
            ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (var row = 0; row < height; row++)
                Marshal.Copy(IntPtr.Add(data.Scan0, row * data.Stride),
                    bytes, row * width * 4, width * 4);
        }
        finally { bitmap.UnlockBits(data); }
        // GDI captures can carry alpha=0; Ignore (not Premultiplied)
        // keeps the OCR input from turning black.
        return SoftwareBitmap.CreateCopyFromBuffer(
            CryptographicBuffer.CreateFromByteArray(bytes),
            BitmapPixelFormat.Bgra8, width, height, BitmapAlphaMode.Ignore);
    }

    /// <summary>Exact normalized matches only: single words, consecutive
    /// word phrases within a line (forward and reversed — Arabic OCR
    /// word order is not guaranteed logical), and whole lines.</summary>
    private static IEnumerable<OcrCandidate> ExactMatches(
        OcrResult result, string wanted, string languageTag)
    {
        var labelWords = wanted.Split(' ',
            StringSplitOptions.RemoveEmptyEntries).Length;
        foreach (var line in result.Lines)
        {
            var words = line.Words;
            if (words.Count == 0) continue;
            if (NormalizeLabel(line.Text) == wanted)
                yield return new OcrCandidate(line.Text.Trim(),
                    Union(words.Select(w => ToRectF(w.BoundingRect))),
                    languageTag);
            var maxPhrase = Math.Min(words.Count, labelWords + 1);
            for (var start = 0; start < words.Count; start++)
            for (var length = 1; length <= maxPhrase &&
                                   start + length <= words.Count; length++)
            {
                var slice = words.Skip(start).Take(length).ToList();
                var box = Union(slice.Select(w => ToRectF(w.BoundingRect)));
                var forward = string.Join(' ', slice.Select(w => w.Text));
                if (NormalizeLabel(forward) == wanted)
                    yield return new OcrCandidate(forward, box, languageTag);
                if (length > 1)
                {
                    var reversed = string.Join(' ',
                        slice.AsEnumerable().Reverse().Select(w => w.Text));
                    if (NormalizeLabel(reversed) == wanted)
                        yield return new OcrCandidate(reversed, box, languageTag);
                }
            }
        }
    }

    private static RectangleF ToRectF(Windows.Foundation.Rect rect) =>
        new((float)rect.X, (float)rect.Y,
            (float)rect.Width, (float)rect.Height);

    private static RectangleF Union(IEnumerable<RectangleF> rects)
    {
        var list = rects.ToList();
        var left = list.Min(r => r.Left);
        var top = list.Min(r => r.Top);
        var right = list.Max(r => r.Right);
        var bottom = list.Max(r => r.Bottom);
        return RectangleF.FromLTRB(left, top, right, bottom);
    }

    /// <summary>The same physical text recognized by two engines (or as
    /// both a line and a phrase) is ONE match, not ambiguity.</summary>
    private static List<OcrCandidate> Dedupe(List<OcrCandidate> matches)
    {
        var distinct = new List<OcrCandidate>();
        foreach (var match in matches)
        {
            var duplicate = distinct.Any(d =>
            {
                var dx = (d.Box.Left + d.Box.Width / 2) -
                         (match.Box.Left + match.Box.Width / 2);
                var dy = (d.Box.Top + d.Box.Height / 2) -
                         (match.Box.Top + match.Box.Height / 2);
                var tolerance = Math.Max(10f,
                    Math.Max(d.Box.Height, match.Box.Height));
                return Math.Abs(dx) <= tolerance && Math.Abs(dy) <= tolerance;
            });
            if (!duplicate) distinct.Add(match);
        }
        return distinct;
    }
}
