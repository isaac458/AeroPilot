using System.Diagnostics;
using System.Windows.Automation;
using AeroPilot.Core;

namespace AeroPilot;

public sealed record UiaElement(int Id, string Name, string Role,
    int X, int Y, int Width, int Height, bool Enabled, bool Focused,
    string Value = "", bool Selected = false, bool Popup = false);

/// <summary>One UIA read: elements plus the live AutomationElement handles,
/// so actions use patterns (Invoke/Value/SelectionItem/Toggle) instead of
/// the mouse wherever the control supports them.</summary>
public sealed class UiaSnapshot
{
    public IReadOnlyList<UiaElement> Elements { get; init; } = Array.Empty<UiaElement>();
    public string ForegroundTitle { get; init; } = "";
    private readonly Dictionary<int, AutomationElement> _handles = new();

    /// <summary>Bounds of popup/side windows merged into this read.</summary>
    public List<MarkRect> Popups { get; } = new();

    public MarkItem ToMark(UiaElement e) =>
        new(e.Id, e.Name, e.Role, e.X, e.Y, e.Width, e.Height, e.Popup);

    internal void AddHandle(int id, AutomationElement el) => _handles[id] = el;

    public StateSnapshot ToState(bool visibleChange = false) => new(
        ForegroundTitle,
        Elements.Where(e => e.Value.Length > 0).Select(e => e.Value).ToList(),
        Elements.Select(e => e.Name).ToList(),
        visibleChange);

    /// <summary>Find by label: exact normalized match wins; otherwise a
    /// unique contains-match. Ambiguous or absent returns null — never guess.</summary>
    public UiaElement? FindByLabel(string label, out bool ambiguous)
    {
        ambiguous = false;
        var wanted = FastCommands.Normalize(label);
        var exact = Elements.Where(e => e.Enabled &&
            FastCommands.Normalize(e.Name) == wanted).ToList();
        if (exact.Count == 1) return exact[0];
        if (exact.Count > 1) { ambiguous = true; return null; }
        var contains = Elements.Where(e => e.Enabled &&
            FastCommands.Normalize(e.Name).Contains(wanted)).ToList();
        if (contains.Count == 1) return contains[0];
        if (contains.Count > 1) ambiguous = true;
        return null;
    }

    public UiaElement? ById(int id) => Elements.FirstOrDefault(e => e.Id == id);

    /// <summary>Activate an element without the mouse when possible:
    /// InvokePattern, then SelectionItemPattern, then TogglePattern.
    /// Returns the method used, or null when the caller must click.</summary>
    public string? TryActivate(UiaElement element)
    {
        if (!_handles.TryGetValue(element.Id, out var el)) return null;
        try
        {
            if (el.TryGetCurrentPattern(InvokePattern.Pattern, out var invoke))
            { Journal.Event("UIA_ACTION", $"invoke \"{element.Name}\" left={element.X} top={element.Y} w={element.Width} h={element.Height}");
                ((InvokePattern)invoke).Invoke(); return "invoke"; }
            if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var select))
            { Journal.Event("UIA_ACTION", $"select \"{element.Name}\" left={element.X} top={element.Y} w={element.Width} h={element.Height}");
                ((SelectionItemPattern)select).Select(); return "select"; }
            if (el.TryGetCurrentPattern(TogglePattern.Pattern, out var toggle))
            { Journal.Event("UIA_ACTION", $"toggle \"{element.Name}\" left={element.X} top={element.Y} w={element.Width} h={element.Height}");
                ((TogglePattern)toggle).Toggle(); return "toggle"; }
        }
        catch { /* pattern vanished: caller falls back to mouse */ }
        return null;
    }

    /// <summary>Expand a submenu via ExpandCollapsePattern (more reliable
    /// than hover timing). False when unsupported; caller hovers/clicks.</summary>
    public bool TryExpand(UiaElement element)
    {
        if (!_handles.TryGetValue(element.Id, out var el)) return false;
        try
        {
            if (el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var ec))
            { Journal.Event("UIA_ACTION", $"expand \"{element.Name}\" left={element.X} top={element.Y} w={element.Width} h={element.Height}");
                ((ExpandCollapsePattern)ec).Expand(); return true; }
        }
        catch { }
        return false;
    }

    /// <summary>Set a field's value via ValuePattern (no typing, no focus
    /// race). False when unsupported/read-only; caller types instead.</summary>
    public bool TrySetValue(UiaElement element, string text)
    {
        if (!_handles.TryGetValue(element.Id, out var el)) return false;
        try
        {
            if (el.TryGetCurrentPattern(ValuePattern.Pattern, out var vp) &&
                !((ValuePattern)vp).Current.IsReadOnly)
            { Journal.Event("UIA_ACTION", $"set_value \"{element.Name}\" left={element.X} top={element.Y} w={element.Width} h={element.Height}");
                ((ValuePattern)vp).SetValue(text); return true; }
        }
        catch { }
        return false;
    }

    /// <summary>Set a slider via RangeValuePattern (Paint 3D
    /// thickness). False when unsupported; caller clicks track.</summary>
    public bool TrySetRange(UiaElement element, double value)
    {
        if (!_handles.TryGetValue(element.Id, out var el)) return false;
        try
        {
            if (el.TryGetCurrentPattern(RangeValuePattern.Pattern,
                    out var rp) &&
                !((RangeValuePattern)rp).Current.IsReadOnly)
            {
                var cur = ((RangeValuePattern)rp).Current;
                var v = Math.Clamp(value, cur.Minimum, cur.Maximum);
                Journal.Event("UIA_ACTION", $"set_range \"{element.Name}\" left={element.X} top={element.Y} w={element.Width} h={element.Height}");
                ((RangeValuePattern)rp).SetValue(v);
                return true;
            }
        }
        catch { }
        return false;
    }

    public UiaElement? Focused => Elements.FirstOrDefault(e => e.Focused);
}

/// <summary>UIA WindowPattern close for a specific frame handle —
/// the method that actually closes UWP frames when WM_CLOSE to the
/// CoreWindow was ignored.</summary>
public static class UiaWindowClose
{
    public static bool TryClose(IntPtr handle)
    {
        try
        {
            var el = AutomationElement.FromHandle(handle);
            if (el is not null &&
                el.TryGetCurrentPattern(WindowPattern.Pattern, out var p))
            { ((WindowPattern)p).Close(); return true; }
        }
        catch { /* stale handle / no pattern: caller falls back */ }
        return false;
    }
}

/// <summary>
/// Reads the foreground window's UI Automation tree as light text+coords.
/// This is the fast path: tens of times cheaper than sending a screenshot,
/// and the model acts by element id/label instead of guessing pixels.
/// </summary>
public static class UiaTree
{
    // Scan budget: a full FindAll(Descendants) occasionally took
    // 2.7-2.8s in the log and cannot be interrupted. The walker below
    // checks a deadline per node, so a scan is capped ~800ms, and a
    // 150ms cache collapses back-to-back reads of the same window.
    private static UiaSnapshot? _cache;
    private static DateTime _cacheAt = DateTime.MinValue;
    private static string _cacheTitle = "";
    private static int _cacheMaxElements;
    private static readonly object CacheLock = new();

    // budgetMs caps the Collect walk (default unchanged); the delete
    // confirm poll passes a smaller one so a single scan cannot blow
    // its wall-clock deadline by the full 800ms.
    public static UiaSnapshot ReadSnapshot(int maxElements = 120,
        bool forceFresh = false, int budgetMs = 800,
        bool breadthFirst = false)
    {
        if (!forceFresh)
            lock (CacheLock)
            {
                // v55: a cached 240-cap snapshot must never
                // satisfy an 800-cap Blockbench request -- the
                // old Count<=max check did exactly that.
                if (_cache is not null &&
                    (DateTime.UtcNow - _cacheAt).TotalMilliseconds < 150 &&
                    _cacheMaxElements >= maxElements)
                    return _cache;
            }
        var elements = new List<UiaElement>();
        var snapshot = new UiaSnapshot { Elements = elements };
        AutomationElement? root;
        try { root = AutomationElement.FocusedElement; }
        catch { return snapshot; }
        if (root is null) return snapshot;

        // Climb to the top-level window: the child of the desktop root.
        // (There is no ControlType.Desktop in System.Windows.Automation;
        // the desktop is AutomationElement.RootElement.)
        var walker = TreeWalker.ControlViewWalker;
        AutomationElement window = root;
        try
        {
            var desktop = AutomationElement.RootElement;
            while (walker.GetParent(window) is { } parent &&
                   !Automation.Compare(parent, desktop))
                window = parent;
        }
        catch { /* keep the focused element as the scan root */ }

        string title = "";
        try { title = window.Current.Name ?? ""; } catch { }
        snapshot = new UiaSnapshot { Elements = elements, ForegroundTitle = title };
        Collect(window, elements, snapshot, maxElements, budgetMs,
            breadthFirst);
        lock (CacheLock)
        {
            _cache = snapshot; _cacheAt = DateTime.UtcNow;
            _cacheTitle = title; _cacheMaxElements = maxElements;
        }
        return snapshot;
    }

    /// <summary>All open context-menu windows (#32768 / ControlType.Menu)
    /// merged into one snapshot. A submenu is its own top-level window, so
    /// the foreground-window snapshot alone can miss "Folder" /
    /// "Text Document" while focus still sits on "New".</summary>
    public static UiaSnapshot ReadMenuSnapshot(int maxElements = 300)
    {
        var elements = new List<UiaElement>();
        var snapshot = new UiaSnapshot { Elements = elements, ForegroundTitle = "menu" };
        try
        {
            var children = AutomationElement.RootElement.FindAll(
                TreeScope.Children, Condition.TrueCondition);
            // Submenus are separate top-level windows created AFTER the
            // main menu, so walk newest-first: the log showed only «مجلد»
            // enumerated before the submenu vanished — the main menu was
            // eating the shared element/time budget first. Each menu now
            // gets its own cap so no window starves another.
            var menus = new List<AutomationElement>();
            foreach (AutomationElement child in children)
            {
                try
                {
                    if (child.Current.ControlType == ControlType.Menu ||
                        child.Current.ClassName == "#32768")
                        menus.Add(child);
                }
                catch { /* menu closed mid-scan */ }
            }
            menus.Reverse();
            foreach (var menu in menus)
            {
                try
                {
                    Collect(menu, elements, snapshot,
                        elements.Count + maxElements, budgetMs: 400);
                }
                catch { /* menu closed mid-scan */ }
            }
        }
        catch { /* no menus: empty snapshot, caller polls */ }
        return snapshot;
    }

    /// <summary>The read the model acts on: fresh, includes unnamed icon
    /// buttons, plus menus and small windows of the foreground app.</summary>
    public static UiaSnapshot ReadForModel(int maxElements = 120,
        int budgetMs = 800)
    {
        var elements = new List<UiaElement>();
        AutomationElement window;
        var title = "";
        var walker = TreeWalker.ControlViewWalker;
        try
        {
            window = AutomationElement.FocusedElement;
            var desktop = AutomationElement.RootElement;
            while (walker.GetParent(window) is { } parent &&
                   !Automation.Compare(parent, desktop))
                window = parent;
        }
        catch { return new UiaSnapshot { Elements = elements }; }
        try { title = window.Current.Name ?? ""; } catch { }
        var snapshot = new UiaSnapshot
        { Elements = elements, ForegroundTitle = title };
        // Popups first so the element cap cannot starve them.
        try
        {
            var pid = window.Current.ProcessId;
            var main = window.Current.BoundingRectangle;
            foreach (AutomationElement child in AutomationElement.RootElement
                         .FindAll(TreeScope.Children, Condition.TrueCondition))
            {
                try
                {
                    if (Automation.Compare(child, window)) continue;
                    var info = child.Current;
                    if (info.ProcessId == Environment.ProcessId) continue;
                    var menu = info.ControlType == ControlType.Menu ||
                        info.ClassName == "#32768";
                    var r = info.BoundingRectangle;
                    if (r.IsEmpty || r.Width < 20 || r.Height < 20) continue;
                    var small = info.ProcessId == pid && !info.IsOffscreen &&
                        r.Width * r.Height < main.Width * main.Height * 0.6;
                    if (!menu && !small) continue;
                    var before = elements.Count;
                    Collect(child, elements, snapshot, before + 60, 200,
                        false, includeUnnamed: true, popup: true);
                    if (elements.Count > before)
                        snapshot.Popups.Add(new MarkRect((int)r.X, (int)r.Y,
                            (int)r.Width, (int)r.Height));
                }
                catch { /* popup closed mid-scan */ }
            }
        }
        catch { }
        Collect(window, elements, snapshot, elements.Count + maxElements,
            budgetMs, false, includeUnnamed: true);
        return snapshot;
    }

    private static void Collect(AutomationElement window,
        List<UiaElement> elements, UiaSnapshot snapshot, int maxElements,
        int budgetMs = 800, bool breadthFirst = false,
        bool includeUnnamed = false, bool popup = false)
    {
        // Control-view walker with a hard deadline instead of one
        // uninterruptible FindAll(Descendants): every node checks the
        // clock, so a pathological tree costs ~budgetMs, not seconds.
        // v55 breadthFirst (Blockbench): DFS dives the deep left
        // tree and reaches the right TRANSFORM panel last, past
        // the cap; BFS visits shallow panel containers across
        // the window first, so Size fields land inside the cap.
        var clock = Stopwatch.StartNew();
        var walker = TreeWalker.ControlViewWalker;
        var frontier = new List<AutomationElement>();
        try
        {
            var first = walker.GetFirstChild(window);
            if (first is not null) frontier.Add(first);
        }
        catch { return; }
        var id = elements.Count;
        var unnamed = 0;
        // Unnamed buttons have their own cap (60): they must not push
        // named elements out of the list.
        while (frontier.Count > 0 && elements.Count - unnamed < maxElements)
        {
            if (clock.ElapsedMilliseconds > budgetMs) break;
            var el = breadthFirst ? frontier[0] : frontier[^1];
            frontier.RemoveAt(breadthFirst ? 0 : frontier.Count - 1);
            try
            {
                var sibling = walker.GetNextSibling(el);
                var child = walker.GetFirstChild(el);
                if (breadthFirst)
                {
                    // Sibling (same level) before child (deeper).
                    if (sibling is not null) frontier.Add(sibling);
                    if (child is not null) frontier.Add(child);
                }
                else
                {
                    if (sibling is not null) frontier.Add(sibling);
                    if (child is not null) frontier.Add(child);
                }

                var name = el.Current.Name?.Trim() ?? "";
                var rect = el.Current.BoundingRectangle;
                var role = el.Current.ControlType.ProgrammaticName
                    .Replace("ControlType.", "");
                var value = "";
                try
                {
                    if (el.TryGetCurrentPattern(ValuePattern.Pattern, out var vp))
                        value = ((ValuePattern)vp).Current.Value ?? "";
                }
                catch { }
                // v87: selected state (Paint tool/swatch list
                // items) so a brush change is verified by the
                // selected tool NAME, not by click dispatch.
                var selected = false;
                try
                {
                    if (el.TryGetCurrentPattern(
                            SelectionItemPattern.Pattern, out var sp))
                        selected = ((SelectionItemPattern)sp)
                            .Current.IsSelected;
                }
                catch { }
                // Unnamed elements are noise EXCEPT value-carrying
                // inputs: Blockbench's Size X/Y/Z fields are unnamed
                // Edits (label is separate Text), and dropping them
                // made resize unverifiable (v26).
                if (name.Length == 0 &&
                    !(role is "Edit" or "ComboBox" or "Spinner" &&
                      (value.Length > 0 || el.Current.HasKeyboardFocus)))
                {
                    if (!includeUnnamed || unnamed >= 60 || rect.IsEmpty ||
                        !Marks.KeepUnnamed(role, rect.Width, rect.Height) ||
                        el.Current.IsOffscreen)
                        continue;
                    unnamed++;
                }
                // Named but empty/offscreen rect: scrollable submenu items
                // below the fold. Keep them (coords 0) so label matching
                // and pattern activation still work; callers must not
                // mouse-click a 0-size element.
                if (rect.IsEmpty || rect.Width <= 0 || rect.Height <= 0)
                    rect = new System.Windows.Rect(0, 0, 0, 0);
                var element = new UiaElement(
                    ++id, name, role,
                    (int)rect.X, (int)rect.Y, (int)rect.Width, (int)rect.Height,
                    el.Current.IsEnabled, el.Current.HasKeyboardFocus, value,
                    selected, popup);
                elements.Add(element);
                snapshot.AddHandle(id, el);
            }
            catch { /* element vanished mid-scan: skip */ }
        }
    }

    /// <summary>How the last AppendDesktopIcons read its icons:
    /// "listview" | "filesystem" | "none". For callers that only take
    /// the count back (DeepAgent's desktop_icons= frame line) but still
    /// want the method in the log without a signature change.</summary>
    public static string LastDesktopIconsMethod { get; private set; } = "none";
    public static string LastDesktopIconsDetail { get; private set; } = "";

    /// <summary>Result of AppendDesktopIconsDetailed: Added is what
    /// landed in the snapshot (after dedupe), Found is what the source
    /// reported, Method/Detail say where they came from.</summary>
    public sealed record DesktopIconsAppendResult(
        int Added, int Found, string Method, string Detail);

    /// <summary>Desktop icons (name + bounds) appended to an existing
    /// snapshot with continuing ids, so the deep model can act on an
    /// icon by element_id/label instead of recognizing it from pixels
    /// alone — icon labels are the first thing JPEG downscaling
    /// destroys. Source is DesktopIcons: the shell SysListView32 read
    /// cross-process (real coords), falling back to Desktop + Public
    /// Desktop filenames (zero-size bounds, Value marks the source).
    /// The old UIA walk of that ListView returned 0 every frame.
    /// No live AutomationElement handle is attached (the ListView read
    /// has none): activation is a mouse click at the cell centre,
    /// which grounding derives from X/Y/Width/Height. Returns how many
    /// were added; duplicates of names already in the snapshot are
    /// skipped. Pass log to get the desktop_icons method/count line.</summary>
    public static int AppendDesktopIcons(UiaSnapshot snapshot,
        int maxIcons = 80, StageLog? log = null) =>
        AppendDesktopIconsDetailed(snapshot, maxIcons, log).Added;

    public static DesktopIconsAppendResult AppendDesktopIconsDetailed(
        UiaSnapshot snapshot, int maxIcons = 80, StageLog? log = null)
    {
        if (snapshot.Elements is not List<UiaElement> elements)
        {
            LastDesktopIconsMethod = "none";
            LastDesktopIconsDetail = "snapshot_not_mutable";
            log?.Line("desktop_icons",
                "method=none count=0 found=0 detail=snapshot_not_mutable");
            return new DesktopIconsAppendResult(
                0, 0, "none", "snapshot_not_mutable");
        }
        DesktopIconsResult result;
        try { result = DesktopIcons.Read(maxIcons); }
        catch (Exception ex)
        {
            // DesktopIcons.Read already swallows its own failures;
            // this is belt-and-braces so a frame never dies on icons.
            result = new DesktopIconsResult("none",
                Array.Empty<DesktopIcon>(),
                $"exception_{ex.GetType().Name}");
        }
        var known = new HashSet<string>(
            elements.Select(e => FastCommands.Normalize(e.Name)));
        var id = elements.Count == 0 ? 0 : elements.Max(e => e.Id);
        var added = 0;
        foreach (var icon in result.Icons)
        {
            if (icon.Name.Length == 0) continue;
            if (!known.Add(FastCommands.Normalize(icon.Name))) continue;
            elements.Add(new UiaElement(
                ++id, icon.Name, "DesktopIcon",
                icon.X, icon.Y, icon.Width, icon.Height,
                Enabled: true, Focused: false,
                // Mark coord-less fallback icons in the element list
                // the model reads, so it names the file instead of
                // trying to click x=0 y=0.
                Value: icon.Source == "filesystem"
                    ? "source=filesystem no_coords" : ""));
            added++;
        }
        LastDesktopIconsMethod = result.Method;
        LastDesktopIconsDetail = result.Detail;
        log?.Line("desktop_icons",
            $"method={result.Method} count={added} " +
            $"found={result.Icons.Count} detail={result.Detail}");
        return new DesktopIconsAppendResult(
            added, result.Icons.Count, result.Method, result.Detail);
    }

    public static IReadOnlyList<UiaElement> ReadForeground(int maxElements = 120) =>
        ReadSnapshot(maxElements).Elements;

    /// <summary>Element list for the deep model. x/y are the element
    /// CENTRE in 0-1000 screenshot coordinates (the click point
    /// grounding derives from the rect), not the rect top-left:
    /// printing the top-left invited corner clicks that land on the
    /// neighbouring desktop icon.</summary>
    public static string Format(IReadOnlyList<UiaElement> elements, int screenW, int screenH) =>
        string.Join('\n', elements.Select(e =>
            $"@{e.Id} {e.Role} \"{e.Name}\"" +
            (e.Value.Length > 0 ? $" value=\"{e.Value}\"" : "") +
            $" x={(e.X + e.Width / 2) * 1000 / Math.Max(1, screenW)}" +
            $" y={(e.Y + e.Height / 2) * 1000 / Math.Max(1, screenH)}" +
            (e.Enabled ? "" : " disabled") + (e.Focused ? " focused" : "") +
            (e.Selected ? " selected" : "") +
            // Scrolled-out Electron content keeps real bounds
            // below the window (place_cube y=1943 on 768px):
            // mark it so the model never picks that element_id.
            ((e.Width > 0 && e.Height > 0 &&
              (e.X + e.Width / 2 < 0 || e.X + e.Width / 2 >= screenW ||
               e.Y + e.Height / 2 < 0 || e.Y + e.Height / 2 >= screenH))
                ? " offscreen" : "")));
}
