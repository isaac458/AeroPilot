namespace AeroPilot.Core;

/// <summary>Keyboard shortcuts the voice model may press with press_keys
/// instead of hunting for buttons. Kept short: it costs quota.</summary>
public static class Shortcuts
{
    public const string Guide =
        "Prefer a keyboard shortcut over clicking when one fits. " +
        "Windows: win+e Explorer, win+i Settings, win+d desktop, alt+tab previous app, " +
        "win+up maximize, win+down minimize. " +
        "Browser: ctrl+t new tab, ctrl+w close tab, ctrl+l address bar, f5 refresh, " +
        "alt+left back, ctrl+j downloads. " +
        "Explorer: alt+up parent folder, ctrl+shift+n new folder, f2 rename selected. " +
        "Office: ctrl+z undo, ctrl+y redo, ctrl+b bold, ctrl+i italic, ctrl+u underline, " +
        "ctrl+c copy, ctrl+v paste, ctrl+f find. PowerPoint: ctrl+m new slide, f5 present. " +
        "Never use shortcuts to save (use save_file) or to size/colour text (use format_text).";

    /// <summary>Extra keys for the app in front, sent once per app with a
    /// tool result so unused tables cost no quota. Null = none.</summary>
    public static (string App, string Keys)? ForApp(string? process, string? title)
    {
        bool Has(string word) =>
            (process ?? "").Contains(word, StringComparison.OrdinalIgnoreCase) ||
            (title ?? "").Contains(word, StringComparison.OrdinalIgnoreCase);
        // Titles first: Photoshop and Blockbench also run inside a browser.
        if (Has("photoshop"))
            return ("Photoshop", "v move, m marquee, l lasso, w quick select, b brush, e eraser, " +
                "g fill/gradient, i eyedropper, s clone, j heal, x swap colours, ctrl+z undo, " +
                "ctrl+d deselect, ctrl+j duplicate layer, ctrl+e merge down, ctrl+g group, ctrl+0 fit");
        if (Has("blockbench"))
            return ("Blockbench", "z view mode, ctrl+b sidebars, ctrl+p screenshot, ctrl+z undo, space swap tool");
        if (Has("capcut"))
            return ("CapCut", "space play/pause, ctrl+b split at playhead, ctrl+z undo, " +
                "ctrl+shift+z redo, ctrl+c copy, ctrl+v paste, home start, end end");
        if (Has("mspaint") || Has("paintstudio"))
            return ("Paint", "ctrl+z undo, ctrl+y redo, ctrl+w resize, ctrl+e properties, " +
                "ctrl+g gridlines, ctrl+r ruler, ctrl+n new");
        if (Has("chrome") || Has("msedge"))
            return ("Browser", "ctrl+shift+t reopen tab, ctrl+tab next tab, ctrl+shift+tab previous tab, " +
                "ctrl+1 to ctrl+8 tab by number, ctrl+9 last tab, ctrl+shift+n private window, esc stop loading");
        return null;
    }
}
