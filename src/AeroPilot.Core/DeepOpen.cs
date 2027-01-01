namespace AeroPilot.Core;

/// <summary>
/// Deep-lane app opening policy (pure, tested). The incident this
/// prevents: the deep model double-clicked the "Blockbench" desktop
/// icon at a rect that actually landed on the "love" folder, Explorer
/// opened instead, and the model repeated the same double-click.
/// Launching an app must therefore never depend on icon pixels when
/// the name resolves to a real app (alias / Start Menu / desktop
/// shortcut / registry / PATH — the AppResolver sources): the click
/// is redirected to open_app resolution, the foreground window title
/// is verified against the expected app, and a mismatch stops the
/// task instead of repeating the double-click. A name that does NOT
/// resolve (a folder like "love", a file, an in-app button) keeps
/// the ordinary click/double path.
/// </summary>
public static class DeepOpenPolicy
{
    // Labels that are UI verbs, never app names. A click on "Save"
    // inside Blockbench (app=Blockbench) must not become "open Save".
    private static readonly HashSet<string> GenericLabels = new(
        new[]
        {
            "save", "open", "new", "create", "delete", "close", "cancel",
            "ok", "yes", "no", "back", "next", "finish", "apply",
            "search", "home", "menu", "file", "edit", "view", "help",
            "login", "sign in", "sign up", "download", "upload",
            "حفظ", "احفظ", "فتح", "افتح", "جديد", "حذف", "اغلاق",
            "إغلاق", "موافق", "الغاء", "إلغاء", "بحث", "ابحث",
            "رجوع", "التالي", "نعم", "لا",
        }.Select(FastCommands.Normalize));

    /// <summary>Icon label -> app name: quotes dropped, a trailing
    /// .lnk/.exe/.url and a " - Shortcut" suffix stripped, whitespace
    /// collapsed. "Blockbench.lnk" and "Blockbench - Shortcut" both
    /// name the app Blockbench.</summary>
    public static string CleanAppName(string? name)
    {
        var clean = string.Join(' ',
            (name ?? "").Trim().Trim('"', '\'')
                .Split(new[] { ' ', '\t', '\r', '\n' },
                    StringSplitOptions.RemoveEmptyEntries));
        foreach (var suffix in new[]
                 { " - shortcut", " shortcut", " - اختصار" })
            if (clean.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                clean = clean[..^suffix.Length].TrimEnd();
        foreach (var ext in new[] { ".lnk", ".exe", ".url" })
            if (clean.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                clean = clean[..^ext.Length].TrimEnd();
        return clean;
    }

    /// <summary>The app a click/double action is trying to launch, or
    /// null when it is not an app-launch shape at all (right-click,
    /// destructive/send effect, generic UI verb, no name anywhere).
    /// The label wins over the app field: app= is context ("click
    /// Create New in Blockbench"), the label is the target. The app
    /// field is the candidate only when there is no label.</summary>
    public static string? CandidateAppName(DesktopAction action,
        string? elementName = null)
    {
        var kind = action.Kind.Trim().ToLowerInvariant();
        if (kind is not ("click" or "double")) return null;
        if (action.Effect.Trim().ToLowerInvariant() is
            "destructive" or "delete" or "send") return null;
        var label = CleanAppName(action.Label);
        if (label.Length == 0) label = CleanAppName(elementName);
        if (label.Length == 0) label = CleanAppName(action.App);
        if (label.Length == 0) return null;
        if (GenericLabels.Contains(FastCommands.Normalize(label)))
            return null;
        // A remaining file extension ("model.bbmodel", "notes.txt")
        // means a file/folder item: double-clicking it should open
        // the file, not just its app. (.lnk/.exe/.url were already
        // stripped by CleanAppName.)
        var dot = label.LastIndexOf('.');
        if (dot > 0)
        {
            var ext = label[(dot + 1)..];
            if (ext.Length is >= 2 and <= 8 &&
                ext.All(char.IsLetterOrDigit) &&
                ext.Any(char.IsLetter))
                return null;
        }
        return label;
    }

    /// <summary>Whether it is worth asking AppResolver about this
    /// candidate. Resolution itself is the known-app test (see
    /// IsKnownResolution); this gate keeps ordinary in-app clicks
    /// from paying a Start-Menu/registry scan and, more importantly,
    /// from being hijacked: a single click redirects only on a
    /// desktop icon or when the model named the same app in app=,
    /// a double-click also when the desktop is foreground (the label
    /// is then an icon label, not an in-app item).</summary>
    public static bool ShouldAttemptResolve(DesktopAction action,
        string? candidate, string? elementRole,
        bool desktopForeground)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        var kind = action.Kind.Trim().ToLowerInvariant();
        if (kind is not ("click" or "double")) return false;
        if (string.Equals(elementRole, "DesktopIcon",
                StringComparison.OrdinalIgnoreCase)) return true;
        var appMatches = FastCommands.Normalize(
                CleanAppName(action.App)) ==
            FastCommands.Normalize(candidate);
        if (appMatches) return true;
        if (kind == "double" &&
            (desktopForeground || FastCommands.IsKnownApp(candidate)))
            return true;
        return false;
    }

    /// <summary>A resolution counts as a KNOWN app only when a real
    /// source produced the target. AppResolver's last resort
    /// (source=shell, target=the name itself) proves nothing — that
    /// is what a folder named "love" gets — so it must fall through
    /// to the ordinary icon double-click. Ambiguous (target null)
    /// is handled by the caller: stop and ask, never guess, and
    /// never fall back to clicking the icon either.</summary>
    public static bool IsKnownResolution(string? source, string? target) =>
        !string.IsNullOrWhiteSpace(target) &&
        source is "alias" or "start_menu" or "registry" or "path" or "adobe"
            or "office" or "capcut";

    /// <summary>Repeat-suppression key for one app-open attempt:
    /// name-based, not coordinate-based, so re-proposing the same
    /// launch with different x/y/element_id is still the same
    /// attempt and must not run again.</summary>
    public static string AttemptKey(string? name) =>
        FastCommands.Normalize(CleanAppName(name));
}

public enum OpenVerifyStatus { Verified, Mismatch, Unverified, Pending }

/// <summary>Foreground-title verification after an open / redirected
/// icon double-click. Verified only when the FOREGROUND window is
/// the expected app (a matching window elsewhere is Pending: the
/// caller switches to it and re-checks). Before the poll expires
/// everything else is Pending — apps load slowly. At expiry, a
/// different real window in front (Explorer "love" when Blockbench
/// was expected) is a Mismatch, and no window at all (desktop /
/// capsule / empty title) is Unverified. Both stop the task; the
/// launch is never repeated.</summary>
public static class OpenVerify
{
    public static OpenVerifyStatus Classify(string expectedName,
        string? target, string? foregroundTitle,
        bool foregroundIsDesktopOrSelf,
        IEnumerable<string>? windowTitles, bool pollExpired)
    {
        if (AppTitleMatch.Matches(foregroundTitle, expectedName, target))
            return OpenVerifyStatus.Verified;
        if (!pollExpired) return OpenVerifyStatus.Pending;
        if (foregroundIsDesktopOrSelf ||
            string.IsNullOrWhiteSpace(foregroundTitle))
            return OpenVerifyStatus.Unverified;
        return OpenVerifyStatus.Mismatch;
    }

    /// <summary>A matching window exists but is not foreground: the
    /// caller switches to it instead of declaring a mismatch.</summary>
    public static string? MatchingWindow(string expectedName,
        string? target, IEnumerable<string>? windowTitles) =>
        windowTitles?.FirstOrDefault(w =>
            AppTitleMatch.Matches(w, expectedName, target));
}

/// <summary>
/// Desktop-icon cell bounds from the shell ListView (pure geometry,
/// tested). LVM_GETITEMPOSITION and LVM_GETITEMRECT both return
/// CLIENT coordinates of the SysListView32; the screen rect is the
/// client rect plus the ListView client origin on screen
/// (ClientToScreen of 0,0) — added exactly once, here. The icon
/// position (top-left of the icon) must lie inside the bounds rect;
/// a rect that disagrees with the position is a torn/stale
/// cross-process read and is discarded in favour of
/// position+spacing rather than clicked. No rect and no position
/// means zero-size: name-only, never mouse-clicked.
/// </summary>
public static class DesktopIconBounds
{
    public static (int X, int Y, int Width, int Height) Choose(
        (int X, int Y, int Width, int Height)? clientRect,
        (int X, int Y)? clientPosition,
        (int Cx, int Cy) spacing,
        int originX, int originY)
    {
        (int X, int Y, int Width, int Height)? rect =
            clientRect is { Width: > 0 and < 2000,
                            Height: > 0 and < 2000 } r ? r : null;
        (int X, int Y)? pos =
            clientPosition is { } p && Sane(p.X, p.Y) ? p : null;
        if (rect is { } bounds && pos is { } icon &&
            icon.X >= bounds.X - 16 &&
            icon.X <= bounds.X + bounds.Width + 16 &&
            icon.Y >= bounds.Y - 16 &&
            icon.Y <= bounds.Y + bounds.Height + 16 &&
            Sane(bounds.X + originX, bounds.Y + originY))
            return (bounds.X + originX, bounds.Y + originY,
                bounds.Width, bounds.Height);
        if (pos is { } origin &&
            Sane(origin.X + originX, origin.Y + originY))
        {
            var cx = spacing.Cx is > 20 and < 400 ? spacing.Cx : 90;
            var cy = spacing.Cy is > 20 and < 400 ? spacing.Cy : 105;
            return (origin.X + originX, origin.Y + originY, cx, cy);
        }
        if (rect is { } only &&
            Sane(only.X + originX, only.Y + originY))
            return (only.X + originX, only.Y + originY,
                only.Width, only.Height);
        return (0, 0, 0, 0);
    }

    // Broad sanity bound (multi-monitor virtual screens go
    // negative); anything wilder is a torn read, not an icon.
    private static bool Sane(int x, int y) =>
        x is > -10000 and < 30000 && y is > -10000 and < 30000;
}
