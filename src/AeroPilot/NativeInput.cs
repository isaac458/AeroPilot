using AeroPilot.Core;
using System.Runtime.InteropServices;

namespace AeroPilot;

/// <summary>Direct Win32 input. The real mouse is borrowed only for the click
/// itself (teleport, 15 ms rest, restore home + hand delta), like Opensky.</summary>
public static class NativeInput
{
    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint Type;
        public MOUSEKEYBDHARDWAREUNION Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct MOUSEKEYBDHARDWAREUNION
    {
        [FieldOffset(0)] public MOUSEINPUT Mouse;
        [FieldOffset(0)] public KEYBDINPUT Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int Dx, Dy;
        public uint MouseData, Flags, Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort Vk, Scan;
        public uint Flags, Time;
        public IntPtr ExtraInfo;
    }

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);

    private const uint INPUT_MOUSE = 0, INPUT_KEYBOARD = 1;
    private const uint MOUSE_LEFTDOWN = 0x0002, MOUSE_LEFTUP = 0x0004,
        MOUSE_RIGHTDOWN = 0x0008, MOUSE_RIGHTUP = 0x0010, MOUSE_WHEEL = 0x0800, MOUSE_HWHEEL = 0x1000;
    private const uint KEYEVENTF_KEYUP = 0x0002, KEYEVENTF_UNICODE = 0x0004;
    private const int SW_MAXIMIZE = 3, SW_MINIMIZE = 6;
    private const uint WM_CLOSE = 0x0010;

    private static void Send(params INPUT[] inputs) =>
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());

    private static INPUT Mouse(uint flags, int data = 0) => new()
    {
        Type = INPUT_MOUSE,
        Data = new MOUSEKEYBDHARDWAREUNION
        {
            Mouse = new MOUSEINPUT { Flags = flags, MouseData = (uint)data }
        }
    };

    private static INPUT Key(ushort vk, bool up) => new()
    {
        Type = INPUT_KEYBOARD,
        Data = new MOUSEKEYBDHARDWAREUNION
        {
            Keyboard = new KEYBDINPUT { Vk = vk, Flags = up ? KEYEVENTF_KEYUP : 0 }
        }
    };

    public static void ClickAt(int x, int y, bool right = false, bool dbl = false)
    {
        Journal.Event("MOUSE_CLICK", $"x={x} y={y} right={right} double={dbl}" + $" window={ForegroundTitle()}");
        Journal.Shot("click", x, y);
        GetCursorPos(out var home);
        SetCursorPos(x, y);
        Thread.Sleep(15);
        var down = right ? MOUSE_RIGHTDOWN : MOUSE_LEFTDOWN;
        var up = right ? MOUSE_RIGHTUP : MOUSE_LEFTUP;
        Send(Mouse(down), Mouse(up));
        if (dbl) { Thread.Sleep(60); Send(Mouse(down), Mouse(up)); }
        Thread.Sleep(30);
        GetCursorPos(out var now);
        // Restore home, following the user's hand if they moved meanwhile
        // (ignore huge jumps: that was not the hand).
        var dx = now.X - x; var dy = now.Y - y;
        if (BorrowMouse?.Invoke() ?? false) return;
        if (Math.Abs(dx) <= 200 && Math.Abs(dy) <= 200)
            SetCursorPos(home.X + dx, home.Y + dy);
        else
            SetCursorPos(home.X, home.Y);
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
    private const int SM_XVIRTUALSCREEN = 76,
        SM_YVIRTUALSCREEN = 77, SM_CXVIRTUALSCREEN = 78,
        SM_CYVIRTUALSCREEN = 79;

    private static INPUT MouseAbsolute(uint flags, int x, int y)
    {
        var vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
        var vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        var vw = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        var vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        return new INPUT
        {
            Type = INPUT_MOUSE,
            Data = new MOUSEKEYBDHARDWAREUNION
            {
                Mouse = new MOUSEINPUT
                {
                    Dx = AeroPilot.Core.DragStroke.NormalizeAbsolute(
                        x, vx, vw),
                    Dy = AeroPilot.Core.DragStroke.NormalizeAbsolute(
                        y, vy, vh),
                    Flags = flags,
                }
            }
        };
    }

    /// <summary>Accurate short wait: Thread.Sleep alone rounds
    /// small delays up to the timer granularity, which either
    /// stalls the stroke or (with 1ms) bursts events.</summary>
    private static void WaitMs(int ms)
    {
        if (ms <= 0) return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            var left = ms - sw.ElapsedMilliseconds;
            if (left > 2) Thread.Sleep(1);
            else Thread.SpinWait(200);
        }
    }

    /// <summary>Drag through absolute points (drawing, sliders).
    /// v74 root fix: moves used to be SetCursorPos teleports
    /// between SendInput down/up — pointer-event apps (Paint 3D)
    /// received press...release with no held-move input and
    /// painted nothing. Now the whole stroke is injected:
    /// DragStroke.Plan events (absolute move, settle, down, hold,
    /// densified MOVE|ABSOLUTE|VIRTUALDESK while held, up), each
    /// sent individually with its delay. Button is always
    /// released, even if an event fails.</summary>
    public static void DragPath(IReadOnlyList<(int X, int Y)> points,
        int delayMs = 12)
    {
        Journal.Event("MOUSE_DRAG", "points=" + string.Join(" ", points.Select(p => $"{p.X},{p.Y}")) + $" window={ForegroundTitle()}");
        var plan = AeroPilot.Core.DragStroke.Plan(points, delayMs);
        if (plan.Count == 0) return;
        GetCursorPos(out var home);
        var down = false;
        try
        {
            foreach (var ev in plan)
            {
                var input = MouseAbsolute(ev.Flags, ev.X, ev.Y);
                var sent = SendInput(1, new[] { input },
                    Marshal.SizeOf<INPUT>());
                if (ev.Kind == AeroPilot.Core.DragStroke.Kind.Down)
                    down = sent == 1;
                if (ev.Kind == AeroPilot.Core.DragStroke.Kind.Up)
                    down = false;
                WaitMs(ev.DelayAfterMs);
            }
        }
        finally
        {
            if (down)
                Send(MouseAbsolute(
                    AeroPilot.Core.DragStroke.FlagMove |
                    AeroPilot.Core.DragStroke.FlagLeftUp |
                    AeroPilot.Core.DragStroke.FlagAbsolute |
                    AeroPilot.Core.DragStroke.FlagVirtualDesk,
                    plan[^1].X, plan[^1].Y));
            // Restore home as an injected move too, so the next
            // app does not see a teleport either.
            Send(MouseAbsolute(
                AeroPilot.Core.DragStroke.FlagMove |
                AeroPilot.Core.DragStroke.FlagAbsolute |
                AeroPilot.Core.DragStroke.FlagVirtualDesk,
                home.X, home.Y));
        }
    }

    public static void Scroll(int notches)
    {
        Journal.Event("SCROLL_AT_CURSOR", $"notches={notches}" + $" window={ForegroundTitle()}");
        GetCursorPos(out var home);
        Send(Mouse(MOUSE_WHEEL, notches * 120));
        Thread.Sleep(100);
        SetCursorPos(home.X, home.Y);
    }

    /// <summary>Wheel over a chosen point: Windows delivers the wheel to
    /// whatever is under the cursor. Restores the user's cursor after.</summary>
    public static void ScrollAt(int notches, int x, int y)
    {
        Journal.Event("SCROLL", $"notches={notches} x={x} y={y}" + $" window={ForegroundTitle()}");
        Journal.Shot("scroll", x, y);
        GetCursorPos(out var home);
        SetCursorPos(x, y);
        Thread.Sleep(30);
        Send(Mouse(MOUSE_WHEEL, notches * 120));
        Thread.Sleep(100);
        SetCursorPos(home.X, home.Y);
    }

    /// <summary>Move over a point and stay there, so hover menus and
    /// tooltips remain open for the next screenshot.</summary>
    public static void HoverSettleAt(int x, int y)
    {
        Journal.Event("MOUSE_HOVER", $"x={x} y={y}" + $" window={ForegroundTitle()}");
        Journal.Shot("hover", x, y);
        SetCursorPos(x - 2, y);
        Thread.Sleep(30);
        // A real move event: some apps ignore a bare cursor teleport.
        Send(MouseAbsolute(0x0001 | 0x8000 | 0x4000, x, y));
        Thread.Sleep(500);
    }

    public static void CtrlClickAt(int x, int y)
    {
        Journal.Event("CTRL_CLICK", $"x={x} y={y}" + $" window={ForegroundTitle()}");
        const ushort vkControl = 0x11;
        Send(Key(vkControl, up: false));
        try { ClickAt(x, y); }
        finally { Send(Key(vkControl, up: true)); }
    }

    /// <summary>Horizontal wheel over a point; positive = right.</summary>
    public static void ScrollHorizontalAt(int notches, int x, int y)
    {
        Journal.Event("SCROLL_SIDE", $"notches={notches} x={x} y={y}" + $" window={ForegroundTitle()}");
        Journal.Shot("scroll", x, y);
        GetCursorPos(out var home);
        SetCursorPos(x, y);
        Thread.Sleep(30);
        Send(Mouse(MOUSE_HWHEEL, notches * 120));
        Thread.Sleep(100);
        SetCursorPos(home.X, home.Y);
    }

    /// <summary>Scroll the middle of the foreground window.</summary>
    public static void ScrollForeground(int notches)
    {
        var r = ForegroundRect();
        if (r.Width <= 0 || r.Height <= 0) { Scroll(notches); return; }
        ScrollAt(notches, r.X + r.Width / 2, r.Y + r.Height / 2);
    }

    public static void TypeText(string text)
    {
        Journal.Event("KEYBOARD_TYPE", (Journal.Hide ? "text=<password>" : $"text={text}") + $" window={ForegroundTitle()}");
        foreach (var ch in text)
        {
            var down = new INPUT
            {
                Type = INPUT_KEYBOARD,
                Data = new MOUSEKEYBDHARDWAREUNION
                {
                    Keyboard = new KEYBDINPUT { Scan = ch, Flags = KEYEVENTF_UNICODE }
                }
            };
            var up = down;
            up.Data.Keyboard.Flags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP;
            Send(down, up);
        }
    }

    private static readonly Dictionary<string, ushort> Vk = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = 0x11, ["control"] = 0x11, ["alt"] = 0x12, ["shift"] = 0x10,
        ["win"] = 0x5B, ["meta"] = 0x5B, ["enter"] = 0x0D, ["return"] = 0x0D,
        ["esc"] = 0x1B, ["escape"] = 0x1B, ["tab"] = 0x09, ["space"] = 0x20,
        ["backspace"] = 0x08, ["delete"] = 0x2E, ["home"] = 0x24, ["end"] = 0x23,
        ["pageup"] = 0x21, ["pagedown"] = 0x22,
        ["left"] = 0x25, ["up"] = 0x26, ["right"] = 0x27, ["down"] = 0x28,
        ["f1"] = 0x70, ["f2"] = 0x71, ["f3"] = 0x72, ["f4"] = 0x73, ["f5"] = 0x74,
        ["f6"] = 0x75, ["f7"] = 0x76, ["f8"] = 0x77, ["f9"] = 0x78, ["f10"] = 0x79,
        ["f11"] = 0x7A, ["f12"] = 0x7B,
        ["printscreen"] = 0x2C, ["prtsc"] = 0x2C,
        ["volumeup"] = 0xAF, ["volumedown"] = 0xAE, ["volumemute"] = 0xAD,
        ["."] = 0xBE, ["period"] = 0xBE, [","] = 0xBC, ["comma"] = 0xBC, [";"] = 0xBA,
        ["="] = 0xBB, ["plus"] = 0xBB, ["-"] = 0xBD, ["minus"] = 0xBD, ["/"] = 0xBF,
        ["slash"] = 0xBF, ["["] = 0xDB, ["]"] = 0xDD, ["pause"] = 0x13, ["insert"] = 0x2D,
    };

    /// <summary>True in auto mode: the user removed the guards.</summary>
    public static Func<bool>? Unrestricted { get; set; }

    /// <summary>"Borrow my mouse": the real cursor follows the action.</summary>
    public static Func<bool>? BorrowMouse { get; set; }
    public static void MoveCursor(int x, int y) => SetCursorPos(x, y);

    public static Func<Action, bool>? RunWithoutOwnHotkeys { get; set; }

    public static bool Press(string chord, bool approved = false)
    {
        var free = approved || (Unrestricted?.Invoke() ?? false);
        Journal.Event("KEY_PRESS", $"keys={chord}" + $" window={ForegroundTitle()}");
        var parts = chord.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var vks = new List<ushort>();
        foreach (var p in parts)
        {
            if (Vk.TryGetValue(p, out var vk)) vks.Add(vk);
            else if (p.Length == 1 && p[0] < 128 && char.IsLetterOrDigit(p[0])) vks.Add((ushort)char.ToUpperInvariant(p[0]));
            else return false;
        }
        // Alt+F4 with the taskbar/desktop focused = shut-down dialog.
        if (!free && vks.Contains((ushort)0x12) && vks.Contains((ushort)0x73) &&
            ShellSafety.IsShellSurface(ForegroundInfo()?.ClassName))
            return false;
        // Ctrl+D in Explorer or on the desktop deletes the selection.
        if (!free && vks.Contains((ushort)0x11) && vks.Contains((ushort)'D') && !vks.Contains((ushort)0x5B) &&
            ForegroundInfo()?.ClassName is "CabinetWClass" or "Progman" or "WorkerW")
            return false;
        var hasModifier = vks.Any(v => v is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C);
        if (hasModifier && RunWithoutOwnHotkeys is { } guard)
            guard(() => { foreach (var vk in vks) Send(Key(vk, false)); for (var i = vks.Count - 1; i >= 0; i--) Send(Key(vks[i], true)); });
        else
        {
            foreach (var vk in vks) Send(Key(vk, false));
            for (var i = vks.Count - 1; i >= 0; i--) Send(Key(vks[i], true));
        }
        return true;
    }

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr l);
    private delegate bool EnumWindowsProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr h, System.Text.StringBuilder text, int max);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr h);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint attach, uint attachTo, bool on);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();

    /// <summary>One top-level window. ProcessId is what the type-focus
    /// guard checks: agent typing must never land in AeroPilot's own
    /// process (the capsule input), whatever the title says.</summary>
    public sealed record WindowInfo(IntPtr Handle, string Title,
        int ProcessId, string ProcessName, string ClassName)
    {
        public bool IsSelf => ProcessId == Environment.ProcessId;
    }

    private static WindowInfo Describe(IntPtr h)
    {
        var title = new System.Text.StringBuilder(512);
        GetWindowText(h, title, title.Capacity);
        var cls = new System.Text.StringBuilder(256);
        GetClassName(h, cls, cls.Capacity);
        GetWindowThreadProcessId(h, out var pid);
        var name = "";
        try { name = Process.GetProcessById((int)pid).ProcessName; }
        catch { /* process exited / access denied: pid still identifies it */ }
        return new WindowInfo(h, title.ToString().Trim(), (int)pid, name,
            cls.ToString());
    }

    public static WindowInfo? ForegroundInfo()
    {
        var h = GetForegroundWindow();
        return h == IntPtr.Zero ? null : Describe(h);
    }

    /// <summary>Visible titled top-level windows in Z-order (top first),
    /// AeroPilot's own windows excluded: the capsule/arrow/settings are
    /// never a typing or switching target for the agent.</summary>
    public static List<WindowInfo> ListWindowInfos()
    {
        var windows = new List<WindowInfo>();
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h)) return true;
            var info = Describe(h);
            if (!info.IsSelf && info.Title.Length > 0) windows.Add(info);
            return true;
        }, IntPtr.Zero);
        return windows;
    }

    /// <summary>v99: visible top-level rects of AeroPilot's
    /// OWN windows (capsule, edge, settings) so a canvas
    /// probe can mask our UI out of its capture — BitBlt
    /// sees the capsule/pointer even when capture-exclusion
    /// is off or renders as a dark block. The fullscreen
    /// pointer overlay window is excluded here (its actual
    /// footprint is masked separately); masking it whole
    /// would blank the entire probe.</summary>
    public static List<AeroPilot.Core.DrawCanvas.Rect>
        SelfWindowRects(int screenW, int screenH)
    {
        var rects = new List<AeroPilot.Core.DrawCanvas.Rect>();
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h)) return true;
            GetWindowThreadProcessId(h, out var pid);
            if (pid != Environment.ProcessId) return true;
            if (!GetWindowRect(h, out var r)) return true;
            var w = r.Right - r.Left;
            var hgt = r.Bottom - r.Top;
            if (w < 8 || hgt < 8) return true;
            if (w >= screenW * 9 / 10 &&
                hgt >= screenH * 9 / 10) return true;
            rects.Add(new AeroPilot.Core.DrawCanvas.Rect(
                r.Left - 4, r.Top - 4, w + 8, hgt + 8));
            return true;
        }, IntPtr.Zero);
        return rects;
    }

    // Last foreground window that was NOT AeroPilot. The capsule watchdog
    // notes it twice a second, so when the user clicks the capsule input
    // (which activates AeroPilot) and submits a command, the agent still
    // knows which app the command is about — Notepad, not the capsule.
    private static WindowInfo? _lastExternal;

    public static void NoteForeground()
    {
        var fg = ForegroundInfo();
        if (fg is { IsSelf: false }) _lastExternal = fg;
    }

    public static WindowInfo? LastExternalWindow()
    {
        if (_lastExternal is { } last && IsWindow(last.Handle))
        {
            var fresh = Describe(last.Handle);
            if (!fresh.IsSelf && fresh.ProcessId == last.ProcessId)
                return _lastExternal = fresh;
        }
        _lastExternal = null;
        return null;
    }

    /// <summary>Bring a window to the foreground. AttachThreadInput to
    /// the current foreground thread lifts the usual SetForegroundWindow
    /// restriction when AeroPilot itself holds focus (capsule input).</summary>
    public static bool ActivateWindow(IntPtr h)
    {
        if (h == IntPtr.Zero || !IsWindow(h)) return false;
        if (IsIconic(h)) ShowWindow(h, 9); // SW_RESTORE
        var fgThread = GetWindowThreadProcessId(GetForegroundWindow(),
            out _);
        var ownThread = GetCurrentThreadId();
        var attached = fgThread != 0 && fgThread != ownThread &&
            AttachThreadInput(ownThread, fgThread, true);
        try
        {
            BringWindowToTop(h);
            return SetForegroundWindow(h);
        }
        finally { if (attached) AttachThreadInput(ownThread, fgThread, false); }
    }

    /// <summary>Hand focus back to the last non-AeroPilot window (or the
    /// topmost external window when none was noted). Returns the window
    /// activated, or null when there is nothing external to focus.</summary>
    public static WindowInfo? ActivateLastExternal()
    {
        var target = LastExternalWindow() ??
            ListWindowInfos().FirstOrDefault(w =>
                w.ClassName is not ("Progman" or "WorkerW"));
        if (target is null) return null;
        return ActivateWindow(target.Handle) ? target : null;
    }

    public static string ForegroundTitle()
    {
        var sb = new System.Text.StringBuilder(512);
        GetWindowText(GetForegroundWindow(), sb, sb.Capacity);
        return sb.ToString();
    }

    /// <summary>Bring the first visible top-level window whose title contains
    /// the text to the foreground. Returns its full title, or null.
    /// AeroPilot's own windows never match.</summary>
    /// <summary>First visible window matching title/process/title
    /// variants, without activating it. Null when none.</summary>
    public static WindowInfo? FindWindow(string titlePart) =>
        ListWindowInfos().FirstOrDefault(w =>
            w.Title.Contains(titlePart, StringComparison.OrdinalIgnoreCase) ||
            w.ProcessName.Equals(titlePart, StringComparison.OrdinalIgnoreCase) ||
            AeroPilot.Core.AppTitleMatch.Matches(w.Title, titlePart, titlePart));

    public static bool IsAlive(IntPtr h) => h != IntPtr.Zero && IsWindow(h);

    /// <summary>WM_CLOSE to one specific window (UWP frame included).</summary>
    public static bool CloseWindow(IntPtr h) =>
        IsAlive(h) && PostMessage(h, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);

    [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr h, uint flags);
    private const uint GA_ROOT = 2, GA_ROOTOWNER = 3;

    /// <summary>The closable frame for a window. UWP apps
    /// (Calculator, Settings) present a Windows.UI.Core.CoreWindow
    /// whose WM_CLOSE/Alt+F4 do nothing — the log showed
    /// gone=False after both. The real frame is the
    /// ApplicationFrameWindow ancestor (or a same-title frame in
    /// the top-level list when parentage is hidden). Closing must
    /// target that handle, never the CoreWindow.</summary>
    public static WindowInfo FrameOf(WindowInfo win)
    {
        var h = win.Handle;
        for (var cur = h; cur != IntPtr.Zero; cur = GetParent(cur))
        {
            var info = Describe(cur);
            if (info.ClassName == "ApplicationFrameWindow")
                return info;
            if (GetParent(cur) == IntPtr.Zero) break;
        }
        foreach (var flag in new[] { GA_ROOT, GA_ROOTOWNER })
        {
            var root = GetAncestor(h, flag);
            if (root != IntPtr.Zero && root != h)
            {
                var info = Describe(root);
                if (info.ClassName == "ApplicationFrameWindow" ||
                    win.ClassName.Contains("CoreWindow"))
                    return info;
            }
        }
        if (win.ClassName.Contains("CoreWindow"))
        {
            var frame = ListWindowInfos().FirstOrDefault(w =>
                w.ClassName == "ApplicationFrameWindow" &&
                (w.Title == win.Title ||
                 AeroPilot.Core.AppTitleMatch.Matches(w.Title, win.Title, win.Title)));
            if (frame is not null) return frame;
        }
        return win;
    }

    public static (int X, int Y, int Width, int Height) RectOf(IntPtr h) =>
        GetWindowRect(h, out var r)
            ? (r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top)
            : (0, 0, 0, 0);

    public static string? SwitchToWindow(string titlePart)
    {
        // Title variants too: «الحاسبة»/calc must find "Calculator",
        // «الرسام»/mspaint must find "Paint" (AppTitleMatch groups),
        // and the process name counts (calc, mspaint, chrome...).
        var found = ListWindowInfos().FirstOrDefault(w =>
            w.Title.Contains(titlePart, StringComparison.OrdinalIgnoreCase) ||
            w.ProcessName.Equals(titlePart, StringComparison.OrdinalIgnoreCase) ||
            AeroPilot.Core.AppTitleMatch.Matches(w.Title, titlePart, titlePart));
        if (found is null) return null;
        ActivateWindow(found.Handle);
        _lastExternal = found;
        return found.Title;
    }

    /// <summary>All visible top-level window titles (desktop access for
    /// the model: it should switch/close real windows, not web-search).
    /// AeroPilot's own capsule is not listed as a target.</summary>
    public static List<string> ListWindows()
    {
        var titles = new List<string>();
        foreach (var w in ListWindowInfos())
            if (!titles.Contains(w.Title)) titles.Add(w.Title);
        return titles;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr h, System.Text.StringBuilder text, int max);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT rect);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    /// <summary>Window class of the foreground window. The desktop itself
    /// is Progman/WorkerW — that is how the create workflow knows the
    /// desktop is already showing (Win+D would toggle it away).</summary>
    public static string ForegroundClass()
    {
        var sb = new System.Text.StringBuilder(256);
        GetClassName(GetForegroundWindow(), sb, sb.Capacity);
        return sb.ToString();
    }

    public static bool IsDesktopForeground() =>
        ForegroundClass() is "Progman" or "WorkerW";

    /// <summary>Foreground window bounds, for picking an empty point
    /// inside an Explorer folder window.</summary>
    public static (int X, int Y, int Width, int Height) ForegroundRect()
    {
        return GetWindowRect(GetForegroundWindow(), out var r)
            ? (r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top)
            : (0, 0, 0, 0);
    }

    /// <summary>Move the real cursor and leave it there (submenu hover).
    /// Unlike ClickAt this does not restore home: menus track the cursor.</summary>
    public static void HoverAt(int x, int y)
    {
        Journal.Event("MOUSE_MOVE", $"x={x} y={y}");
        SetCursorPos(x, y);
    }

    public static void MaximizeForeground() => ShowWindow(GetForegroundWindow(), SW_MAXIMIZE);
    public static void MinimizeForeground() => ShowWindow(GetForegroundWindow(), SW_MINIMIZE);
    public static void CloseForeground() => PostMessage(GetForegroundWindow(), WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
}
