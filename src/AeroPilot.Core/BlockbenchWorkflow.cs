namespace AeroPilot.Core;

/// <summary>
/// Deterministic Blockbench rename/resize planning (v29). Until now
/// the policy only VERIFIED in code while the model still drove
/// every click — and the model timed out twice / OCR-clicked
/// Confirm / typed into the canvas. The workflow is mechanical
/// (outliner item → double-click → type → Enter; Size fields →
/// set → read back), so code plans it from the UIA snapshot and
/// the host executes it; the model is fallback only, for when the
/// elements are not in the snapshot (project/cube not created yet,
/// Electron tree shape changed). Pure functions over BbElement so
/// the planning is unit-testable without Windows.
///
/// Snapshot shape audited from UiaTree.Collect: ControlViewWalker,
/// document order, unnamed elements dropped EXCEPT value-carrying
/// Edit/ComboBox/Spinner (the Size inputs), roles are UIA
/// ControlType names (TreeItem/ListItem/Edit/Text/Button/...),
/// Value from ValuePattern. Electron outliner rows surface as
/// ListItem/TreeItem/DataItem; the splash screen's recent-project
/// rows are the same roles, so an editor marker is required before
/// any row is treated as a cube.
/// </summary>
public static class BlockbenchWorkflow
{
    // v55: live snap showed TRANSFORM Size 2,2,2 while the
    // workflow log ended at Position with fields=0. Two
    // truncations stacked: the 400-element snapshot cap (DFS
    // reaches the right panel last) and the right_panel log
    // note cap. Blockbench snapshots now read up to 800
    // elements, breadth-first (shallow panel containers
    // before deep left-tree leaves), with a budget that can
    // actually fill the cap.
    public const int SnapshotMaxElements = 800;
    public const int SnapshotBudgetMs = 1600;
    // v55: scroll loops are capped in TOTAL per workflow
    // attempt, not per call site: v54 scrolled 8x in
    // before_reset, then 8x again in panel_loop, then the
    // panel loop itself ran 8 steps -- ~20 wheel turns that
    // changed nothing. Two transform scrolls + four panel
    // steps (drag/keys/scrollbar/scroll) is the honest cap.
    public const int TransformScrollMaxSteps = 2;
    public const int PanelLoopMaxSteps = 4;

    /// <summary>v57 (verified live): Ctrl+A inside a Size
    /// field does NOT select the field text in Blockbench --
    /// it is the app shortcut that DESELECTS ALL elements
    /// (outliner counter drops to 0/3), so the typed value
    /// goes nowhere and Y never changes (8x2x8). Clicking a
    /// Size field auto-selects its value, so typing replaces
    /// it directly. The fallback clear is Home+Shift+End
    /// (field-local selection) -- never Ctrl+A, and never a
    /// bare Delete (with focus lost, Delete removes the
    /// selected element).</summary>
    public static readonly string[] ResizeTypingClearKeys =
        { "home", "shift+end" };

    /// <summary>v57: the outliner selection counter ("0 / 3")
    /// is the deselection witness: zero selected of N total.
    /// "0 / 0" (empty project) and "1 / 3" are not
    /// deselection. Host re-selects the cube row when this
    /// is true before typing into a Size field.</summary>
    public static bool SelectionDeselected(
        IEnumerable<BbElement> elements)
    {
        foreach (var e in elements)
            foreach (var s in new[] { e.Name, e.Value })
            {
                var m = System.Text.RegularExpressions.Regex
                    .Match(s.Trim(), @"^0\s*/\s*([1-9]\d*)$");
                if (m.Success) return true;
            }
        return false;
    }

    /// <summary>v55: Electron numeric inputs surface two ways:
    /// unnamed Edit with ValuePattern value, OR Group/Text
    /// whose NAME is the number ("2") with empty Value (live
    /// device UIA: group '2' x3 beside Size). Effective
    /// numeric value accepts both; a pure-number name on a
    /// wide/tall container is not a field.</summary>
    public static double? NumericValue(BbElement e)
    {
        if (double.TryParse(e.Value.Trim(),
                System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture,
                out var v))
            return v;
        if (e.Role is "Group" or "Text" or "Edit" &&
            e.HasBounds && e.Width <= 140 && e.Height <= 48 &&
            double.TryParse(e.Name.Trim(),
                System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture,
                out var n))
            return n;
        return null;
    }

    public static bool IsNumericField(BbElement e) =>
        e.Enabled &&
        FastCommands.Normalize(e.Name) != "diameter" &&
        (e.Role is "Edit" or "Spinner" or "ComboBox" ||
         // Name-carried numbers only as small field-sized
         // boxes; labels/containers never qualify.
         (e.Role is "Group" or "Text" && e.HasBounds &&
          e.Width <= 140 && e.Height <= 48)) &&
        NumericValue(e) is not null;
    // Chrome that must never be mistaken for an outliner element:
    // menus, tabs, splash cards, dialog buttons, panel headers.
    private static readonly string[] ChromeNames =
    {
        "file", "edit", "view", "tools", "help", "outliner", "uv",
        "texture", "textures", "animate", "paint", "model", "home",
        "recent", "search", "confirm", "cancel", "generic model",
        "create new model", "new tab", "add cube", "add mesh",
        "add group", "add_2", "add cuboid", "cuboid", "size", "position", "rotation",
        "origin", "pivot", "name", "project", "format", "settings",
        "blockbench", "cube uv", "group uv",
    };

    private static bool IsChrome(string name)
    {
        var n = FastCommands.Normalize(name);
        if (n.Length == 0) return true;
        if (ChromeNames.Any(c => FastCommands.Normalize(c) == n))
            return true;
        // Mode tabs (Edit/Paint/Animate, icon+label forms) are
        // chrome, never the cube (v33: Paint tab selected as
        // the outliner row, then no Size fields exist).
        if (IsModeTabName(name)) return true;
        // Glyph-only names ("\uF1FC" with no label) are icon
        // chrome; a cube row always carries a readable name.
        if (NameTokens(name).Length == 0) return true;
        // v32 log: the workflow picked a ListItem
        // "list_armature_bones" @1202,1007 — offscreen, in the
        // right panel, and ranked as an element row because
        // "bone" is an element word. Armature/tool panel rows are
        // never the cube, whatever else their concatenated
        // icon+label name contains.
        if (n.Contains("armature") ||
            IsForbiddenPanelName(name) ||
            n.Split(' ').Any(t => t is "tools" or "sessions" or
                "resources"))
            return true;
        // Icon-font ligature names from the log (arrow_forward,
        // chevron_right, fiber_manual_record, content_cut...).
        // Electron concatenates icon + label with spaces, so an
        // underscore token anywhere marks chrome, not just a
        // single-token name.
        if (n.Split(' ').Any(t => t.Contains('_'))) return true;
        return false;
    }

    /// <summary>True when the snapshot looks like the Blockbench
    /// editor (a project is open), not the splash/home screen whose
    /// recent-project rows would otherwise be double-clicked as if
    /// they were cubes.</summary>
    public static bool EditorOpen(IReadOnlyList<BbElement> elements) =>
        elements.Any(e =>
        {
            var n = FastCommands.Normalize(e.Name);
            return n is "outliner" or "uv" or "size" ||
                   n.Contains("add cube") || n == "add_2";
        });

    /// <summary>Exact Add Cube control (v35): "add_2" icon or
    /// "Add Cube" label (or icon+label), enabled + on-screen.
    /// Exact only — "Add Mesh"/"Add Group"/place_cube are other
    /// actions and must never be clicked as Add Cube.</summary>
    public static BbElement? FindAddCubeButton(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0) =>
        elements.Where(e => e.Enabled &&
                IsOnScreen(e, screenWidth, screenHeight) &&
                e.Role is not ("Document" or "Edit" or "ComboBox") &&
                IsAddCubeName(e.Name))
            .OrderBy(e => e.Role == "Button" ? 0 :
                e.Role is "Text" or "Group" ? 1 : 2)
            .ThenBy(e => e.Y).ThenBy(e => e.X)
            .FirstOrDefault();

    /// <summary>Exact Confirm button of the Add Cube dialog
    /// (v35): exact name, Button preferred, enabled + on-screen.
    /// OCR Confirm clicks were a v26 failure; this is UIA only.</summary>
    public static BbElement? FindConfirmButton(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0) =>
        elements.Where(e => e.Enabled &&
                IsOnScreen(e, screenWidth, screenHeight) &&
                e.Role is "Button" or "Text" or "Group" &&
                FastCommands.Normalize(e.Name) == "confirm")
            .OrderBy(e => e.Role == "Button" ? 0 : 1)
            .ThenBy(e => e.Y).ThenBy(e => e.X)
            .FirstOrDefault();

    /// <summary>v42: exact Cancel button (Add Mesh dialog).</summary>
    public static BbElement? FindCancelButton(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0) =>
        elements.Where(e => e.Enabled &&
                IsOnScreen(e, screenWidth, screenHeight) &&
                e.Role is "Button" or "Text" or "Group" &&
                FastCommands.Normalize(e.Name) == "cancel")
            .OrderBy(e => e.Role == "Button" ? 0 : 1)
            .ThenBy(e => e.Y).ThenBy(e => e.X)
            .FirstOrDefault();

    /// <summary>v42 root cause: a Mesh element has NO Size
    /// fields in ELEMENT (only Shading/Render Order), however
    /// long the panel is scrolled/dragged. Only a Cube/Cuboid
    /// element exposes Size X/Y/Z. The outliner "+" (add_2)
    /// creates a Mesh (Add Mesh dialog, Shape/Diameter/Height),
    /// so the cube must come from the dropdown beside "+":
    /// Add Cube / Cuboid menu item, exact name only.</summary>
    public static bool IsMeshRow(BbElement e) =>
        NameTokens(e.Name).Contains("mesh");

    public static bool IsCuboidRow(BbElement e,
        string targetName = "")
    {
        var tokens = NameTokens(e.Name);
        if (tokens.Contains("cube") || tokens.Contains("cuboid"))
            return true;
        // A renamed cube row carries only the target name; a
        // mesh row always says mesh, so exact-target non-mesh
        // rows count as the cuboid already present.
        return !tokens.Contains("mesh") &&
            targetName.Length > 0 &&
            HasExactToken(e.Name, targetName);
    }

    /// <summary>The Cube/Cuboid outliner row to select/rename/
    /// resize, never a mesh row when a cuboid exists.</summary>
    public static BbElement? FindCuboidRow(
        IReadOnlyList<BbElement> elements, string targetName = "",
        int screenWidth = 0, int screenHeight = 0) =>
        OutlinerCandidates(elements, targetName, screenWidth,
                screenHeight)
            .Where(e => IsCuboidRow(e, targetName))
            .OrderBy(e => targetName.Length > 0 &&
                HasExactToken(e.Name, targetName) ? 0 :
                NameTokens(e.Name).Any(t =>
                    t is "cube" or "cuboid") ? 1 : 2)
            .FirstOrDefault();

    /// <summary>Dropdown arrow beside the outliner add_2 "+":
    /// same row, just right of it, arrow/expand name or a small
    /// control. Null = host clicks AddDropdownPoint instead.</summary>
    public static BbElement? FindAddDropdownButton(
        IReadOnlyList<BbElement> elements, BbElement? addButton,
        int screenWidth = 0, int screenHeight = 0)
    {
        if (addButton is null || !addButton.HasBounds)
            return null;
        return elements.Where(e => e.Enabled && e.HasBounds &&
                e.Id != addButton.Id &&
                IsOnScreen(e, screenWidth, screenHeight) &&
                Math.Abs(e.CenterY - addButton.CenterY) <= 20 &&
                e.CenterX > addButton.CenterX &&
                e.CenterX <= addButton.CenterX + 70 &&
                e.Width <= 40 &&
                e.Role is not ("Edit" or "Document"))
            .OrderBy(e =>
            {
                var n = FastCommands.Normalize(e.Name);
                return n.Contains("arrow") || n.Contains("expand") ||
                    n.Contains("drop") || n.Contains("more") ? 0 : 1;
            })
            .ThenBy(e => e.CenterX)
            .FirstOrDefault();
    }

    /// <summary>Click point for the dropdown arrow when UIA
    /// exposes no element for it: just right of add_2.</summary>
    public static (int X, int Y) AddDropdownPoint(
        BbElement addButton) =>
        (addButton.X + addButton.Width + 10, addButton.CenterY);

    /// <summary>Exact Add Cube / Cuboid menu item from the add
    /// dropdown. "Add Mesh" is a different element type and is
    /// never accepted here.</summary>
    public static BbElement? FindCuboidMenuItem(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0)
    {
        static bool IsCuboidItem(string name)
        {
            var n = FastCommands.Normalize(name);
            // v43 log: the dropdown item's accessible name is
            // the tooltip "Adds a new cube", not "Add Cube" —
            // v42 found no item and fell back to add_2 (mesh).
            if (n.Contains("mesh") || n.Contains("group"))
                return false;
            string[] exact = { "add cube", "cube", "cuboid",
                "add cuboid", "new cube", "adds a new cube",
                "add a new cube", "adds a new cuboid",
                "add a new cuboid", "adds cube", "adds cuboid",
                "creates a new cube", "create a new cube" };
            return exact.Contains(n) ||
                   exact.Any(x => n.EndsWith(" " + x,
                       StringComparison.Ordinal));
        }
        return elements.Where(e => e.Enabled &&
                IsOnScreen(e, screenWidth, screenHeight) &&
                (e.Role is "MenuItem" or "ListItem" or "Button" or
                    "Text" or "Group" or "TreeItem") &&
                IsCuboidItem(e.Name))
            .OrderBy(e => e.Role == "MenuItem" ? 0 : 1)
            .ThenBy(e => e.Y).ThenBy(e => e.X)
            .FirstOrDefault();
    }

    /// <summary>Add Mesh dialog open (Shape/Diameter/Height):
    /// confirming it creates a mesh with no Size. Host cancels
    /// it and uses the dropdown Cuboid route instead.</summary>
    public static bool IsAddMeshDialog(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0)
    {
        bool Visible(BbElement e) => e.Enabled && e.HasBounds &&
            (screenWidth <= 0 && screenHeight <= 0 ||
             IsOnScreen(e, screenWidth, screenHeight));
        return elements.Any(e => Visible(e) &&
                   FastCommands.Normalize(e.Name) == "add mesh") &&
               elements.Any(e => Visible(e) &&
                   FastCommands.Normalize(e.Name) is
                       "diameter" or "shape" or "height");
    }

    /// <summary>v42 rename exactness for UIA ValuePattern
    /// SetValue: field value must equal the target exactly
    /// (normalized), never merely contain it (rocketrocket).</summary>
    public static bool RenameValueExact(BbElement? field,
        string targetName) =>
        field is not null && targetName.Length > 0 &&
        FastCommands.Normalize(field.Value) ==
            FastCommands.Normalize(targetName);

    public static bool IsRenameSetValueField(BbElement? field) =>
        field is not null && field.Enabled &&
        field.Role is "Edit" or "ComboBox" &&
        !IsFileNameField(field);

    /// <summary>v44: rename verified ONLY by the outliner row
    /// after SetValue + Enter + blur (host clicks the cuboid
    /// row to commit). An exact Name/inline field while the row
    /// still says cube/mesh is NOT verified — Electron may not
    /// have committed it. Host polls Fresh() until the row
    /// itself carries the exact target token.</summary>
    public static bool RenameVerifiedAfterSetValue(
        IReadOnlyList<BbElement> elements, string targetName,
        int screenWidth = 0, int screenHeight = 0) =>
        targetName.Length > 0 &&
        RenameAlreadyExact(elements, targetName,
            screenWidth, screenHeight);

    /// <summary>Deterministic Confirm of the new-project dialog
    /// (v37): the dialog (visible File Name + Format/Create New
    /// Model) blocks Edit mode and Add Cube, and leaving its
    /// Confirm to the model burned rounds / hit 503s with the
    /// project uncreated. Code clicks the exact on-screen Confirm
    /// Button, re-reads, then the SAME workflow attempt continues
    /// to Edit mode + add_cube. No dialog = never click a stray
    /// Confirm (e.g. an Add Cube dialog is handled by add_cube
    /// itself, not here).</summary>
    public sealed record NewProjectConfirmDecision(
        bool ShouldConfirm, string Reason, bool Dialog,
        BbElement? Button);

    public static NewProjectConfirmDecision
        DecideNewProjectConfirm(
            IReadOnlyList<BbElement> elements,
            int screenWidth = 0, int screenHeight = 0)
    {
        var dialog = IsNewProjectDialog(elements, screenWidth,
            screenHeight);
        var button = dialog
            ? FindConfirmButton(elements, screenWidth, screenHeight)
            : null;
        var reason = !dialog ? "no_dialog" :
            button is null ? "confirm_missing" :
            "confirm_new_project";
        return new NewProjectConfirmDecision(
            reason == "confirm_new_project", reason, dialog,
            button);
    }

    /// <summary>A Cube/Cuboid outliner row is present (v35;
    /// v42: a mesh row does NOT count — it has no Size).</summary>
    public static bool HasOutlinerCube(
        IReadOnlyList<BbElement> elements, string targetName = "",
        int screenWidth = 0, int screenHeight = 0) =>
        FindCuboidRow(elements, targetName, screenWidth,
            screenHeight) is not null;

    /// <summary>Code should add a cube first (v35): editor open,
    /// no new-project dialog, and no outliner cube row. On the
    /// splash screen / dialog there is nothing to add to yet.</summary>
    public static bool ShouldAddCube(
        IReadOnlyList<BbElement> elements, string targetName = "",
        int screenWidth = 0, int screenHeight = 0) =>
        DecideAddCube(elements, targetName, screenWidth,
            screenHeight).ShouldAdd;

    private static bool IsAddCubeName(string name)
    {
        var n = FastCommands.Normalize(name);
        return n is "add_2" or "add cube" or
                   "add_2 add cube" or "add cube add_2" ||
               n.EndsWith(" add_2", StringComparison.Ordinal) ||
               n.EndsWith(" add cube", StringComparison.Ordinal);
    }

    /// <summary>Full add-cube decision with the reason (v36).
    /// v35 gated silently: editor=True + candidates=[] yet no
    /// add_cube log, because a broad NameVerified (any element
    /// carrying "rocket" — project title/tab included) or a
    /// hidden new-project dialog in the Electron tree made the
    /// condition false with no trace. Every workflow attempt now
    /// logs this decision verbatim.</summary>
    public sealed record AddCubeDecision(bool ShouldAdd,
        string Reason, bool Editor, bool NewProjectDialog,
        bool HasCube, bool NameVerified, bool AlreadyAttempted,
        BbElement? Button, bool MeshOnly = false);

    public static AddCubeDecision DecideAddCube(
        IReadOnlyList<BbElement> elements, string targetName = "",
        int screenWidth = 0, int screenHeight = 0,
        bool alreadyAttempted = false, bool nameVerified = false)
    {
        var editor = EditorOpen(elements);
        var dialog = IsNewProjectDialog(elements, screenWidth,
            screenHeight);
        var hasCube = HasOutlinerCube(elements, targetName,
            screenWidth, screenHeight);
        var button = FindAddCubeButton(elements, screenWidth,
            screenHeight);
        // v42: mesh rows only = no Size anywhere; a Cuboid
        // must be added even though the outliner is not empty.
        var meshOnly = !hasCube && OutlinerCandidates(elements,
                targetName, screenWidth, screenHeight)
            .Any(IsMeshRow);
        var reason =
            alreadyAttempted ? "already_attempted" :
            !editor ? "editor_closed" :
            dialog ? "new_project_dialog" :
            hasCube ? "cube_present" :
            button is null ? "add_button_missing" :
            meshOnly ? "mesh_only_add_cuboid" :
            "add_cube";
        return new AddCubeDecision(
            reason is "add_cube" or "add_button_missing" or
                "mesh_only_add_cuboid",
            reason, editor, dialog, hasCube, nameVerified,
            alreadyAttempted, button, meshOnly);
    }

    /// <summary>An element whose exact-token target name proves
    /// the cube rename (v36): an outliner row (list role, or
    /// Group/Text in the outliner zone) — never the project
    /// title/tab/header carrying the same word, which silently
    /// suppressed deterministic Add Cube in v35. Bounds-less
    /// list rows still count (some UIA trees omit bounds).</summary>
    public static bool IsNameEvidenceElement(BbElement e)
    {
        if (!e.Enabled || IsModeTab(e)) return false;
        if (e.Role is "TreeItem" or "ListItem" or "DataItem")
            return IsOutlinerZone(e);
        if (e.Role is "Group" or "Text")
            return IsOutlinerZone(e) && !IsChrome(e.Name);
        return false;
    }

    /// <summary>Top menu bar (v30 log: the workflow clicked the
    /// "Mesh" MENU at 352,14 — a Group whose name says mesh, so the
    /// Group/Text fallback accepted it as the outliner row). Nothing
    /// in the top 40px is an outliner row, whatever its name/role.</summary>
    public static bool IsTopMenu(BbElement e) =>
        e.HasBounds && e.Y < 40;

    /// <summary>Top chrome band (v34): menu bar + mode-tab strip.
    /// The Paint mode tab sits at y=69 (centre 1220,84 in the log),
    /// well below the 40px menu cutoff, so IsTopMenu alone never
    /// excluded it. No element with Y &lt; 120 is ever an outliner
    /// candidate; the Edit mode tab in this band is clicked only
    /// by FindEditModeTab, never as the cube.</summary>
    public const int TopChromeY = 120;

    public static bool IsTopChrome(BbElement e) =>
        e.HasBounds && e.Y < TopChromeY;

    /// <summary>Outliner rows live in the bottom panel (v34):
    /// candidates must start at Y &gt;= 400. Ranking by a preferred
    /// zone was not enough — when the real row was missing from
    /// the snapshot, the Paint tab at y=69 was the only candidate
    /// left and got selected. A hard floor means "no honest
    /// candidate" instead of clicking top chrome. Bounds-less
    /// rows (Y=0) are excluded too: their geometry is unverifiable.</summary>
    public const int OutlinerMinY = 400;

    public static bool IsOutlinerZone(BbElement e) =>
        e.HasBounds && e.Y >= OutlinerMinY && !IsTopChrome(e);

    /// <summary>Clickable centre is actually on the primary screen.
    /// Electron keeps scrolled-out panel content in UIA with real
    /// bounds below the window (v31 log: place_cube centre y=1943
    /// on a 768px screen); clamping that to the bottom edge clicks
    /// whatever happens to be there, so offscreen is a refusal,
    /// never a clamp.</summary>
    public static bool IsOnScreen(BbElement e, int screenWidth,
        int screenHeight) =>
        e.HasBounds &&
        (screenWidth <= 0 || (e.CenterX >= 0 &&
            e.CenterX < screenWidth)) &&
        (screenHeight <= 0 || (e.CenterY >= 0 &&
            e.CenterY < screenHeight));

    // Blockbench top mode tabs: Edit (deployed_code icon), Paint
    // (format_paint/brush icon), Animate (movie icon). Electron
    // concatenates icon + label ("deployed_code Edit",
    // "format_paint Paint", "movie Animate"). v33 log: the
    // workflow selected the Paint mode tab as if it were the
    // outliner row, and in Paint mode there are no Size fields
    // at all — resize found nothing however long it searched.
    // v34 log: the real tab name is a FontAwesome GLYPH + label
    // ("\uF1FC Paint" @1181,69, centre 1220,84) — the glyph token
    // is not an icon word, so IsModeTabName missed it entirely
    // and the y<40 top-menu cutoff did not apply at y=69.
    private static readonly string[] ModeWords =
        { "edit", "paint", "animate" };
    private static readonly string[] ModeIconWords =
        { "deployed", "code", "format", "brush", "movie",
          "animation", "mode", "icon" };

    // Tokens with icon glyphs stripped: private-use/symbol
    // characters (FontAwesome "\uF1FC", attached or standalone)
    // carry no letters/digits, so "\uF1FC Paint" and
    // "\uF1FCPaint" both tokenize to ["paint"], while a real
    // row "visibility paint" keeps its visibility token.
    // v56: icon glyphs are SEPARATORS, not stripped-and-glued.
    // Live row name is glyph+"rocket"+glyphs+"visibility" with
    // no spaces; stripping glyphs glued it to "rocketvisibility"
    // (and "meshvisibility"), so exact-token name verification
    // failed on a row that WAS exactly rocket, the workflow
    // reported incomplete after a verified resize, and the
    // model then ruined it. Split on every non-letter/digit.
    private static string[] NameTokens(string name) =>
        FastCommands.Normalize(name)
            .Split(FastCommands.Normalize(name)
                .Where(c => !char.IsLetterOrDigit(c))
                .Distinct().ToArray(),
                StringSplitOptions.RemoveEmptyEntries);

    /// <summary>True when a NAME is a mode-tab name: the mode
    /// word alone, icon+mode ("deployed_code Edit"), glyph+mode
    /// ("\uF1FC Paint", v34), or mode+"mode" ("Paint mode"). An
    /// outliner row is never this: "visibility paint" (a cube
    /// named paint) carries the visibility token and is NOT a
    /// mode tab.</summary>
    public static bool IsModeTabName(string? name)
    {
        var tokens = NameTokens(name ?? "");
        if (tokens.Length == 0 || tokens.Length > 3) return false;
        if (tokens.Any(t => t is "visibility" or "cube" or
                "mesh" or "bone"))
            return false;
        if (!ModeWords.Contains(tokens[^1])) return false;
        return tokens[..^1].All(t =>
            ModeIconWords.Contains(t) || ModeWords.Contains(t));
    }

    /// <summary>Which mode a tab selects: edit/paint/animate,
    /// or "" when the element is not a mode tab. The Edit MENU
    /// item (File/Edit/View bar) is never the Edit mode tab.</summary>
    public static string ModeOf(BbElement e)
    {
        if (e.Role == "MenuItem" || !IsModeTabName(e.Name))
            return "";
        return NameTokens(e.Name)[^1];
    }

    public static bool IsModeTab(BbElement e) =>
        ModeOf(e).Length > 0;

    /// <summary>The Edit mode tab (deployed_code/Edit) to click
    /// FIRST, before rename/resize: only Edit mode exposes the
    /// outliner + Element Size fields the workflow needs.
    /// On-screen, enabled; the top menu bar's exact "Edit"
    /// (y&lt;40, no icon) is the menu, never the mode tab.</summary>
    public static BbElement? FindEditModeTab(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0) =>
        elements
            .Where(e => e.Enabled && ModeOf(e) == "edit" &&
                IsOnScreen(e, screenWidth, screenHeight) &&
                !(e.Y < 40 &&
                  FastCommands.Normalize(e.Name) == "edit"))
            .OrderBy(e => FastCommands.Normalize(e.Name)
                .Contains("deployed") ? 0 : 1)
            .ThenBy(e => e.Role == "TabItem" ? 0 : 1)
            .ThenBy(e => e.Y).ThenBy(e => e.X)
            .FirstOrDefault();

    private static readonly string[] ForbiddenPanelNames =
        { "tools", "sessions", "resources" };

    /// <summary>Panels the model must never open during a
    /// rename/resize task (v31 log: numeric_edits=[] because the
    /// properties panel was closed, and the model wandered into
    /// the Tools chevron instead of the Element panel). Matches
    /// the panel header itself ("Tools", "Tools (102/147)",
    /// chevron labels naming it), not element names that merely
    /// contain the word later.</summary>
    public static bool IsForbiddenPanelName(string? name)
    {
        var n = FastCommands.Normalize(name ?? "")
            .Replace('_', ' ');
        return ForbiddenPanelNames.Any(panel =>
            n == panel ||
            n.StartsWith(panel + " ", StringComparison.Ordinal) ||
            n.StartsWith(panel + "(", StringComparison.Ordinal) ||
            n.EndsWith(" " + panel, StringComparison.Ordinal));
    }

    /// <summary>Why a model click is forbidden during Blockbench
    /// rename/resize, or null when it may proceed: forbidden panel
    /// (by label or by the element it resolves to), an element_id
    /// whose centre is offscreen, or raw model coords outside the
    /// 0-1000 grid. Checked in the gate AND again at execution,
    /// so no route (repeat alternative, OCR) can bypass it.</summary>
    public static string? ForbiddenModelClick(DesktopAction a,
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0)
    {
        var kind = a.Kind.Trim().ToLowerInvariant();
        if (kind is not ("click" or "double" or "right"))
            return null;
        if (IsForbiddenPanelName(a.Label))
            return $"blocked:blockbench_panel '{a.Label}' is a " +
                   "Tools/Sessions/Resources panel — never open " +
                   "those during rename/resize; the Element/" +
                   "properties panel is opened in code. Click the " +
                   "cube in the outliner or its Size fields instead";
        BbElement? el = null;
        if (a.ElementId > 0)
            el = elements.FirstOrDefault(e => e.Id == a.ElementId);
        if (el is null && a.Label.Length > 0)
        {
            var wanted = FastCommands.Normalize(a.Label);
            var exact = elements.Where(e =>
                FastCommands.Normalize(e.Name) == wanted).ToList();
            if (exact.Count == 1) el = exact[0];
        }
        // Paint/Animate mode tabs: in those modes there are no
        // Size fields, so a rename/resize task must never enter
        // them (v33). The Edit tab stays allowed — code clicks
        // it first, and the model may too.
        if (IsModeTabName(a.Label) &&
            NameTokens(a.Label)[^1] != "edit")
            return $"blocked:blockbench_mode '{a.Label}' is the " +
                   "Paint/Animate mode tab — never enter it " +
                   "during rename/resize; Edit mode (deployed_code) " +
                   "is where the outliner and Size fields live";
        if (el is not null && IsModeTab(el) &&
            ModeOf(el) != "edit")
            return $"blocked:blockbench_mode element {el.Id} " +
                   $"'{el.Name}' is the {ModeOf(el)} mode tab — " +
                   "never enter it during rename/resize; Edit " +
                   "mode is opened in code first";
        if (el is not null && IsForbiddenPanelName(el.Name))
            return $"blocked:blockbench_panel element {el.Id} " +
                   $"'{el.Name}' is a Tools/Sessions/Resources " +
                   "panel — never open those during rename/resize; " +
                   "click the cube in the outliner or its Size " +
                   "fields instead";
        if (el is not null && el.HasBounds &&
            !IsOnScreen(el, screenWidth, screenHeight))
            return $"blocked:blockbench_offscreen element {el.Id} " +
                   $"'{el.Name}' centre {el.CenterX},{el.CenterY} " +
                   $"is outside the {screenWidth}x{screenHeight} " +
                   "screen (scrolled-out panel content) — it is " +
                   "refused, not clamped; pick an on-screen " +
                   "outliner/Size element";
        if ((a.X > 1000 || a.Y > 1000 || a.X < 0 || a.Y < 0) &&
            !(a.X == 0 && a.Y == 0))
            return $"blocked:blockbench_offscreen coords " +
                   $"{a.X},{a.Y} are outside the 0-1000 grid — " +
                   "refused, not clamped; click by element_id/" +
                   "label from the on-screen UIA list instead";
        return null;
    }

    /// <summary>True when Element/properties content is exposed:
    /// a Size label/row or the neighbouring property labels. The
    /// v31 failure had none of these (numeric_edits=[]) — the
    /// panel was closed, so there was nothing to find.</summary>
    /// <summary>v38: ELEMENT header visible = panel already open.
    /// Clicking its toggle would CLOSE it; host must scroll only
    /// and re-search Size fields after each scroll.</summary>
    public static bool ElementPanelVisible(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0) =>
        elements.Any(e => e.Enabled &&
            IsOnScreen(e, screenWidth, screenHeight) &&
            !IsTopMenu(e) && !IsForbiddenPanelName(e.Name) &&
            FastCommands.Normalize(e.Name) is
                "element" or "element properties" or "العنصر") ||
        PropertiesPanelOpen(elements, screenWidth, screenHeight);

    /// <summary>v38: exact name already present (outliner token or
    /// Name field value) -> skip all rename typing.</summary>
    public static bool RenameAlreadyExact(
        IReadOnlyList<BbElement> elements, string targetName,
        int screenWidth = 0, int screenHeight = 0) =>
        // v40 screenshot: project tab says rocket, outliner rows
        // still say mesh. Only an actual outliner row counts;
        // tab/title/Name-field values never skip renaming it.
        !IsNewProjectDialog(elements, screenWidth, screenHeight) &&
        OutlinerCandidates(elements, targetName, screenWidth,
                screenHeight)
            .Any(e => IsCuboidRow(e, targetName) &&
                HasExactToken(e.Name, targetName));

    /// <summary>v44: scroll point INSIDE the ELEMENT panel as
    /// it currently sits. After the v41 splitter drag the panel
    /// moved to the top-right (y113-190 on 1366x768), so the
    /// old fixed bottom point y~675 hovered over the outliner
    /// and scrolled nothing. Derive from the header: top panel
    /// -> x~1200,y~160; bottom panel -> x~1200,y~680.</summary>
    public static (int X, int Y) ElementPanelScrollPoint(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0)
    {
        var x = screenWidth > 0 ? Math.Min(screenWidth - 80,
            Math.Max(1050, screenWidth * 88 / 100)) : 1200;
        var h = FindElementPanelHeader(elements, screenWidth,
            screenHeight);
        if (h is null)
            return (x, screenHeight > 0
                ? Math.Min(screenHeight - 60,
                    Math.Max(620, screenHeight * 88 / 100)) : 680);
        // Panel content sits below its header; clamp inside
        // the observed band so the wheel lands on the panel,
        // never on the header toggle or the canvas/outliner.
        var y = h.CenterY < 300
            ? Math.Clamp(h.CenterY + 38, 140, 180)
            : Math.Clamp(h.CenterY + 60, 620,
                screenHeight > 0 ? screenHeight - 60 : 680);
        return (x, y);
    }

    public static (int X, int Y) ElementPanelScrollPoint(
        int screenWidth = 0, int screenHeight = 0) =>
        ElementPanelScrollPoint(Array.Empty<BbElement>(),
            screenWidth, screenHeight);

    /// <summary>v46 screenshot: ELEMENT top-right shows only
    /// Shading / Render Order — the BOTTOM sections of the
    /// panel. Name/Position/Size sit ABOVE them, so the panel
    /// is scrolled DOWN and Size is above the fold. Scrolling
    /// down further (v40-v45) only buries it deeper; the wheel
    /// must go UP (+notches) inside ELEMENT. True when a
    /// bottom-section label is visible in the panel while no
    /// Size label/fields are exposed.</summary>
    public static bool ElementPanelScrolledDown(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0)
    {
        var h = FindElementPanelHeader(elements, screenWidth,
            screenHeight);
        if (h is null) return false;
        bool PanelLabel(BbElement e, params string[] names) =>
            e.Enabled && e.HasBounds &&
            IsOnScreen(e, screenWidth, screenHeight) &&
            e.CenterX > h.CenterX - 60 &&
            e.CenterY > h.CenterY &&
            names.Contains(FastCommands.Normalize(e.Name));
        var bottomVisible = elements.Any(e =>
            PanelLabel(e, "shading", "render order"));
        var sizeVisible = elements.Any(e =>
            PanelLabel(e, "size", "الحجم", "المقاس")) ||
            FindSizeFields(elements, screenWidth,
                screenHeight).Count >= 2;
        return bottomVisible && !sizeVisible;
    }

    /// <summary>v46: wheel direction inside ELEMENT from what
    /// the panel currently shows, re-evaluated each step:
    /// bottom sections (Shading/Render Order) without Size ->
    /// scroll UP +5 toward Name/Position/Size; top sections
    /// (Name/Position) without Size -> small scroll DOWN -3
    /// (Size is just below them, do not overshoot back to
    /// Shading); otherwise scroll DOWN -5 (v40 fold case).
    /// NativeInput.Scroll: positive notches = wheel up.</summary>
    public static int ElementPanelScrollNotches(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0)
    {
        if (ElementPanelScrolledDown(elements, screenWidth,
                screenHeight))
            return 5;
        var h = FindElementPanelHeader(elements, screenWidth,
            screenHeight);
        if (h is not null && elements.Any(e => e.Enabled &&
                e.HasBounds &&
                IsOnScreen(e, screenWidth, screenHeight) &&
                e.CenterX > h.CenterX - 60 &&
                e.CenterY > h.CenterY &&
                FastCommands.Normalize(e.Name) is
                    "name" or "position" or "rotation" or
                    "origin" or "pivot") &&
            FindSizeFields(elements, screenWidth,
                screenHeight).Count < 2)
            return -3;
        return -5;
    }

    /// <summary>v41: keys that clear an inline rename field
    /// without relying on Ctrl+A (Electron inline inputs may
    /// ignore it, appending instead): Home, Shift+End, Delete.
    /// Host triple-clicks first, then these, then verifies empty
    /// via UIA value before typing.</summary>
    public static IReadOnlyList<string> RenameClearKeys =>
        new[] { "home", "shift+end", "delete" };

    public static bool IsRenameFieldEmpty(BbElement? field) =>
        field is not null && field.Value.Trim().Length == 0;

    /// <summary>v41: ELEMENT header element (bottom-right panel)
    /// whose top edge is the resize splitter. Exact label,
    /// on-screen, right half, below top chrome.</summary>
    public static BbElement? FindElementPanelHeader(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0) =>
        elements.Where(e => e.Enabled &&
                IsOnScreen(e, screenWidth, screenHeight) &&
                !IsTopMenu(e) &&
                (screenWidth <= 0 || e.CenterX > screenWidth / 2) &&
                FastCommands.Normalize(e.Name) is
                    "element" or "element properties" or "العنصر")
            .OrderByDescending(e => e.CenterY).FirstOrDefault();

    /// <summary>v41: drag plan to enlarge ELEMENT panel: grab
    /// splitter just above header, drag up ~220px in steps.
    /// Null when header unknown/too high to enlarge.</summary>
    public static IReadOnlyList<(int X, int Y)>?
        ElementPanelDragPlan(IReadOnlyList<BbElement> elements,
            int screenWidth = 0, int screenHeight = 0)
    {
        var h = FindElementPanelHeader(elements, screenWidth,
            screenHeight);
        if (h is null || h.CenterY < 300) return null;
        var x = Math.Clamp(h.CenterX + 120, 0,
            screenWidth > 0 ? screenWidth - 40 : h.CenterX + 120);
        var y0 = Math.Max(0, h.Y - 4);
        var y1 = Math.Max(160, y0 - 220);
        if (y0 - y1 < 60) return null;
        var pts = new List<(int, int)>();
        for (var i = 0; i <= 10; i++)
            pts.Add((x, y0 + (y1 - y0) * i / 10));
        return pts;
    }

    /// <summary>v45: ELEMENT panel is short at top (y113-190);
    /// scrolling a 77px strip exposes nothing. Drag its BOTTOM
    /// splitter down ~300px to enlarge, then scroll inside.
    /// Null unless header is in that short top band.</summary>
    public static IReadOnlyList<(int X, int Y)>?
        ElementPanelExpandDownPlan(
            IReadOnlyList<BbElement> elements,
            int screenWidth = 0, int screenHeight = 0)
    {
        var h = FindElementPanelHeader(elements, screenWidth,
            screenHeight);
        if (h is null || h.CenterY >= 300) return null;
        var x = Math.Clamp(h.CenterX + 120, 0,
            screenWidth > 0 ? screenWidth - 40 : h.CenterX + 120);
        // Bottom edge of the short panel: lowest right-panel
        // content below the header, else header+~68 (190 on
        // the observed 1366x768 layout).
        // v46: only ELEMENT's own content counts toward its
        // bottom edge — v45 took the lowest right element
        // under y300 (the MCP panel) and dragged from y295,
        // inside MCP, moving nothing.
        var bottom = elements.Where(e => e.HasBounds &&
                e.CenterX > h.CenterX - 60 &&
                e.CenterY > h.CenterY && e.CenterY < 300 &&
                FastCommands.Normalize(e.Name) is
                    "shading" or "render order" or "flat" or
                    "smooth" or "auto" or "size" or "position" or
                    "name")
            .Select(e => e.Y + e.Height).DefaultIfEmpty(0).Max();
        var y0 = bottom > h.CenterY ? bottom + 4
            : h.CenterY + 68;
        var y1 = Math.Min(y0 + 300,
            screenHeight > 0 ? screenHeight - 80 : y0 + 300);
        if (y1 - y0 < 100) return null;
        var pts = new List<(int, int)>();
        for (var i = 0; i <= 12; i++)
            pts.Add((x, y0 + (y1 - y0) * i / 12));
        return pts;
    }

    /// <summary>v47 screenshot: ELEMENT header y113 shows
    /// Render Order only and MCP header sits directly below
    /// at y~190 — ELEMENT is a ~77px strip, so scrolling
    /// inside it (v46 up / v40 down) exposes nothing. The
    /// splitter between the panels is just above the MCP
    /// header: drag THAT down ~350px to expand ELEMENT,
    /// then scroll up/down inside the enlarged panel to
    /// find Size. Null unless MCP is the next panel below
    /// a short top ELEMENT.</summary>
    public static BbElement? FindMcpPanelHeader(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0)
    {
        var h = FindElementPanelHeader(elements, screenWidth,
            screenHeight);
        if (h is null) return null;
        return elements.Where(e => e.Enabled && e.HasBounds &&
                IsOnScreen(e, screenWidth, screenHeight) &&
                e.CenterX > h.CenterX - 60 &&
                e.CenterY > h.CenterY &&
                e.CenterY - h.CenterY <= 160 &&
                FastCommands.Normalize(e.Name) == "mcp")
            .OrderBy(e => e.CenterY).FirstOrDefault();
    }

    public static IReadOnlyList<(int X, int Y)>?
        ElementPanelExpandViaMcpPlan(
            IReadOnlyList<BbElement> elements,
            int screenWidth = 0, int screenHeight = 0)
    {
        var h = FindElementPanelHeader(elements, screenWidth,
            screenHeight);
        if (h is null || h.CenterY >= 300) return null;
        var mcp = FindMcpPanelHeader(elements, screenWidth,
            screenHeight);
        if (mcp is null) return null;
        var x = Math.Clamp(h.CenterX + 120, 0,
            screenWidth > 0 ? screenWidth - 40 : h.CenterX + 120);
        // Grab the splitter just above the MCP header, not
        // the header itself (dragging the header may detach
        // the panel instead of resizing ELEMENT).
        var y0 = Math.Max(h.CenterY + 20, mcp.Y - 4);
        var y1 = Math.Min(y0 + 350,
            screenHeight > 0 ? screenHeight - 80 : y0 + 350);
        if (y1 - y0 < 150) return null;
        var pts = new List<(int, int)>();
        for (var i = 0; i <= 14; i++)
            pts.Add((x, y0 + (y1 - y0) * i / 14));
        return pts;
    }

    /// <summary>v48: wheel scroll inside ELEMENT did not move
    /// it (v46/v47 log: Render Order stayed). Focus the panel
    /// CONTENT (never the header toggle, which closes it),
    /// then keyboard to top: PageUp, Home, PageUp. Electron
    /// scroll containers answer keys once focused even when
    /// synthetic wheel events are ignored.</summary>
    public static IReadOnlyList<string> ElementPanelTopKeys =>
        new[] { "pageup", "home", "pageup" };

    public static (int X, int Y)? ElementPanelClickPoint(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0)
    {
        var h = FindElementPanelHeader(elements, screenWidth,
            screenHeight);
        if (h is null) return null;
        var (x, y) = ElementPanelScrollPoint(elements,
            screenWidth, screenHeight);
        // Below header, inside content; left of dropdowns.
        return (Math.Min(x, h.CenterX + 60),
            Math.Max(y, h.CenterY + 30));
    }

    /// <summary>v48: drag ELEMENT's own scrollbar thumb UP.
    /// Thumb sits at panel right edge; when scrolled down it
    /// is near panel bottom. Drag from just above MCP/next
    /// panel (or panel bottom) up to just below header.
    /// Null without header or room to drag.</summary>
    public static IReadOnlyList<(int X, int Y)>?
        ElementPanelScrollbarUpPlan(
            IReadOnlyList<BbElement> elements,
            int screenWidth = 0, int screenHeight = 0)
    {
        var h = FindElementPanelHeader(elements, screenWidth,
            screenHeight);
        if (h is null || screenWidth <= 0) return null;
        var mcp = FindMcpPanelHeader(elements, screenWidth,
            screenHeight);
        var x = screenWidth - 10;
        var y0 = mcp is not null ? mcp.Y - 14
            : h.CenterY + 160;
        if (screenHeight > 0)
            y0 = Math.Min(y0, screenHeight - 40);
        var y1 = h.CenterY + 24;
        if (y0 - y1 < 30) return null;
        var pts = new List<(int, int)>();
        for (var i = 0; i <= 12; i++)
            pts.Add((x, y0 + (y1 - y0) * i / 12));
        return pts;
    }

    /// <summary>v50 root: v47 splitter drag and v48 keys/wheel
    /// moved nothing (log: MCP stayed y191, ELEMENT stayed a
    /// 77px strip showing Render Order only). The MCP panel
    /// itself occupies the space ELEMENT needs; scrolling a
    /// compressed strip can never expose Size. Close the MCP
    /// panel via its OWN header menu (more_vert on the MCP
    /// row -> Close Panel); ELEMENT then expands into the
    /// freed space and the existing keys/scroll-up find Size.
    /// Fallback: View menu -> Reset Layout/Interface. The MCP
    /// panel is reopenable from View, so this is reversible.
    /// True only when MCP compresses a short top ELEMENT and
    /// no Size fields are exposed.</summary>
    public static bool McpCompressesElement(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0) =>
        FindMcpPanelHeader(elements, screenWidth,
            screenHeight) is not null &&
        FindSizeFields(elements, screenWidth,
            screenHeight).Count < 2;

    /// <summary>v50: more_vert button ON the MCP header row
    /// (log: MCP@1060,191 more_vert@1093,190). Row-matched so
    /// ELEMENT's own more_vert@1128,112 is never clicked —
    /// that would open ELEMENT's menu, not MCP's.</summary>
    public static BbElement? FindMcpPanelMenuButton(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0)
    {
        var mcp = FindMcpPanelHeader(elements, screenWidth,
            screenHeight);
        if (mcp is null) return null;
        return elements.Where(e => e.Enabled && e.HasBounds &&
                IsOnScreen(e, screenWidth, screenHeight) &&
                FastCommands.Normalize(e.Name) == "more_vert" &&
                e.CenterX > mcp.CenterX &&
                Math.Abs(e.CenterY - mcp.CenterY) <= 14)
            .OrderBy(e => e.CenterX).FirstOrDefault();
    }

    /// <summary>v50: Close Panel item in the MCP header menu.
    /// Exact labels only; a bare "Close" counts only below
    /// the top menu bar (menu items, not window chrome).</summary>
    public static BbElement? FindClosePanelMenuItem(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0) =>
        elements.Where(e => e.Enabled && e.HasBounds &&
                IsOnScreen(e, screenWidth, screenHeight) &&
                e.CenterY > 60 &&
                e.Role is "ListItem" or "Text" or "Group" or
                    "MenuItem" or "Button" &&
                FastCommands.Normalize(e.Name) is
                    "close panel" or "close" or
                    "اغلاق اللوحة" or "إغلاق اللوحة")
            .OrderBy(e => FastCommands.Normalize(e.Name) ==
                "close panel" ? 0 : 1)
            .ThenBy(e => e.CenterY).FirstOrDefault();

    /// <summary>v51 (official Blockbench wiki): Size sliders
    /// live in the Element panel, and Reset Layout is in the
    /// HELP menu — not View (v50 log: view_reset_menu
    /// item=none, close_mcp_menu item=none). ELEMENT is
    /// compressed when its header sits in the short top band
    /// (y113, Render Order only, MCP y191) and no Size fields
    /// are exposed; a tall panel lower down has room and the
    /// scroll loop handles it, so no layout reset there.</summary>
    public static bool ElementCompressedNoSize(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0)
    {
        var h = FindElementPanelHeader(elements, screenWidth,
            screenHeight);
        // v52: after Help > Reset Layout the panel header is
        // TRANSFORM | ELEMENT tabs. That is the FIXED layout,
        // not compression: Size is hidden only because the
        // TRANSFORM tab is active. Never reset again while
        // the tabs are present — click TRANSFORM instead (v53).
        return h is not null && h.CenterY < 300 &&
            FindElementTab(elements, screenWidth,
                screenHeight) is null &&
            FindSizeFields(elements, screenWidth,
                screenHeight).Count < 2;
    }

    /// <summary>v53 (verified live): Size fields are in the
    /// TRANSFORM tab (Position/Size/Pivot/Rotation); ELEMENT
    /// only has Render Order. v52 clicked ELEMENT - wrong tab.
    /// Find TRANSFORM beside ELEMENT, same header row, below
    /// top menu (menu Transform y~20 never counts).</summary>
    public static BbElement? FindTransformTab(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0)
    {
        bool Tab(BbElement e, string name) =>
            e.Enabled && e.HasBounds &&
            IsOnScreen(e, screenWidth, screenHeight) &&
            e.CenterY >= 60 && !IsTopMenu(e) &&
            e.Role is "Text" or "Button" or "ListItem" or
                "Tab" or "Group" &&
            FastCommands.Normalize(e.Name) == name;
        var elementTabs = elements
            .Where(e => Tab(e, "element")).ToList();
        if (elementTabs.Count == 0) return null;
        return elements.Where(e => Tab(e, "transform") &&
                elementTabs.Any(t =>
                    Math.Abs(t.CenterY - e.CenterY) <= 20 &&
                    Math.Abs(t.CenterX - e.CenterX) <= 350))
            .OrderBy(e => e.CenterY).FirstOrDefault();
    }

    /// <summary>Tab-pair detection only; never click ELEMENT
    /// for Size (v53).</summary>
    public static BbElement? FindElementTab(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0)
    {
        var transform = FindTransformTab(elements, screenWidth,
            screenHeight);
        if (transform is null) return null;
        return elements.Where(e => e.Enabled && e.HasBounds &&
                IsOnScreen(e, screenWidth, screenHeight) &&
                e.CenterY >= 60 && !IsTopMenu(e) &&
                FastCommands.Normalize(e.Name) == "element" &&
                Math.Abs(transform.CenterY - e.CenterY) <= 20 &&
                Math.Abs(transform.CenterX - e.CenterX) <= 350)
            .OrderBy(e => e.CenterY).FirstOrDefault();
    }

    public static bool HasTransformElementTabs(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0) =>
        FindElementTab(elements, screenWidth, screenHeight)
            is not null;

    /// <summary>v54: TRANSFORM active shows Position only;
    /// Size below fold. Strict Size = Size label + numeric
    /// row aligned with it (Position row never counts).</summary>
    public static BbElement? FindSizeLabel(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0) =>
        elements.Where(e => e.Enabled && e.HasBounds &&
                IsOnScreen(e, screenWidth, screenHeight) &&
                FastCommands.Normalize(e.Name) is
                    "size" or "الحجم" or "المقاس")
            .OrderBy(e => e.CenterY).FirstOrDefault();

    public static IReadOnlyList<BbElement> FindStrictSizeFields(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0) =>
        FindTransformFields(elements,
            new[] { "size", "الحجم", "المقاس" },
            screenWidth, screenHeight);

    /// <summary>v76: strict Position row (label + its 3 numeric
    /// fields), the same evidence bar as Size — the rocket
    /// workflow writes Position and must never write the Size
    /// row as Position or vice versa.</summary>
    public static IReadOnlyList<BbElement> FindPositionFields(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0) =>
        FindTransformFields(elements,
            new[] { "position", "الموضع", "الموقع" },
            screenWidth, screenHeight);

    /// <summary>Numeric fields aligned with a TRANSFORM row
    /// label (Position/Size/Pivot/Rotation), X order, max 3.
    /// Label-anchored only: geometry guessing between the
    /// stacked Position and Size rows is how values land in
    /// the wrong row.</summary>
    public static IReadOnlyList<BbElement> FindTransformFields(
        IReadOnlyList<BbElement> elements,
        IReadOnlyList<string> labelNames,
        int screenWidth = 0, int screenHeight = 0)
    {
        var wanted = labelNames
            .Select(FastCommands.Normalize).ToHashSet();
        var label = elements.Where(e => e.Enabled && e.HasBounds &&
                IsOnScreen(e, screenWidth, screenHeight) &&
                wanted.Contains(FastCommands.Normalize(e.Name)))
            .OrderBy(e => e.CenterY).FirstOrDefault();
        if (label is null) return Array.Empty<BbElement>();
        var near = NumericEdits(elements).Where(e => e.HasBounds &&
                IsOnScreen(e, screenWidth, screenHeight) &&
                Math.Abs(e.CenterY - label.CenterY) <= 40 &&
                e.CenterX >= label.CenterX - 20).ToList();
        if (near.Count == 0) return Array.Empty<BbElement>();
        // Position and Size rows stack ~one row apart: take
        // only the Y-cluster closest to THIS label, never a
        // mix of both rows ordered by X.
        var rowY = near.OrderBy(e =>
                Math.Abs(e.CenterY - label.CenterY))
            .First().CenterY;
        return near.Where(e => Math.Abs(e.CenterY - rowY) <= 14)
            .OrderBy(e => e.CenterX).Take(3).ToList();
    }

    public static IReadOnlyList<double> TransformFieldValues(
        IReadOnlyList<BbElement> fields) =>
        fields.Select(e => NumericValue(e) ?? double.NaN)
            .Where(v => !double.IsNaN(v)).ToList();

    public static bool TransformPositionOnly(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0)
    {
        var tab = FindTransformTab(elements, screenWidth,
            screenHeight);
        if (tab is null) return false;
        var position = elements.Any(e => e.Enabled &&
            e.HasBounds &&
            IsOnScreen(e, screenWidth, screenHeight) &&
            e.CenterY > tab.CenterY &&
            Math.Abs(e.CenterX - tab.CenterX) <= 350 &&
            FastCommands.Normalize(e.Name) is
                "position" or "الموضع");
        return position && FindStrictSizeFields(elements,
            screenWidth, screenHeight).Count < 3;
    }

    /// <summary>v54: hover INSIDE TRANSFORM panel below tab,
    /// over Position row; wheel DOWN (-5) reveals Size.</summary>
    public static (int X, int Y) TransformPanelScrollPoint(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0)
    {
        var tab = FindTransformTab(elements, screenWidth,
            screenHeight);
        var pos = elements.Where(e => e.HasBounds &&
                FastCommands.Normalize(e.Name) is
                    "position" or "الموضع")
            .OrderBy(e => e.CenterY).FirstOrDefault();
        var x = screenWidth > 0
            ? Math.Clamp((tab?.CenterX ?? screenWidth * 7 / 8)
                + 90, 0, screenWidth - 40) : 1200;
        var y = pos is not null ? pos.CenterY + 30
            : (tab?.CenterY ?? 113) + 70;
        if (screenHeight > 0)
            y = Math.Clamp(y, 80, screenHeight - 60);
        return (x, y);
    }

    public const int TransformScrollDownNotches = -5;

    /// <summary>v51: top Help menu (y&lt;60, left half) —
    /// official home of Reset Layout.</summary>
    public static BbElement? FindHelpMenu(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0) =>
        elements.Where(e => e.Enabled && e.HasBounds &&
                IsOnScreen(e, screenWidth, screenHeight) &&
                e.CenterY < 60 &&
                (screenWidth <= 0 ||
                    e.CenterX < screenWidth / 2) &&
                FastCommands.Normalize(e.Name) is
                    "help" or "مساعدة" or "المساعدة")
            .OrderBy(e => e.CenterX).FirstOrDefault();

    /// <summary>v50 fallback kept for compatibility: top View
    /// menu. NOT where Reset Layout lives (see Help, v51).</summary>
    public static BbElement? FindViewMenu(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0) =>
        elements.Where(e => e.Enabled && e.HasBounds &&
                IsOnScreen(e, screenWidth, screenHeight) &&
                e.CenterY < 60 &&
                (screenWidth <= 0 ||
                    e.CenterX < screenWidth / 2) &&
                FastCommands.Normalize(e.Name) is
                    "view" or "عرض")
            .OrderBy(e => e.CenterX).FirstOrDefault();

    /// <summary>v51: Reset Layout item in the Help menu.
    /// Exact "reset layout" wins; reset+interface/panels also
    /// accepted. A bare Reset (project/settings) never
    /// matches.</summary>
    public static BbElement? FindResetLayoutMenuItem(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0) =>
        elements.Where(e => e.Enabled && e.HasBounds &&
                IsOnScreen(e, screenWidth, screenHeight) &&
                e.CenterY > 40 &&
                e.Role is "ListItem" or "Text" or "Group" or
                    "MenuItem" or "Button")
            .Where(e =>
            {
                var n = FastCommands.Normalize(e.Name);
                return n.Contains("reset") &&
                    (n.Contains("layout") ||
                     n.Contains("interface") ||
                     n.Contains("panel"));
            })
            .OrderBy(e => FastCommands.Normalize(e.Name) ==
                "reset layout" ? 0 : 1)
            .ThenBy(e => e.CenterY).FirstOrDefault();

    /// <summary>v45: rename field from candidates: an Edit
    /// whose VALUE is the target appended/repeated
    /// (rocketrocket @y586) is the inline rename field even
    /// when unfocused/unlabelled. SetValue THAT exact field;
    /// never type (appending made rocketrocket). Filter/
    /// numeric/File Name edits never match: value must
    /// contain the target.</summary>
    public static BbElement? FindRenameFieldCandidate(
        IReadOnlyList<BbElement> elements, string targetName,
        int screenWidth = 0, int screenHeight = 0)
    {
        var t = FastCommands.Normalize(targetName)
            .Replace(" ", "");
        if (t.Length == 0) return null;
        return elements.Where(e => e.Enabled && e.HasBounds &&
                e.Role is "Edit" or "ComboBox" &&
                !IsFileNameField(e) &&
                IsOnScreen(e, screenWidth, screenHeight) &&
                !FastCommands.Normalize(e.Name)
                    .Contains("filter"))
            .Select(e => (e, v: FastCommands.Normalize(e.Value)
                .Replace(" ", "")))
            .Where(x => x.v.Contains(t))
            .OrderBy(x => x.v == t ? 2 :
                x.v.Replace(t, "").Length == 0 ? 0 : 1)
            .ThenByDescending(x => x.e.CenterY)
            .Select(x => x.e).FirstOrDefault();
    }

    /// <summary>v39: OUTLINER header in the LEFT panel, exact
    /// label, on-screen. Clicking it expands a collapsed panel.</summary>
    public static BbElement? FindOutlinerHeader(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0) =>
        elements.Where(e => e.Enabled &&
                IsOnScreen(e, screenWidth, screenHeight) &&
                !IsTopChrome(e) &&
                (screenWidth <= 0 || e.CenterX < screenWidth / 2) &&
                FastCommands.Normalize(e.Name) is
                    "outliner" or "المخطط" &&
                e.Role is "Text" or "Button" or "Group" or
                    "ListItem" or "TreeItem")
            .OrderBy(e => e.CenterY).FirstOrDefault();

    /// <summary>v39: hover point for scrolling the left outliner
    /// panel: header centre, else left-bottom fallback.</summary>
    public static (int X, int Y) OutlinerPanelPoint(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0)
    {
        var h = FindOutlinerHeader(elements, screenWidth,
            screenHeight);
        if (h is not null) return (h.CenterX,
            Math.Min(screenHeight > 0 ? screenHeight - 80 : 640,
                h.CenterY + 120));
        return (screenWidth > 0 ? screenWidth / 8 : 170,
            screenHeight > 0 ? screenHeight * 3 / 4 : 576);
    }

    public static bool PropertiesPanelOpen(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0) =>
        FindSizeFields(elements, screenWidth, screenHeight)
            .Count >= 2 ||
        elements.Any(e => IsOnScreen(e, screenWidth, screenHeight) &&
            FastCommands.Normalize(e.Name) is
                "size" or "position" or "rotation" or "origin" or
                "pivot" or "الحجم" or "المقاس");

    /// <summary>On-screen controls that open the Element/
    /// properties panel, best first: exact Element/Properties
    /// tab or header, then a header naming them. ONLY labelled
    /// Element/Properties controls qualify (v32 log: a generic
    /// "expand_more" chevron @1351,124 was clicked as the
    /// properties target and opened who-knows-what while
    /// numeric_edits stayed []). Forbidden panels, offscreen
    /// elements and the top menu bar are never candidates; when
    /// this returns empty the host uses the keyboard route
    /// (select the outliner row, Tab through focus) instead of
    /// clicking an unlabelled chevron.</summary>
    public static IReadOnlyList<BbElement> PropertiesPanelTargets(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0)
    {
        int Rank(BbElement e)
        {
            var n = FastCommands.Normalize(e.Name);
            if (n is "element" or "properties" or
                    "element properties" or "cube properties" or
                    "خصائص" or "العنصر")
                return 0;
            if (n.Contains("element") || n.Contains("properties") ||
                n.Contains(FastCommands.Normalize("خصائص")))
                return 1;
            return 2;
        }
        return elements
            .Where(e => e.Enabled && IsOnScreen(e, screenWidth,
                            screenHeight) &&
                        !IsTopMenu(e) &&
                        !IsForbiddenPanelName(e.Name) &&
                        e.Role is "TabItem" or "Button" or "Text" or
                            "Group" or "ListItem" or "TreeItem" &&
                        Rank(e) < 2)
            .OrderBy(Rank)
            .ThenBy(e => e.CenterY)
            .ToList();
    }

    /// <summary>All on-screen Edit/Text elements in the right
    /// panel — logged when resize still finds no Size fields, so
    /// "numeric_edits=[]" shows what the panel actually exposed
    /// (labels included, not just numeric inputs).</summary>
    public static string RightPanelCandidatesNote(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0, int max = 32)
    {
        // v55: prioritise TRANSFORM/ELEMENT labels and numeric
        // fields over filler text -- the old first-20 note cut
        // off at Position, hiding whether Size was captured.
        static int Rank(BbElement e)
        {
            var n = FastCommands.Normalize(e.Name);
            if (n is "transform" or "element" or "size" or
                    "position" or "pivot" or "rotation" or
                    "الحجم" or "المقاس" or "الموضع")
                return 0;
            if (IsNumericField(e)) return 1;
            return 2;
        }
        return CandidatesNote(elements.Where(e => e.Enabled &&
            e.Role is "Edit" or "Text" or "ComboBox" or
                "Spinner" or "Group" &&
            IsOnScreen(e, screenWidth, screenHeight) &&
            (screenWidth <= 0 || e.CenterX > screenWidth / 2))
            .OrderBy(Rank).ThenBy(e => e.CenterY)
            .ThenBy(e => e.CenterX), max);
    }

    /// <summary>Where to hover while scrolling the properties
    /// panel: the panel target itself, else an on-screen
    /// right/bottom property label, else null (host falls back to
    /// a fixed right-panel point). Never a forbidden panel.</summary>
    public static BbElement? PropertiesScrollTarget(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0) =>
        PropertiesPanelTargets(elements, screenWidth, screenHeight)
            .FirstOrDefault() ??
        elements.FirstOrDefault(e => e.Enabled &&
            IsOnScreen(e, screenWidth, screenHeight) &&
            !IsForbiddenPanelName(e.Name) &&
            FastCommands.Normalize(e.Name) is
                "size" or "position" or "rotation" or "origin" or
                "pivot");

    /// <summary>Exact-token name match: "visibility rocket" carries
    /// the token rocket, "rocketrocket" does NOT (v30: rename
    /// appended to the existing text and a contains-check would
    /// have called that verified). Multi-word targets must appear
    /// as an exact consecutive token sequence.</summary>
    public static bool HasExactToken(string name, string target)
    {
        // v56: glyph/private-use chars separate tokens (see
        // NameTokens) — glyph+rocket+glyph+visibility carries
        // the exact token rocket; rocketrocket still does not.
        static string[] Tokens(string s)
        {
            var n = FastCommands.Normalize(s);
            return n.Split(n.Where(c => !char.IsLetterOrDigit(c))
                    .Distinct().ToArray(),
                StringSplitOptions.RemoveEmptyEntries);
        }
        var have = Tokens(name);
        var want = Tokens(target);
        if (want.Length == 0 || have.Length < want.Length)
            return false;
        for (var i = 0; i + want.Length <= have.Length; i++)
            if (have.Skip(i).Take(want.Length).SequenceEqual(want))
                return true;
        return false;
    }

    /// <summary>Outliner rows that could be the cube/mesh, best
    /// first. Hard geometry gate (v34): Y &gt;= 400 ONLY, and no
    /// element with Y &lt; 120 (menu + mode-tab chrome band) ever
    /// qualifies — the glyph Paint tab @1181,69 was selected as
    /// the cube because ranking preferred the bottom panel but
    /// never forbade the top. Bounds-less rows are excluded
    /// (unverifiable geometry). Candidates are also ON-SCREEN
    /// ONLY when the screen size is known (v32 log: an offscreen
    /// list_armature_bones row @1202,1007 on a 768px screen was
    /// picked; GlideClick then refused it and the workflow
    /// stalled). Armature, Tools/Sessions/Resources and mode
    /// tabs (glyph forms included) are chrome, never candidates.
    /// Within the gate, preferred zone is the outliner proper:
    /// centre y 500-700 and x left of ~900 (scaled), where the
    /// rocket/cube row lives; exact target token there wins,
    /// then cube/mesh/visibility rows there, then other rows
    /// at Y &gt;= 400.</summary>
    public static IReadOnlyList<BbElement> OutlinerCandidates(
        IReadOnlyList<BbElement> elements, string targetName = "",
        int screenWidth = 0, int screenHeight = 0)
    {
        var wanted = FastCommands.Normalize(targetName);
        bool OnScreen(BbElement e) =>
            (screenWidth <= 0 && screenHeight <= 0) ||
            IsOnScreen(e, screenWidth, screenHeight);
        bool ListRole(BbElement e) =>
            e.Role is "TreeItem" or "ListItem" or "DataItem";
        var rows = elements
            .Where(e => e.Enabled && ListRole(e) &&
                        !IsChrome(e.Name) && !IsModeTab(e) &&
                        IsOutlinerZone(e) && OnScreen(e))
            .ToList();
        if (rows.Count == 0)
        {
            // Electron sometimes exposes outliner rows as plain
            // Group/Text. Only accept those in the left panel, at
            // Y >= 400 like list rows, and only when the name
            // says cube/mesh/bone or it is a visibility row — a
            // generic label is not evidence enough to click, and
            // top chrome (Y < 120, incl. the Mesh menu and the
            // glyph Paint tab) is excluded by IsOutlinerZone.
            rows = elements.Where(e => e.Enabled &&
                e.Role is "Group" or "Text" && !IsChrome(e.Name) &&
                !IsModeTab(e) && IsOutlinerZone(e) && OnScreen(e) &&
                (IsElementName(e.Name) ||
                 FastCommands.Normalize(e.Name)
                     .Contains("visibility")) &&
                (screenWidth <= 0 ||
                 e.X + e.Width <= screenWidth * 2 / 5)).ToList();
        }
        // Outliner zone on the reference 1366x768 layout:
        // y 500-700, x < 900; scale the x bound with screen width.
        var zoneRight = screenWidth > 0
            ? Math.Min(900, screenWidth * 2 / 3 + 60) : 900;
        bool Preferred(BbElement e) => e.HasBounds &&
            e.CenterY is >= 500 and <= 700 &&
            e.CenterX < zoneRight;
        int Rank(BbElement e)
        {
            var n = FastCommands.Normalize(e.Name);
            var exact = wanted.Length > 0 &&
                HasExactToken(e.Name, targetName);
            var elementRow = IsElementName(e.Name) ||
                n.Contains("visibility") ||
                (wanted.Length > 0 && n.Contains(wanted));
            // v42: cuboid rows before mesh rows — a mesh has
            // no Size, so selecting/renaming it can never
            // finish a resize, even if it carries the name.
            var cuboid = IsCuboidRow(e, targetName);
            var mesh = IsMeshRow(e);
            if (cuboid && exact) return 0;
            if (cuboid && Preferred(e)) return 1;
            if (cuboid) return 2;
            if (exact && !mesh && Preferred(e)) return 3;
            if (exact && !mesh) return 4;
            if (elementRow && !mesh && Preferred(e)) return 5;
            if (elementRow && !mesh && e.HasBounds &&
                e.CenterX < zoneRight) return 6;
            if (Preferred(e) && !mesh) return 7;
            if (!mesh) return 8;
            return 9;
        }
        return rows
            .OrderBy(Rank)
            .ThenBy(e => e.HasBounds ? e.Y : int.MaxValue)
            .ToList();
    }

    private static bool IsElementName(string name)
    {
        var n = FastCommands.Normalize(name);
        return n.Contains("cube") || n.Contains("mesh") ||
               n.Contains("bone") ||
               n.Contains(FastCommands.Normalize("مكعب"));
    }

    /// <summary>The one outliner element to rename, or null when
    /// there is no honest candidate (caller logs candidates and
    /// falls back to the model — never clicks a guess).</summary>
    public static BbElement? FindOutlinerElement(
        IReadOnlyList<BbElement> elements, string targetName = "",
        int screenWidth = 0, int screenHeight = 0)
    {
        if (!EditorOpen(elements)) return null;
        var rows = OutlinerCandidates(elements, targetName,
            screenWidth, screenHeight);
        // Every candidate has bounds at Y >= 400 (v34 gate), so
        // the best-ranked row is directly clickable; no candidate
        // means null — never a top-chrome guess.
        return rows.FirstOrDefault();
    }

    /// <summary>The new-project dialog's "File Name" field names
    /// the PROJECT file, not the cube — "file name" contains
    /// "name", so it must never serve as the rename field or as
    /// rename verification (v32).</summary>
    public static bool IsFileNameField(BbElement e)
    {
        var n = FastCommands.Normalize(e.Name);
        return n.Contains("file name") || n.Contains("filename") ||
               n.Contains("project name");
    }

    /// <summary>New-project dialog open (File Name + Format /
    /// Create New Model): no cube exists yet, so nothing in this
    /// snapshot can verify a cube rename.</summary>
    public static bool IsNewProjectDialog(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0)
    {
        // Electron keeps hidden panels in UIA: a File Name field
        // scrolled offscreen / bounds-less is not an open dialog
        // and must not suppress Add Cube (v36). Visible only:
        // bounds required, on-screen when the screen is known.
        bool Visible(BbElement e) => e.Enabled && e.HasBounds &&
            (screenWidth <= 0 && screenHeight <= 0 ||
             IsOnScreen(e, screenWidth, screenHeight));
        return elements.Any(e => Visible(e) &&
                   IsFileNameField(e)) &&
               elements.Any(e =>
               {
                   if (!Visible(e)) return false;
                   var n = FastCommands.Normalize(e.Name);
                   return n is "format" or "create new model" or
                              "generic model" or "new project";
               });
    }

    /// <summary>The Name property field (Edit labelled name/الاسم),
    /// the rename route when inline rename does not open. The
    /// new-project File Name field is excluded; an exact "name"
    /// label wins over a containing one.</summary>
    public static BbElement? FindNameField(
        IReadOnlyList<BbElement> elements)
    {
        var labelled = elements.Where(e => e.Enabled &&
                e.Role == "Edit" && !IsFileNameField(e) &&
                (FastCommands.Normalize(e.Name).Contains("name") ||
                 FastCommands.Normalize(e.Name).Contains(
                     FastCommands.Normalize("اسم"))))
            .OrderBy(e => FastCommands.Normalize(e.Name) is
                "name" or "الاسم" ? 0 : 1)
            .FirstOrDefault();
        if (labelled is not null) return labelled;
        // Blockbench shape: a "Name" Text label beside an unnamed
        // Edit on the same row. A "File Name" label never counts.
        var label = elements.FirstOrDefault(e => e.HasBounds &&
            e.Role is "Text" or "Group" && !IsFileNameField(e) &&
            FastCommands.Normalize(e.Name) is "name" or "الاسم");
        if (label is null) return null;
        return elements.Where(e => e.Enabled && e.Role == "Edit" &&
                e.HasBounds && !IsFileNameField(e) &&
                Math.Abs(e.CenterY - label.CenterY) <= 20 &&
                e.CenterX >= label.CenterX)
            .OrderBy(e => e.CenterX).FirstOrDefault();
    }

    /// <summary>Focused Edit after double-click/F2 = inline rename
    /// input. The Document/canvas is never an Edit, so this cannot
    /// repeat the v26 type-into-canvas failure; the focused File
    /// Name field of the new-project dialog is not inline rename.</summary>
    public static BbElement? FindInlineRenameInput(
        IReadOnlyList<BbElement> elements) =>
        elements.FirstOrDefault(e => e.Focused && e.Enabled &&
            e.Role is "Edit" or "ComboBox" && !IsFileNameField(e));

    /// <summary>Every numeric Edit/Spinner/ComboBox in the
    /// snapshot — logged verbatim when resize cannot find its
    /// fields, so "fields=0" is diagnosable (v30 log had a single
    /// Edit@242,633 candidate and no values at all).</summary>
    public static IReadOnlyList<BbElement> NumericEdits(
        IReadOnlyList<BbElement> elements) =>
        elements.Where(IsNumericField).ToList();

    public static string NumericEditCandidatesNote(
        IReadOnlyList<BbElement> elements, int max = 20) =>
        CandidatesNote(NumericEdits(elements), max);

    /// <summary>Size X/Y/Z input elements, in X order. Three
    /// routes, best evidence first:
    ///  1. Geometry (v30): a row of numeric edits in the
    ///     right/bottom properties panel (bottom y&gt;500 or right
    ///     half), clustered by Y, preferring the row beside/under
    ///     the Size label. Document order alone failed: the
    ///     snapshot walk does not guarantee the Size label precedes
    ///     its inputs, and with no cube selected the properties
    ///     panel shows no Size row at all (host selects first).
    ///  2. Numeric inputs after the Size label in document order.
    ///  3. Numeric edits whose name says size/width/height/depth.
    /// The longest route wins; geometry wins ties.</summary>
    public static IReadOnlyList<BbElement> FindSizeFields(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0)
    {
        // Scrolled-out panel content stays in UIA below the window
        // (place_cube y=1943); its numeric edits are not clickable
        // Size fields and must not verify a resize either.
        if (screenWidth > 0 || screenHeight > 0)
            elements = elements.Where(e => !e.HasBounds ||
                IsOnScreen(e, screenWidth, screenHeight)).ToList();
        static bool Numeric(BbElement e) => IsNumericField(e);
        var sizeLabel = elements.FirstOrDefault(e =>
            FastCommands.Normalize(e.Name) is
                "size" or "الحجم" or "المقاس");

        // 1) Geometry: numeric-edit rows in the properties panel.
        var width = screenWidth > 0 ? screenWidth
            : elements.Where(e => e.HasBounds)
                .Select(e => e.X + e.Width).DefaultIfEmpty(0).Max();
        var panel = NumericEdits(elements).Where(e => Numeric(e) &&
            e.HasBounds &&
            (e.CenterY > 500 ||
             (width > 0 && e.CenterX > width / 2))).ToList();
        var rows = new List<List<BbElement>>();
        foreach (var e in panel.OrderBy(e => e.CenterY)
                     .ThenBy(e => e.CenterX))
        {
            var row = rows.FirstOrDefault(r =>
                Math.Abs(r[0].CenterY - e.CenterY) <= 14);
            if (row is null) rows.Add(row = new List<BbElement>());
            row.Add(e);
        }
        var otherLabels = elements.Where(e => e.HasBounds &&
            FastCommands.Normalize(e.Name) is
                "position" or "pivot" or "rotation" or
                "origin" or "الموضع").ToList();
        var geometry = rows
            .Where(r => r.Count >= 2 &&
                // v54: Position/Pivot/Rotation row is not Size
                !(otherLabels.Any(l =>
                    Math.Abs(l.CenterY - r[0].CenterY) <= 40) &&
                  !(sizeLabel is { HasBounds: true } &&
                    Math.Abs(sizeLabel.CenterY - r[0].CenterY)
                        <= 40)))
            .Select(r => r.OrderBy(e => e.CenterX).Take(3).ToList())
            .OrderByDescending(r => sizeLabel is { HasBounds: true } &&
                Math.Abs(sizeLabel.CenterY - r[0].CenterY) <= 40)
            .ThenByDescending(r => r.Count == 3)
            .ThenBy(r => sizeLabel is { HasBounds: true }
                ? Math.Abs(sizeLabel.CenterY - r[0].CenterY)
                : r[0].CenterY)
            .FirstOrDefault() ?? new List<BbElement>();

        // 2) Document order after the Size label.
        var sizeAt = sizeLabel is null ? -1
            : elements.ToList().IndexOf(sizeLabel);
        var fields = new List<BbElement>();
        if (sizeAt >= 0)
        {
            for (var i = sizeAt + 1;
                 i < elements.Count && fields.Count < 3; i++)
            {
                if (fields.Count > 0 &&
                    elements[i].Role is "Text" or "Group" &&
                    elements[i].Name.Length > 0 && !Numeric(elements[i]))
                    break; // numeric-name fields pass Numeric()
                if (Numeric(elements[i])) fields.Add(elements[i]);
            }
        }
        if (geometry.Count >= fields.Count && geometry.Count > 0)
            return geometry;
        if (fields.Count > 0) return fields;

        // 3) Named size inputs.
        foreach (var e in elements)
        {
            var name = FastCommands.Normalize(e.Name);
            if ((name.Contains("size") || name.Contains("width") ||
                 name.Contains("height") || name.Contains("depth") ||
                 name.Contains("حجم")) && Numeric(e))
                fields.Add(e);
        }
        return fields;
    }

    /// <summary>Values to write into the size fields: explicit
    /// target (one value = uniform cube, written to all fields),
    /// else direction from baseline (bigger = double, smaller =
    /// half, never below 1). Empty = nothing honest to write.</summary>
    public static IReadOnlyList<double> EffectiveTargetSize(
        BlockbenchTaskState state, IReadOnlyList<double>? baseline,
        int fieldCount)
    {
        if (!state.ResizeAsked || fieldCount <= 0)
            return Array.Empty<double>();
        if (state.TargetSize.Count > 0)
        {
            var values = state.TargetSize.Take(fieldCount).ToList();
            while (values.Count < fieldCount &&
                   state.TargetSize.Count == 1)
                values.Add(state.TargetSize[0]);
            return values;
        }
        if (state.ResizeDirection == 0 ||
            baseline is not { Count: > 0 })
            return Array.Empty<double>();
        return baseline.Take(fieldCount).Select(v =>
            state.ResizeDirection > 0
                ? Math.Max(v * 2, v + 1)
                : Math.Max(1, v / 2)).ToList();
    }

    /// <summary>Compact candidate list for the log when the
    /// workflow cannot proceed: role:name@x,y, capped, so a failed
    /// deterministic attempt is diagnosable from the log alone.</summary>
    public static string CandidatesNote(
        IEnumerable<BbElement> elements, int max = 12) =>
        string.Join(" | ", elements.Take(max).Select(e =>
            $"{e.Role}:{(e.Name.Length > 24 ? e.Name[..24] : e.Name)}" +
            (e.Value.Length > 0 ? $"={e.Value}" : "") +
            (e.HasBounds ? $"@{e.X},{e.Y}" : "@nobounds")));
}
