namespace AeroPilot.Core;

/// <summary>v77 general app knowledge: tools are DISCOVERED from
/// the live UIA tree of whatever app is foreground (Word ribbon,
/// Excel, Paint brushes, Blockbench panels, or an app never seen
/// before), cached per app, and fed to the deep prompt as a
/// catalog. Nothing here is a hardcoded Word/Excel/Paint list:
/// the catalog is exactly the buttons/menus/tabs/fields the app
/// itself exposes right now, with roles and bounds, so the model
/// clicks by exact tool name instead of guessing coordinates,
/// and an unknown app is learned by safe read-only exploration
/// (open menus/tabs, enumerate, Escape) before acting.</summary>
public sealed record UiTool(string Name, string Role, string Value,
    int Id, int X, int Y, int Width, int Height, bool Enabled)
{
    public bool HasBounds => Width > 0 && Height > 0;
    public int CenterX => X + Width / 2;
    public int CenterY => Y + Height / 2;
    public string Key => FastCommands.Normalize(Name) + "|" +
        Role.ToLowerInvariant();
    /// <summary>Never auto-explored / never clicked blind: these
    /// mutate or destroy. Exploration is read-only.</summary>
    public bool IsDangerous => AppKnowledge.IsDangerousName(Name);
    public bool IsExplorable => Enabled && HasBounds &&
        !IsDangerous && !AppKnowledge.IsWindowChromeName(Name) &&
        AppKnowledge.IsExplorableRole(Role);
}

public sealed class AppToolRegistry
{
    private readonly Dictionary<string, Dictionary<string, UiTool>>
        _byApp = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _explored =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    public static string AppKey(string processOrTitle)
    {
        var n = FastCommands.Normalize(processOrTitle ?? "");
        // Title carries document names; keep the app-ish tail.
        var dash = n.LastIndexOf(" - ", StringComparison.Ordinal);
        if (dash >= 0 && dash + 3 < n.Length) n = n[(dash + 3)..];
        return n.Length == 0 ? "unknown" : n;
    }

    /// <summary>Merge one live snapshot into the app's catalog.
    /// Returns how many NEW tools were learned.</summary>
    public int Observe(string app, IEnumerable<BbElement> elements)
    {
        var key = AppKey(app);
        lock (_gate)
        {
            if (!_byApp.TryGetValue(key, out var tools))
                _byApp[key] = tools = new(StringComparer.OrdinalIgnoreCase);
            var learned = 0;
            foreach (var e in elements)
            {
                if (!AppKnowledge.IsTool(e)) continue;
                var tool = new UiTool(e.Name.Trim(), e.Role,
                    e.Value ?? "", e.Id, e.X, e.Y, e.Width,
                    e.Height, e.Enabled);
                if (!tools.ContainsKey(tool.Key)) learned++;
                tools[tool.Key] = tool;
            }
            return learned;
        }
    }

    public IReadOnlyList<UiTool> Tools(string app)
    {
        lock (_gate)
            return _byApp.TryGetValue(AppKey(app), out var tools)
                ? tools.Values.OrderBy(t => t.Y).ThenBy(t => t.X)
                    .ToList()
                : Array.Empty<UiTool>();
    }

    public int Count(string app) => Tools(app).Count;

    /// <summary>Exact-name tool lookup (normalized). Ambiguous
    /// exact matches return null — never guess which one.</summary>
    public UiTool? FindExact(string app, string name)
    {
        var wanted = FastCommands.Normalize(name);
        var hits = Tools(app).Where(t => t.Enabled &&
            FastCommands.Normalize(t.Name) == wanted).ToList();
        return hits.Count == 1 ? hits[0] : null;
    }

    /// <summary>Alternative tools for a failed one: same shared
    /// token, different exact name, safe first. The retry path
    /// when a tool click has no verified effect.</summary>
    public IReadOnlyList<UiTool> Alternatives(string app,
        string failedName, int max = 4)
    {
        var tokens = FastCommands.Normalize(failedName)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length >= 3).ToHashSet();
        return Tools(app)
            .Where(t => t.Enabled && !t.IsDangerous &&
                FastCommands.Normalize(t.Name) !=
                    FastCommands.Normalize(failedName) &&
                FastCommands.Normalize(t.Name).Split(' ')
                    .Any(tokens.Contains))
            .Take(max).ToList();
    }

    public bool MarkExplored(string app, UiTool tool)
    {
        lock (_gate)
        {
            var key = AppKey(app);
            if (!_explored.TryGetValue(key, out var set))
                _explored[key] = set = new(StringComparer.OrdinalIgnoreCase);
            return set.Add(tool.Key);
        }
    }

    public bool WasExplored(string app, UiTool tool)
    {
        lock (_gate)
            return _explored.TryGetValue(AppKey(app), out var set) &&
                set.Contains(tool.Key);
    }

    /// <summary>Next safe exploration targets: menus/tabs not yet
    /// opened, dangerous names excluded by construction.</summary>
    public IReadOnlyList<UiTool> ExplorationTargets(string app,
        int max = 3) => Tools(app)
        .Where(t => t.IsExplorable && !WasExplored(app, t))
        .Take(max).ToList();

    /// <summary>Prompt catalog: tools relevant to the request
    /// first (token overlap), then menus/tabs, capped. Exact
    /// names + roles + centres so clicks use label/element_id.</summary>
    public string PromptCatalog(string app, string request,
        int max = 60)
    {
        var tools = Tools(app);
        if (tools.Count == 0) return "";
        var tokens = FastCommands.Normalize(request)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length >= 3).ToHashSet();
        int Score(UiTool t)
        {
            var name = FastCommands.Normalize(t.Name);
            var score = name.Split(' ').Count(tokens.Contains) * 10;
            if (AppKnowledge.IsExplorableRole(t.Role)) score += 3;
            if (t.IsDangerous) score -= 5;
            return score;
        }
        var picked = tools.Where(t => t.Enabled)
            .OrderByDescending(Score).ThenBy(t => t.Y)
            .Take(max).ToList();
        // Names and roles only. Ids are renumbered on every snapshot and
        // these bounds are screen pixels (the model speaks 0-1000), so
        // a remembered id or position would point at something else.
        return "APP TOOL CATALOG (names seen earlier in this app; some " +
            "may be hidden now. Take element_id and position ONLY from " +
            "the current UIA list. If a tool is not in that list, open " +
            "its menu/tab first, then use the newly listed entry): " +
            string.Join("; ", picked.Select(t =>
                $"\"{t.Name}\"[{t.Role}]")) + ". ";
    }
}

public static class AppKnowledge
{
    private static readonly string[] ToolRoles =
    {
        "button", "splitbutton", "menuitem", "tabitem", "tab",
        "listitem", "checkbox", "radiobutton", "combobox",
        "edit", "slider", "hyperlink", "treeitem",
    };
    private static readonly string[] ExplorableRoles =
        { "menuitem", "tabitem", "tab" };
    private static readonly string[] DangerousWords =
    {
        "delete", "remove", "discard", "send", "pay", "purchase",
        "حذف", "احذف", "إرسال", "ارسال", "دفع", "شراء",
        "don't save", "dont save", "عدم الحفظ", "تجاهل",
    };

    public static bool IsTool(BbElement e) =>
        e.Name.Trim().Length >= 2 && e.Width > 0 && e.Height > 0 &&
        ToolRoles.Contains(e.Role.ToLowerInvariant()
            .Replace(" ", "").Replace("_", ""));

    public static bool IsExplorableRole(string role) =>
        ExplorableRoles.Contains(role.ToLowerInvariant()
            .Replace(" ", "").Replace("_", ""));

    /// <summary>v81: window-chrome menus are never exploration
    /// targets — Paint's "System"/«النظام» menu triggered the
    /// save dialog. Exact names only, so an app's real
    /// "System Settings" tab stays explorable.</summary>
    public static bool IsWindowChromeName(string name)
    {
        var n = FastCommands.Normalize(name).Trim('‏', '‎', ' ');
        return n is "system" or "window" or "النظام" or "نافذة" ||
            n.StartsWith("system menu", StringComparison.Ordinal) ||
            n.StartsWith("window menu", StringComparison.Ordinal);
    }

    public static bool IsDangerousName(string name)
    {
        var n = FastCommands.Normalize(name);
        return DangerousWords.Any(w =>
            n.Contains(FastCommands.Normalize(w)));
    }

    /// <summary>Effect verification after a tool use: title,
    /// label set, or a field value must observably change.
    /// No change = the tool did not land; retry an alternative
    /// instead of repeating the same click.</summary>
    public static (bool Verified, string Evidence) VerifyEffect(
        string titleBefore, IEnumerable<BbElement> before,
        string titleAfter, IEnumerable<BbElement> after)
    {
        if (!string.Equals(titleBefore, titleAfter,
                StringComparison.OrdinalIgnoreCase))
            return (true, "title_changed");
        var b = before.Select(e => e.Name).Where(n => n.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var a = after.Select(e => e.Name).Where(n => n.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var gained = a.Except(b, StringComparer.OrdinalIgnoreCase)
            .Take(3).ToList();
        if (gained.Count > 0)
            return (true, "appeared:" + string.Join(",", gained));
        var bv = before.Where(e => e.Value.Length > 0)
            .Select(e => e.Name + "=" + e.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var av = after.Where(e => e.Value.Length > 0)
            .Select(e => e.Name + "=" + e.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!bv.SetEquals(av)) return (true, "value_changed");
        return (false, "no_observable_effect");
    }

    /// <summary>Clean-canvas decision (Isaac: old drawing stayed
    /// under the new one). A new drawing starts on a NEW canvas:
    /// Ctrl+N, and if the app asks about unsaved work, the
    /// discard choice is taken ONLY because the user asked for
    /// a new drawing — never for an edit of the current one.</summary>
    /// <summary>v89: an EDIT of the current drawing («غيّر لون
    /// الجسم», «بدّل القلم ولون الرأس») must NEVER clean the
    /// canvas — even when it also contains a draw word
    /// («عدل الرسمة وارسم جناح»). Edit verb wins, always.</summary>
    public static bool IsEditRequest(string request)
    {
        var n = FastCommands.Normalize(request);
        return new[] { "عدل", "عدّل", "غيّر", "غير", "بدل",
                "بدّل", "لون", "استعمل", "استخدم", "edit",
                "change", "modify", "recolor", "recolour",
                "switch", "احذف", "امسح", "شيل", "ازل", "أزل",
                "الممحاة", "delete", "erase", "remove",
                "eraser" }.Any(w =>
            n.Contains(FastCommands.Normalize(w)));
    }

    public static bool WantsCleanCanvas(string request)
    {
        if (IsEditRequest(request)) return false;
        var n = FastCommands.Normalize(request);
        return new[] { "ارسم", "رسم", "draw", "dessine",
            "dibuja" }.Any(w =>
            n.Contains(FastCommands.Normalize(w)));
    }

    /// <summary>v89: model actions that would reset the canvas
    /// (Ctrl+N, menu New/جديد, discard dialog) — stripped from
    /// any batch while the request is an edit, so a model
    /// fallback can never wipe the drawing being edited.</summary>
    public static bool IsCanvasResetAction(string kind,
        string text, string label)
    {
        var k = kind.Trim().ToLowerInvariant();
        var t = FastCommands.Normalize(text + " " + label);
        if (k == "press" && (t.Contains("ctrl+n") ||
                t.Contains("ctrl + n")))
            return true;
        if (k is "click" or "press")
            return t.Contains(FastCommands.Normalize("جديد")) ||
                t.Contains("new drawing") ||
                t.Contains("don't save") ||
                t.Contains("dont save") ||
                t.Contains(FastCommands.Normalize("عدم الحفظ"));
        return false;
    }

    /// <summary>v82: a new drawing whose canvas is not yet
    /// verified blank. While pending, code cleans deterministically
    /// before the first model round and no model drag may execute
    /// (v81: model roof drag landed on the old picture).</summary>
    public static bool CleanCanvasPending(string request,
        bool cleanDone) =>
        WantsCleanCanvas(request) && !cleanDone;

    public static bool ModelActionAllowedBeforeClean(
        string request, bool cleanDone, string kind) =>
        !CleanCanvasPending(request, cleanDone) ||
        !string.Equals(kind.Trim(), "drag",
            StringComparison.OrdinalIgnoreCase);

    public static UiTool? FindDiscardChoice(
        IEnumerable<BbElement> elements) => elements
        .Where(e => e.Enabled && e.Width > 0)
        .Select(e => new UiTool(e.Name, e.Role, e.Value, e.Id,
            e.X, e.Y, e.Width, e.Height, e.Enabled))
        .FirstOrDefault(t =>
        {
            var n = FastCommands.Normalize(t.Name);
            return n.Contains("don't save") ||
                n.Contains("dont save") ||
                n.Contains("do not save") ||
                n.Contains("discard") ||
                n.Contains(FastCommands.Normalize("عدم الحفظ")) ||
                n.Contains(FastCommands.Normalize("لا تحفظ")) ||
                n.Contains(FastCommands.Normalize("بدون حفظ")) ||
                n.Contains(FastCommands.Normalize("تجاهل"));
        });

    /// <summary>v78: app the request targets, so exploration
    /// never runs in whatever happened to be foreground
    /// (VS Code) before Paint was opened. Parses the open
    /// clause; "" when no app is named.</summary>
    public static string TargetApp(string request)
    {
        var tokens = FastCommands.Normalize(request)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var openers = new[] { "افتح", "افتحلي", "شغل", "open",
            "launch", "ouvre", "lance", "abre" }
            .Select(FastCommands.Normalize).ToHashSet();
        var stops = new[] { "ثم", "و", "and", "then", "بعدين",
            "وارسم", "وصمم", "وسوي", "واكتب", "وابحث", "واضغط",
            "وغير", "وعدل", "draw", "design", "write", "search" }
            .Select(FastCommands.Normalize).ToHashSet();
        for (var i = 0; i < tokens.Length; i++)
        {
            if (!openers.Contains(tokens[i])) continue;
            var name = new List<string>();
            for (var j = i + 1; j < tokens.Length &&
                 name.Count < 3; j++)
            {
                var tok = tokens[j];
                if (stops.Contains(tok) ||
                    (name.Count > 0 && tok.Length > 2 &&
                     tok[0] == 'و' && stops.Contains("و" + tok[1..])))
                    break;
                if (tok is "مجلد" or "ملف" or "تبويب" or
                    "folder" or "file" or "tab") return "";
                name.Add(tok);
            }
            return string.Join(' ', name);
        }
        return "";
    }

    public static bool IsForegroundTarget(string target,
        string? title, string? process) =>
        target.Length == 0 ||
        AppTitleMatch.Matches(title, target, target) ||
        AppTitleMatch.ProcessMatches(process, target, target);

    private static UiTool? FindChoice(
        IEnumerable<BbElement> elements, string[] names) =>
        elements.Where(e => e.Enabled && e.Width > 0)
        .Select(e => new UiTool(e.Name, e.Role, e.Value, e.Id,
            e.X, e.Y, e.Width, e.Height, e.Enabled))
        .FirstOrDefault(t => names.Any(n =>
            FastCommands.Normalize(t.Name) ==
            FastCommands.Normalize(n) ||
            FastCommands.Normalize(t.Name).StartsWith(
                FastCommands.Normalize(n) + " ",
                StringComparison.Ordinal)));

    /// <summary>v83: Paint 3D «قائمة» sits top-right; the
    /// left «توسيع القائمة» only expands the tools panel and
    /// is never the file menu. Prefer the rightmost exact
    /// قائمة/Menu, then File/ملف (classic Paint).</summary>
    public static UiTool? FindMenuButton(
        IEnumerable<BbElement> elements)
    {
        var list = elements.ToList();
        foreach (var names in new[] {
                     new[] { "قائمة", "القائمة", "Menu" },
                     new[] { "File", "ملف" } })
        {
            var hits = list
                .Where(e => e.Enabled && e.Width > 0 && names.Any(n =>
                    FastCommands.Normalize(e.Name) ==
                    FastCommands.Normalize(n)))
                .OrderByDescending(e => e.X).ToList();
            if (hits.Count > 0)
            {
                var e = hits[0];
                return new UiTool(e.Name, e.Role, e.Value, e.Id,
                    e.X, e.Y, e.Width, e.Height, e.Enabled);
            }
        }
        return null;
    }

    /// <summary>v83: geometry fallback when UIA has no named
    /// menu element (live menu=none): Paint 3D «قائمة» icon
    /// is at the top-right corner of the title bar.</summary>
    public static (int X, int Y) PaintMenuPoint(
        int screenWidth, int screenHeight) =>
        (Math.Max(0, screenWidth - 36), 42);

    /// <summary>v83: safe title-bar point to click for keyboard
    /// focus before Ctrl+N — centre of the title bar, away
    /// from window buttons and the menu icon. Live v82:
    /// Paint was foreground but Ctrl+N produced no dialog
    /// and the ratio never moved (focus elsewhere).</summary>
    public static (int X, int Y) PaintTitleBarPoint(
        int screenWidth, int screenHeight) =>
        (screenWidth / 2, 16);

    /// <summary>New-drawing entry inside that menu. Exact-ish:
    /// "New" / «جديد» / "New drawing", never "New window"
    /// neighbours picked by substring.</summary>
    public static UiTool? FindNewChoice(
        IEnumerable<BbElement> elements) => elements
        .Where(e => e.Enabled && e.Width > 0)
        .Select(e => new UiTool(e.Name, e.Role, e.Value, e.Id,
            e.X, e.Y, e.Width, e.Height, e.Enabled))
        .FirstOrDefault(t =>
        {
            var n = FastCommands.Normalize(t.Name);
            return n is "new" or "جديد" or "new drawing" or
                "رسم جديد" or "لوحة جديدة" or "new canvas" ||
                n.StartsWith("new ", StringComparison.Ordinal) &&
                !n.Contains("window") && !n.Contains("tab");
        });
}
