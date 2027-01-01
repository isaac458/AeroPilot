using AeroPilot.Core;

namespace AeroPilot;

/// <summary>One desktop icon. X/Y are the cell's top-left in physical
/// screen pixels (the UiaElement convention everywhere else; the click
/// centre is X+Width/2, Y+Height/2). Width/Height are 0 when the source
/// has no coordinates (filesystem fallback) — such an element must
/// never be mouse-clicked, only named.</summary>
public sealed record DesktopIcon(
    string Name, int X, int Y, int Width, int Height, string Source);

/// <summary>Method is "listview" (shell SysListView32, real coords),
/// "filesystem" (Desktop + Public Desktop names, no coords) or "none".
/// Detail is a log-safe single token trail (stage/error/count).</summary>
public sealed record DesktopIconsResult(
    string Method, IReadOnlyList<DesktopIcon> Icons, string Detail);

/// <summary>
/// Desktop icons from the shell itself. The old UIA walk of the
/// Progman/WorkerW SysListView32 returned 0 every frame (the desktop
/// ListView exposes no usable UIA children in this configuration), so
/// read the ListView directly, cross-process, the way every desktop
/// icon tool does:
///
///   Progman/WorkerW -> SHELLDLL_DefView -> SysListView32
///   LVM_GETITEMCOUNT, then per item LVM_GETITEMTEXTW +
///   LVM_GETITEMPOSITION (+ LVM_GETITEMRECT for the cell bounds).
///
/// LVM_GETITEMPOSITION / LVM_GETITEMRECT return CLIENT coordinates
/// of the SysListView32, not screen coordinates: the screen rect is
/// client rect + the ListView client origin (ClientToScreen of 0,0),
/// added exactly once in DesktopIconBounds.Choose, which also
/// cross-checks the rect against the icon position and discards a
/// rect that disagrees (torn/stale read) instead of clicking it.
/// (Audit note: the origin offset was already applied per point;
/// it is now computed once, logged as origin=x,y, and unit-tested.)
///
/// The LVITEM/POINT/RECT buffers must live in explorer.exe's address
/// space (the ListView dereferences the pointers in its own process),
/// hence OpenProcess(VM_OPERATION|VM_READ|VM_WRITE) + VirtualAllocEx +
/// WriteProcessMemory/ReadProcessMemory, with the remote block and the
/// process handle always released. Every message goes through
/// SendMessageTimeout with a small per-message timeout inside one
/// overall deadline, so a hung explorer costs ~800ms once, never a
/// frozen agent. Any failure (no shell window, icons hidden, access
/// denied, timeout, empty) falls back to the filesystem: names from
/// the user Desktop and Public Desktop folders, marked
/// source=filesystem with zero-size bounds.
/// </summary>
public static class DesktopIcons
{
    private const int BudgetMs = 800;
    private const int MaxTextChars = 512;

    // Remote buffer layout (one allocation in explorer):
    //   LVITEM  128 bytes at 0
    //   RECT     16 bytes at 128
    //   POINT     8 bytes at 144
    //   text   1024 bytes at 256 (512 UTF-16 chars)
    private const int LvItemOffset = 0;
    private const int LvItemSize = 128;
    private const int RectOffset = 128;
    private const int PointOffset = 144;
    private const int TextOffset = 256;
    private const int BufferSize = TextOffset + MaxTextChars * 2;

    public static DesktopIconsResult Read(int maxIcons = 80)
    {
        maxIcons = Math.Clamp(maxIcons, 0, 200);
        if (maxIcons == 0)
            return new DesktopIconsResult(
                "none", Array.Empty<DesktopIcon>(), "max_icons=0");
        var listView = TryReadListView(maxIcons, out var detail);
        if (listView is { Count: > 0 })
            return new DesktopIconsResult("listview", listView, detail);
        return ReadFilesystem(maxIcons, detail);
    }

    // ---- Shell ListView (cross-process) ----

    private static List<DesktopIcon>? TryReadListView(
        int maxIcons, out string detail)
    {
        detail = "listview_not_found";
        var clock = Stopwatch.StartNew();
        IntPtr process = IntPtr.Zero;
        IntPtr remote = IntPtr.Zero;
        try
        {
            var listView = FindDesktopListView();
            if (listView == IntPtr.Zero) return null;
            if (!IsWindowVisible(listView))
            {
                // "Show desktop icons" is off: coords would point at
                // icons the user cannot see. Names only, via fallback.
                detail = "listview_hidden";
                return null;
            }
            GetWindowThreadProcessId(listView, out var pid);
            if (pid == 0)
            {
                detail = "listview_no_pid";
                return null;
            }
            process = OpenProcess(
                ProcessVmOperation | ProcessVmRead | ProcessVmWrite,
                false, pid);
            if (process == IntPtr.Zero)
            {
                detail = $"open_process_failed_err={Marshal.GetLastWin32Error()}";
                return null;
            }
            remote = VirtualAllocEx(process, IntPtr.Zero,
                (IntPtr)BufferSize, MemCommit | MemReserve, PageReadWrite);
            if (remote == IntPtr.Zero)
            {
                detail = $"virtual_alloc_failed_err={Marshal.GetLastWin32Error()}";
                return null;
            }

            if (!Send(listView, LvmGetItemCount, IntPtr.Zero, IntPtr.Zero,
                    clock, out var countResult))
            {
                detail = "get_item_count_timeout";
                return null;
            }
            var count = countResult.ToInt32();
            if (count <= 0)
            {
                detail = $"listview_count={count}";
                return null;
            }
            // Client origin on screen, once: every item rect/position
            // below is in ListView client coordinates.
            var origin = new NativePoint(0, 0);
            if (!ClientToScreen(listView, ref origin))
            {
                detail = "client_to_screen_failed";
                return null;
            }
            var spacing = ItemSpacing(listView, clock);
            var icons = new List<DesktopIcon>();
            var take = Math.Min(count, maxIcons);
            for (var i = 0; i < take; i++)
            {
                if (clock.ElapsedMilliseconds > BudgetMs)
                {
                    detail = $"pid={pid},raw_count={count},origin={origin.X},{origin.Y},partial=deadline";
                    return icons.Count > 0 ? icons : null;
                }
                var name = ItemText(listView, process, remote, i, clock);
                if (name is null)
                {
                    // Timeout/hang mid-list: keep what we have rather
                    // than dropping to coord-less filesystem names.
                    detail = $"pid={pid},raw_count={count},origin={origin.X},{origin.Y},partial=text_timeout";
                    return icons.Count > 0 ? icons : null;
                }
                if (name.Length == 0) continue;
                var (x, y, w, h) = ItemBounds(
                    listView, process, remote, i, spacing, origin, clock);
                icons.Add(new DesktopIcon(name, x, y, w, h, "listview"));
            }
            detail = $"pid={pid},raw_count={count},origin={origin.X},{origin.Y}";
            return icons;
        }
        catch (Exception ex)
        {
            detail = $"listview_exception_{ex.GetType().Name}";
            return null;
        }
        finally
        {
            if (remote != IntPtr.Zero && process != IntPtr.Zero)
                VirtualFreeEx(process, remote, IntPtr.Zero, MemRelease);
            if (process != IntPtr.Zero) CloseHandle(process);
        }
    }

    /// <summary>Progman/WorkerW top-level -> SHELLDLL_DefView ->
    /// SysListView32. Enumerating (instead of one FindWindow chain)
    /// covers the wallpaper-slideshow layout where the DefView sits
    /// under a WorkerW sibling of Progman, and requiring the
    /// SHELLDLL_DefView parent keeps Explorer folder windows'
    /// SysListView32 out. A visible candidate wins over a hidden one.</summary>
    private static IntPtr FindDesktopListView()
    {
        IntPtr visible = IntPtr.Zero;
        IntPtr any = IntPtr.Zero;
        EnumWindows((top, _) =>
        {
            try
            {
                var topClass = ClassName(top);
                if (topClass is not ("Progman" or "WorkerW")) return true;
                EnumChildWindows(top, (child, _) =>
                {
                    try
                    {
                        if (ClassName(child) == "SysListView32" &&
                            ClassName(GetParent(child)) == "SHELLDLL_DefView")
                        {
                            if (any == IntPtr.Zero) any = child;
                            if (visible == IntPtr.Zero &&
                                IsWindowVisible(child))
                                visible = child;
                        }
                    }
                    catch { /* window closed mid-enum */ }
                    return true;
                }, IntPtr.Zero);
            }
            catch { /* window closed mid-enum */ }
            return true;
        }, IntPtr.Zero);
        return visible != IntPtr.Zero ? visible : any;
    }

    private static string ClassName(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return "";
        var sb = new StringBuilder(256);
        return GetClassName(hwnd, sb, sb.Capacity) > 0 ? sb.ToString() : "";
    }

    /// <summary>One bounded message to explorer. False on timeout or
    /// failure (SMTO_ABORTIFHUNG makes a hung shell fail fast instead
    /// of eating the whole timeout).</summary>
    private static bool Send(IntPtr hwnd, uint msg, IntPtr wParam,
        IntPtr lParam, Stopwatch clock, out IntPtr result)
    {
        result = IntPtr.Zero;
        var remaining = BudgetMs - (int)clock.ElapsedMilliseconds;
        if (remaining <= 0) return false;
        var timeout = (uint)Math.Min(250, remaining);
        return SendMessageTimeout(hwnd, msg, wParam, lParam,
            SmtoAbortIfHung, timeout, out result) != IntPtr.Zero;
    }

    private static (int Cx, int Cy) ItemSpacing(
        IntPtr listView, Stopwatch clock)
    {
        // LVM_GETITEMSPACING: wParam TRUE = large-icon view (desktop),
        // result packs cx in the low word, cy in the high word.
        if (Send(listView, LvmGetItemSpacing, (IntPtr)1, IntPtr.Zero,
                clock, out var result))
        {
            var packed = result.ToInt32();
            var cx = packed & 0xFFFF;
            var cy = (packed >> 16) & 0xFFFF;
            if (cx is > 20 and < 400 && cy is > 20 and < 400)
                return (cx, cy);
        }
        return (90, 105);
    }

    /// <summary>Item label via LVM_GETITEMTEXTW. Null = message failed
    /// or timed out (caller stops); "" = genuinely empty label.</summary>
    private static string? ItemText(IntPtr listView, IntPtr process,
        IntPtr remote, int index, Stopwatch clock)
    {
        var lvItem = new byte[LvItemSize];
        // LVITEMW: iItem at 4, iSubItem at 8, pszText at 24 (x64) / 20
        // (x86), cchTextMax right after the pointer. The desktop shell
        // is the same bitness as this process in practice; both
        // layouts are written correctly for our own bitness.
        PutInt32(lvItem, 4, index);
        PutInt32(lvItem, 8, 0);
        var textPtrOffset = IntPtr.Size == 8 ? 24 : 20;
        PutPtr(lvItem, textPtrOffset, remote + TextOffset);
        PutInt32(lvItem, textPtrOffset + IntPtr.Size, MaxTextChars);
        if (!WriteRemote(process, remote + LvItemOffset, lvItem))
            return null;
        if (!Send(listView, LvmGetItemTextW, (IntPtr)index,
                remote + LvItemOffset, clock, out _))
            return null;
        var bytes = ReadRemote(process, remote + TextOffset,
            MaxTextChars * 2);
        if (bytes is null) return null;
        var text = Encoding.Unicode.GetString(bytes);
        var nul = text.IndexOf('\0');
        if (nul >= 0) text = text[..nul];
        return text.Trim();
    }

    /// <summary>Cell bounds in screen pixels. Both ListView reads
    /// are CLIENT coordinates; DesktopIconBounds.Choose adds the
    /// client origin (ClientToScreen 0,0, computed once by the
    /// caller) exactly once, prefers the LVIR_BOUNDS rect only when
    /// it agrees with the LVM_GETITEMPOSITION icon position, falls
    /// back to position+spacing, and returns zero-size (name-only,
    /// never clicked) when neither read is usable.</summary>
    private static (int X, int Y, int Width, int Height) ItemBounds(
        IntPtr listView, IntPtr process, IntPtr remote, int index,
        (int Cx, int Cy) spacing, NativePoint origin, Stopwatch clock)
    {
        (int X, int Y)? position = null;
        if (Send(listView, LvmGetItemPosition, (IntPtr)index,
                remote + PointOffset, clock, out var posOk) &&
            posOk != IntPtr.Zero &&
            ReadRemote(process, remote + PointOffset, 8) is { } point)
            position = (BitConverter.ToInt32(point, 0),
                        BitConverter.ToInt32(point, 4));

        // RECT.left carries the LVIR_* code on the way in.
        (int X, int Y, int Width, int Height)? rect = null;
        var rectBytes = new byte[16];
        PutInt32(rectBytes, 0, LvirBounds);
        if (WriteRemote(process, remote + RectOffset, rectBytes) &&
            Send(listView, LvmGetItemRect, (IntPtr)index,
                remote + RectOffset, clock, out var rectOk) &&
            rectOk != IntPtr.Zero &&
            ReadRemote(process, remote + RectOffset, 16) is { } raw)
        {
            var left = BitConverter.ToInt32(raw, 0);
            var top = BitConverter.ToInt32(raw, 4);
            rect = (left, top,
                BitConverter.ToInt32(raw, 8) - left,
                BitConverter.ToInt32(raw, 12) - top);
        }

        return DesktopIconBounds.Choose(
            rect, position, spacing, origin.X, origin.Y);
    }

    private static bool WriteRemote(IntPtr process, IntPtr address,
        byte[] bytes) =>
        WriteProcessMemory(process, address, bytes, (IntPtr)bytes.Length,
            out var written) && written.ToInt64() == bytes.Length;

    private static byte[]? ReadRemote(IntPtr process, IntPtr address,
        int length)
    {
        var bytes = new byte[length];
        return ReadProcessMemory(process, address, bytes,
                (IntPtr)length, out var read) &&
               read.ToInt64() == length
            ? bytes : null;
    }

    private static void PutInt32(byte[] buffer, int offset, int value) =>
        BitConverter.TryWriteBytes(buffer.AsSpan(offset), value);

    private static void PutPtr(byte[] buffer, int offset, IntPtr value)
    {
        if (IntPtr.Size == 8)
            BitConverter.TryWriteBytes(buffer.AsSpan(offset),
                value.ToInt64());
        else
            BitConverter.TryWriteBytes(buffer.AsSpan(offset),
                value.ToInt32());
    }

    // ---- Filesystem fallback (names only, no coords) ----

    private static DesktopIconsResult ReadFilesystem(
        int maxIcons, string listViewDetail)
    {
        var icons = new List<DesktopIcon>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var roots = new[]
        {
            Environment.GetFolderPath(
                Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(
                Environment.SpecialFolder.CommonDesktopDirectory),
        };
        foreach (var root in roots)
        {
            if (icons.Count >= maxIcons) break;
            if (root.Length == 0 || !Directory.Exists(root)) continue;
            List<string> names;
            try
            {
                names = Directory.EnumerateFileSystemEntries(root)
                    .Where(path =>
                    {
                        // desktop.ini and hidden entries are not icons
                        // the user sees; do not offer them as targets.
                        var name = Path.GetFileName(path);
                        if (name.Equals("desktop.ini",
                                StringComparison.OrdinalIgnoreCase))
                            return false;
                        try
                        {
                            return (File.GetAttributes(path) &
                                    FileAttributes.Hidden) == 0;
                        }
                        catch { return false; }
                    })
                    .Select(Path.GetFileName)
                    .Where(n => !string.IsNullOrEmpty(n))
                    .Select(n => n!)
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch { continue; /* unreadable root: try the other */ }
            foreach (var name in names)
            {
                if (icons.Count >= maxIcons) break;
                if (seen.Add(name))
                    icons.Add(new DesktopIcon(
                        name, 0, 0, 0, 0, "filesystem"));
            }
        }
        return new DesktopIconsResult(
            icons.Count > 0 ? "filesystem" : "none", icons,
            $"fallback_from={listViewDetail}");
    }

    // ---- Win32 ----

    private const uint ProcessVmOperation = 0x0008;
    private const uint ProcessVmRead = 0x0010;
    private const uint ProcessVmWrite = 0x0020;
    private const uint MemCommit = 0x1000;
    private const uint MemReserve = 0x2000;
    private const uint MemRelease = 0x8000;
    private const uint PageReadWrite = 0x04;
    private const uint SmtoAbortIfHung = 0x0002;

    private const uint LvmFirst = 0x1000;
    private const uint LvmGetItemCount = LvmFirst + 4;
    private const uint LvmGetItemRect = LvmFirst + 14;
    private const uint LvmGetItemPosition = LvmFirst + 16;
    private const uint LvmGetItemSpacing = LvmFirst + 51;
    private const uint LvmGetItemTextW = LvmFirst + 115;
    private const int LvirBounds = 0;

    private delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
        public NativePoint(int x, int y) { X = x; Y = y; }
    }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(
        IntPtr parent, EnumProc callback, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(
        IntPtr hwnd, StringBuilder className, int maxCount);

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(
        IntPtr hwnd, out uint processId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg,
        IntPtr wParam, IntPtr lParam, uint flags, uint timeout,
        out IntPtr result);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(
        IntPtr hwnd, ref NativePoint point);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(
        uint access, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAllocEx(IntPtr process,
        IntPtr address, IntPtr size, uint allocationType, uint protect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualFreeEx(IntPtr process,
        IntPtr address, IntPtr size, uint freeType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteProcessMemory(IntPtr process,
        IntPtr address, byte[] buffer, IntPtr size, out IntPtr written);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(IntPtr process,
        IntPtr address, byte[] buffer, IntPtr size, out IntPtr read);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
