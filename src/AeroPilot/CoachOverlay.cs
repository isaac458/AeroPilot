using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using AeroPilot.Core;

namespace AeroPilot;

/// <summary>Per-pixel-alpha desktop overlay for AeroPilot's Explain &amp;
/// Interactive Step-by-Step Coach modes. Click-through (WS_EX_TRANSPARENT)
/// so the user interacts directly with real apps while the overlay tracks
/// clicks on the highlighted step and advances smoothly to the next one.</summary>
public sealed class CoachOverlay : Form
{
    private readonly AppSettings _settings;
    private readonly StageLog? _log;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 30 };
    private readonly SynchronizationContext? _ui = SynchronizationContext.Current;
    private Bitmap? _bitmap;
    private CoachSession? _session;
    private DateTime _shownAt = DateTime.UtcNow;
    private DateTime _completeUntil = DateTime.MinValue;
    private bool _prevLeftDown;
    private bool _prevEscDown;
    private bool _rendering;
    private Func<CoachStep, Task<CoachStep>>? _reground;
    private bool _regrounding;
    private string _doneMessage = "";

    public bool IsShowing => _session is { IsActive: true } || DateTime.UtcNow < _completeUntil;

    public CoachOverlay(AppSettings settings, StageLog? log = null)
    {
        _settings = settings;
        _log = log;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1366, 768);
        TopMost = true;
        ShowInTaskbar = false;
        _timer.Tick += Tick;
        _timer.Start();
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE
            cp.ExStyle |= 0x00080000 | 0x00000020 | 0x00000080 | 0x08000000;
            return cp;
        }
    }

    private void OnUi(Action a)
    {
        if (_ui != null && SynchronizationContext.Current != _ui)
            _ui.Post(_ => { try { a(); } catch (Exception ex) { _log?.Line("coach_overlay_err", ex.Message); } }, null);
        else a();
    }

    public void ShowPlan(CoachPlan plan, Func<CoachStep, Task<CoachStep>>? reground = null)
    {
        OnUi(() =>
        {
            _reground = reground;
            _session = new CoachSession(plan);
            _shownAt = DateTime.UtcNow;
            _completeUntil = DateTime.MinValue;
            _prevLeftDown = (GetAsyncKeyState(0x01) & 0x8000) != 0;
            _prevEscDown = (GetAsyncKeyState(0x1B) & 0x8000) != 0;
            Bounds = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1366, 768);
            if (!Visible) { Show(); CaptureExclusion.Apply(Handle, _settings.HideFromCapture); }
            Render();
            _log?.Line("coach_show", $"mode={plan.Mode} steps={plan.Steps.Count} heading={plan.Heading}");
        });
    }

    public void Dismiss()
    {
        OnUi(() =>
        {
            _session?.Dismiss();
            _session = null;
            _completeUntil = DateTime.MinValue;
            Hide();
        });
    }

    private async void Tick(object? sender, EventArgs e)
    {
        if (!Visible) return;

        // Completion toast auto-close
        if (_session is null)
        {
            if (DateTime.UtcNow >= _completeUntil) { Hide(); return; }
            Render();
            return;
        }

        // Escape dismisses any active explain card or coaching tour
        var escDown = (GetAsyncKeyState(0x1B) & 0x8000) != 0;
        if (escDown && !_prevEscDown)
        {
            Dismiss();
            return;
        }
        _prevEscDown = escDown;

        // Auto-fade single explain cards after 16 seconds
        if (_session.Mode == CoachMode.Explain &&
            (DateTime.UtcNow - _shownAt).TotalSeconds > 16)
        {
            Dismiss();
            return;
        }

        // Interactive click detection without blocking real clicks
        var leftDown = (GetAsyncKeyState(0x01) & 0x8000) != 0;
        if (leftDown && !_prevLeftDown && !_regrounding)
        {
            GetCursorPos(out var pt);
            var localX = pt.X - Left;
            var localY = pt.Y - Top;
            var beforeIdx = _session.Index;
            if (_session.HandleClick(localX, localY, pad: 18))
            {
                if (_session.IsDismissed)
                {
                    _session = null;
                    Hide();
                    return;
                }
                if (_session.IsCompleted)
                {
                    var en = _settings.UiLanguage == "en";
                    _doneMessage = en
                        ? "All steps completed — great job!"
                        : "أحسنت! أتممت جميع الخطوات بنجاح";
                    _session = null;
                    _completeUntil = DateTime.UtcNow.AddSeconds(2.8);
                    _log?.Line("coach_complete", "all_steps_done");
                    Render();
                    return;
                }
                if (_session.Index != beforeIdx && _session.Current is { } nextStep)
                {
                    _shownAt = DateTime.UtcNow;
                    _log?.Line("coach_step", $"step={nextStep.Number}/{_session.TotalSteps} label={nextStep.TargetLabel}");
                    if (_reground is not null)
                    {
                        _regrounding = true;
                        try
                        {
                            await Task.Delay(260); // let app open menu/tab after user's click
                            var resolved = await _reground(nextStep);
                            _session?.UpdateCurrentBounds(resolved);
                        }
                        catch (Exception ex) { _log?.Line("coach_reground_err", ex.Message); }
                        finally { _regrounding = false; }
                    }
                }
            }
        }
        _prevLeftDown = leftDown;
        Render();
    }

    private void Render()
    {
        if (_rendering || Width <= 0 || Height <= 0) return;
        _rendering = true;
        try
        {
            if (_bitmap is null || _bitmap.Width != Width || _bitmap.Height != Height)
            {
                _bitmap?.Dispose();
                _bitmap = new Bitmap(Width, Height, PixelFormat.Format32bppPArgb);
            }
            using (var g = Graphics.FromImage(_bitmap))
            {
                g.Clear(Color.Transparent);
                var phase = (float)((DateTime.UtcNow - _shownAt).TotalSeconds);
                if (_session is { Current: { } step })
                {
                    var accent = ResolveAccent(step.AccentHex);
                    DrawCoachScene(g, Width, Height, step, _session.Mode,
                        _session.TotalSteps, accent, phase, _settings.UiLanguage != "en");
                }
                else if (DateTime.UtcNow < _completeUntil)
                {
                    DrawCompleteBanner(g, Width, Height, _doneMessage,
                        ResolveAccent("#3BE3A5"), _settings.UiLanguage != "en");
                }
            }

            var screenDc = GetDC(IntPtr.Zero);
            var memDc = CreateCompatibleDC(screenDc);
            var hbmp = _bitmap.GetHbitmap(Color.FromArgb(0));
            var old = SelectObject(memDc, hbmp);
            var dst = Location;
            var size = Size;
            var src = Point.Empty;
            var blend = new Blend { Alpha = 255, Format = 1 };
            UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, 2);
            SelectObject(memDc, old);
            DeleteObject(hbmp);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
        catch { /* skip frame rather than crashing UI */ }
        finally { _rendering = false; }
    }

    private Color ResolveAccent(string modelHex)
    {
        if (!string.IsNullOrWhiteSpace(modelHex))
            try { return ColorTranslator.FromHtml(modelHex); } catch { }
        return Color.FromArgb(244, 244, 245); // clean neutral chalk instead of neon blue
    }

    /// <summary>Public pure GDI+ renderer reused by visual preview tests so
    /// preview images match the real desktop overlay pixel-for-pixel.</summary>
    public static void DrawCoachScene(Graphics g, int canvasW, int canvasH,
        CoachStep step, CoachMode mode, int totalSteps, Color accent,
        float phaseSec, bool rtl)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

        var pulse = 0.5f + 0.5f * MathF.Sin(phaseSec * 3.0f);
        var target = step.HasBounds
            ? new RectangleF(step.X, step.Y, step.Width, step.Height)
            : new RectangleF(canvasW / 2f - 48, canvasH / 2f - 22, 96, 44);

        // Gentle neutral charcoal dim (true black, zero blue wash)
        if (step.Shape == "spotlight" || mode == CoachMode.Coach)
        {
            var alpha = step.Shape == "spotlight" ? 110 : 54;
            using var dimPath = new GraphicsPath();
            dimPath.AddRectangle(new RectangleF(0, 0, canvasW, canvasH));
            var hole = RectangleF.Inflate(target, 8, 8);
            using var holePath = Theme.RoundedRect(hole, step.Shape == "circle" ? Math.Max(hole.Width, hole.Height) / 2f : 10f);
            dimPath.AddPath(holePath, false);
            dimPath.FillMode = FillMode.Alternate;
            using var dim = new SolidBrush(Color.FromArgb(alpha, 0, 0, 0));
            g.FillPath(dim, dimPath);
        }

        // Crisp restrained highlight shape chosen by the model (no neon blur tubes)
        DrawHighlightShape(g, target, step.Shape, accent, pulse);

        // Clean solid numbered badge for Coach Mode
        if (mode == CoachMode.Coach)
        {
            var bx = rtl ? target.Right - 4 : target.Left - 22;
            var by = Math.Max(8f, target.Top - 13);
            bx = Math.Clamp(bx, 8f, canvasW - 34f);
            var badgeRect = new RectangleF(bx, by, 24, 24);
            var isLightAccent = (accent.R * 0.299 + accent.G * 0.587 + accent.B * 0.114) > 165;
            using (var bSh = new SolidBrush(Color.FromArgb(110, 0, 0, 0)))
                g.FillEllipse(bSh, new RectangleF(bx, by + 2, 24, 24));
            using (var bFill = new SolidBrush(accent))
                g.FillEllipse(bFill, badgeRect);
            using (var bRim = new Pen(isLightAccent ? Color.FromArgb(200, 24, 24, 27) : Color.FromArgb(220, 255, 255, 255), 1.4f))
                g.DrawEllipse(bRim, badgeRect);
            using var nFont = new Font("Segoe UI", 9.8f, FontStyle.Bold, GraphicsUnit.Point);
            TextRenderer.DrawText(g, step.Number.ToString(), nFont,
                Rectangle.Round(badgeRect),
                isLightAccent ? Color.FromArgb(24, 24, 27) : Color.White,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        // Crisp editorial popover card
        DrawCard(g, canvasW, canvasH, target, step, mode, totalSteps, accent, rtl);
    }

    private static void DrawHighlightShape(Graphics g, RectangleF target, string shape,
        Color accent, float pulse)
    {
        var pad = 4f + pulse * 1.6f;
        var box = RectangleF.Inflate(target, pad, pad);
        var stroke = Color.FromArgb((int)(205 + pulse * 45), accent);
        var under = Color.FromArgb(135, 0, 0, 0);

        switch (shape)
        {
            case "circle":
            {
                var d = Math.Max(box.Width, box.Height) + 6;
                var cx = box.Left + box.Width / 2f;
                var cy = box.Top + box.Height / 2f;
                var circle = new RectangleF(cx - d / 2f, cy - d / 2f, d, d);
                using (var sh = new Pen(under, 4.2f))
                    g.DrawEllipse(sh, circle);
                using (var rim = new Pen(stroke, 2.2f))
                    g.DrawEllipse(rim, circle);
                break;
            }
            case "rect":
            {
                using (var sh = new Pen(under, 4f))
                    g.DrawRectangle(sh, box.X, box.Y, box.Width, box.Height);
                using (var rim = new Pen(stroke, 2f))
                    g.DrawRectangle(rim, box.X, box.Y, box.Width, box.Height);
                // Crisp Figma-like corner anchor dots
                foreach (var pt in new[] { new PointF(box.Left, box.Top), new PointF(box.Right, box.Top), new PointF(box.Left, box.Bottom), new PointF(box.Right, box.Bottom) })
                {
                    using var f = new SolidBrush(Color.White);
                    using var b = new Pen(stroke, 1.4f);
                    g.FillRectangle(f, pt.X - 2.5f, pt.Y - 2.5f, 5f, 5f);
                    g.DrawRectangle(b, pt.X - 2.5f, pt.Y - 2.5f, 5f, 5f);
                }
                break;
            }
            case "bracket":
            {
                var len = Math.Min(14f, Math.Min(box.Width, box.Height) * 0.4f);
                using var sh = new Pen(under, 4.2f) { StartCap = LineCap.Square, EndCap = LineCap.Square };
                using var pen = new Pen(stroke, 2.2f) { StartCap = LineCap.Square, EndCap = LineCap.Square };
                foreach (var p in new[] { sh, pen })
                {
                    g.DrawLines(p, new[] { new PointF(box.Left, box.Top + len), new PointF(box.Left, box.Top), new PointF(box.Left + len, box.Top) });
                    g.DrawLines(p, new[] { new PointF(box.Right - len, box.Top), new PointF(box.Right, box.Top), new PointF(box.Right, box.Top + len) });
                    g.DrawLines(p, new[] { new PointF(box.Left, box.Bottom - len), new PointF(box.Left, box.Bottom), new PointF(box.Left + len, box.Bottom) });
                    g.DrawLines(p, new[] { new PointF(box.Right - len, box.Bottom), new PointF(box.Right, box.Bottom), new PointF(box.Right, box.Bottom - len) });
                }
                break;
            }
            case "underline":
            {
                var y = target.Bottom + 4f;
                using var sh = new Pen(under, 4.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                using var pen = new Pen(stroke, 2.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawLine(sh, target.Left, y, target.Right, y);
                g.DrawLine(pen, target.Left, y, target.Right, y);
                break;
            }
            case "arrow":
            {
                var tip = new PointF(target.Left + target.Width / 2f, target.Top - 6f);
                var tail = new PointF(tip.X, tip.Y - 26f - pulse * 3f);
                using var sh = new Pen(under, 4.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                using var pen = new Pen(stroke, 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                g.DrawLine(sh, tail, tip);
                g.DrawLine(pen, tail, tip);
                g.DrawLines(sh, new[] { new PointF(tip.X - 6.5f, tip.Y - 7.5f), tip, new PointF(tip.X + 6.5f, tip.Y - 7.5f) });
                g.DrawLines(pen, new[] { new PointF(tip.X - 6.5f, tip.Y - 7.5f), tip, new PointF(tip.X + 6.5f, tip.Y - 7.5f) });
                using var rp = Theme.RoundedRect(RectangleF.Inflate(target, 3, 3), 8f);
                using var soft = new Pen(Color.FromArgb(140, stroke), 1.4f);
                g.DrawPath(soft, rp);
                break;
            }
            default: // rounded_rect | spotlight
            {
                using var rp = Theme.RoundedRect(box, 10f);
                using (var sh = new Pen(under, 4f))
                    g.DrawPath(sh, rp);
                using (var rim = new Pen(stroke, 2f))
                    g.DrawPath(rim, rp);
                break;
            }
        }
    }

    private static void DrawCard(Graphics g, int canvasW, int canvasH, RectangleF target,
        CoachStep step, CoachMode mode, int totalSteps, Color accent, bool rtl)
    {
        var isPaper = step.CardStyle == "paper";
        var isPill = step.CardStyle == "pill";
        var isBadge = step.CardStyle == "badge";
        var isCallout = step.CardStyle == "callout";

        var maxCardW = isPill ? 360 : 308;
        var padX = isPill ? 16 : 16;
        var padY = isPill ? 10 : 13;

        using var titleFont = new Font("Segoe UI", isPill ? 11.2f : 12.8f, FontStyle.Bold, GraphicsUnit.Point);
        using var bodyFont = new Font("Segoe UI", 9.8f, FontStyle.Regular, GraphicsUnit.Point);
        using var metaFont = new Font("Segoe UI", 8.6f, FontStyle.Bold, GraphicsUnit.Point);

        var flags = TextFormatFlags.WordBreak | (rtl ? TextFormatFlags.Right | TextFormatFlags.RightToLeft : TextFormatFlags.Left);
        var innerW = maxCardW - padX * 2;
        var titleSz = TextRenderer.MeasureText(step.Title, titleFont, new Size(innerW, 200), flags);
        var bodySz = string.IsNullOrWhiteSpace(step.Body)
            ? Size.Empty
            : TextRenderer.MeasureText(step.Body, bodyFont, new Size(innerW, 300), flags);
        var headerH = (mode == CoachMode.Coach || isBadge) && !isPill ? 18 : 0;
        var cardW = Math.Clamp(Math.Max(titleSz.Width, bodySz.Width) + padX * 2 + 6, isPill ? 160 : 210, maxCardW);
        var cardH = padY * 2 + headerH + titleSz.Height + (bodySz.Height > 0 ? bodySz.Height + 5 : 0);

        var gap = step.Shape == "arrow" ? 16f : 14f;
        var cardX = target.Left + target.Width / 2f - cardW / 2f;
        var cardY = target.Bottom + gap;
        if (cardY + cardH > canvasH - 16)
            cardY = target.Top - gap - cardH;
        cardX = Math.Clamp(cardX, 14f, Math.Max(14f, canvasW - cardW - 14f));
        cardY = Math.Clamp(cardY, 14f, Math.Max(14f, canvasH - cardH - 14f));

        var rect = new RectangleF(cardX, cardY, cardW, cardH);
        var radius = isPill ? cardH / 2f : 12f;

        // Grounded natural elevation shadow (zero neon halo!)
        using (var sh1 = new SolidBrush(Color.FromArgb(isPaper ? 65 : 95, 0, 0, 0)))
            Theme.FillRounded(g, new RectangleF(rect.X, rect.Y + 10, rect.Width, rect.Height), radius, sh1);
        using (var sh2 = new SolidBrush(Color.FromArgb(45, 0, 0, 0)))
            Theme.FillRounded(g, new RectangleF(rect.X, rect.Y + 3, rect.Width, rect.Height), radius, sh2);

        var bgFill = isPaper ? Color.FromArgb(248, 247, 247, 245) : Color.FromArgb(242, 24, 24, 27);
        var rimColor = isPaper ? Color.FromArgb(32, 24, 24, 27) : Color.FromArgb(40, 255, 255, 255);
        var titleColor = isPaper ? Color.FromArgb(24, 24, 27) : Color.FromArgb(250, 250, 250);
        var bodyColor = isPaper ? Color.FromArgb(82, 82, 91) : Color.FromArgb(178, 178, 188);
        var metaColor = isPaper ? Color.FromArgb(113, 113, 122) : Color.FromArgb(148, 148, 158);

        // Directional pointer tail for callout cards
        if (isCallout)
        {
            var anchorX = Math.Clamp(target.Left + target.Width / 2f, rect.Left + 22, rect.Right - 22);
            var below = rect.Top > target.Bottom;
            PointF[] tail = below
                ? new[] { new PointF(anchorX - 7, rect.Top + 1), new PointF(anchorX, rect.Top - 8), new PointF(anchorX + 7, rect.Top + 1) }
                : new[] { new PointF(anchorX - 7, rect.Bottom - 1), new PointF(anchorX, rect.Bottom + 8), new PointF(anchorX + 7, rect.Bottom - 1) };
            using var tb = new SolidBrush(bgFill);
            g.FillPolygon(tb, tail);
            using var tp = new Pen(rimColor, 1f);
            g.DrawLines(tp, tail);
        }

        using (var fill = new SolidBrush(bgFill))
            Theme.FillRounded(g, rect, radius, fill);

        if (isBadge)
        {
            using var clip = Theme.RoundedRect(rect, radius);
            var st = g.Save();
            g.SetClip(clip);
            using var rule = new SolidBrush(accent);
            g.FillRectangle(rule, rtl ? rect.Right - 3.5f : rect.Left, rect.Y, 3.5f, rect.Height);
            g.Restore(st);
        }

        using (var rimPath = Theme.RoundedRect(rect, radius))
        using (var rimPen = new Pen(rimColor, 1f))
            g.DrawPath(rimPen, rimPath);

        var y = (int)rect.Y + padY;
        var x = (int)rect.X + padX;
        if (headerH > 0)
        {
            var label = mode == CoachMode.Coach
                ? $"\u2066{step.Number} / {totalSteps}\u2069"
                : (rtl ? "ملاحظة" : "NOTE");
            TextRenderer.DrawText(g, label, metaFont,
                new Rectangle(x, y, innerW, 15), metaColor, flags);
            y += headerH;
        }

        TextRenderer.DrawText(g, step.Title, titleFont,
            new Rectangle(x, y, innerW, titleSz.Height + 2), titleColor, flags);

        if (bodySz.Height > 0)
        {
            y += titleSz.Height + 5;
            TextRenderer.DrawText(g, step.Body, bodyFont,
                new Rectangle(x, y, innerW, bodySz.Height + 2), bodyColor, flags);
        }
    }

    private static void DrawCompleteBanner(Graphics g, int canvasW, int canvasH,
        string message, Color accent, bool rtl)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        using var font = new Font("Segoe UI", 11.2f, FontStyle.Bold, GraphicsUnit.Point);
        var sz = TextRenderer.MeasureText(message, font);
        var w = Math.Min(canvasW - 40, sz.Width + 54);
        var h = 44f;
        var rect = new RectangleF((canvasW - w) / 2f, 24f, w, h);
        using (var sh = new SolidBrush(Color.FromArgb(90, 0, 0, 0)))
            Theme.FillRounded(g, new RectangleF(rect.X, rect.Y + 6, rect.Width, rect.Height), 12f, sh);
        using (var bg = new SolidBrush(Color.FromArgb(244, 24, 24, 27)))
            Theme.FillRounded(g, rect, 12f, bg);
        using (var path = Theme.RoundedRect(rect, 12f))
        using (var pen = new Pen(Color.FromArgb(46, 255, 255, 255), 1f))
            g.DrawPath(pen, path);
        var cx = rtl ? rect.Right - 20f : rect.Left + 20f;
        var cy = rect.Y + h / 2f;
        using var chk = new Pen(Color.FromArgb(250, 250, 250), 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        g.DrawLines(chk, new[] { new PointF(cx - 5, cy), new PointF(cx - 1.5f, cy + 4), new PointF(cx + 5.5f, cy - 4) });
        TextRenderer.DrawText(g, message, font,
            new Rectangle((int)rect.X + (rtl ? 14 : 34), (int)rect.Y, (int)rect.Width - 48, (int)rect.Height),
            Color.FromArgb(250, 250, 250), TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _timer.Dispose(); _bitmap?.Dispose(); }
        base.Dispose(disposing);
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Blend { public byte Op, Flags, Alpha, Format; }
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT pt);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr o);
    [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dstDc, ref Point dst, ref Size size, IntPtr srcDc, ref Point src, int key, ref Blend blend, int flags);
}
