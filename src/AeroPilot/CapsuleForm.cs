using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using AeroPilot.Core;

namespace AeroPilot;

public enum CapsuleState { Idle, Listen, Work, Ask, Done }

/// <summary>Capsule UI is ui/capsule.html inside WebView2; same public API as before.</summary>
public sealed class CapsuleForm : Form
{
    private const int W = 460, H = 240;
    private const int ShadowPad = 14; // invisible alpha=0 margin for anti-aliased glow & shadow
    private int _lastW = 54, _lastH = 54, _lastTotalW, _lastTotalH;
    private AppSettings _settings = new(); // init before base ctor can hit CreateParams
    private StageLog? _log;
    private readonly Microsoft.Web.WebView2.WinForms.WebView2 _web = new() { Dock = DockStyle.Fill };
    private readonly System.Windows.Forms.Timer _done = new() { Interval = 4000 };
    private readonly System.Windows.Forms.Timer _topWatchdog = new() { Interval = 500 };
    private CapsuleState _state = CapsuleState.Idle;
    private string _status = "", _question = "";
    private bool En => _settings.UiLanguage == "en";
    private string Ready => En ? "Ready" : "جاهز";
    private string Listening => En ? "Listening" : "راني نسمع";
    private string Working => En ? "Working" : "راني نخدم";
    private string Waiting => En ? "Waiting for your OK" : "نستنى موافقتك";
    private TaskCompletionSource<bool>? _askTcs;
    private bool _ready;
    private bool _listening; // mic session on: Done must return to Listen, not Idle
    private readonly bool _headless;

    public event Action? MicToggled;
    public event Action<string>? TextSubmitted;
    public event Action? SettingsRequested;
    public event Action? StopRequested;

    public CapsuleForm(AppSettings? settings, StageLog? log = null, bool headless = false)
    {
        _headless = headless;
        _settings = (settings ?? new AppSettings()).Normalize();
        _log = log;
        settings = _settings;
        Theme.Apply(settings);
        Text = "AeroPilot";
        Icon = AppIcon.Load();
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        TopMost = settings.CapsuleAlwaysOnTop;
        ShowInTaskbar = !_headless;
        BackColor = Color.Black;
        if (!_headless)
        {
            Environment.SetEnvironmentVariable("WEBVIEW2_DEFAULT_BACKGROUND_COLOR", "0x00000000");
            _web.DefaultBackgroundColor = Color.Transparent;
            Controls.Add(_web);
        }
        else { Visible = false; Opacity = 0; Size = new Size(1, 1); Location = new Point(-32000, -32000); }
        _done.Tick += (_, _) => SetState(_listening ? CapsuleState.Listen : CapsuleState.Idle,
            _listening ? Listening : Ready);
        // Other topmost windows (and fullscreen apps) can still cover a
        // plain TopMost capsule; re-assert HWND_TOPMOST twice a second
        // without ever activating/stealing focus (SWP_NOACTIVATE).
        _topWatchdog.Tick += (_, _) =>
        {
            // Remember the last non-AeroPilot foreground window so agent
            // typing can return focus there (TypeFocus) instead of
            // landing in the capsule input.
            try { NativeInput.NoteForeground(); } catch { /* next tick */ }
            try { if (_settings.CapsuleAlwaysOnTop && Visible && IsHandleCreated) ApplyAlwaysOnTop(); }
            catch (Exception ex) { _log?.Line("topmost_watchdog_error", ex.ToString()); }
        };
        // Started in OnHandleCreated: no timer before a handle exists.
    }

    private const int WsExTopmost = 0x00000008;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExNoRedirectionBitmap = 0x00200000;
    private const int GwlExStyle = -20;
    private const uint SwpNoSize = 0x0001, SwpNoMove = 0x0002,
        SwpNoActivate = 0x0010;
    private static readonly IntPtr HwndTopmost = new(-1);
    private static readonly IntPtr HwndNoTopmost = new(-2);

    protected override bool ShowWithoutActivation => true;
    protected override void SetVisibleCore(bool value) => base.SetVisibleCore(_headless ? false : value);

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // WS_EX_TOPMOST (when enabled) | WS_EX_NOACTIVATE: floats
            // above other windows without stealing focus, while staying
            // visible in the Windows taskbar with the AeroPilot icon.
            cp.ExStyle |= WsExNoActivate;
            if (!_headless) cp.ExStyle |= WsExNoRedirectionBitmap;
            if (_settings?.CapsuleAlwaysOnTop ?? true) cp.ExStyle |= WsExTopmost;
            return cp;
        }
    }

    /// <summary>Apply the CapsuleAlwaysOnTop setting live (startup,
    /// settings save, and the 500ms watchdog): TopMost property,
    /// WS_EX_TOPMOST ex-style bit, and SetWindowPos(HWND_TOPMOST,
    /// SWP_NOACTIVATE). The rim edge follows, raised after the capsule
    /// so it stays above it. Turning the setting off demotes both with
    /// HWND_NOTOPMOST; NOACTIVATE/TOOLWINDOW stay either way.</summary>
    public void ApplyAlwaysOnTop()
    {
        if (InvokeRequired) { BeginInvoke(ApplyAlwaysOnTop); return; }
        var on = _settings.CapsuleAlwaysOnTop;
        if (TopMost != on) TopMost = on;
        if (!IsHandleCreated) return;
        var ex = (IntPtr.Size == 8
            ? GetWindowLongPtr(Handle, GwlExStyle)
            : GetWindowLong(Handle, GwlExStyle)).ToInt64();
        var want = (on ? ex | WsExTopmost : ex & ~WsExTopmost)
            | WsExNoActivate;
        want &= ~WsExToolWindow;
        if (want != ex)
        {
            if (IntPtr.Size == 8)
                SetWindowLongPtr(Handle, GwlExStyle, new IntPtr(want));
            else SetWindowLong(Handle, GwlExStyle, new IntPtr(want));
        }
        SetWindowPos(Handle, on ? HwndTopmost : HwndNoTopmost, 0, 0, 0, 0,
            SwpNoMove | SwpNoSize | SwpNoActivate);
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter,
        int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern IntPtr GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern IntPtr SetWindowLong(IntPtr hwnd, int index, IntPtr value);

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _topWatchdog.Dispose(); _done.Dispose(); }
        base.Dispose(disposing);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if (_headless) base.OnPaintBackground(e);
    }

    protected override async void OnLoad(EventArgs e)
    {
        if (_headless) return;
        base.OnLoad(e);
        var k = DeviceDpi / 96f;
        var area = Screen.PrimaryScreen?.WorkingArea ?? Screen.AllScreens.FirstOrDefault()?.WorkingArea ?? new Rectangle(0, 0, 1366, 768);
        Size = new Size((int)(W * k), (int)(H * k));
        Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + (int)(6 * k));
        Shape(54, 54);
        try
        {
            Environment.SetEnvironmentVariable("WEBVIEW2_DEFAULT_BACKGROUND_COLOR", "0x00000000");
            var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AeroPilot", "webview");
            var env = await Microsoft.Web.WebView2.Core.CoreWebView2Environment.CreateAsync(null, data);
            await _web.EnsureCoreWebView2Async(env);
            _web.DefaultBackgroundColor = Color.Transparent;
            _log?.Line("capsule_transparency", "mode=noredirection_bitmap");
            _web.CoreWebView2.WebMessageReceived += (_, m) => Receive(m.WebMessageAsJson);
            _web.CoreWebView2.NavigationCompleted += (_, _) => { _ready = true; Push(); };
            _web.CoreWebView2.Navigate(new Uri(Path.Combine(AppContext.BaseDirectory, "ui", "capsule.html")).AbsoluteUri);
        }
        catch (Exception ex)
        {
            // Never exit silently at startup: log full stack, show the
            // error in the capsule itself, keep the app alive.
            _log?.Line("capsule_webview_error", ex.ToString());
            _status = "WebView2: " + ex.Message;
            Controls.Add(new Label { Text = _status, Dock = DockStyle.Fill,
                ForeColor = Theme.Sand, BackColor = Theme.Ink,
                TextAlign = ContentAlignment.MiddleCenter });
        }
    }

    private void Receive(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var root = doc.RootElement;
        root.TryGetProperty("value", out var v);
        switch (root.GetProperty("type").GetString())
        {
            case "size": Shape(v.GetProperty("w").GetInt32(), v.GetProperty("h").GetInt32()); break;
            case "command":
            {
                var command = v.GetString()!;
                // Hand focus back to the target app BEFORE the command
                // runs: this form is WS_EX_NOACTIVATE, but the explicit
                // input click activated it, and agent typing used to
                // land in this capsule input instead of e.g. Notepad.
                ReleaseFocusToTarget();
                TextSubmitted?.Invoke(command);
                break;
            }
            // Only the user's explicit click on the input activates the
            // capsule (NOACTIVATE otherwise); submission releases it.
            case "focus": Activate(); _web.Focus(); break;
            case "mic": MicToggled?.Invoke(); break;
            case "stop": AnswerAsk(false); StopRequested?.Invoke(); break;
            case "settings": SettingsRequested?.Invoke(); break;
            case "approve": AnswerAsk(true); ReleaseFocusToTarget(); break;
            case "reject": AnswerAsk(false); ReleaseFocusToTarget(); break;
        }
    }

    /// <summary>Return keyboard focus to the last non-AeroPilot window
    /// after a typed command / approval answer, so subsequent agent
    /// typing and keys go to the target app, never this capsule.</summary>
    private void ReleaseFocusToTarget()
    {
        try
        {
            var target = NativeInput.ActivateLastExternal();
            _log?.Line("capsule_focus_released",
                $"target={target?.Title ?? "none"}");
        }
        catch (Exception ex)
        {
            _log?.Line("capsule_focus_release_error", ex.Message);
        }
    }

    private static Color BaseColorFor(AppSettings settings) =>
        Color.FromArgb(11, 19, 36);

    private static string ResolveAccent(AppSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.Theme) && settings.Theme != "dunes")
            return settings.Theme switch
            {
                "silk" => "#FF8A9A",
                "night" => "#9B86FF",
                "oasis" => "#4CD4B0",
                _ => "#3B9EFF",
            };
        return ThemeCatalog.Find(settings.ThemeBackground)?.AccentHex ?? "#3B9EFF";
    }

    private void Shape(int w, int h)
    {
        _lastW = Math.Clamp(w, 40, W - ShadowPad * 2);
        _lastH = Math.Clamp(h, 40, H - ShadowPad * 2);
        var totalW = _lastW + ShadowPad * 2;
        var totalH = _lastH + ShadowPad * 2;
        if (totalW == _lastTotalW && totalH == _lastTotalH) return;
        _lastTotalW = totalW;
        _lastTotalH = totalH;
        var k = DeviceDpi / 96f;
        int pw = Math.Min(Width, (int)Math.Ceiling(totalW * k)),
            ph = Math.Min(Height, (int)Math.Ceiling(totalH * k)),
            x = (Width - pw) / 2;
        var d = (int)(Math.Min(totalH / 2f, _lastH > 80 ? 24 + ShadowPad : 48) * 2 * k);
        var old = Region;
        Region = Region.FromHrgn(CreateRoundRectRgn(x, 0, x + pw, ph, d, d));
        old?.Dispose();
    }

    private static string BackgroundUri(AppSettings settings) =>
        ThemeCatalog.ResolveBackgroundUri(settings);

    private void Push()
    {
        if (!_ready) return;
        _web.CoreWebView2.PostWebMessageAsJson(System.Text.Json.JsonSerializer.Serialize(new
        {
            state = _state.ToString().ToLowerInvariant(), status = _status,
            ask = _question, theme = _settings.Theme, reduce = _settings.ReduceMotion,
            lang = _settings.UiLanguage,
            background = BackgroundUri(_settings), brightness = _settings.ThemeBrightness,
            opacity = _settings.ThemeOpacity, blur = _settings.ThemeBlur,
            mode = "dark", accent = ResolveAccent(_settings),
        }));
    }

    public void SetState(CapsuleState state, string? status = null)
    {
        if (_headless) return;
        if (InvokeRequired) { BeginInvoke(() => SetState(state, status)); return; }
        _state = state;
        if (status is not null) _status = status;
        _done.Stop();
        if (state == CapsuleState.Done) _done.Start();
        Push();
    }

    public void SetStatus(string text)
    {
        if (_headless) return;
        if (InvokeRequired) { BeginInvoke(() => SetStatus(text)); return; }
        _status = text;
        Push();
    }

    public void SetListening(bool listening)
    {
        _listening = listening;
        SetState(listening ? CapsuleState.Listen : CapsuleState.Idle, listening ? Listening : Ready);
    }

    public Task<bool> AskAsync(string question)
    {
        var tcs = new TaskCompletionSource<bool>();
        BeginInvoke(() =>
        {
            _askTcs = tcs;
            _question = question;
            SetState(CapsuleState.Ask, Waiting);
        });
        return tcs.Task;
    }

    private void AnswerAsk(bool yes)
    {
        if (_askTcs is null) return;
        _askTcs.TrySetResult(yes);
        _askTcs = null;
        SetState(CapsuleState.Work, Working);
    }

    public void RefreshTheme()
    {
        if (_headless) return;
        if (InvokeRequired) { BeginInvoke(RefreshTheme); return; }
        Theme.Apply(_settings);
        BackColor = Color.Black;
        _web.DefaultBackgroundColor = Color.Transparent;
        CaptureExclusion.Apply(Handle, _settings.HideFromCapture);
        ApplyAlwaysOnTop();
        RegisterShortcuts();
        if (IsHandleCreated && !_headless) Shape(_lastW, _lastH);
        Push();
    }

    // Global shortcuts: record toggle (default ctrl+space, Settings >
    // Safety) and stop (default ctrl+shift+s).
    private const int HotkeyId = 0xA17F;
    private const int RecordHotkeyId = 0xA180;
    private int _hotkeySuppressDepth;
    private long _suppressHotkeysUntilTicks;

    /// <summary>Temporarily unregisters AeroPilot's global hotkeys while
    /// sending a synthetic chord so e.g. save_file's ctrl+shift+s reaches
    /// Notepad instead of triggering AeroPilot's own StopShortcut.</summary>
    public bool RunWithoutHotkeys(Action send)
    {
        if (!IsHandleCreated || IsDisposed) { send(); return true; }
        var depth = Interlocked.Increment(ref _hotkeySuppressDepth);
        try
        {
            if (depth == 1)
                SetHotkeysRegistered(false);
            send();
            if (depth == 1)
                Thread.Sleep(60); // let Windows deliver the chord to target first
            return true;
        }
        finally
        {
            Interlocked.Exchange(ref _suppressHotkeysUntilTicks,
                DateTime.UtcNow.AddMilliseconds(180).Ticks);
            if (Interlocked.Decrement(ref _hotkeySuppressDepth) == 0)
                SetHotkeysRegistered(true);
        }
    }

    private void SetHotkeysRegistered(bool register)
    {
        try
        {
            void Apply()
            {
                if (!IsHandleCreated || IsDisposed) return;
                if (register) RegisterShortcuts();
                else { UnregisterHotKey(Handle, HotkeyId); UnregisterHotKey(Handle, RecordHotkeyId); }
            }
            if (InvokeRequired) Invoke(Apply);
            else Apply();
        }
        catch { /* form closing/handle unavailable */ }
    }

    public void RegisterShortcuts()
    {
        RegisterOne(HotkeyId, _settings.StopShortcut);
        RegisterOne(RecordHotkeyId, _settings.RecordShortcut);
    }

    private void RegisterOne(int id, string spec)
    {
        if (!IsHandleCreated) return;
        UnregisterHotKey(Handle, id);
        var parts = (spec ?? "").ToLowerInvariant()
            .Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        uint mods = 0; var key = Keys.None;
        foreach (var part in parts)
            switch (part)
            {
                case "ctrl": case "control": mods |= 0x2; break;
                case "shift": mods |= 0x4; break;
                case "alt": mods |= 0x1; break;
                case "win": mods |= 0x8; break;
                default:
                    if (part.Length == 1) key = (Keys)char.ToUpperInvariant(part[0]);
                    else Enum.TryParse(part, true, out key);
                    break;
            }
        if (key != Keys.None) RegisterHotKey(Handle, id, mods, (uint)key);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0312) // WM_HOTKEY
        {
            if (Volatile.Read(ref _hotkeySuppressDepth) > 0 ||
                DateTime.UtcNow.Ticks < Interlocked.Read(ref _suppressHotkeysUntilTicks))
                return;
            if (m.WParam.ToInt32() == HotkeyId)
            { AnswerAsk(false); StopRequested?.Invoke(); return; }
            if (m.WParam.ToInt32() == RecordHotkeyId)
            { MicToggled?.Invoke(); return; }
        }
        base.WndProc(ref m);
    }

    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr h, int id);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int x1, int y1, int x2, int y2, int w, int h);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        CaptureExclusion.Apply(Handle, _settings.HideFromCapture);
        ApplyAlwaysOnTop();
        RegisterShortcuts();
        if (!_topWatchdog.Enabled) _topWatchdog.Start();
    }
}

/// <summary>Anti-aliased rim over the capsule: a window Region alone has jagged edges.</summary>
internal sealed class CapsuleEdge : Form
{
    public CapsuleEdge() { FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual; }
    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x00080000 | 0x20 | 0x80 | 0x08000000; // layered, click-through, tool, no-activate
            return cp;
        }
    }

    private bool _drawing;
    public void Draw(Rectangle r, float radius, Color? color = null, float thickness = 3.5f)
    {
        if (_drawing || r.Width<=0 || r.Height<=0) return; _drawing=true; try {
        var inset = thickness < 2f ? 0.7f : 1.75f;
        var pad = thickness < 2f ? 1.8f : 4.5f;
        using var bmp = new Bitmap(r.Width, r.Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bmp))
        using (var pen = new Pen(color ?? Theme.Ink, thickness))
        using (var path = Theme.RoundedRect(new RectangleF(inset, inset, r.Width - pad, r.Height - pad), Math.Max(1f, radius - inset)))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
            g.DrawPath(pen, path);
        }
        var screen = GetDC(IntPtr.Zero);
        var mem = CreateCompatibleDC(screen);
        var hbmp = bmp.GetHbitmap(Color.FromArgb(0));
        var old = SelectObject(mem, hbmp);
        var dst = r.Location; var size = r.Size; var src = Point.Empty;
        var blend = new Blend { Alpha = 255, Format = 1 };
        UpdateLayeredWindow(Handle, screen, ref dst, ref size, mem, ref src, 0, ref blend, 2);
        SelectObject(mem, old); DeleteObject(hbmp); DeleteDC(mem); ReleaseDC(IntPtr.Zero, screen);
        } catch { /* GDI frame skipped, never crash UI */ } finally { _drawing=false; }
    }

    [StructLayout(LayoutKind.Sequential)] private struct Blend { public byte Op, Flags, Alpha, Format; }
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr o);
    [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dstDc, ref Point dst, ref Size size, IntPtr srcDc, ref Point src, int key, ref Blend blend, int flags);
}

/// <summary>WDA_EXCLUDEFROMCAPTURE (0x11): visible to user, hidden from screenshots.</summary>
internal static class CaptureExclusion
{
    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

    public static void Apply(IntPtr hwnd, bool exclude = true)
    {
        try { SetWindowDisplayAffinity(hwnd, exclude ? 0x11u : 0u); }
        catch { /* older Windows */ }
    }
}

/// <summary>
/// Virtual pointer overlay (design): sun arrow, dot trail, click ripples,
/// action tag beside it. Click-through + capture-excluded.
///
/// Rendered as a per-pixel-alpha layered window (UpdateLayeredWindow).
/// The old TransparencyKey=Magenta approach forced every semi-transparent
/// trail/ripple/shadow pixel opaque and blended it with magenta — the
/// main reason the pointer looked washed out with pink fringing.
/// </summary>
public sealed class ArrowOverlay : Form
{
    private AppSettings _settings = new();
    private PointF _pos = new(-100, -100), _target = new(-100, -100);
    private string _label = "";
    private readonly List<(PointF P, DateTime At)> _trail = new();
    private readonly List<(PointF P, DateTime At)> _ripples = new();
    private DateTime _lastDot = DateTime.MinValue;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 16 };
    private Bitmap? _bitmap;
    private bool _rendering;
    private readonly SynchronizationContext? _ui = SynchronizationContext.Current;
    private readonly StageLog? _log;
    private void OnUi(Action a){ if(_ui!=null && SynchronizationContext.Current!=_ui) _ui.Post(_=>{try{a();}catch(Exception ex){_log?.Line("arrow_error",ex.GetType().Name);}},null); else a(); }

    public ArrowOverlay(AppSettings? settings, StageLog? log = null)
    {
        _settings = (settings ?? new AppSettings()).Normalize(); _log = log;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1366, 768);
        TopMost = true;
        ShowInTaskbar = false;
        _timer.Tick += (_, _) =>
        {
            if (!Visible || _pos.X < 0) return;
            _pos = new PointF(_pos.X + (_target.X - _pos.X) * 0.22f,
                              _pos.Y + (_target.Y - _pos.Y) * 0.22f);
            if (_settings.PointerTrail &&
                (DateTime.Now - _lastDot).TotalMilliseconds > 30)
            {
                _trail.Add((_pos, DateTime.Now));
                _lastDot = DateTime.Now;
            }
            _trail.RemoveAll(d => (DateTime.Now - d.At).TotalMilliseconds > 550);
            _ripples.RemoveAll(r => (DateTime.Now - r.At).TotalMilliseconds > 600);
            Render();
        };
        _timer.Start();
    }

    // Show() must never activate this overlay: it shares AeroPilot's
    // process, so activation would steal focus from the target app
    // exactly like the capsule did.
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

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        CaptureExclusion.Apply(Handle, _settings.HideFromCapture);
    }

    public void GlideTo(int x, int y, string label = "")
    {
        if (SynchronizationContext.Current != _ui) { OnUi(() => GlideTo(x, y, label)); return; }
        // First appearance: glide in from the capsule (top centre)
        // instead of teleporting, so the user sees where it came from.
        if (_pos.X < 0) _pos = new PointF(Bounds.Width / 2f, 40);
        _target = new PointF(x, y);
        // Tag = element label only, truncated — never the whole task.
        _label = PointerTag.Short(label);
        TopMost = true;
        if (!Visible) { _ = Handle; Render(); Show(); }
        BringToFront();
        Render();
    }

    /// <summary>v99: hide the pointer (arrow, trail, ripples,
    /// dark label) before a canvas probe captures the screen,
    /// so our own overlay is never counted as ink on a blank
    /// canvas. Returns where it was, for masking/logging.
    /// Next GlideTo brings it back (from the capsule).</summary>
    public (int X, int Y, bool OnScreen) ParkForCapture()
    {
        var from = ((int)Math.Round(_target.X),
            (int)Math.Round(_target.Y),
            _target.X >= 0 && _target.Y >= 0);
        OnUi(HideArrow);
        return from;
    }

    public void ClickPulse()
    {
        if (SynchronizationContext.Current != _ui) { OnUi(ClickPulse); return; }
        if (_settings.PointerRipple) _ripples.Add((_pos, DateTime.Now));
    }

    private System.Windows.Forms.Timer? _hideSoon;
    /// <summary>Keep the ripple visible briefly, then fade the pointer.</summary>
    public void HideSoon(int ms = 900)
    {
        if (SynchronizationContext.Current != _ui) { OnUi(() => HideSoon(ms)); return; }
        _hideSoon?.Stop(); _hideSoon?.Dispose();
        _hideSoon = new System.Windows.Forms.Timer { Interval = ms };
        _hideSoon.Tick += (_, _) => { _hideSoon?.Stop(); HideArrow(); };
        _hideSoon.Start();
    }

    public void HideArrow()
    {
        if (SynchronizationContext.Current != _ui) { OnUi(HideArrow); return; }
        Hide();
        _pos = _target = new PointF(-100, -100);
        _trail.Clear(); _ripples.Clear(); _label = "";
    }

    private static int Alpha(double value) =>
        Math.Clamp((int)Math.Round(value), 0, 255);
    private static float FadeAge(DateTime at, double ms) =>
        Math.Clamp((float)(DateTime.Now - at).TotalMilliseconds / (float)ms, 0f, 1f);

    private void DrawScene(Graphics g)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        var color = Theme.Hex(_settings.PointerColor);
        var arrowEdge = Color.FromArgb(230, 10, 18, 34);

        // Luminous glass comet trail (soft outer halo + bright fading core)
        foreach (var (p, at) in _trail)
        {
            var age = FadeAge(at, 560);
            var inv = 1f - age;
            var glowR = Math.Max(1.5f, 9f * (0.35f + inv * 0.65f));
            var coreR = Math.Max(0.8f, 4.2f * (0.25f + inv * 0.75f));
            using (var glow = new SolidBrush(Color.FromArgb(Alpha(88 * inv * inv), color)))
                g.FillEllipse(glow, p.X - glowR, p.Y - glowR, glowR * 2, glowR * 2);
            using (var core = new SolidBrush(Color.FromArgb(Alpha(225 * inv), Theme.Lighten(color, 0.42))))
                g.FillEllipse(core, p.X - coreR, p.Y - coreR, coreR * 2, coreR * 2);
        }

        // Sleek dual ease-out click ripples + subtle flash pulse
        foreach (var (p, at) in _ripples)
        {
            var age = FadeAge(at, 640);
            var inv = 1f - age;
            var ease = 1f - inv * inv * inv;
            var r = 6f + ease * 30f;
            if (age < 0.28f)
            {
                var f = 1f - age / 0.28f;
                var fr = 6f + (1f - f) * 14f;
                using var flash = new SolidBrush(Color.FromArgb(Alpha(95 * f), Theme.Lighten(color, 0.55)));
                g.FillEllipse(flash, p.X - fr, p.Y - fr, fr * 2, fr * 2);
            }
            using (var halo = new Pen(Color.FromArgb(Alpha(95 * inv), color), 5.5f))
                g.DrawEllipse(halo, p.X - r, p.Y - r, r * 2, r * 2);
            using (var ring = new Pen(Color.FromArgb(Alpha(245 * inv), Theme.Lighten(color, 0.35)), 2f))
                g.DrawEllipse(ring, p.X - r, p.Y - r, r * 2, r * 2);
            var r2 = 3f + ease * 18f;
            using (var inner = new Pen(Color.FromArgb(Alpha(180 * inv), Color.White), 1.3f))
                g.DrawEllipse(inner, p.X - r2, p.Y - r2, r2 * 2, r2 * 2);
        }

        var s = _settings.PointerSizePercent / 100f;
        var p0 = _pos;
        // Soft aura behind pointer tip so it pops over windows
        using (var aura = new SolidBrush(Color.FromArgb(55, color)))
            g.FillEllipse(aura, p0.X - 6 * s, p0.Y - 6 * s, 16 * s, 16 * s);

        PointF[] arrow =
        {
            p0, new(p0.X + 24 * s, p0.Y + 9 * s),
            new(p0.X + 13.5f * s, p0.Y + 13.5f * s), new(p0.X + 9 * s, p0.Y + 24 * s),
        };
        // Soft layered drop shadow
        using (var sh1 = new SolidBrush(Color.FromArgb(52, 0, 0, 0)))
            g.FillPolygon(sh1, arrow.Select(p => new PointF(p.X + 3, p.Y + 4.5f)).ToArray());
        using (var sh2 = new SolidBrush(Color.FromArgb(95, 0, 0, 0)))
            g.FillPolygon(sh2, arrow.Select(p => new PointF(p.X + 1.4f, p.Y + 2.2f)).ToArray());

        // Crisp gradient fill matching AeroPilot glass identity
        using (var fill = new LinearGradientBrush(
                   new RectangleF(p0.X, p0.Y - 1, 26 * s, 26 * s),
                   Theme.Lighten(color, 0.42), color,
                   LinearGradientMode.ForwardDiagonal))
            g.FillPolygon(fill, arrow);
        using (var edge = new Pen(arrowEdge, 1.5f) { LineJoin = LineJoin.Round })
            g.DrawPolygon(edge, arrow);
        // Subtle specular sheen along leading top edge
        using (var sheen = new Pen(Color.FromArgb(170, 255, 255, 255), 1f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            g.DrawLine(sheen, new PointF(p0.X + 2 * s, p0.Y + 1.5f * s), new PointF(p0.X + 20 * s, p0.Y + 8 * s));

        // Modern frosted glass action tag pill
        if (_settings.PointerLabel && _label.Length > 0)
        {
            using var font = Theme.Font(9.5f, FontStyle.Bold);
            var size = TextRenderer.MeasureText(_label, font);
            var pillH = 28f;
            var pillW = size.Width + 34f;
            var rect = new RectangleF(p0.X + 26 * s, p0.Y + 24 * s, pillW, pillH);
            using (var shadow = new SolidBrush(Color.FromArgb(96, 0, 0, 0)))
                Theme.FillRounded(g, new RectangleF(rect.X, rect.Y + 3, rect.Width, rect.Height), 14, shadow);
            var pillBg = Color.FromArgb(228, 10, 18, 34);
            var pillFg = Color.FromArgb(255, 244, 248, 255);
            var pillBorder = Color.FromArgb(150, Theme.Lighten(color, 0.25));
            using (var bg = new SolidBrush(pillBg))
                Theme.FillRounded(g, rect, 14, bg);
            using (var rimPath = Theme.RoundedRect(rect, 14))
            using (var rimPen = new Pen(pillBorder, 1.2f))
                g.DrawPath(rimPen, rimPath);
            // Glowing indicator dot inside pill (start side in RTL)
            var dotX = rect.Right - 14f;
            var dotY = rect.Y + rect.Height / 2f;
            using (var dGlow = new SolidBrush(Color.FromArgb(95, color)))
                g.FillEllipse(dGlow, dotX - 5.5f, dotY - 5.5f, 11f, 11f);
            using (var dCore = new SolidBrush(Theme.Lighten(color, 0.25)))
                g.FillEllipse(dCore, dotX - 3f, dotY - 3f, 6f, 6f);
            TextRenderer.DrawText(g, _label, font,
                new Rectangle((int)rect.X + 10, (int)rect.Y, (int)rect.Width - 28, (int)rect.Height),
                pillFg,
                TextFormatFlags.VerticalCenter | TextFormatFlags.RightToLeft | TextFormatFlags.EndEllipsis);
        }
    }

    private void Render()
    {
        if (_rendering || !IsHandleCreated || _pos.X < 0) return;
        _rendering = true;
        try {
        if (_bitmap == null || _bitmap.Width != Bounds.Width || _bitmap.Height != Bounds.Height)
        { _bitmap?.Dispose(); _bitmap = new Bitmap(Bounds.Width, Bounds.Height, PixelFormat.Format32bppArgb); }
        using (var g = Graphics.FromImage(_bitmap))
        {
            g.Clear(Color.Transparent);
            DrawScene(g);
            g.Flush(System.Drawing.Drawing2D.FlushIntention.Sync);
        } // Graphics disposed before GetHbitmap: bitmap no longer in use
        var screenDc = GetDC(IntPtr.Zero);
        var memDc = CreateCompatibleDC(screenDc);
        var hBitmap = _bitmap.GetHbitmap(Color.FromArgb(0));
        var old = SelectObject(memDc, hBitmap);
        try
        {
            var dst = new NativePoint(Bounds.Left, Bounds.Top);
            var size = new NativeSize(Bounds.Width, Bounds.Height);
            var src = new NativePoint(0, 0);
            var blend = new BlendFunction
            {
                BlendOp = 0, // AC_SRC_OVER
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = 1, // AC_SRC_ALPHA
            };
            UpdateLayeredWindow(Handle, screenDc, ref dst, ref size,
                memDc, ref src, 0, ref blend, 2); // ULW_ALPHA
        }
        finally
        {
            SelectObject(memDc, old);
            DeleteObject(hBitmap);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
        } catch (Exception ex) { _log?.Line("arrow_render_error", ex.GetType().Name + ": " + ex.Message); }
        finally { _rendering = false; }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _timer.Dispose(); _bitmap?.Dispose(); }
        base.Dispose(disposing);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; public NativePoint(int x, int y) { X = x; Y = y; } }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSize { public int Cx, Cy; public NativeSize(int cx, int cy) { Cx = cx; Cy = cy; } }
    [StructLayout(LayoutKind.Sequential)]
    private struct BlendFunction
    {
        public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("user32.dll")]
    private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dstDc,
        ref NativePoint dst, ref NativeSize size, IntPtr srcDc, ref NativePoint src,
        int colorKey, ref BlendFunction blend, int flags);
}
