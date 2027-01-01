using System.Drawing.Drawing2D;
using System.Drawing.Text;
using AeroPilot.Core;

namespace AeroPilot;

/// <summary>
/// Claude v3 design tokens: ink #1F1420, sand #F7EBDD, sun #FFB423,
/// rose #F2545B, jade #3FBF8F, Alexandria. Themes: dunes (default),
/// silk, night, oasis.
///
/// WinForms controls do NOT alpha-blend their BackColor (a translucent
/// Color renders as a washed-out grey), so every translucent design
/// color (#ffffff18 glass, 7% cards, …) is pre-blended here into an
/// opaque color against the surface it sits on. Alpha is only used
/// inside custom Paint code, where GDI+ blends correctly.
/// </summary>
internal static class Theme
{
    public static Color Ink = Hex("#1F1420");
    public static Color Sand = Hex("#F7EBDD");
    public static Color Sun = Hex("#FFB423");
    public static Color Rose = Hex("#F2545B");
    public static Color Jade = Hex("#3FBF8F");
    public static Color Window = Hex("#FFF6EC");
    public static Color Text = Hex("#1F1420");

    // Derived opaque surfaces (recomputed in Apply).
    public static Color InkTop = Hex("#35203A");     // capsule gradient top
    public static Color InkDeep = Hex("#140B16");    // capsule gradient bottom
    public static Color GlassOnInk = Hex("#3D2C40");  // #ffffff18 over ink
    public static Color GlassOnInkHover = Hex("#4C3850");
    public static Color InputOnInk = Hex("#2E1F33");  // input pill on ink
    public static Color Card = Hex("#FFFBF4");       // settings row card
    public static Color CardBorder = Hex("#EAD9C2");
    public static Color Pane = Hex("#FBF0DF");       // settings pane (sand)
    public static Color ChipOff = Hex("#EFE0CB");    // unselected chip
    public static Color SwitchOff = Hex("#C9BBA6");
    public static Color MutedText = Hex("#6B5A52");

    public static Color Hex(string? h) { try { return ColorTranslator.FromHtml(string.IsNullOrWhiteSpace(h) ? "#FFB423" : h); } catch { return Color.FromArgb(0xFF,0xB4,0x23); } }

    /// <summary>Opaque result of fg at alpha (0..1) over bg.</summary>
    public static Color Blend(Color fg, Color bg, double alpha)
    {
        alpha = Math.Clamp(alpha, 0, 1);
        return Color.FromArgb(
            (int)Math.Round(fg.R * alpha + bg.R * (1 - alpha)),
            (int)Math.Round(fg.G * alpha + bg.G * (1 - alpha)),
            (int)Math.Round(fg.B * alpha + bg.B * (1 - alpha)));
    }

    public static Color Lighten(Color c, double amount) => Blend(Color.White, c, amount);
    public static Color Darken(Color c, double amount) => Blend(Color.Black, c, amount);

    public static void Apply(AppSettings? s)
    {
        s = (s ?? new AppSettings()).Normalize();
        switch (s.Theme)
        {
            case "silk": Sun = Hex("#FF8A8F"); Ink = Hex("#2A1024"); Window = Hex("#FFF0F1"); Text = Ink; break;
            case "night": Sun = Hex("#FFB423"); Ink = Hex("#170F1C"); Window = Hex("#2B1E31"); Text = Sand; break;
            case "oasis": Sun = Hex("#E6D86A"); Ink = Hex("#14251D"); Window = Hex("#F3F6E8"); Text = Ink; break;
            default: Sun = Hex("#FFB423"); Ink = Hex("#1F1420"); Window = Hex("#FFF6EC"); Text = Ink; break;
        }
        Rose = Hex("#F2545B"); Jade = Hex("#3FBF8F"); Sand = Hex("#F7EBDD");

        InkTop = Blend(Color.White, Ink, 0.11);
        InkDeep = Blend(Color.Black, Ink, 0.30);
        GlassOnInk = Blend(Color.White, Ink, 0.15);
        GlassOnInkHover = Blend(Color.White, Ink, 0.24);
        InputOnInk = Blend(Color.White, Ink, 0.08);
        if (s.Theme == "night")
        {
            Pane = Blend(Window, Ink, 0.45);
            Card = Blend(Color.White, Window, 0.12);
            CardBorder = Blend(Color.White, Window, 0.20);
            ChipOff = Blend(Color.White, Window, 0.14);
            SwitchOff = Blend(Color.White, Window, 0.32);
            MutedText = Blend(Sand, Window, 0.62);
        }
        else
        {
            Pane = Blend(Sand, Window, 0.18);
            Card = Blend(Color.White, Window, 0.72);
            CardBorder = Blend(Text, Window, 0.16);
            ChipOff = Blend(Text, Window, 0.10);
            SwitchOff = Blend(Text, Window, 0.32);
            MutedText = Blend(Text, Window, 0.68);
        }
    }

    private static string? _family;
    private static string? _semibold;

    /// <summary>
    /// Alexandria if actually installed (new Font() silently substitutes
    /// a generic family when it is not, which looks washed out), else
    /// Segoe UI, using Semibold for medium/bold weights like the design.
    /// </summary>
    public static Font Font(float size, FontStyle style = FontStyle.Regular)
    {
        if (_family is null)
        {
            using var fonts = new InstalledFontCollection();
            var names = fonts.Families.Select(f => f.Name).ToHashSet();
            _family = names.Contains("Alexandria") ? "Alexandria" : "Segoe UI";
            _semibold = names.Contains("Segoe UI Semibold") ? "Segoe UI Semibold" : _family;
        }
        if (_family == "Alexandria") return new Font(_family, size, style);
        // Segoe UI Semibold already carries the weight; Bold on top of it
        // would synthesize a heavier, blurrier face.
        return style == FontStyle.Bold
            ? new Font(_semibold!, size, FontStyle.Regular)
            : new Font(_family, size, style);
    }

    public static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        radius = Math.Min(radius, Math.Min(r.Width, r.Height) / 2f);
        var d = radius * 2f;
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public static void FillRounded(Graphics g, RectangleF r, float radius, Brush brush)
    {
        using var path = RoundedRect(r, radius);
        g.FillPath(brush, path);
    }

    /// <summary>Vertical gradient fill, lighter at top (design surfaces).</summary>
    public static void FillGradient(Graphics g, RectangleF r, float radius, Color top, Color bottom)
    {
        using var brush = new LinearGradientBrush(
            new RectangleF(r.X, r.Y - 1, r.Width, r.Height + 2), top, bottom,
            LinearGradientMode.Vertical);
        FillRounded(g, r, radius, brush);
    }
}

internal enum PillIcon { None, Mic, Gear, Close }

/// <summary>
/// Pill button painted like the design: fully rounded, vertical
/// gradient, hover/press states, optional vector icon. Replaces flat
/// square WinForms buttons (which also mangled translucent fills).
/// Text goes through TextRenderer so Arabic shaping stays intact.
/// </summary>
internal sealed class PillButton : Button
{
    public Color Fill = Theme.Sun;
    public Color TextColor = Theme.Ink;
    public float Radius = 99f;
    public PillIcon Icon = PillIcon.None;
    public Color? Dot;
    public ContentAlignment Align = ContentAlignment.MiddleCenter;

    private bool _hover, _pressed;

    public PillButton()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        Cursor = Cursors.Hand;
        TabStop = false;
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = _pressed = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { _pressed = true; Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _pressed = false; Invalidate(); base.OnMouseUp(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new RectangleF(0.5f, 0.5f, Width - 1, Height - 3);
        var fill = _pressed ? Theme.Darken(Fill, 0.12)
                 : _hover ? Theme.Lighten(Fill, 0.10) : Fill;
        // Soft shadow under saturated pills, then gradient body.
        using (var shadow = new SolidBrush(Color.FromArgb(70, 0, 0, 0)))
            Theme.FillRounded(g, new RectangleF(rect.X, rect.Y + 2, rect.Width, rect.Height), Radius, shadow);
        Theme.FillGradient(g, rect, Radius, Theme.Lighten(fill, 0.16), Theme.Darken(fill, 0.08));
        // Inset top highlight (design: inset 0 1px #ffffff26).
        using var hi = new Pen(Color.FromArgb(64, 255, 255, 255), 1f);
        using var hiPath = Theme.RoundedRect(
            new RectangleF(rect.X + 1, rect.Y + 1, rect.Width - 2, rect.Height - 2), Radius);
        g.DrawPath(hi, hiPath);

        if (Icon != PillIcon.None) { DrawIcon(g); return; }

        var textRect = new Rectangle(6, 0, Width - 12, Height);
        if (Dot is { } dot)
        {
            using var b = new SolidBrush(dot);
            g.FillEllipse(b, 12, Height / 2f - 6, 12, 12);
            using var edge = new Pen(Color.FromArgb(90, 0, 0, 0), 1f);
            g.DrawEllipse(edge, 12, Height / 2f - 6, 12, 12);
            textRect.X += 16; textRect.Width -= 16;
        }
        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
                    (Align == ContentAlignment.MiddleRight
                        ? TextFormatFlags.Right | TextFormatFlags.RightToLeft
                        : TextFormatFlags.HorizontalCenter);
        TextRenderer.DrawText(g, Text, Font, textRect, TextColor, flags);
    }

    private void DrawIcon(Graphics g)
    {
        float cx = Width / 2f, cy = Height / 2f;
        using var pen = new Pen(TextColor, 2f)
        { StartCap = LineCap.Round, EndCap = LineCap.Round };
        switch (Icon)
        {
            case PillIcon.Mic:
                using (var b = new SolidBrush(TextColor))
                    Theme.FillRounded(g, new RectangleF(cx - 3.5f, cy - 9, 7, 12), 3.5f, b);
                g.DrawArc(pen, cx - 7, cy - 6, 14, 13, 0, 180);
                g.DrawLine(pen, cx, cy + 7, cx, cy + 10);
                break;
            case PillIcon.Gear:
                for (var i = 0; i < 8; i++)
                {
                    var a = i * Math.PI / 4;
                    g.DrawLine(pen,
                        cx + (float)Math.Cos(a) * 5.5f, cy + (float)Math.Sin(a) * 5.5f,
                        cx + (float)Math.Cos(a) * 9f, cy + (float)Math.Sin(a) * 9f);
                }
                using (var b = new SolidBrush(TextColor))
                    g.FillEllipse(b, cx - 5.5f, cy - 5.5f, 11, 11);
                using (var hole = new SolidBrush(Fill))
                    g.FillEllipse(hole, cx - 2.4f, cy - 2.4f, 4.8f, 4.8f);
                break;
            case PillIcon.Close:
                g.DrawLine(pen, cx - 5, cy - 5, cx + 5, cy + 5);
                g.DrawLine(pen, cx + 5, cy - 5, cx - 5, cy + 5);
                break;
        }
    }
}

/// <summary>Design switch: 46x26 pill, jade when on, white knob with shadow.</summary>
internal sealed class SwitchToggle : Control
{
    public bool Checked;
    public SwitchToggle()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Size = new Size(52, 28);
        Cursor = Cursors.Hand;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var track = new RectangleF(0.5f, 0.5f, Width - 1, Height - 1);
        if (Checked)
            Theme.FillGradient(g, track, 99, Theme.Lighten(Theme.Jade, 0.14), Theme.Darken(Theme.Jade, 0.10));
        else
            Theme.FillGradient(g, track, 99, Theme.Lighten(Theme.SwitchOff, 0.10), Theme.SwitchOff);
        var knob = Checked ? Width - Height + 2.5f : 2.5f;
        using var shadow = new SolidBrush(Color.FromArgb(80, 0, 0, 0));
        g.FillEllipse(shadow, knob, 3.5f, Height - 5, Height - 5);
        using var white = new SolidBrush(Color.White);
        g.FillEllipse(white, knob, 2.5f, Height - 5, Height - 5);
    }
}

/// <summary>Settings row card: rounded opaque fill, border, soft bottom edge.</summary>
internal sealed class CardPanel : Panel
{
    public Color Fill = Theme.Card;
    public Color Border = Theme.CardBorder;

    public CardPanel()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new RectangleF(0.5f, 0.5f, Width - 1, Height - 2);
        using (var shadow = new SolidBrush(Color.FromArgb(36, 31, 20, 32)))
            Theme.FillRounded(g, new RectangleF(rect.X, rect.Y + 2, rect.Width, rect.Height), 14, shadow);
        Theme.FillGradient(g, rect, 14, Theme.Lighten(Fill, 0.18), Fill);
        using var pen = new Pen(Border, 1f);
        using var path = Theme.RoundedRect(rect, 14);
        g.DrawPath(pen, path);
    }
}
