using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using AeroPilot.Core;

namespace AeroPilot;

/// <summary>One captured frame plus the geometry the model actually got,
/// so logs can prove the resolution instead of assuming it.</summary>
public sealed record CaptureFrame(byte[] Jpeg, int Width, int Height,
    int SourceWidth, int SourceHeight, int Quality)
{
    /// <summary>Same frame with numbered boxes, for the model only. Jpeg
    /// stays clean so change detection compares like with like.</summary>
    public byte[]? Marked { get; init; }
}

/// <summary>
/// Fast in-memory capture: BitBlt via Graphics.CopyFromScreen, JPEG,
/// never written to disk. Native resolution by default (maxWidth 0 =
/// no downscale up to 1920 wide, quality 85): downscaling a 1366x768
/// desktop to 1280/q75 blurred icon labels past recognition.
/// NOTE: Windows.Graphics.Capture (WGC) is faster still (~&lt;6 ms) but needs
/// WinRT interop; this is the dependency-free fallback. Swap Capture's
/// body for WGC when packaging with the Windows App SDK.
/// </summary>
public static class ScreenCapture
{
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    private const int SM_CXSCREEN = 0, SM_CYSCREEN = 1;

    public static (int Width, int Height) PrimarySize =>
        (GetSystemMetrics(SM_CXSCREEN), GetSystemMetrics(SM_CYSCREEN));

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out Rect r);
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    /// <summary>method: "fullscreen" (BitBlt whole screen) or "foreground"
    /// (BitBlt only the foreground window — smaller, faster, more private).
    /// maxWidth 0 = native up to 1920.</summary>
    public static CaptureFrame Capture(int maxWidth = 0, int quality = 85,
        string method = "fullscreen", IReadOnlyList<MarkItem>? marks = null)
    {
        quality = CaptureSizing.ClampQuality(quality);
        var (w, h) = PrimarySize;
        var ox = 0; var oy = 0;
        if (method == "foreground" &&
            GetWindowRect(GetForegroundWindow(), out var r) &&
            r.Right - r.Left > 50 && r.Bottom - r.Top > 50)
        {
            ox = Math.Max(0, r.Left); oy = Math.Max(0, r.Top);
            w = Math.Min(w - ox, r.Right - ox);
            h = Math.Min(h - oy, r.Bottom - oy);
        }
        using var shot = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(shot))
            g.CopyFromScreen(ox, oy, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);

        var (tw, th) = CaptureSizing.TargetSize(w, h, maxWidth);
        Bitmap frame = shot;
        if (tw != w || th != h)
        {
            // High-quality bicubic: the Bitmap(shot,w,h) constructor's
            // default interpolation is what smeared small text.
            frame = new Bitmap(tw, th, PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(frame);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(shot, 0, 0, tw, th);
        }
        try
        {
            using var ms = new MemoryStream();
            var codec = ImageCodecInfo.GetImageEncoders()
                .First(c => c.FormatID == ImageFormat.Jpeg.Guid);
            using var parms = new EncoderParameters(1);
            parms.Param[0] = new EncoderParameter(
                System.Drawing.Imaging.Encoder.Quality, (long)quality);
            frame.Save(ms, codec, parms);
            byte[]? marked = null;
            if (marks is { Count: > 0 })
            {
                using var copy = new Bitmap(frame);
                DrawMarks(copy, marks, ox, oy, (float)tw / w, (float)th / h);
                using var markedStream = new MemoryStream();
                copy.Save(markedStream, codec, parms);
                marked = markedStream.ToArray();
            }
            return new CaptureFrame(ms.ToArray(), tw, th, w, h, quality)
            { Marked = marked };
        }
        finally
        {
            if (!ReferenceEquals(frame, shot)) frame.Dispose();
        }
    }

    private static void DrawMarks(Bitmap image,
        IReadOnlyList<MarkItem> marks, int ox, int oy, float sx, float sy)
    {
        using var g = Graphics.FromImage(image);
        using var pen = new Pen(Color.Magenta, 1);
        using var font = new Font("Arial", 11, FontStyle.Bold,
            GraphicsUnit.Pixel);
        foreach (var m in marks)
        {
            var x = (m.X - ox) * sx;
            var y = (m.Y - oy) * sy;
            g.DrawRectangle(pen, x, y, m.Width * sx, m.Height * sy);
        }
        // Labels last so no later box line crosses a number.
        foreach (var m in marks)
        {
            var text = m.Id.ToString();
            var size = g.MeasureString(text, font);
            var x = Math.Max(0, (m.X - ox) * sx);
            var y = Math.Max(0, (m.Y - oy) * sy);
            g.FillRectangle(Brushes.Yellow, x, y, size.Width - 2, 12);
            g.DrawString(text, font, Brushes.Black, x - 1, y - 1);
        }
    }

    /// <summary>Smaller copy of an earlier frame (the "before" image).</summary>
    public static byte[] Shrink(byte[] jpeg, int maxWidth = 960)
    {
        using var input = new MemoryStream(jpeg);
        using var image = Image.FromStream(input);
        var w = Math.Min(maxWidth, image.Width);
        var h = Math.Max(1, image.Height * w / image.Width);
        using var small = new Bitmap(image, w, h);
        using var output = new MemoryStream();
        small.Save(output, ImageFormat.Jpeg);
        return output.ToArray();
    }

    public static byte[] CaptureJpeg(int maxWidth = 0, int quality = 85,
        string method = "fullscreen") => Capture(maxWidth, quality, method).Jpeg;

    /// <summary>v65: count strong-red pixels in a screen region
    /// (Word title colour verification; OCR/UIA cannot read it).</summary>
    public static int CountRedPixels(int x, int y, int w, int h)
    {
        var (sw, sh) = PrimarySize;
        x = Math.Clamp(x, 0, Math.Max(0, sw - 1));
        y = Math.Clamp(y, 0, Math.Max(0, sh - 1));
        w = Math.Clamp(w, 1, sw - x);
        h = Math.Clamp(h, 1, sh - y);
        using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
            g.CopyFromScreen(x, y, 0, 0, new Size(w, h),
                CopyPixelOperation.SourceCopy);
        var count = 0;
        for (var yy = 0; yy < h; yy++)
            for (var xx = 0; xx < w; xx++)
            {
                var c = bmp.GetPixel(xx, yy);
                if (OfficeWorkflow.IsRedPixel(c.R, c.G, c.B)) count++;
            }
        return count;
    }

    /// <summary>v69: sampled full-screen pixels for canvas
    /// detection (DrawCanvas.FindWhiteCanvas).</summary>
    public static (List<DrawCanvas.Rgb> Pixels, int Width,
        int Height) CapturePixels(int step = 4)
    {
        var (sw, sh) = PrimarySize;
        using var bmp = new Bitmap(sw, sh,
            PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
            g.CopyFromScreen(0, 0, 0, 0, new Size(sw, sh),
                CopyPixelOperation.SourceCopy);
        var w = (sw + step - 1) / step;
        var h = (sh + step - 1) / step;
        var pixels = new List<DrawCanvas.Rgb>(w * h);
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var c = bmp.GetPixel(
                    Math.Min(sw - 1, x * step),
                    Math.Min(sh - 1, y * step));
                pixels.Add(new DrawCanvas.Rgb(c.R, c.G, c.B));
            }
        return (pixels, w, h);
    }

    /// <summary>v69: count one canonical colour inside a screen
    /// rect only (house red/blue inside the canvas, never the
    /// palette or grey panel).</summary>
    public static int CountColorPixels(DrawCanvas.Rect region,
        string canon, int step = 2)
    {
        var (sw, sh) = PrimarySize;
        var x0 = Math.Clamp(region.X, 0, sw - 1);
        var y0 = Math.Clamp(region.Y, 0, sh - 1);
        var w = Math.Clamp(region.Width, 1, sw - x0);
        var h = Math.Clamp(region.Height, 1, sh - y0);
        using var bmp = new Bitmap(w, h,
            PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
            g.CopyFromScreen(x0, y0, 0, 0, new Size(w, h),
                CopyPixelOperation.SourceCopy);
        var count = 0;
        for (var y = 0; y < h; y += step)
            for (var x = 0; x < w; x += step)
            {
                var c = bmp.GetPixel(x, y);
                if (DrawCanvas.IsColorPixel(canon,
                        new DrawCanvas.Rgb(c.R, c.G, c.B)))
                    count++;
            }
        // Normalise sampled count to full-res scale.
        return count * step * step;
    }

    /// <summary>Cheap scene fingerprint to detect visible change between rounds.</summary>
    public static long Fingerprint(byte[] jpeg)
    {
        // FNV-1a over a sample: enough to tell "screen changed" from "same".
        long hash = unchecked((long)14695981039346656037UL);
        var step = Math.Max(1, jpeg.Length / 4096);
        for (var i = 0; i < jpeg.Length; i += step)
            hash = unchecked((hash ^ jpeg[i]) * 1099511628211L);
        return hash;
    }
}
