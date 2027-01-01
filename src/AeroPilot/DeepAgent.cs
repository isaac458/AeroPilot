using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using AeroPilot.Core;

namespace AeroPilot;

/// <summary>
/// The deep lane, background thread only. Each model round returns a SHORT
/// SAFE BATCH (e.g. click + type + Enter) plus the expected result; the
/// batch is validated whole by code gates, truncated at the first click
/// after a mutation, executed preferring UIA patterns over the mouse, and
/// verified ONCE against the expected state — visible change alone never
/// counts. Hard round/deadline caps. Never blocks voice or UI.
/// </summary>
public sealed class DeepAgent
{
    private readonly AppSettings _settings;
    private readonly StageLog _log;
    private readonly Func<string, Task<bool>> _approve;
    private readonly ArrowOverlay? _arrow;
    // Per-round model budget: 15 s, retried ONCE on timeout (logged
    // deep_model_timeout). The old flat 25 s HttpClient timeout
    // stopped the whole task with no retry and no log line.
    private static readonly HttpClient Http = new()
        { Timeout = Timeout.InfiniteTimeSpan };
    private const int ModelRoundTimeoutMs = 15_000;
    private string _lastError = "";
    // v77: live-discovered tool catalogs, cached per app for
    // the whole session (Word/Excel/Paint/Blockbench/unknown).
    private static readonly AppToolRegistry Tools = new();

    /// <summary>Per-task launch guards. OpenAttempted is keyed by
    /// normalized app name (not coords): one open / redirected icon
    /// double-click per app per task, verified against the
    /// foreground title; a mismatch stops the task and the launch
    /// is never repeated with different coordinates. DoubleAttempted
    /// is the same guard for ordinary labelled double-clicks
    /// (desktop folders/files): never repeat the same double.</summary>
    private sealed class RunState
    {
        public HashSet<string> OpenAttempted { get; } = new();
        public HashSet<string> DoubleAttempted { get; } = new();
        // Drawing evidence: a drag executed OK and the screen visibly
        // changed (weak verify). The model drew 3 red circles then
        // kept re-proposing the drag until repeat-stop instead of
        // done — with this evidence, a repeated drag / unverified
        // done is accepted as done, never redrawn.
        public bool DrawVisible { get; set; }
        // Typing evidence + cap: deep typed the same clause 15+
        // times (field_missing_text verify, varying text dodged the
        // repeat gate) and burned the Gemini 15/min quota. After a
        // type lands (TypeFocus readback verified, or screen changed)
        // a repeat type / unverified done is accepted as done, and
        // no target gets more than 2 type actions per task.
        public bool TypeVisible { get; set; }
        // Press evidence: a shortcut press (alt+tab/ctrl+c/...) often
        // has no visible verify (copy) or only weak change, so the
        // model re-proposed it until repeat-stop. Once a press ran
        // OK, a repeat press / unverified done is accepted as done.
        public bool PressDone { get; set; }
        public string LastPressKeys { get; set; } = "";
        public bool LastTypeVerified { get; set; }
        public Dictionary<string, int> TypeCounts { get; } = new();
        // Draw phase machine + per-path delete approvals (v24).
        public DrawTaskState Draw { get; set; } = new("");
        // Blockbench rename/resize: verified from UIA name/size
        // readback only; baseline size captured on first snapshot.
        public BlockbenchTaskState Blockbench { get; set; } = new("");
        public IReadOnlyList<double>? BlockbenchBaseline { get; set; }
        // Deterministic Blockbench workflow (v29): attempts are
        // capped and keyed by what was missing, so a not-yet-created
        // cube retries after the model creates it, but a genuinely
        // absent element does not loop code-side every round.
        public int BbWorkflowAttempts { get; set; }
        public string BbWorkflowLastMissing { get; set; } = "";
        // v35: deterministic Add Cube runs once per task, so a
        // row the snapshot still misses cannot spawn cubes.
        public bool BbCubeAddAttempted { get; set; }
        // CapCut edit: UIA-evidence verification only (v27).
        public CapCutTaskState CapCut { get; set; } = new("");
        public List<string>? CapCutBaseline { get; set; }
        public int CapCutWorkflowAttempts { get; set; }
        // v62 deterministic Office (Word title / Excel table).
        public int OfficeWorkflowAttempts { get; set; }
        public int DrawWorkflowAttempts { get; set; }
        // v85 generic planner cache + recolour edit target.
        public IReadOnlyList<PlanPart>? DrawPlan { get; set; }
        public bool DrawPlanAsked { get; set; }
        public bool CleanCanvasDone { get; set; }
        // v79: clean ONCE per draw command. v78 re-ran the
        // whole Ctrl+N/menu sequence every workflow round
        // when the blank gate kept failing.
        public bool CleanCanvasAttempted { get; set; }
        public bool ExploredUnknownApp { get; set; }
        public bool TargetOpenAttempted { get; set; }
        public string Request { get; set; } = "";
        public OfficeWorkflow.WordTask? OfficeWord { get; set; }
        public OfficeWorkflow.ExcelTask? OfficeExcel { get; set; }
        public HashSet<string> ApprovedDeletePaths { get; } =
            new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>One executed action. Fatal is a stop-and-report
    /// message (open mismatch/unverified, repeat launch, ambiguous
    /// app): the batch and the whole deep task end with it instead
    /// of another model round re-proposing the same step.</summary>
    private sealed record ExecOutcome(bool Ok, string? Fatal = null);

    private ActionBatch? Fail(string stage, string message)
    {
        _lastError = $"{stage}: {message}";
        var clean = message.Replace('\n', ' ').Replace('\r', ' ');
        if (clean.Length > 200) clean = clean[..200];
        _log.Line("deep_error", $"stage={stage} message={clean}");
        return null;
    }

    public DeepAgent(AppSettings settings, StageLog log, Func<string, Task<bool>> approve,
        ArrowOverlay? arrow = null)
    {
        _settings = settings; _log = log; _approve = approve; _arrow = arrow;
    }

    private static List<BbElement> Bb(UiaSnapshot snapshot) =>
        snapshot.Elements.Select(e => new BbElement(e.Name, e.Role,
            e.Value, e.Focused, e.Enabled, e.Id,
            e.X, e.Y, e.Width, e.Height, e.Selected)).ToList();

    private static bool IsBlockbenchForeground(UiaSnapshot snapshot) =>
        snapshot.ForegroundTitle.Contains("Blockbench",
            StringComparison.OrdinalIgnoreCase) ||
        (NativeInput.ForegroundInfo() is { } fg && !fg.IsSelf &&
         (fg.ProcessName.Contains("blockbench",
              StringComparison.OrdinalIgnoreCase) ||
          fg.Title.Contains("Blockbench",
              StringComparison.OrdinalIgnoreCase)));

    /// <summary>Deterministic Blockbench rename/resize (v29), no
    /// model round: outliner row → click → double-click (F2 if no
    /// inline input) → type name → Enter → read name back; Size
    /// fields → click each (value auto-selected) → type → Enter →
    /// read values back. Returns the Done message only on UIA
    /// verification; null = honest fallback to the model, with the
    /// candidates logged so the failure is diagnosable.</summary>
    private string? TryBlockbenchWorkflow(RunState state, int screenW,
        int screenH, CancellationToken ct)
    {
        var bb = state.Blockbench;
        // v55: 800 cap, breadth-first, budget to fill it --
        // TRANSFORM Size sat past the 400 DFS cap.
        UiaSnapshot Fresh() => UiaTree.ReadSnapshot(
            BlockbenchWorkflow.SnapshotMaxElements,
            forceFresh: true,
            budgetMs: BlockbenchWorkflow.SnapshotBudgetMs,
            breadthFirst: true);
        void GlideClick(BbElement el, bool dbl = false)
        {
            // Never click (or clamp-click) scrolled-out content:
            // Electron keeps it in UIA below the window (v31
            // place_cube centre y=1943 on a 768px screen).
            if (!BlockbenchWorkflow.IsOnScreen(el, screenW, screenH))
            {
                _log.Line("deep_bb_workflow",
                    "stage=click_offscreen_refused el=" +
                    $"{el.Role}:{PointerTag.Short(el.Name)} " +
                    $"@{el.CenterX},{el.CenterY} " +
                    $"screen={screenW}x{screenH}");
                return;
            }
            _log.Line("pointer_glide",
                $"x={el.CenterX} y={el.CenterY} " +
                $"label={PointerTag.Short(el.Name)}");
            _arrow?.GlideTo(el.CenterX, el.CenterY, el.Name);
            Thread.Sleep(220);
            NativeInput.ClickAt(el.CenterX, el.CenterY, dbl: dbl);
            _arrow?.ClickPulse();
        }
        void GlideClickPoint(int x, int y, string label)
        {
            if (x < 0 || y < 0 || x >= screenW || y >= screenH)
            {
                _log.Line("deep_bb_workflow",
                    $"stage=click_offscreen_refused point={x},{y} " +
                    $"screen={screenW}x{screenH}");
                return;
            }
            _log.Line("pointer_glide", $"x={x} y={y} label={label}");
            _arrow?.GlideTo(x, y, label);
            Thread.Sleep(220);
            NativeInput.ClickAt(x, y);
            _arrow?.ClickPulse();
        }
        // v42: rename/size via UIA ValuePattern SetValue exact —
        // typing appends in Electron inline inputs (rocketrocket);
        // SetValue replaces the whole value, then read back.
        bool TrySetBbValue(UiaSnapshot snap, BbElement field,
            string value) =>
            BlockbenchWorkflow.IsRenameSetValueField(field) &&
            snap.ById(field.Id) is { } uia &&
            snap.TrySetValue(uia, value);
        static string Num(double v) => v.ToString("0.###",
            System.Globalization.CultureInfo.InvariantCulture);

        var snapshot = Fresh();
        // v44: after SetValue+Enter, BLUR by clicking the
        // cuboid outliner row (commits the Electron field),
        // then poll fresh snapshots until the ROW itself
        // carries the exact name. Field-only exactness is
        // not verification.
        bool PollRenameVerified(string method)
        {
            snapshot = Fresh();
            var blurRow = BlockbenchWorkflow.FindCuboidRow(
                Bb(snapshot), bb.TargetName, screenW, screenH);
            if (blurRow is { HasBounds: true })
            {
                _log.Line("deep_bb_workflow",
                    "stage=rename_blur el=" +
                    $"{blurRow.Role}:" +
                    $"{PointerTag.Short(blurRow.Name)} " +
                    $"@{blurRow.CenterX},{blurRow.CenterY}");
                GlideClick(blurRow);
                Thread.Sleep(350);
            }
            else
            {
                NativeInput.Press("tab");
                Thread.Sleep(300);
            }
            for (var t = 0; t < 6; t++)
            {
                snapshot = Fresh();
                var els = Bb(snapshot);
                var ok = BlockbenchWorkflow
                    .RenameVerifiedAfterSetValue(els,
                        bb.TargetName, screenW, screenH);
                _log.Line("deep_bb_rename",
                    $"verified={ok} method={method} " +
                    $"try={t} name={bb.TargetName} " +
                    "field_value=" + PointerTag.Short(
                        BlockbenchWorkflow.FindNameField(els)
                            ?.Value ?? "") +
                    " row=" + (BlockbenchWorkflow.FindCuboidRow(
                        els, bb.TargetName, screenW, screenH)
                        is { } r
                        ? PointerTag.Short(r.Name) : "none"));
                if (ok) return true;
                Thread.Sleep(300);
            }
            return false;
        }
        // v46 screenshot: an Add Mesh dialog (Shape Cuboid /
        // Diameter / Height, Confirm/Cancel) is already open
        // over the editor, cube rows "rocket" behind it. It
        // blocks every click below and confirming it would
        // create a mesh (no Size). Cancel it FIRST, before
        // baseline/Edit mode/add/rename/resize.
        if (BlockbenchWorkflow.IsAddMeshDialog(Bb(snapshot),
                screenW, screenH))
        {
            ct.ThrowIfCancellationRequested();
            var cancel = BlockbenchWorkflow.FindCancelButton(
                Bb(snapshot), screenW, screenH);
            _log.Line("deep_bb_workflow",
                "stage=add_mesh_cancel_first cancel=" +
                (cancel is null ? "escape" :
                    $"{cancel.Role}:" +
                    $"{PointerTag.Short(cancel.Name)}" +
                    $"@{cancel.CenterX},{cancel.CenterY}"));
            if (cancel is not null) GlideClick(cancel);
            else NativeInput.Press("escape");
            Thread.Sleep(500);
            snapshot = Fresh();
            _log.Line("deep_bb_workflow",
                "stage=add_mesh_cancel_first_state dialog=" +
                $"{BlockbenchWorkflow.IsAddMeshDialog(Bb(snapshot), screenW, screenH)} " +
                "editor=" +
                $"{BlockbenchWorkflow.EditorOpen(Bb(snapshot))}");
        }
        state.BlockbenchBaseline ??=
            BlockbenchTaskState.SizeFieldValues(Bb(snapshot));
        _log.Line("deep_bb_workflow",
            $"stage=start attempt={state.BbWorkflowAttempts} " +
            $"rename={bb.TargetName} resize={bb.ResizeAsked} " +
            $"editor={BlockbenchWorkflow.EditorOpen(Bb(snapshot))}");

        // New-project dialog FIRST (v37): Confirm it in code,
        // then fall through to Edit mode + add_cube in this same
        // attempt. Before, the dialog silently skipped Edit mode,
        // blocked add_cube (reason=new_project_dialog), and the
        // model had to spend a round clicking Confirm — or died
        // on a 503 with no project created.
        var confirmDecision = BlockbenchWorkflow
            .DecideNewProjectConfirm(Bb(snapshot), screenW, screenH);
        _log.Line("deep_bb_workflow",
            "stage=new_project_confirm_decision " +
            $"should_confirm={confirmDecision.ShouldConfirm} " +
            $"reason={confirmDecision.Reason} " +
            $"dialog={confirmDecision.Dialog} " +
            "button=" + (confirmDecision.Button is null ? "none" :
                $"{confirmDecision.Button.Role}:" +
                $"{PointerTag.Short(confirmDecision.Button.Name)}" +
                $"@{confirmDecision.Button.CenterX}," +
                $"{confirmDecision.Button.CenterY}"));
        if (confirmDecision.Dialog && !confirmDecision.ShouldConfirm)
            _log.Line("deep_bb_workflow",
                "stage=new_project_confirm_none candidates=[" +
                BlockbenchWorkflow.CandidatesNote(
                    Bb(snapshot).Where(e =>
                        FastCommands.Normalize(e.Name)
                            .Contains("confirm") ||
                        FastCommands.Normalize(e.Name)
                            .Contains("cancel"))) + "]");
        if (confirmDecision.ShouldConfirm &&
            confirmDecision.Button is { } confirmBtn)
        {
            ct.ThrowIfCancellationRequested();
            _log.Line("deep_bb_workflow",
                "stage=new_project_confirm target=" +
                $"{confirmBtn.Role}:" +
                $"{PointerTag.Short(confirmBtn.Name)} " +
                $"@{confirmBtn.CenterX},{confirmBtn.CenterY}");
            GlideClick(confirmBtn);
            Thread.Sleep(600);
            snapshot = Fresh();
            if (state.BlockbenchBaseline is null ||
                state.BlockbenchBaseline.Count == 0)
                state.BlockbenchBaseline =
                    BlockbenchTaskState.SizeFieldValues(
                        Bb(snapshot));
            _log.Line("deep_bb_workflow",
                "stage=new_project_confirm_state dialog=" +
                $"{BlockbenchWorkflow.IsNewProjectDialog(Bb(snapshot), screenW, screenH)} " +
                "editor=" +
                $"{BlockbenchWorkflow.EditorOpen(Bb(snapshot))} " +
                "add_button=" +
                $"{BlockbenchWorkflow.FindAddCubeButton(Bb(snapshot), screenW, screenH) is not null}");
        }

        // Edit mode FIRST (v33): the workflow had selected the
        // Paint mode tab, and in Paint/Animate mode there are
        // no Size fields to find. Click deployed_code/Edit
        // before touching the outliner, then re-read. Skipped
        // while the new-project dialog is open (no cube yet,
        // and a click outside it helps nothing) and on the
        // splash screen (no mode tabs / editor yet).
        if (!BlockbenchWorkflow.IsNewProjectDialog(Bb(snapshot), screenW, screenH))
        {
            ct.ThrowIfCancellationRequested();
            var modeTabs = Bb(snapshot)
                .Where(BlockbenchWorkflow.IsModeTab).ToList();
            var editTab = BlockbenchWorkflow.FindEditModeTab(
                Bb(snapshot), screenW, screenH);
            if (editTab is not null &&
                (BlockbenchWorkflow.EditorOpen(Bb(snapshot)) ||
                 modeTabs.Any(e =>
                     BlockbenchWorkflow.ModeOf(e) != "edit")))
            {
                _log.Line("deep_bb_workflow",
                    "stage=edit_mode target=" +
                    $"{editTab.Role}:{PointerTag.Short(editTab.Name)} " +
                    $"@{editTab.CenterX},{editTab.CenterY} " +
                    "mode_tabs=[" +
                    BlockbenchWorkflow.CandidatesNote(modeTabs) +
                    "]");
                GlideClick(editTab);
                Thread.Sleep(450);
                snapshot = Fresh();
                if (state.BlockbenchBaseline is null ||
                    state.BlockbenchBaseline.Count == 0)
                    state.BlockbenchBaseline =
                        BlockbenchTaskState.SizeFieldValues(
                            Bb(snapshot));
                _log.Line("deep_bb_workflow",
                    "stage=edit_mode_state editor=" +
                    $"{BlockbenchWorkflow.EditorOpen(Bb(snapshot))} " +
                    "size_fields=" +
                    $"{BlockbenchWorkflow.FindSizeFields(Bb(snapshot), screenW, screenH).Count}");
            }
            else
                _log.Line("deep_bb_workflow",
                    "stage=edit_mode_none editor=" +
                    $"{BlockbenchWorkflow.EditorOpen(Bb(snapshot))} " +
                    "mode_tabs=[" +
                    BlockbenchWorkflow.CandidatesNote(modeTabs) +
                    "]");
        }

        // v39: no outliner candidates -> expand/scroll the LEFT
        // outliner panel and re-snapshot before deciding add.
        if (BlockbenchWorkflow.EditorOpen(Bb(snapshot)) &&
            BlockbenchWorkflow.OutlinerCandidates(Bb(snapshot),
                bb.TargetName, screenW, screenH).Count == 0)
        {
            ct.ThrowIfCancellationRequested();
            var header = BlockbenchWorkflow.FindOutlinerHeader(
                Bb(snapshot), screenW, screenH);
            _log.Line("deep_bb_workflow",
                "stage=outliner_expand header=" + (header is null
                    ? "none" : $"{header.Role}:" +
                      $"{PointerTag.Short(header.Name)}" +
                      $"@{header.CenterX},{header.CenterY}"));
            if (header is not null) { GlideClick(header);
                Thread.Sleep(400); snapshot = Fresh(); }
            for (var i = 0; i < 2 &&
                 BlockbenchWorkflow.OutlinerCandidates(
                     Bb(snapshot), bb.TargetName, screenW,
                     screenH).Count == 0; i++)
            {
                var (ox, oy) = BlockbenchWorkflow
                    .OutlinerPanelPoint(Bb(snapshot), screenW,
                        screenH);
                var notches = i == 0 ? -5 : 5;
                _log.Line("deep_bb_workflow",
                    $"stage=outliner_scroll x={ox} y={oy} " +
                    $"notches={notches} step={i}");
                _arrow?.GlideTo(ox, oy, "outliner");
                NativeInput.HoverAt(ox, oy);
                Thread.Sleep(150);
                NativeInput.Scroll(notches);
                Thread.Sleep(400);
                snapshot = Fresh();
            }
            _log.Line("deep_bb_workflow",
                "stage=outliner_expand_state candidates=" +
                $"{BlockbenchWorkflow.OutlinerCandidates(Bb(snapshot), bb.TargetName, screenW, screenH).Count}");
        }

        // v76 complete rocket: five named cuboids built in
        // code (body/nose/2 fins/window), each renamed exactly
        // and Size+Position set + read back while selected.
        // The old "rocket" was one enlarged cube; a design
        // request must never be claimed by that path. Existing
        // exact part rows are reused and corrected (idempotent
        // rerun), a generic cube/cuboid row is repurposed
        // before adding another, mesh rows are never used.
        if (bb.IsRocketDesign)
        {
            var missing0 = BlockbenchRocket.MissingParts(
                Bb(snapshot), screenW, screenH);
            _log.Line("deep_bb_workflow",
                "stage=rocket_start parts=" +
                $"{BlockbenchRocket.Parts.Count} editor=" +
                $"{BlockbenchWorkflow.EditorOpen(Bb(snapshot))} " +
                "missing=[" + string.Join(",",
                    missing0.Select(p => p.Name)) + "]");
            if (!BlockbenchWorkflow.EditorOpen(Bb(snapshot)))
            {
                _log.Line("deep_bb_workflow",
                    "stage=rocket_editor_closed fallback=model");
                return null;
            }
            BbElement? RocketGenericRow() =>
                BlockbenchWorkflow.OutlinerCandidates(
                        Bb(snapshot), "", screenW, screenH)
                    .FirstOrDefault(e =>
                        !BlockbenchWorkflow.IsMeshRow(e) &&
                        (BlockbenchWorkflow.HasExactToken(
                             e.Name, "cube") ||
                         BlockbenchWorkflow.HasExactToken(
                             e.Name, "cuboid")) &&
                        !BlockbenchRocket.Parts.Any(p =>
                            BlockbenchWorkflow.HasExactToken(
                                e.Name, p.Name)));
            bool RocketAddCuboid(RocketPart part)
            {
                var addBtn = BlockbenchWorkflow
                    .FindAddCubeButton(Bb(snapshot),
                        screenW, screenH);
                if (addBtn is null)
                {
                    _log.Line("deep_bb_workflow",
                        "stage=rocket_add_none part=" +
                        $"{part.Name} candidates=[" +
                        BlockbenchWorkflow.CandidatesNote(
                            Bb(snapshot).Where(e =>
                                FastCommands.Normalize(e.Name)
                                    .Contains("add"))) + "]");
                    return false;
                }
                var dropdown = BlockbenchWorkflow
                    .FindAddDropdownButton(Bb(snapshot), addBtn,
                        screenW, screenH);
                var (dx, dy) = dropdown is not null
                    ? (dropdown.CenterX, dropdown.CenterY)
                    : BlockbenchWorkflow.AddDropdownPoint(addBtn);
                _log.Line("deep_bb_workflow",
                    $"stage=rocket_add_dropdown part={part.Name} " +
                    $"@{dx},{dy}");
                GlideClickPoint(dx, dy, "add dropdown");
                Thread.Sleep(500);
                snapshot = Fresh();
                var menuItem = BlockbenchWorkflow
                    .FindCuboidMenuItem(Bb(snapshot), screenW,
                        screenH);
                if (menuItem is not null)
                {
                    _log.Line("deep_bb_workflow",
                        "stage=rocket_add_cuboid part=" +
                        $"{part.Name} item=" +
                        $"{PointerTag.Short(menuItem.Name)}");
                    GlideClick(menuItem);
                    Thread.Sleep(600);
                    snapshot = Fresh();
                }
                else
                {
                    NativeInput.Press("escape");
                    Thread.Sleep(250);
                    GlideClick(addBtn);
                    Thread.Sleep(500);
                    snapshot = Fresh();
                }
                if (BlockbenchWorkflow.IsAddMeshDialog(
                        Bb(snapshot), screenW, screenH))
                {
                    var cancel = BlockbenchWorkflow
                        .FindCancelButton(Bb(snapshot),
                            screenW, screenH);
                    _log.Line("deep_bb_workflow",
                        "stage=rocket_add_mesh_cancelled part=" +
                        part.Name);
                    if (cancel is not null) GlideClick(cancel);
                    else NativeInput.Press("escape");
                    Thread.Sleep(500);
                    snapshot = Fresh();
                    return false;
                }
                var confirm = BlockbenchWorkflow
                    .FindConfirmButton(Bb(snapshot),
                        screenW, screenH);
                if (confirm is not null)
                {
                    GlideClick(confirm);
                    Thread.Sleep(500);
                    snapshot = Fresh();
                }
                return true;
            }
            bool RocketPollName(RocketPart part, string method)
            {
                for (var t = 0; t < 6; t++)
                {
                    snapshot = Fresh();
                    var row = BlockbenchRocket.FindPartRow(
                        Bb(snapshot), part.Name, screenW, screenH);
                    _log.Line("deep_bb_rocket_rename",
                        $"part={part.Name} method={method} " +
                        $"try={t} verified={row is not null} " +
                        "row=" + (row is null ? "none" :
                            PointerTag.Short(row.Name)));
                    if (row is not null) return true;
                    Thread.Sleep(300);
                }
                return false;
            }
            bool RocketRename(BbElement row, RocketPart part)
            {
                GlideClick(row);
                Thread.Sleep(400);
                snapshot = Fresh();
                var nameField = BlockbenchWorkflow
                        .FindRenameFieldCandidate(Bb(snapshot),
                            part.Name, screenW, screenH) ??
                    BlockbenchWorkflow.FindNameField(Bb(snapshot));
                if (nameField is not null &&
                    !BlockbenchWorkflow.RenameValueExact(
                        nameField, part.Name) &&
                    TrySetBbValue(snapshot, nameField, part.Name))
                {
                    _log.Line("deep_bb_workflow",
                        "stage=rocket_rename_setvalue part=" +
                        $"{part.Name} field=name ok=True");
                    NativeInput.Press("enter");
                    Thread.Sleep(300);
                    if (RocketPollName(part, "setvalue"))
                        return true;
                }
                snapshot = Fresh();
                var again = BlockbenchRocket.FindPartRow(
                        Bb(snapshot), part.Name, screenW, screenH) ??
                    RocketGenericRow() ?? row;
                GlideClick(again, dbl: true);
                Thread.Sleep(400);
                snapshot = Fresh();
                var input = BlockbenchWorkflow
                    .FindInlineRenameInput(Bb(snapshot));
                if (input is null)
                {
                    NativeInput.Press("f2");
                    Thread.Sleep(400);
                    snapshot = Fresh();
                    input = BlockbenchWorkflow
                        .FindInlineRenameInput(Bb(snapshot));
                }
                var field = input ?? BlockbenchWorkflow
                        .FindRenameFieldCandidate(Bb(snapshot),
                            part.Name, screenW, screenH) ??
                    BlockbenchWorkflow.FindNameField(Bb(snapshot));
                if (field is null)
                {
                    _log.Line("deep_bb_workflow",
                        "stage=rocket_rename_no_input part=" +
                        $"{part.Name} candidates=[" +
                        BlockbenchWorkflow.CandidatesNote(
                            Bb(snapshot).Where(e =>
                                e.Role is "Edit" or "ComboBox")) +
                        "]");
                    return false;
                }
                if (!BlockbenchWorkflow.RenameValueExact(
                        field, part.Name) &&
                    TrySetBbValue(snapshot, field, part.Name))
                {
                    NativeInput.Press("enter");
                    Thread.Sleep(300);
                    if (RocketPollName(part, "setvalue_inline"))
                        return true;
                    snapshot = Fresh();
                    field = BlockbenchWorkflow
                            .FindInlineRenameInput(Bb(snapshot)) ??
                        BlockbenchWorkflow.FindNameField(
                            Bb(snapshot)) ?? field;
                }
                // Clear + type fallback: never append blindly.
                if (field.HasBounds)
                {
                    GlideClick(field);
                    NativeInput.ClickAt(field.CenterX,
                        field.CenterY);
                    NativeInput.ClickAt(field.CenterX,
                        field.CenterY);
                }
                Thread.Sleep(150);
                foreach (var k in BlockbenchWorkflow
                             .RenameClearKeys)
                { NativeInput.Press(k); Thread.Sleep(80); }
                Thread.Sleep(200);
                NativeInput.TypeText(part.Name);
                Thread.Sleep(120);
                NativeInput.Press("enter");
                Thread.Sleep(450);
                return RocketPollName(part, "clear_type");
            }
            var rocketResetTried = false;
            bool RocketEnsureRow(string label, RocketPart part)
            {
                IReadOnlyList<BbElement> RowFields() =>
                    label == "size"
                        ? BlockbenchWorkflow.FindStrictSizeFields(
                            Bb(snapshot), screenW, screenH)
                        : BlockbenchWorkflow.FindPositionFields(
                            Bb(snapshot), screenW, screenH);
                for (var step = 0; step < 6; step++)
                {
                    snapshot = Fresh();
                    var fields = RowFields();
                    _log.Line("deep_bb_workflow",
                        "stage=rocket_transform_fields part=" +
                        $"{part.Name} row={label} step={step} " +
                        $"fields={fields.Count} right_panel=[" +
                        BlockbenchWorkflow
                            .RightPanelCandidatesNote(
                                Bb(snapshot), screenW, screenH) +
                        "]");
                    if (fields.Count >= 3) return true;
                    ct.ThrowIfCancellationRequested();
                    var tab = BlockbenchWorkflow.FindTransformTab(
                        Bb(snapshot), screenW, screenH);
                    if (tab is not null && step == 0)
                    {
                        GlideClick(tab);
                        Thread.Sleep(600);
                        continue;
                    }
                    if (!rocketResetTried &&
                        BlockbenchWorkflow.ElementCompressedNoSize(
                            Bb(snapshot), screenW, screenH))
                    {
                        rocketResetTried = true;
                        var help = BlockbenchWorkflow.FindHelpMenu(
                            Bb(snapshot), screenW, screenH);
                        if (help is not null)
                        {
                            GlideClick(help);
                            Thread.Sleep(600);
                            snapshot = Fresh();
                            var reset = BlockbenchWorkflow
                                .FindResetLayoutMenuItem(
                                    Bb(snapshot), screenW, screenH);
                            _log.Line("deep_bb_workflow",
                                "stage=rocket_help_reset item=" +
                                (reset is null ? "none" :
                                    PointerTag.Short(reset.Name)));
                            if (reset is not null)
                                GlideClick(reset);
                            else NativeInput.Press("escape");
                            Thread.Sleep(800);
                            // Reset can drop the selection.
                            snapshot = Fresh();
                            var prow = BlockbenchRocket.FindPartRow(
                                Bb(snapshot), part.Name,
                                screenW, screenH);
                            if (prow is { HasBounds: true })
                            {
                                GlideClick(prow);
                                Thread.Sleep(400);
                            }
                            continue;
                        }
                    }
                    // Position sits above Size: scroll down
                    // for Size, up for Position.
                    var (sx, sy) = BlockbenchWorkflow
                        .TransformPanelScrollPoint(Bb(snapshot),
                            screenW, screenH);
                    var notches = label == "size" ? -5 : 5;
                    _log.Line("deep_bb_workflow",
                        "stage=rocket_transform_scroll part=" +
                        $"{part.Name} row={label} x={sx} y={sy} " +
                        $"notches={notches} step={step}");
                    _arrow?.GlideTo(sx, sy, "TRANSFORM");
                    NativeInput.HoverAt(sx, sy);
                    Thread.Sleep(150);
                    NativeInput.Scroll(notches);
                    Thread.Sleep(450);
                }
                snapshot = Fresh();
                return RowFields().Count >= 3;
            }
            bool RocketSetRow(string label,
                IReadOnlyList<double> values, RocketPart part)
            {
                IReadOnlyList<BbElement> RowFields() =>
                    label == "size"
                        ? BlockbenchWorkflow.FindStrictSizeFields(
                            Bb(snapshot), screenW, screenH)
                        : BlockbenchWorkflow.FindPositionFields(
                            Bb(snapshot), screenW, screenH);
                for (var i = 0; i < 3; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    snapshot = Fresh();
                    if (BlockbenchWorkflow.SelectionDeselected(
                            Bb(snapshot)))
                    {
                        var prow = BlockbenchRocket.FindPartRow(
                            Bb(snapshot), part.Name,
                            screenW, screenH);
                        _log.Line("deep_bb_workflow",
                            "stage=rocket_reselect part=" +
                            $"{part.Name} row={label} index={i} " +
                            $"found={prow is not null}");
                        if (prow is { HasBounds: true })
                        {
                            GlideClick(prow);
                            Thread.Sleep(400);
                            snapshot = Fresh();
                        }
                    }
                    var fields = RowFields();
                    if (i >= fields.Count ||
                        !fields[i].HasBounds)
                    {
                        _log.Line("deep_bb_workflow",
                            "stage=rocket_field_lost part=" +
                            $"{part.Name} row={label} index={i} " +
                            $"fields={fields.Count}");
                        return false;
                    }
                    _log.Line("deep_bb_workflow",
                        "stage=rocket_set part=" + part.Name +
                        $" row={label} index={i} " +
                        $"value={Num(values[i])} " +
                        $"@{fields[i].CenterX},{fields[i].CenterY}");
                    GlideClick(fields[i]);
                    Thread.Sleep(200);
                    snapshot = Fresh();
                    fields = RowFields();
                    var setOk = i < fields.Count &&
                        TrySetBbValue(snapshot, fields[i],
                            Num(values[i]));
                    if (!setOk)
                        // Click auto-selected the value; typing
                        // replaces it. NEVER ctrl+a here
                        // (deselect-all, v57).
                        NativeInput.TypeText(Num(values[i]));
                    Thread.Sleep(120);
                    NativeInput.Press("enter");
                    Thread.Sleep(300);
                    snapshot = Fresh();
                    fields = RowFields();
                    var readback = i < fields.Count
                        ? BlockbenchWorkflow.NumericValue(fields[i])
                        : null;
                    if (readback != values[i] &&
                        i < fields.Count && fields[i].HasBounds)
                    {
                        _log.Line("deep_bb_workflow",
                            "stage=rocket_set_fallback part=" +
                            $"{part.Name} row={label} index={i} " +
                            $"value={Num(values[i])} " +
                            $"readback={readback} keys=" +
                            string.Join(",", BlockbenchWorkflow
                                .ResizeTypingClearKeys));
                        GlideClick(fields[i]);
                        Thread.Sleep(200);
                        foreach (var key in BlockbenchWorkflow
                                     .ResizeTypingClearKeys)
                        {
                            NativeInput.Press(key);
                            Thread.Sleep(80);
                        }
                        NativeInput.TypeText(Num(values[i]));
                        Thread.Sleep(120);
                        NativeInput.Press("enter");
                        Thread.Sleep(300);
                    }
                }
                snapshot = Fresh();
                var finalValues = BlockbenchWorkflow
                    .TransformFieldValues(RowFields());
                var ok = finalValues.Count >= 3 &&
                    values.SequenceEqual(finalValues.Take(3));
                _log.Line("deep_bb_rocket_row",
                    $"part={part.Name} row={label} " +
                    "values=" + string.Join("x", values) +
                    " readback=" +
                    string.Join("x", finalValues) +
                    $" verified={ok}");
                return ok;
            }
            foreach (var part in BlockbenchRocket.Parts)
            {
                ct.ThrowIfCancellationRequested();
                snapshot = Fresh();
                var row = BlockbenchRocket.FindPartRow(
                    Bb(snapshot), part.Name, screenW, screenH);
                if (row is null)
                {
                    row = RocketGenericRow();
                    if (row is not null)
                        _log.Line("deep_bb_workflow",
                            "stage=rocket_reuse_generic part=" +
                            $"{part.Name} row=" +
                            PointerTag.Short(row.Name));
                    else
                    {
                        if (!RocketAddCuboid(part))
                        {
                            _log.Line("deep_bb_workflow",
                                "stage=rocket_part_failed part=" +
                                $"{part.Name} stage_failed=add " +
                                "fallback=model");
                            return null;
                        }
                        snapshot = Fresh();
                        row = BlockbenchRocket.FindPartRow(
                                Bb(snapshot), part.Name,
                                screenW, screenH) ??
                            RocketGenericRow();
                    }
                    if (row is null || !row.HasBounds)
                    {
                        _log.Line("deep_bb_workflow",
                            "stage=rocket_part_failed part=" +
                            $"{part.Name} stage_failed=no_row " +
                            "candidates=[" +
                            BlockbenchWorkflow.CandidatesNote(
                                BlockbenchWorkflow
                                    .OutlinerCandidates(
                                        Bb(snapshot), part.Name,
                                        screenW, screenH)) +
                            "] fallback=model");
                        return null;
                    }
                    if (!RocketRename(row, part))
                    {
                        _log.Line("deep_bb_workflow",
                            "stage=rocket_part_failed part=" +
                            $"{part.Name} stage_failed=rename " +
                            "fallback=model");
                        return null;
                    }
                    snapshot = Fresh();
                    row = BlockbenchRocket.FindPartRow(
                        Bb(snapshot), part.Name, screenW, screenH);
                }
                if (row is null || !row.HasBounds)
                {
                    _log.Line("deep_bb_workflow",
                        "stage=rocket_part_failed part=" +
                        $"{part.Name} stage_failed=row_lost " +
                        "fallback=model");
                    return null;
                }
                GlideClick(row);
                Thread.Sleep(400);
                snapshot = Fresh();
                if (!RocketEnsureRow("size", part) ||
                    !RocketSetRow("size", part.Size, part) ||
                    !RocketEnsureRow("position", part) ||
                    !RocketSetRow("position", part.Position, part))
                {
                    _log.Line("deep_bb_workflow",
                        "stage=rocket_part_failed part=" +
                        $"{part.Name} stage_failed=transform " +
                        "fallback=model");
                    return null;
                }
                snapshot = Fresh();
                var sizeVals = BlockbenchWorkflow
                    .TransformFieldValues(BlockbenchWorkflow
                        .FindStrictSizeFields(Bb(snapshot),
                            screenW, screenH));
                var posVals = BlockbenchWorkflow
                    .TransformFieldValues(BlockbenchWorkflow
                        .FindPositionFields(Bb(snapshot),
                            screenW, screenH));
                // Each row already verified exact at write
                // time (RocketSetRow); a short panel may show
                // only one row now, so an absent row here does
                // not un-verify it, but a visible wrong row
                // does fail the part.
                var partOk = BlockbenchRocket.FindPartRow(
                        Bb(snapshot), part.Name,
                        screenW, screenH) is not null &&
                    (sizeVals.Count < 3 || part.Size
                        .SequenceEqual(sizeVals.Take(3))) &&
                    (posVals.Count < 3 || part.Position
                        .SequenceEqual(posVals.Take(3)));
                _log.Line("deep_bb_rocket_part",
                    $"part={part.Name} size=" +
                    string.Join("x", sizeVals) + " pos=" +
                    string.Join(",", posVals) +
                    $" verified={partOk}");
                if (!partOk)
                {
                    _log.Line("deep_bb_workflow",
                        "stage=rocket_part_failed part=" +
                        $"{part.Name} stage_failed=verify " +
                        "fallback=model");
                    return null;
                }
            }
            snapshot = Fresh();
            if (BlockbenchRocket.NamesVerified(Bb(snapshot),
                    screenW, screenH))
            {
                _log.Line("deep_blockbench_verified",
                    "via=deterministic_rocket parts=" +
                    $"{BlockbenchRocket.Parts.Count} [" +
                    BlockbenchRocket.DescribeAll() + "]");
                return "Done: complete rocket verified in " +
                    "Blockbench: " +
                    BlockbenchRocket.DescribeAll() + ".";
            }
            _log.Line("deep_bb_workflow",
                "stage=rocket_incomplete missing=" +
                bb.Missing(Bb(snapshot), null, screenW, screenH) +
                " fallback=model");
            return null;
        }

        // Add a cube IN CODE when the editor is open but the
        // outliner has none (v35): exact add_2/Add Cube UIA
        // click, exact Confirm if the dialog appears, then
        // re-snapshot so rename/resize below see the new row.
        // Once per task; a verified name means a cube exists
        // even if its row is missing from this snapshot.
        var addDecision = BlockbenchWorkflow.DecideAddCube(
            Bb(snapshot), bb.TargetName, screenW, screenH,
            state.BbCubeAddAttempted,
            bb.NameVerified(Bb(snapshot), screenW, screenH));
        _log.Line("deep_bb_workflow",
            "stage=add_cube_decision " +
            $"should_add={addDecision.ShouldAdd} " +
            $"reason={addDecision.Reason} " +
            $"editor={addDecision.Editor} " +
            $"new_project={addDecision.NewProjectDialog} " +
            $"has_cube={addDecision.HasCube} " +
            $"name_verified={addDecision.NameVerified} " +
            $"already_attempted={addDecision.AlreadyAttempted} " +
            $"mesh_only={addDecision.MeshOnly} " +
            "button=" + (addDecision.Button is null ? "none" :
                $"{addDecision.Button.Role}:" +
                $"{PointerTag.Short(addDecision.Button.Name)}" +
                $"@{addDecision.Button.CenterX}," +
                $"{addDecision.Button.CenterY}"));
        if (addDecision.ShouldAdd)
        {
            ct.ThrowIfCancellationRequested();
            var addBtn = addDecision.Button;
            if (addBtn is null)
                _log.Line("deep_bb_workflow",
                    "stage=add_cube_none candidates=[" +
                    BlockbenchWorkflow.CandidatesNote(
                        Bb(snapshot).Where(e =>
                            FastCommands.Normalize(e.Name)
                                .Contains("add"))) + "]");
            else
            {
                // v42: add_2 ("+") creates a Mesh (no Size).
                // Open the dropdown beside it and pick the
                // exact Add Cube/Cuboid item first.
                var dropdown = BlockbenchWorkflow
                    .FindAddDropdownButton(Bb(snapshot), addBtn,
                        screenW, screenH);
                var (dx, dy) = dropdown is not null
                    ? (dropdown.CenterX, dropdown.CenterY)
                    : BlockbenchWorkflow.AddDropdownPoint(addBtn);
                _log.Line("deep_bb_workflow",
                    "stage=add_cuboid_dropdown target=" +
                    (dropdown is null ? "point" :
                        $"{dropdown.Role}:" +
                        $"{PointerTag.Short(dropdown.Name)}") +
                    $" @{dx},{dy} add=" +
                    $"{addBtn.Role}:{PointerTag.Short(addBtn.Name)}" +
                    $"@{addBtn.CenterX},{addBtn.CenterY}");
                GlideClickPoint(dx, dy, "add dropdown");
                Thread.Sleep(500);
                snapshot = Fresh();
                var menuItem = BlockbenchWorkflow
                    .FindCuboidMenuItem(Bb(snapshot), screenW,
                        screenH);
                _log.Line("deep_bb_workflow",
                    "stage=add_cuboid_menu item=" +
                    (menuItem is null ? "none candidates=[" +
                        BlockbenchWorkflow.CandidatesNote(
                            Bb(snapshot).Where(e =>
                                FastCommands.Normalize(e.Name)
                                    .Contains("add") ||
                                FastCommands.Normalize(e.Name)
                                    .Contains("cube") ||
                                FastCommands.Normalize(e.Name)
                                    .Contains("mesh"))) + "]"
                        : $"{menuItem.Role}:" +
                          $"{PointerTag.Short(menuItem.Name)}" +
                          $"@{menuItem.CenterX}," +
                          $"{menuItem.CenterY}"));
                if (menuItem is not null)
                {
                    state.BbCubeAddAttempted = true;
                    GlideClick(menuItem);
                    Thread.Sleep(600);
                    snapshot = Fresh();
                }
                else
                {
                    // No Cuboid item exposed: close the menu,
                    // fall back to add_2, but never Confirm an
                    // Add Mesh dialog (mesh has no Size).
                    NativeInput.Press("escape");
                    Thread.Sleep(250);
                    _log.Line("deep_bb_workflow",
                        "stage=add_cube target=" +
                        $"{addBtn.Role}:" +
                        $"{PointerTag.Short(addBtn.Name)} " +
                        $"@{addBtn.CenterX},{addBtn.CenterY}");
                    state.BbCubeAddAttempted = true;
                    GlideClick(addBtn);
                    Thread.Sleep(500);
                    snapshot = Fresh();
                }
                if (BlockbenchWorkflow.IsAddMeshDialog(
                        Bb(snapshot), screenW, screenH))
                {
                    var cancel = BlockbenchWorkflow
                        .FindCancelButton(Bb(snapshot), screenW,
                            screenH);
                    _log.Line("deep_bb_workflow",
                        "stage=add_mesh_dialog_cancelled cancel=" +
                        (cancel is null ? "escape" :
                            $"{cancel.Role}:" +
                            $"{PointerTag.Short(cancel.Name)}"));
                    if (cancel is not null) GlideClick(cancel);
                    else NativeInput.Press("escape");
                    Thread.Sleep(500);
                    snapshot = Fresh();
                }
                else
                {
                    var confirm = BlockbenchWorkflow
                        .FindConfirmButton(Bb(snapshot), screenW,
                            screenH);
                    if (confirm is not null)
                    {
                        _log.Line("deep_bb_workflow",
                            "stage=add_cube_confirm target=" +
                            $"{confirm.Role}:" +
                            $"{PointerTag.Short(confirm.Name)} " +
                            $"@{confirm.CenterX},{confirm.CenterY}");
                        GlideClick(confirm);
                        Thread.Sleep(500);
                        snapshot = Fresh();
                    }
                    else
                        _log.Line("deep_bb_workflow",
                            "stage=add_cube_no_confirm");
                }
                // New cuboid: baseline must come from ITS Size
                // fields, not any earlier mesh snapshot.
                state.BlockbenchBaseline = null;
                var row = BlockbenchWorkflow.FindCuboidRow(
                    Bb(snapshot), bb.TargetName, screenW, screenH);
                _log.Line("deep_bb_workflow",
                    "stage=add_cube_state editor=" +
                    $"{BlockbenchWorkflow.EditorOpen(Bb(snapshot))} " +
                    "cuboid=" + (row is null ? "none" :
                        $"{row.Role}:{PointerTag.Short(row.Name)}") +
                    " size_fields=" +
                    $"{BlockbenchWorkflow.FindSizeFields(Bb(snapshot), screenW, screenH).Count}");
                if (row is { HasBounds: true })
                {
                    _log.Line("deep_bb_workflow",
                        "stage=cuboid_select el=" +
                        $"{row.Role}:{PointerTag.Short(row.Name)} " +
                        $"@{row.CenterX},{row.CenterY}");
                    GlideClick(row);
                    Thread.Sleep(400);
                    snapshot = Fresh();
                }
            }
        }

        if (bb.RenameAsked && BlockbenchWorkflow.RenameAlreadyExact(
                Bb(snapshot), bb.TargetName, screenW, screenH))
            _log.Line("deep_bb_workflow",
                $"stage=rename_skip_exact name={bb.TargetName}");
        else if (bb.RenameAsked)
        {
            ct.ThrowIfCancellationRequested();
            var el = BlockbenchWorkflow.FindCuboidRow(
                    Bb(snapshot), bb.TargetName, screenW, screenH) ??
                BlockbenchWorkflow.FindOutlinerElement(
                    Bb(snapshot), bb.TargetName, screenW, screenH);
            if (el is null || !el.HasBounds)
            {
                var candidates = BlockbenchWorkflow
                    .OutlinerCandidates(Bb(snapshot), bb.TargetName,
                        screenW, screenH);
                _log.Line("deep_bb_workflow",
                    "stage=rename_no_outliner candidates=[" +
                    BlockbenchWorkflow.CandidatesNote(
                        candidates.Count > 0 ? candidates
                            : Bb(snapshot).Where(e =>
                                e.Role is "TreeItem" or "ListItem"
                                    or "DataItem")) + "]");
            }
            else
            {
                _log.Line("deep_bb_workflow",
                    $"stage=rename el={el.Role}:{PointerTag.Short(el.Name)} " +
                    $"@{el.CenterX},{el.CenterY}");
                GlideClick(el);                 // select cuboid row
                Thread.Sleep(400);
                snapshot = Fresh();
                // v42: ELEMENT Name field + ValuePattern
                // SetValue exact first; inline rename second;
                // clear+type only when SetValue unsupported.
                // v45: Edit rocketrocket candidate wins over
                // any labelled field: SetValue that exact one.
                var nameField = BlockbenchWorkflow
                    .FindRenameFieldCandidate(Bb(snapshot),
                        bb.TargetName, screenW, screenH) ??
                    BlockbenchWorkflow.FindNameField(Bb(snapshot));
                if (nameField is not null)
                    _log.Line("deep_bb_workflow",
                        "stage=rename_field_candidate " +
                        $"{nameField.Role}:" +
                        $"{PointerTag.Short(nameField.Value)} " +
                        $"@{nameField.CenterX}," +
                        $"{nameField.CenterY}");
                var setOk = false;
                if (nameField is not null &&
                    BlockbenchWorkflow.IsCuboidRow(el,
                        bb.TargetName) &&
                    BlockbenchWorkflow.RenameValueExact(
                        nameField, bb.TargetName))
                {
                    _log.Line("deep_bb_workflow",
                        "stage=rename_skip_exact_field " +
                        $"name={bb.TargetName}");
                    // v44: field exact is not row verified;
                    // blur + poll the row before skipping.
                    NativeInput.Press("enter");
                    Thread.Sleep(200);
                    setOk = PollRenameVerified(
                        "skip_exact_field");
                }
                if (nameField is not null &&
                    !BlockbenchWorkflow.RenameValueExact(
                        nameField, bb.TargetName))
                {
                    setOk = TrySetBbValue(snapshot, nameField,
                        bb.TargetName);
                    _log.Line("deep_bb_workflow",
                        "stage=rename_setvalue field=name " +
                        $"ok={setOk} before=" +
                        $"{PointerTag.Short(nameField.Value)} " +
                        $"target={bb.TargetName}");
                    if (setOk)
                    {
                        NativeInput.Press("enter");
                        Thread.Sleep(300);
                        setOk = PollRenameVerified("setvalue");
                    }
                }
                BbElement? field = null;
                if (!setOk &&
                    !BlockbenchWorkflow.RenameAlreadyExact(
                        Bb(snapshot), bb.TargetName, screenW,
                        screenH))
                {
                GlideClick(el, dbl: true);      // inline rename
                Thread.Sleep(400);
                snapshot = Fresh();
                var input = BlockbenchWorkflow
                    .FindInlineRenameInput(Bb(snapshot));
                if (input is null)
                {
                    NativeInput.Press("f2");
                    Thread.Sleep(400);
                    snapshot = Fresh();
                    input = BlockbenchWorkflow
                        .FindInlineRenameInput(Bb(snapshot));
                }
                field = input ?? BlockbenchWorkflow
                    .FindRenameFieldCandidate(Bb(snapshot),
                        bb.TargetName, screenW, screenH) ??
                    BlockbenchWorkflow.FindNameField(Bb(snapshot));
                if (field is not null &&
                    !BlockbenchWorkflow.RenameValueExact(
                        field, bb.TargetName) &&
                    TrySetBbValue(snapshot, field, bb.TargetName))
                {
                    _log.Line("deep_bb_workflow",
                        "stage=rename_setvalue field=inline " +
                        $"ok=True target={bb.TargetName}");
                    NativeInput.Press("enter");
                    Thread.Sleep(300);
                    setOk = PollRenameVerified("setvalue_inline");
                    field = null;
                }
                }
                if (field is null && !setOk &&
                    !BlockbenchWorkflow.RenameAlreadyExact(
                        Bb(snapshot), bb.TargetName, screenW,
                        screenH))
                {
                    _log.Line("deep_bb_workflow",
                        "stage=rename_no_input candidates=[" +
                        BlockbenchWorkflow.CandidatesNote(
                            Bb(snapshot).Where(e =>
                                e.Role is "Edit" or "ComboBox")) + "]");
                }
                else if (field is not null)
                {
                    if (FastCommands.Normalize(field.Value) ==
                        FastCommands.Normalize(bb.TargetName))
                    {
                        _log.Line("deep_bb_workflow",
                            "stage=rename_skip_exact_field " +
                            $"name={bb.TargetName}");
                    }
                    else
                    {
                    // v41: triple-click selects inline text,
                    // Home+Shift+End+Delete clears even if Ctrl+A
                    // ignored; verify EMPTY via UIA before typing,
                    // retry clear once, never append blindly.
                    _log.Line("deep_bb_workflow",
                        "stage=rename_clear field_value=" +
                        $"{PointerTag.Short(field.Value)}");
                    for (var clearTry = 0; clearTry < 2; clearTry++)
                    {
                        if (field.HasBounds)
                        {
                            GlideClick(field);
                            NativeInput.ClickAt(field.CenterX,
                                field.CenterY);
                            NativeInput.ClickAt(field.CenterX,
                                field.CenterY);
                        }
                        Thread.Sleep(150);
                        foreach (var k in BlockbenchWorkflow
                                     .RenameClearKeys)
                        { NativeInput.Press(k); Thread.Sleep(80); }
                        Thread.Sleep(200);
                        snapshot = Fresh();
                        field = BlockbenchWorkflow
                            .FindInlineRenameInput(Bb(snapshot)) ??
                            BlockbenchWorkflow
                                .FindNameField(Bb(snapshot)) ?? field;
                        var empty = BlockbenchWorkflow
                            .IsRenameFieldEmpty(field);
                        _log.Line("deep_bb_workflow",
                            $"stage=rename_cleared try={clearTry} " +
                            $"empty={empty} value=" +
                            $"{PointerTag.Short(field.Value)}");
                        if (empty) break;
                    }
                    NativeInput.TypeText(bb.TargetName);
                    Thread.Sleep(120);
                    NativeInput.Press("enter");
                    Thread.Sleep(450);
                    snapshot = Fresh();
                    _log.Line("deep_bb_rename",
                        $"verified={bb.NameVerified(Bb(snapshot), screenW, screenH)} " +
                        $"name={bb.TargetName}");
                    }
                }
            }
        }

        snapshot = Fresh();
        if (bb.ResizeAsked &&
            !bb.SizeVerified(Bb(snapshot), state.BlockbenchBaseline))
        {
            ct.ThrowIfCancellationRequested();
            // Select the cube FIRST: the Size row only exists in
            // the properties panel for the selected element (v30
            // log: fields=0 with one stray Edit@242,633 because
            // the Mesh menu was clicked instead of the outliner
            // row, so nothing was selected).
            var cube = BlockbenchWorkflow.FindCuboidRow(
                    Bb(snapshot), bb.TargetName, screenW, screenH) ??
                (BlockbenchWorkflow.FindOutlinerElement(
                    Bb(snapshot), bb.TargetName, screenW, screenH)
                    is { } anyRow &&
                 !BlockbenchWorkflow.IsMeshRow(anyRow)
                    ? anyRow : null);
            if (cube is { HasBounds: true })
            {
                _log.Line("deep_bb_workflow",
                    $"stage=resize_select el={cube.Role}:" +
                    $"{PointerTag.Short(cube.Name)} " +
                    $"@{cube.CenterX},{cube.CenterY}");
                GlideClick(cube);
                Thread.Sleep(400);
                snapshot = Fresh();
            }
            else
                _log.Line("deep_bb_workflow",
                    "stage=resize_select_none candidates=[" +
                    BlockbenchWorkflow.CandidatesNote(
                        BlockbenchWorkflow.OutlinerCandidates(
                            Bb(snapshot), bb.TargetName, screenW,
                            screenH)) +
                    "]");
            var fields = BlockbenchWorkflow.FindSizeFields(
                Bb(snapshot), screenW, screenH);
            // Open the Element/properties panel IN CODE when no
            // Size row is exposed (v31: numeric_edits=[] — panel
            // closed — and the model wandered into Tools and
            // offscreen place_cube; v32: a generic expand_more
            // chevron @1351,124 was clicked as the target). Only
            // labelled Element/Properties controls are clicked;
            // with none, select the outliner row and Tab through
            // focus / scroll the right panel, re-reading after
            // every step. Forbidden panels, generic chevrons and
            // offscreen elements are never candidates.
            // No cube = no properties panel to open (v35): the
            // keyboard/scroll hunt only burned ~13s per attempt
            // and Tabbed through unrelated UI. Skip it entirely;
            // resize_no_fields below reports honestly.
            if (cube is null)
                _log.Line("deep_bb_workflow",
                    "stage=resize_no_cube_skip_properties " +
                    $"fields={fields.Count}");
            // v53 (verified live): Size in TRANSFORM tab
            // (Position/Size/Pivot/Rotation); ELEMENT only
            // Render Order. Cube selected above first.
            // Click TRANSFORM before reset decision and
            // again after reset; re-search Size.
            bool ClickTransformTab(string when)
            {
                if (cube is null || fields.Count >= 2)
                    return false;
                var tab = BlockbenchWorkflow.FindTransformTab(
                    Bb(snapshot), screenW, screenH);
                if (tab is null) return false;
                ct.ThrowIfCancellationRequested();
                _log.Line("deep_bb_workflow",
                    $"stage=transform_tab when={when} " +
                    $"target={tab.Role}:" +
                    $"{PointerTag.Short(tab.Name)} " +
                    $"@{tab.CenterX},{tab.CenterY}");
                GlideClick(tab);
                Thread.Sleep(600);
                snapshot = Fresh();
                fields = BlockbenchWorkflow.FindSizeFields(
                    Bb(snapshot), screenW, screenH);
                _log.Line("deep_bb_workflow",
                    $"stage=transform_tab_state when={when} " +
                    $"fields={fields.Count} right_panel=[" +
                    BlockbenchWorkflow
                        .RightPanelCandidatesNote(
                            Bb(snapshot), screenW, screenH) +
                    "]");
                return true;
            }
            // v54: TRANSFORM shows Position only, Size below
            // fold: scroll DOWN inside panel until Size
            // label + 3 numeric fields (strict; Position
            // row must never be written as Size).
            var transformScrollBudget =
                BlockbenchWorkflow.TransformScrollMaxSteps;
            bool ScrollTransformDown(string when)
            {
                var scrolled = false;
                for (var step = 0; cube is not null &&
                     transformScrollBudget > 0 &&
                     BlockbenchWorkflow
                         .TransformPositionOnly(Bb(snapshot),
                             screenW, screenH); step++)
                {
                    ct.ThrowIfCancellationRequested();
                    var (sx, sy) = BlockbenchWorkflow
                        .TransformPanelScrollPoint(
                            Bb(snapshot), screenW, screenH);
                    _log.Line("deep_bb_workflow",
                        "stage=transform_scroll_down " +
                        $"when={when} x={sx} y={sy} " +
                        "notches=" + BlockbenchWorkflow
                            .TransformScrollDownNotches +
                        $" step={step}");
                    _arrow?.GlideTo(sx, sy, "TRANSFORM");
                    NativeInput.HoverAt(sx, sy);
                    Thread.Sleep(150);
                    NativeInput.Scroll(BlockbenchWorkflow
                        .TransformScrollDownNotches);
                    Thread.Sleep(450);
                    snapshot = Fresh();
                    fields = BlockbenchWorkflow
                        .FindStrictSizeFields(Bb(snapshot),
                            screenW, screenH);
                    if (fields.Count < 3)
                        fields = BlockbenchWorkflow
                            .FindSizeFields(Bb(snapshot),
                                screenW, screenH);
                    _log.Line("deep_bb_workflow",
                        "stage=transform_scroll_state " +
                        $"when={when} step={step} " +
                        $"fields={fields.Count} strict=" +
                        BlockbenchWorkflow
                            .FindStrictSizeFields(
                                Bb(snapshot), screenW,
                                screenH).Count +
                        " right_panel=[" + BlockbenchWorkflow
                            .RightPanelCandidatesNote(
                                Bb(snapshot), screenW,
                                screenH) + "]");
                    scrolled = true;
                    transformScrollBudget--;
                }
                if (!scrolled && cube is not null &&
                    transformScrollBudget <= 0 &&
                    BlockbenchWorkflow.TransformPositionOnly(
                        Bb(snapshot), screenW, screenH))
                    _log.Line("deep_bb_workflow",
                        "stage=transform_scroll_cap " +
                        $"when={when} budget_exhausted=true");
                return scrolled;
            }
            ClickTransformTab("before_reset");
            ScrollTransformDown("before_reset");
            // v51 (official wiki): Size sliders are in the
            // Element panel; Reset Layout is in HELP, not View
            // (v50: close_mcp_menu item=none and
            // view_reset_menu item=none). When ELEMENT is a
            // compressed top strip with no Size, Help > Reset
            // Layout FIRST, then re-search Size; the scroll
            // loop below finishes exposing it. Close-MCP is
            // only the fallback if Help/Reset is not found.
            if (cube is not null && fields.Count < 2 &&
                BlockbenchWorkflow.ElementCompressedNoSize(
                    Bb(snapshot), screenW, screenH))
            {
                ct.ThrowIfCancellationRequested();
                var help = BlockbenchWorkflow.FindHelpMenu(
                    Bb(snapshot), screenW, screenH);
                _log.Line("deep_bb_workflow",
                    "stage=help_reset_layout help=" +
                    (help is null ? "none" :
                        $"@{help.CenterX},{help.CenterY}"));
                var resetDone = false;
                if (help is not null)
                {
                    GlideClick(help);
                    Thread.Sleep(600);
                    snapshot = Fresh();
                    var reset = BlockbenchWorkflow
                        .FindResetLayoutMenuItem(
                            Bb(snapshot), screenW, screenH);
                    _log.Line("deep_bb_workflow",
                        "stage=help_reset_menu item=" +
                        (reset is null ? "none" :
                            $"{reset.Role}:" +
                            $"{PointerTag.Short(reset.Name)} " +
                            $"@{reset.CenterX}," +
                            $"{reset.CenterY}"));
                    if (reset is not null)
                    {
                        GlideClick(reset);
                        resetDone = true;
                    }
                    else NativeInput.Press("escape");
                    Thread.Sleep(800);
                    snapshot = Fresh();
                }
                fields = BlockbenchWorkflow.FindSizeFields(
                    Bb(snapshot), screenW, screenH);
                _log.Line("deep_bb_workflow",
                    $"stage=help_reset_state reset={resetDone} " +
                    $"fields={fields.Count} right_panel=[" +
                    BlockbenchWorkflow.RightPanelCandidatesNote(
                        Bb(snapshot), screenW, screenH) + "]");
                // v53: click TRANSFORM for Size before
                // any MCP/scroll fallback.
                ClickTransformTab("after_reset");
                ScrollTransformDown("after_reset");
                if (!resetDone && fields.Count < 2 &&
                    BlockbenchWorkflow.McpCompressesElement(
                        Bb(snapshot), screenW, screenH))
                {
                    var menuBtn = BlockbenchWorkflow
                        .FindMcpPanelMenuButton(Bb(snapshot),
                            screenW, screenH);
                    _log.Line("deep_bb_workflow",
                        "stage=close_mcp_panel menu=" +
                        (menuBtn is null ? "none" :
                            $"{menuBtn.Role}:more_vert " +
                            $"@{menuBtn.CenterX}," +
                            $"{menuBtn.CenterY}"));
                    if (menuBtn is not null)
                    {
                        GlideClick(menuBtn);
                        Thread.Sleep(600);
                        snapshot = Fresh();
                        var item = BlockbenchWorkflow
                            .FindClosePanelMenuItem(
                                Bb(snapshot), screenW, screenH);
                        _log.Line("deep_bb_workflow",
                            "stage=close_mcp_menu item=" +
                            (item is null ? "none" :
                                $"{item.Role}:" +
                                $"{PointerTag.Short(item.Name)} " +
                                $"@{item.CenterX}," +
                                $"{item.CenterY}"));
                        if (item is not null) GlideClick(item);
                        else NativeInput.Press("escape");
                        Thread.Sleep(600);
                        snapshot = Fresh();
                    }
                    fields = BlockbenchWorkflow.FindSizeFields(
                        Bb(snapshot), screenW, screenH);
                    _log.Line("deep_bb_workflow",
                        "stage=close_mcp_state mcp=" +
                        $"{BlockbenchWorkflow.FindMcpPanelHeader(Bb(snapshot), screenW, screenH) is not null} " +
                        $"fields={fields.Count} right_panel=[" +
                        BlockbenchWorkflow
                            .RightPanelCandidatesNote(
                                Bb(snapshot), screenW,
                                screenH) + "]");
                }
            }
            for (var panelStep = 0;
                 cube is not null && fields.Count < 2 &&
                 panelStep < BlockbenchWorkflow.PanelLoopMaxSteps;
                 panelStep++)
            {
                ct.ThrowIfCancellationRequested();
                var panelTargets = BlockbenchWorkflow
                    .PropertiesPanelTargets(Bb(snapshot),
                        screenW, screenH);
                var scrollTarget = BlockbenchWorkflow
                    .PropertiesScrollTarget(Bb(snapshot),
                        screenW, screenH);
                // v53: tabs present -> Size only under
                // TRANSFORM; loop must not click ELEMENT.
                if (panelStep == 0 &&
                    ClickTransformTab("panel_loop"))
                    continue;
                if (ScrollTransformDown("panel_loop"))
                    continue;
                if (BlockbenchWorkflow.ElementPanelVisible(
                        Bb(snapshot), screenW, screenH))
                {
                    // v38: ELEMENT visible -> toggle click would
                    // close it. Scroll only, then re-search below.
                    // v46 screenshot: panel shows Shading/Render
                    // Order (its bottom sections) — it is
                    // scrolled DOWN and Size is ABOVE. Scroll UP
                    // inside ELEMENT; no splitter drag while
                    // scrolled down (v45 dragged inside MCP).
                    var scrolledDown = BlockbenchWorkflow
                        .ElementPanelScrolledDown(Bb(snapshot),
                            screenW, screenH);
                    // v47: MCP directly below a short top
                    // ELEMENT (Render Order only, MCP y~190):
                    // drag the MCP splitter down 350px FIRST,
                    // even when scrolled down — a 77px strip
                    // cannot scroll Size into view. Later
                    // steps scroll up/down inside enlarged
                    // ELEMENT via ElementPanelScrollNotches.
                    var dragMcp = panelStep == 0
                        ? BlockbenchWorkflow
                            .ElementPanelExpandViaMcpPlan(
                                Bb(snapshot), screenW, screenH)
                        : null;
                    var dragDown = panelStep == 0 && !scrolledDown
                        ? BlockbenchWorkflow
                            .ElementPanelExpandDownPlan(
                                Bb(snapshot), screenW, screenH)
                        : null;
                    var drag = panelStep == 0
                        ? BlockbenchWorkflow.ElementPanelDragPlan(
                            Bb(snapshot), screenW, screenH) : null;
                    if (dragMcp is not null)
                    {
                        _log.Line("deep_bb_workflow",
                            "stage=properties_drag_mcp_down " +
                            $"from={dragMcp[0].X}," +
                            $"{dragMcp[0].Y} " +
                            $"to={dragMcp[^1].X}," +
                            $"{dragMcp[^1].Y}");
                        _arrow?.GlideTo(dragMcp[0].X,
                            dragMcp[0].Y, "ELEMENT");
                        NativeInput.DragPath(dragMcp);
                    }
                    else if (dragDown is not null)
                    {
                        // v45: short top panel y113-190: drag
                        // bottom splitter DOWN 300px, scroll
                        // on later steps.
                        _log.Line("deep_bb_workflow",
                            "stage=properties_drag_down " +
                            $"from={dragDown[0].X}," +
                            $"{dragDown[0].Y} " +
                            $"to={dragDown[^1].X}," +
                            $"{dragDown[^1].Y}");
                        _arrow?.GlideTo(dragDown[0].X,
                            dragDown[0].Y, "ELEMENT");
                        NativeInput.DragPath(dragDown);
                    }
                    else
                    if (drag is not null)
                    {
                        // v41: ELEMENT is a thin bottom strip;
                        // scrolling inside it may never expose
                        // Size. Drag its splitter/header up to
                        // enlarge, then scroll on later steps.
                        _log.Line("deep_bb_workflow",
                            "stage=properties_drag_up " +
                            $"from={drag[0].X},{drag[0].Y} " +
                            $"to={drag[^1].X},{drag[^1].Y}");
                        _arrow?.GlideTo(drag[0].X, drag[0].Y,
                            "ELEMENT");
                        NativeInput.DragPath(drag);
                    }
                    else if (panelStep == 1 &&
                        BlockbenchWorkflow.ElementPanelClickPoint(
                            Bb(snapshot), screenW, screenH)
                            is { } clickPt)
                    {
                        // v48: wheel ignored; focus ELEMENT
                        // content, PageUp/Home to top (Size).
                        _log.Line("deep_bb_workflow",
                            "stage=properties_keys " +
                            $"x={clickPt.X} y={clickPt.Y} " +
                            "keys=pageup,home,pageup " +
                            $"step={panelStep}");
                        GlideClickPoint(clickPt.X, clickPt.Y,
                            "ELEMENT");
                        Thread.Sleep(250);
                        foreach (var key in BlockbenchWorkflow
                            .ElementPanelTopKeys)
                        {
                            NativeInput.Press(key);
                            Thread.Sleep(200);
                        }
                    }
                    else if (panelStep == 2 &&
                        BlockbenchWorkflow
                            .ElementPanelScrollbarUpPlan(
                                Bb(snapshot), screenW, screenH)
                            is { } thumb)
                    {
                        // v48: drag scrollbar thumb up.
                        _log.Line("deep_bb_workflow",
                            "stage=properties_scrollbar_up " +
                            $"from={thumb[0].X},{thumb[0].Y} " +
                            $"to={thumb[^1].X},{thumb[^1].Y} " +
                            $"step={panelStep}");
                        _arrow?.GlideTo(thumb[0].X,
                            thumb[0].Y, "ELEMENT");
                        NativeInput.DragPath(thumb);
                    }
                    else
                    {
                    var (hx, hy) = BlockbenchWorkflow
                        .ElementPanelScrollPoint(Bb(snapshot),
                            screenW, screenH);
                    // v46: direction from panel content each
                    // step: +5 up when Shading/Render Order
                    // show without Size, -3 down from
                    // Name/Position, else -5 down (v40).
                    var notches = BlockbenchWorkflow
                        .ElementPanelScrollNotches(Bb(snapshot),
                            screenW, screenH);
                    _log.Line("deep_bb_workflow",
                        "stage=properties_scroll_only " +
                        $"x={hx} y={hy} notches={notches} " +
                        $"scrolled_down={scrolledDown} " +
                        $"step={panelStep}");
                    _arrow?.GlideTo(hx, hy, "properties");
                    NativeInput.HoverAt(hx, hy);
                    Thread.Sleep(150);
                    NativeInput.Scroll(notches);
                    }
                }
                else if (panelStep == 0 && panelTargets.Count > 0 &&
                    !BlockbenchWorkflow.PropertiesPanelOpen(
                        Bb(snapshot), screenW, screenH))
                {
                    var t = panelTargets[0];
                    _log.Line("deep_bb_workflow",
                        "stage=properties_open target=" +
                        $"{t.Role}:{PointerTag.Short(t.Name)} " +
                        $"@{t.CenterX},{t.CenterY} " +
                        "candidates=[" +
                        BlockbenchWorkflow.CandidatesNote(panelTargets) +
                        "]");
                    GlideClick(t);
                }
                else if (panelStep == 3 && panelTargets.Count > 1)
                {
                    var t = panelTargets[1];
                    _log.Line("deep_bb_workflow",
                        "stage=properties_open target=" +
                        $"{t.Role}:{PointerTag.Short(t.Name)} " +
                        $"@{t.CenterX},{t.CenterY}");
                    GlideClick(t);
                }
                else if (panelStep is 0 or 2 or 5)
                {
                    // No labelled Element/Properties control (or
                    // clicking it exposed nothing): keyboard
                    // route. Re-select the outliner row so focus
                    // starts in the editor, then Tab through the
                    // focus order — Electron panels expose their
                    // inputs to Tab even when UIA labels are
                    // missing. Never a generic expand_more click.
                    _log.Line("deep_bb_workflow",
                        "stage=properties_keyboard route=tab " +
                        $"step={panelStep} labelled_targets=" +
                        $"{panelTargets.Count} right_panel=[" +
                        BlockbenchWorkflow
                            .RightPanelCandidatesNote(
                                Bb(snapshot), screenW, screenH) +
                        "]");
                    if (cube is { HasBounds: true })
                    {
                        GlideClick(cube);
                        Thread.Sleep(250);
                    }
                    for (var tab = 0; tab < 6; tab++)
                    {
                        NativeInput.Press(panelStep == 5
                            ? "shift+tab" : "tab");
                        Thread.Sleep(120);
                    }
                }
                else
                {
                    var hx = scrollTarget?.CenterX ??
                        Math.Max(0, screenW * 3 / 4);
                    var hy = scrollTarget?.CenterY ??
                        Math.Max(0, screenH * 2 / 3);
                    var notches = panelStep % 2 == 1 ? -5 : 5;
                    _log.Line("deep_bb_workflow",
                        $"stage=properties_scroll x={hx} y={hy} " +
                        $"notches={notches} step={panelStep}");
                    _arrow?.GlideTo(hx, hy, "properties");
                    NativeInput.HoverAt(hx, hy);
                    Thread.Sleep(150);
                    NativeInput.Scroll(notches);
                }
                Thread.Sleep(450);
                snapshot = Fresh();
                fields = BlockbenchWorkflow.FindSizeFields(
                    Bb(snapshot), screenW, screenH);
                _log.Line("deep_bb_workflow",
                    $"stage=properties_state step={panelStep} " +
                    "open=" + BlockbenchWorkflow
                        .PropertiesPanelOpen(Bb(snapshot),
                            screenW, screenH) +
                    $" fields={fields.Count}");
            }
            // Log ALL numeric edits, not just the chosen row:
            // fields=0 must show what the panel actually exposed.
            _log.Line("deep_bb_workflow",
                $"stage=resize_candidates fields={fields.Count} " +
                "numeric_edits=[" +
                BlockbenchWorkflow.NumericEditCandidatesNote(
                    Bb(snapshot)) + "] right_panel=[" +
                BlockbenchWorkflow.RightPanelCandidatesNote(
                    Bb(snapshot), screenW, screenH) + "]");
            if ((state.BlockbenchBaseline is null ||
                    state.BlockbenchBaseline.Count == 0) &&
                fields.Count > 0)
                state.BlockbenchBaseline = fields.Select(f =>
                    BlockbenchWorkflow.NumericValue(f) ?? 0)
                    .ToList();
            var targets = BlockbenchWorkflow.EffectiveTargetSize(
                bb, state.BlockbenchBaseline, fields.Count);
            if (fields.Count == 0 || targets.Count == 0)
            {
                _log.Line("deep_bb_workflow",
                    $"stage=resize_no_fields fields={fields.Count} " +
                    $"targets={targets.Count} numeric_edits=[" +
                    BlockbenchWorkflow.NumericEditCandidatesNote(
                        Bb(snapshot)) + "] right_panel=[" +
                    BlockbenchWorkflow.RightPanelCandidatesNote(
                        Bb(snapshot), screenW, screenH) + "]");
            }
            else
            {
                // v57: Ctrl+A in a Size field deselects ALL
                // elements (counter 0/3, verified live), so a
                // field edit can lose the selection mid-loop.
                // Before typing, witness the counter and
                // re-select the cube row if it dropped to zero.
                bool ReselectIfDeselected(string when)
                {
                    if (!BlockbenchWorkflow.SelectionDeselected(
                            Bb(snapshot)))
                        return false;
                    var row = BlockbenchWorkflow.FindCuboidRow(
                            Bb(snapshot), bb.TargetName,
                            screenW, screenH) ??
                        (BlockbenchWorkflow.FindOutlinerElement(
                                Bb(snapshot), bb.TargetName,
                                screenW, screenH) is { } anyRow &&
                         !BlockbenchWorkflow.IsMeshRow(anyRow)
                            ? anyRow : null);
                    _log.Line("deep_bb_workflow",
                        $"stage=resize_reselect when={when} " +
                        (row is { HasBounds: true }
                            ? $"el={row.Role}:" +
                              $"{PointerTag.Short(row.Name)} " +
                              $"@{row.CenterX},{row.CenterY}"
                            : "el=none"));
                    if (row is not { HasBounds: true })
                        return false;
                    GlideClick(row);
                    Thread.Sleep(400);
                    snapshot = Fresh();
                    fields = BlockbenchWorkflow.FindSizeFields(
                        Bb(snapshot), screenW, screenH);
                    return true;
                }
                for (var i = 0; i < targets.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    // Re-read per field: Enter re-renders the panel
                    // and stale coords/ids would click the wrong box.
                    snapshot = Fresh();
                    fields = BlockbenchWorkflow
                        .FindSizeFields(Bb(snapshot), screenW,
                            screenH);
                    ReselectIfDeselected($"before_index_{i}");
                    if (i >= fields.Count || !fields[i].HasBounds)
                    {
                        _log.Line("deep_bb_workflow",
                            $"stage=resize_field_lost index={i} " +
                            $"fields={fields.Count}");
                        break;
                    }
                    _log.Line("deep_bb_workflow",
                        $"stage=resize index={i} value={Num(targets[i])} " +
                        $"@{fields[i].CenterX},{fields[i].CenterY}");
                    GlideClick(fields[i]);
                    Thread.Sleep(200);
                    snapshot = Fresh();
                    fields = BlockbenchWorkflow
                        .FindSizeFields(Bb(snapshot), screenW,
                            screenH);
                    var sizeSet = i < fields.Count &&
                        TrySetBbValue(snapshot, fields[i],
                            Num(targets[i]));
                    _log.Line("deep_bb_workflow",
                        "stage=resize_setvalue " +
                        $"index={i} ok={sizeSet} " +
                        $"value={Num(targets[i])}");
                    if (!sizeSet)
                    {
                        // v57: NO Ctrl+A / Delete here. The
                        // click auto-selected the field value,
                        // so typing replaces it; Ctrl+A is
                        // Blockbench's deselect-all shortcut
                        // (0/3) and Delete could remove the
                        // element if focus was lost.
                        NativeInput.TypeText(Num(targets[i]));
                        Thread.Sleep(120);
                    }
                    NativeInput.Press("enter");
                    Thread.Sleep(300);
                    // v56: per-field READBACK. v55: Y stayed 2
                    // (SetValue false/uncommitted) while X/Z
                    // became 4, and nobody re-checked Y. If this
                    // field does not read the target, typing
                    // fallback with a fresh click/focus — once.
                    snapshot = Fresh();
                    fields = BlockbenchWorkflow
                        .FindSizeFields(Bb(snapshot), screenW,
                            screenH);
                    var readback = i < fields.Count
                        ? BlockbenchWorkflow.NumericValue(fields[i])
                        : null;
                    if (readback != targets[i] &&
                        i < fields.Count && fields[i].HasBounds)
                    {
                        _log.Line("deep_bb_workflow",
                            "stage=resize_typing_fallback " +
                            $"index={i} value={Num(targets[i])} " +
                            $"setvalue_ok={sizeSet} " +
                            $"readback={readback} " +
                            "keys=" + string.Join(",",
                                BlockbenchWorkflow
                                    .ResizeTypingClearKeys));
                        // A deselected cube (0/N) has no Size
                        // row to type into: re-select first,
                        // then re-find the field.
                        ReselectIfDeselected(
                            $"fallback_index_{i}");
                        if (i < fields.Count &&
                            fields[i].HasBounds)
                        {
                            GlideClick(fields[i]);
                            Thread.Sleep(200);
                            // v57: field-local clear only --
                            // Home+Shift+End, then typing
                            // replaces the selection. Never
                            // Ctrl+A (deselect-all) / Delete.
                            foreach (var key in BlockbenchWorkflow
                                         .ResizeTypingClearKeys)
                            {
                                NativeInput.Press(key);
                                Thread.Sleep(80);
                            }
                            NativeInput.TypeText(Num(targets[i]));
                            Thread.Sleep(120);
                            NativeInput.Press("enter");
                            Thread.Sleep(300);
                        }
                    }
                }
                snapshot = Fresh();
                _log.Line("deep_bb_resize",
                    $"verified={bb.SizeVerified(Bb(snapshot), state.BlockbenchBaseline)} " +
                    "values=" + string.Join("x",
                        BlockbenchTaskState.SizeFieldValues(
                            Bb(snapshot))));
            }
        }

        snapshot = Fresh();
        if (bb.Verified(Bb(snapshot), state.BlockbenchBaseline,
                screenW, screenH))
        {
            var sizeNote = string.Join("x",
                BlockbenchTaskState.SizeFieldValues(Bb(snapshot)));
            _log.Line("deep_blockbench_verified",
                $"via=deterministic name={bb.TargetName} size={sizeNote}");
            return "Done: verified in Blockbench" +
                (bb.RenameAsked ? $" name=\"{bb.TargetName}\"" : "") +
                (bb.ResizeAsked ? " size=" + sizeNote : "") + ".";
        }
        _log.Line("deep_bb_workflow",
            "stage=incomplete missing=" +
            bb.Missing(Bb(snapshot), state.BlockbenchBaseline,
                screenW, screenH) +
            $" name_verified={bb.NameVerified(Bb(snapshot), screenW, screenH)}" +
            $" size_verified={bb.SizeVerified(Bb(snapshot), state.BlockbenchBaseline)}" +
            " fallback=model");
        return null;
    }


    private static bool IsCapCutForeground(UiaSnapshot snapshot) =>
        snapshot.ForegroundTitle.Contains("CapCut",
            StringComparison.OrdinalIgnoreCase) ||
        (NativeInput.ForegroundInfo() is { } fg && !fg.IsSelf &&
         fg.ProcessName.Contains("capcut",
             StringComparison.OrdinalIgnoreCase));

    /// <summary>Deterministic CapCut add-text (v60): drag the
    /// Default text tile to the timeline FIRST (Add text header
    /// click does nothing; OCR splits Default/text), verify the
    /// element outside the left panel, click player/edit field,
    /// Ctrl+A, type, verify readback.</summary>
    private async Task<string?> TryCapCutTextWorkflow(
        RunState state, CancellationToken ct)
    {
        var target = state.CapCut.TargetText;
        if (target.Length == 0) return null;
        var (sw, sh) = ScreenCapture.PrimarySize;
        var snap0 = UiaTree.ReadSnapshot(240, forceFresh: true);
        if (CapCutWorkflow.TextVerified(Bb(snap0), target))
        {
            state.CapCut.Observe(
                new[] { new DesktopAction("click") }, new[] { true });
            return $"Done: text \"{target}\" verified in CapCut.";
        }
        async Task<bool> Appeared()
        {
            var snap = UiaTree.ReadSnapshot(240, forceFresh: true);
            if (CapCutWorkflow.FindTextEditField(Bb(snap), target)
                    is not null)
                return true;
            var words = await Grounding.OcrWordsAsync(_log, ct);
            return CapCutWorkflow.TextAppearedOutsidePanel(
                words, target, sw);
        }
        if (!await Appeared())
        {
            var words = await Grounding.OcrWordsAsync(_log, ct);
            var tile = CapCutWorkflow.FindDefaultTextTile(words, sw, sh)
                ?? CapCutWorkflow.TileGeometryPoint(sw, sh);
            var via = CapCutWorkflow.FindDefaultTextTile(words, sw, sh)
                is not null ? "ocr_split" : "geometry";
            var drop = CapCutWorkflow.TimelinePoint(sw, sh);
            _log.Line("deep_capcut_workflow",
                $"stage=drag_tile via={via} from={tile.X},{tile.Y} " +
                $"to={drop.X},{drop.Y}");
            _arrow?.GlideTo(tile.X, tile.Y, "Default text");
            await Task.Delay(220, ct);
            NativeInput.DragPath(new[] {
                tile,
                ((tile.X + drop.X) / 2, (tile.Y + drop.Y) / 2),
                drop });
            _arrow?.ClickPulse();
            await Task.Delay(900, ct);
        }
        var appeared = await Appeared();
        _log.Line("deep_capcut_workflow",
            $"stage=element_check appeared={appeared}");
        if (!appeared) return null;
        var snap2 = UiaTree.ReadSnapshot(240, forceFresh: true);
        var field = CapCutWorkflow.FindTextEditField(
            Bb(snap2), target, sw);
        if (field is not null && field.Width > 0 &&
            field.CenterX > sw * 2 / 3)
        {
            _log.Line("deep_capcut_workflow",
                "stage=right_panel_edit via=uia " +
                $"x={field.CenterX} y={field.CenterY}");
            _arrow?.GlideTo(field.CenterX, field.CenterY, "Basic");
            NativeInput.ClickAt(field.CenterX, field.CenterY);
        }
        else
        {
            var words2 = await Grounding.OcrWordsAsync(_log, ct);
            var box = CapCutWorkflow.FindRightPanelEditBox(
                words2, sw, sh);
            var point = box ??
                CapCutWorkflow.RightPanelEditPoint(sw, sh);
            _log.Line("deep_capcut_workflow",
                "stage=right_panel_edit via=" +
                (box is not null ? "ocr" : "geometry") +
                $" x={point.X} y={point.Y}");
            _arrow?.GlideTo(point.X, point.Y, "Basic");
            NativeInput.ClickAt(point.X, point.Y);
        }
        await Task.Delay(300, ct);
        NativeInput.Press("ctrl+a");
        NativeInput.TypeText(target);
        await Task.Delay(700, ct);
        state.CapCut.Observe(
            new[] { new DesktopAction("type", Text: target) },
            new[] { true });
        var snap3 = UiaTree.ReadSnapshot(240, forceFresh: true);
        var words3 = await Grounding.OcrWordsAsync(_log, ct);
        var verified = CapCutWorkflow.TextVerified(Bb(snap3), target,
            words3.Select(w => w.Text));
        _log.Line("deep_capcut_workflow",
            $"stage=verify verified={verified} words={words3.Count}");
        if (verified)
            _log.Line("deep_capcut_verified",
                "via=deterministic_text_workflow");
        return verified
            ? $"Done: text \"{target}\" verified in CapCut."
            : null;
    }


    private static bool IsPaintForeground(UiaSnapshot snapshot) =>
        snapshot.ForegroundTitle.Contains("Paint",
            StringComparison.OrdinalIgnoreCase) ||
        snapshot.ForegroundTitle.Contains("الرسام") ||
        (NativeInput.ForegroundInfo() is { } fg && !fg.IsSelf &&
         (fg.ProcessName.Contains("mspaint",
              StringComparison.OrdinalIgnoreCase) ||
          fg.ProcessName.Contains("PaintStudio",
              StringComparison.OrdinalIgnoreCase) ||
          fg.Title.Contains("Paint",
              StringComparison.OrdinalIgnoreCase)));

    /// <summary>v82: clean canvas deterministically BEFORE the
    /// first model round of a new drawing. v81 house: Paint was
    /// opened by target_first AFTER the draw-workflow check, so
    /// the model dragged a roof onto the old picture before any
    /// clean ran. Now RunAsync calls this right after target_first
    /// (and TryDrawWorkflow reuses it); a model drag is gated
    /// until it returns true. True = clean verified or not wanted
    /// (edit); false = wanted but not verified — never draw.</summary>
    private async Task<bool> EnsureCleanCanvasAsync(RunState state,
        UiaSnapshot snapshot, CancellationToken ct)
    {
        // v89: edit NEVER cleans, whatever words it carries.
        if (AppKnowledge.IsEditRequest(state.Request))
        {
            _log.Line("deep_draw_workflow",
                "stage=edit_no_clean reason=edit_request");
            return true;
        }
        if (!AppKnowledge.WantsCleanCanvas(state.Request))
            return true;
        if (state.CleanCanvasDone) return true;
        if (!IsPaintForeground(snapshot)) return false;
        var (sw, sh) = ScreenCapture.PrimarySize;
        // v72: maximize Paint BEFORE canvas detection — a
        // restored/small window shrinks the white rect under
        // the size floor, especially with blobs on it.
        if (IsPaintForeground(snapshot))
        {
            var before = NativeInput.ForegroundRect();
            NativeInput.MaximizeForeground();
            _log.Line("deep_draw_workflow",
                "stage=maximize_paint before=" +
                $"{before.X},{before.Y},{before.Width}x{before.Height}");
            await Task.Delay(650, ct);
        }
        // v78 clean canvas, verified: Ctrl+N did not clear
        // (save dialog unseen / Paint ignored it) and the new
        // drawing layered over the old. Now: probe blankness
        // by white-pixel ratio inside the canvas; Ctrl+N ->
        // poll for the save dialog -> Don't Save/عدم الحفظ;
        // re-probe; still not blank -> menu New -> discard
        // again; still not blank -> honest failure, never
        // draw over the old picture. Edit requests never
        // reach here (WantsCleanCanvas=false).
        // v96: probe carries coloured-pixel evidence
        // (count, excluded bottom-shadow samples, and a
        // location/RGB sample of counted pixels) so a
        // persistent colored~0.0106 at white=0.989 can be
        // audited from the log, not guessed at.
        async Task<(DrawCanvas.Rect? Rect, double Ratio,
            double Colored, string Evidence)> ProbeCanvas()
        {
            // v99: our own overlay is not ink. Live blank
            // sample carried the dark pointer label at canvas
            // centre + a red dot, so the probe counted
            // AeroPilot itself. Park/hide the pointer first,
            // let the UI thread apply it, then mask any
            // remaining own-window rects (capsule/settings)
            // and the pointer's old footprint (hide race)
            // out of the capture before measuring.
            var park = _arrow?.ParkForCapture();
            if (park is { OnScreen: true })
                await Task.Delay(140, ct);
            var (pix, pw, ph) =
                ScreenCapture.CapturePixels(step: 4);
            var overlayRects =
                NativeInput.SelfWindowRects(sw, sh);
            if (park is { OnScreen: true } pk)
                overlayRects.Add(
                    DrawCanvas.PointerFootprint(pk.X, pk.Y));
            var overlayMasked = DrawCanvas.MaskOverlayRects(
                pix, pw, ph, 4, overlayRects);
            _log.Line("deep_draw_workflow",
                "stage=probe_overlay_excluded pointer_parked=" +
                (park is { OnScreen: true } p2
                    ? $"from={p2.X},{p2.Y}"
                    : "already_offscreen") +
                $" overlay_rects={overlayRects.Count} " +
                $"overlay_masked={overlayMasked}");
            // v80: largest white connected component, sidebar
            // x<260 excluded — the v79 row-run rect swallowed
            // the sidebar (28,248,1220x372, blank=0.858).
            var (comp, ratio) = DrawCanvas.LargestWhiteComponent(
                pix, pw, ph, step: 4);
            if (comp is not null)
            {
                var cp = DrawCanvas.ProbeColored(
                    pix, pw, ph, comp, step: 4);
                return (comp, ratio, cp.Share,
                    $"colored_count={cp.Count}/{cp.Total} " +
                    $"bottom_excluded={cp.BottomExcluded} " +
                    $"colored_sample={cp.Sample}");
            }
            var white = DrawCanvas.FindWhiteCanvas(pix, pw, ph,
                step: 4);
            if (white is null) return (null, 0, 1, "colored_sample=none");
            var fresh = UiaTree.ReadSnapshot(400,
                forceFresh: true);
            var rect = DrawCanvas.Combine(white,
                DrawCanvas.FindCanvasElement(Bb(fresh), sw, sh))
                ?? white;
            var wp = DrawCanvas.ProbeColored(
                pix, pw, ph, rect, step: 4);
            return (rect, DrawCanvas.WhiteRatio(pix, pw, ph,
                rect, step: 4), wp.Share,
                $"colored_count={wp.Count}/{wp.Total} " +
                $"bottom_excluded={wp.BottomExcluded} " +
                $"colored_sample={wp.Sample}");
        }
        // v92: after discarding, Paint can expose a
        // stable-looking rect while the new blank canvas
        // is still replacing/fading in. Rect stability is
        // not settled, and white<0.98 on an early probe is
        // not proof clean failed. Poll until the canvas is
        // actually blank or the full 6s timeout expires;
        // never return on the first/stable rect.
        async Task<(DrawCanvas.Rect? Rect, double Ratio,
            double Colored, string Evidence)>
            ProbeCanvasSettled(string via)
        {
            var elapsed = 700;
            await Task.Delay(elapsed, ct);
            var probe = await ProbeCanvas();
            for (var i = 0;
                 DrawCanvas.ShouldKeepSettling(elapsed,
                     probe.Ratio, probe.Colored); i++)
            {
                var delay = DrawCanvas.NextSettleDelayMs(elapsed);
                await Task.Delay(delay, ct);
                elapsed += delay;
                probe = await ProbeCanvas();
                _log.Line("deep_draw_workflow",
                    $"stage=clean_canvas_settle via={via} " +
                    $"try={i} elapsed_ms={elapsed} rect=" +
                    (probe.Rect is null ? "none" :
                        $"{probe.Rect.X},{probe.Rect.Y}," +
                        $"{probe.Rect.Width}x{probe.Rect.Height}") +
                    $" white_ratio={probe.Ratio:F3}" +
                    $" colored={probe.Colored:F4} " +
                    probe.Evidence +
                    " blank=" + DrawCanvas.IsBlankCanvas(
                        probe.Ratio, probe.Colored));
            }
            return probe;
        }
        async Task<bool> DiscardSaveDialog(string via)
        {
            for (var poll = 0; poll < 5; poll++)
            {
                await Task.Delay(500, ct);
                var dialog = UiaTree.ReadSnapshot(400,
                    forceFresh: true);
                if (AppKnowledge.FindDiscardChoice(Bb(dialog))
                        is not { } discard) continue;
                _log.Line("deep_draw_workflow",
                    $"stage=clean_canvas_discard via={via} " +
                    $"poll={poll} choice=" +
                    PointerTag.Short(discard.Name));
                _arrow?.GlideTo(discard.CenterX,
                    discard.CenterY, discard.Name);
                await Task.Delay(200, ct);
                if (dialog.ById(discard.Id) is { } dh &&
                    dialog.TryActivate(dh) is null)
                    NativeInput.ClickAt(discard.CenterX,
                        discard.CenterY);
                await Task.Delay(900, ct);
                _log.Line("deep_draw_workflow",
                    $"stage=clean_canvas_dialog via={via} " +
                    "seen=True discarded=True");
                return true;
            }
            _log.Line("deep_draw_workflow",
                $"stage=clean_canvas_dialog via={via} " +
                "seen=False discarded=False");
            return false;
        }
        // v83: foreground != keyboard focus. Live v82 Ctrl+N
        // produced no dialog, ratio stuck at 0.973. Click the
        // title bar (safe centre point) and verify Paint is
        // still foreground before sending keys/menu clicks.
        async Task<bool> FocusPaint(string via)
        {
            var (tx, ty) =
                AppKnowledge.PaintTitleBarPoint(sw, sh);
            _arrow?.GlideTo(tx, ty, "الرسام");
            NativeInput.ClickAt(tx, ty);
            await Task.Delay(350, ct);
            var fg = NativeInput.ForegroundInfo();
            var ok = fg is not null && !fg.IsSelf &&
                (fg.ProcessName.Contains("mspaint",
                     StringComparison.OrdinalIgnoreCase) ||
                 fg.ProcessName.Contains("PaintStudio",
                     StringComparison.OrdinalIgnoreCase) ||
                 fg.Title.Contains("Paint",
                     StringComparison.OrdinalIgnoreCase) ||
                 fg.Title.Contains("الرسام"));
            _log.Line("deep_draw_workflow",
                $"stage=clean_canvas_focus via={via} ok={ok} " +
                $"at={tx},{ty} foreground=" +
                PointerTag.Short(fg?.Title ?? "none"));
            return ok;
        }
        if (state.CleanCanvasAttempted &&
            !state.CleanCanvasDone &&
            AppKnowledge.WantsCleanCanvas(state.Request) &&
            IsPaintForeground(snapshot))
        {
            // v79 clean once per command: a failed clean is
            // terminal for this command, never re-cleaned
            // (and never drawn over) on the next round.
            _log.Line("deep_draw_workflow",
                "stage=clean_canvas_skip " +
                "reason=already_attempted");
            return false;
        }
        if (!state.CleanCanvasAttempted &&
            AppKnowledge.WantsCleanCanvas(state.Request) &&
            IsPaintForeground(snapshot))
        {
            state.CleanCanvasAttempted = true;
            var (rect0, ratio0, colored0, evidence0) =
                await ProbeCanvas();
            _log.Line("deep_draw_workflow",
                $"stage=clean_canvas_probe white_ratio={ratio0:F3} " +
                $"colored={colored0:F4} {evidence0} " +
                $"blank={DrawCanvas.IsBlankCanvas(ratio0, colored0)}");
            if (rect0 is not null &&
                DrawCanvas.IsBlankCanvas(ratio0, colored0))
                state.CleanCanvasDone = true;
            else
            {
                await FocusPaint("ctrl_n");
                NativeInput.Press("ctrl+n");
                _log.Line("deep_draw_workflow",
                    "stage=clean_canvas via=ctrl_n");
                await DiscardSaveDialog("ctrl_n");
                var (rect1, ratio1, colored1, evidence1) =
                    await ProbeCanvasSettled("ctrl_n");
                _log.Line("deep_draw_workflow",
                    "stage=clean_canvas_verify via=ctrl_n " +
                    $"white_ratio={ratio1:F3} " +
                    $"colored={colored1:F4} {evidence1} " +
                    $"blank={DrawCanvas.IsBlankCanvas(ratio1, colored1)}");
                if (rect1 is not null &&
                    DrawCanvas.IsBlankCanvas(ratio1, colored1))
                    state.CleanCanvasDone = true;
                else
                {
                    // v83 Menu «قائمة» > «جديد» retry. Live
                    // v82 menu=none: UIA exposes no named menu
                    // element, so fall back to the top-right
                    // geometry point; poll for «جديد» and
                    // verify the menu actually opened.
                    await FocusPaint("menu_new");
                    var menuSnap = UiaTree.ReadSnapshot(400,
                        forceFresh: true);
                    var menu = AppKnowledge.FindMenuButton(
                        Bb(menuSnap));
                    var (gx, gy) =
                        AppKnowledge.PaintMenuPoint(sw, sh);
                    var menuX = menu?.CenterX ?? gx;
                    var menuY = menu?.CenterY ?? gy;
                    _log.Line("deep_draw_workflow",
                        "stage=clean_canvas_menu_retry menu=" +
                        (menu is null
                            ? $"geometry_top_right@{gx},{gy}"
                            : PointerTag.Short(menu.Name) +
                              $"@{menuX},{menuY}"));
                    _arrow?.GlideTo(menuX, menuY, "قائمة");
                    await Task.Delay(200, ct);
                    if (menu is null ||
                        menuSnap.ById(menu.Id) is not { } mh ||
                        menuSnap.TryActivate(mh) is null)
                        NativeInput.ClickAt(menuX, menuY);
                    UiTool? newItem = null;
                    UiaSnapshot? newSnap = null;
                    for (var poll = 0; poll < 5 &&
                         newItem is null; poll++)
                    {
                        await Task.Delay(450, ct);
                        newSnap = UiaTree.ReadSnapshot(400,
                            forceFresh: true);
                        newItem = AppKnowledge.FindNewChoice(
                            Bb(newSnap));
                    }
                    _log.Line("deep_draw_workflow",
                        "stage=clean_canvas_menu_open " +
                        $"new_found={newItem is not null}" +
                        (newItem is null ? "" :
                            " choice=" +
                            PointerTag.Short(newItem.Name)));
                    if (newItem is not null && newSnap is not null)
                    {
                        _arrow?.GlideTo(newItem.CenterX,
                            newItem.CenterY, newItem.Name);
                        await Task.Delay(200, ct);
                        if (newSnap.ById(newItem.Id)
                                is { } nh &&
                            newSnap.TryActivate(nh) is null)
                            NativeInput.ClickAt(
                                newItem.CenterX,
                                newItem.CenterY);
                        await DiscardSaveDialog("menu_new");
                    }
                    else NativeInput.Press("escape");
                    var (rect2, ratio2, colored2, evidence2) =
                        await ProbeCanvasSettled("menu_new");
                    _log.Line("deep_draw_workflow",
                        "stage=clean_canvas_verify via=menu_new " +
                        $"white_ratio={ratio2:F3} " +
                    $"colored={colored2:F4} {evidence2} " +
                        $"blank={DrawCanvas.IsBlankCanvas(ratio2, colored2)}");
                    if (rect2 is not null &&
                        DrawCanvas.IsBlankCanvas(ratio2, colored2))
                        state.CleanCanvasDone = true;
                }
            }
            if (!state.CleanCanvasDone)
            {
                _log.Line("deep_draw_workflow",
                    "stage=clean_canvas_failed " +
                    "reason=canvas_not_blank");
                return false;
            }
        }
        return state.CleanCanvasDone;
    }

    /// <summary>v87: switch Paint tool by exact name and verify
    /// the SELECTED tool name from a fresh UIA read
    /// («فرشاة ألوان زيتية» selected), never click dispatch.</summary>
    private async Task<bool> TrySelectDrawToolAsync(string tool,
        CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var snap = UiaTree.ReadSnapshot(400, forceFresh: true);
            var els = Bb(snap);
            var el = DrawCanvas.FindTool(els, tool);
            var selected = DrawCanvas.SelectedTool(els);
            _log.Line("deep_draw_workflow",
                $"stage=tool_select tool={tool} attempt={attempt} " +
                "element=" + (el is null ? "none"
                    : PointerTag.Short(el.Name)) +
                " selected=" + (selected is null ? "none"
                    : PointerTag.Short(selected.Name)));
            if (el is not null && el.Selected) return true;
            if (el is null)
            {
                var (sw, sh) = ScreenCapture.PrimarySize;
                var opener = DrawTaskState.FindPaletteOpener(
                    els, sw, sh);
                if (opener is null) return false;
                _arrow?.GlideTo(opener.CenterX, opener.CenterY,
                    opener.Name);
                await Task.Delay(200, ct);
                if (snap.ById(opener.Id) is { } oh &&
                    snap.TryActivate(oh) is null &&
                    opener.HasBounds)
                    NativeInput.ClickAt(opener.CenterX,
                        opener.CenterY);
                await Task.Delay(600, ct);
                continue;
            }
            _arrow?.GlideTo(el.CenterX, el.CenterY, el.Name);
            await Task.Delay(200, ct);
            if (snap.ById(el.Id) is { } h &&
                snap.TryActivate(h) is null && el.HasBounds)
                NativeInput.ClickAt(el.CenterX, el.CenterY);
            _arrow?.ClickPulse();
            await Task.Delay(500, ct);
        }
        var final = Bb(UiaTree.ReadSnapshot(400, forceFresh: true));
        var finalEl = DrawCanvas.FindTool(final, tool);
        var ok = finalEl is not null &&
            (finalEl.Selected || finalEl.Focused);
        _log.Line("deep_draw_workflow",
            $"stage=tool_selected tool={tool} ok={ok} name=" +
            (finalEl is null ? "none"
                : PointerTag.Short(finalEl.Name)) +
            $" selected={finalEl?.Selected}");
        return ok;
    }


    /// <summary>v94 erase ONE stored part with the ERASER tool
    /// («احذف الذيل»): select الممحاة and verify it is the
    /// selected tool by name, set a wide thickness, drag dense
    /// strokes over the part region, verify its colour is gone
    /// inside the part. Never paints over it with a pencil.
    /// One slower second pass before honest failure.</summary>
    private async Task<bool> TryEraseWorkflow(RunState state,
        CancellationToken ct, PlanPart part,
        Action? onEraseStrokes = null)
    {
        var (sw, sh) = ScreenCapture.PrimarySize;
        DrawCanvas.Rect? canvas = null;
        for (var attempt = 0; attempt < 3 && canvas is null;
             attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var fresh = UiaTree.ReadSnapshot(400,
                forceFresh: true);
            var (pixels, pw, ph) =
                ScreenCapture.CapturePixels(step: 4);
            var white = DrawCanvas.LargestWhiteComponent(
                    pixels, pw, ph, step: 4).Rect ??
                DrawCanvas.FindWhiteCanvas(pixels, pw, ph,
                    step: 4);
            canvas = DrawCanvas.Combine(white,
                DrawCanvas.FindCanvasElement(Bb(fresh), sw, sh));
            if (canvas is null && attempt < 2)
                await Task.Delay(500, ct);
        }
        if (canvas is null)
        {
            _log.Line("deep_draw_plan",
                $"stage=erase_failed part={part.Name} " +
                "reason=canvas_missing");
            return false;
        }
        var geom = DrawPlanner.Geometry(canvas,
            new[] { part })[0];
        var canon = part.Color.Length > 0 ? part.Color : "black";
        (int Count, double Fill) Evidence()
        {
            var (pix, pw, ph) =
                ScreenCapture.CapturePixels(step: 2);
            var ev = DrawCanvas.AnalyzeShape(pix, pw, ph, 2,
                geom, canon);
            return (ev.Count, ev.FillRatio);
        }
        var before = Evidence();
        if (!await TrySelectDrawToolAsync("eraser", ct))
        {
            _log.Line("deep_draw_plan",
                $"stage=erase_failed part={part.Name} " +
                "reason=eraser_not_selected");
            return false;
        }
        // Wide eraser, verified from the thickness control.
        var targetThick = DrawCanvas.ToolTargetThickness("eraser");
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var snap = UiaTree.ReadSnapshot(400,
                forceFresh: true);
            var els = Bb(snap);
            var thick = DrawCanvas.FindThicknessControl(els);
            var selected = DrawCanvas.SelectedTool(els);
            _log.Line("deep_draw_plan",
                $"stage=erase_tool_selected part={part.Name} " +
                "tool=eraser name=" + (selected is null
                    ? "none" : PointerTag.Short(selected.Name)) +
                $" selected={selected?.Selected} " +
                "thickness=" + (thick is null ? "absent"
                    : DrawCanvas.ThicknessValue(thick)
                        .ToString()) +
                $" target={targetThick}");
            if (selected is null ||
                DrawCanvas.ToolCanonForName(selected.Name)
                    != "eraser")
                return false;
            if (thick is null ||
                DrawCanvas.ThicknessOk(thick, targetThick))
                break;
            var set = snap.ById(thick.Id) is { } th &&
                snap.TrySetRange(th, targetThick);
            if (!set)
            {
                var pt = DrawCanvas.ThicknessPoint(thick,
                    targetThick);
                _arrow?.GlideTo(pt.X, pt.Y, "Thickness");
                await Task.Delay(200, ct);
                NativeInput.ClickAt(pt.X, pt.Y);
            }
            await Task.Delay(450, ct);
        }
        var expanded = DrawCanvas.Expanded(geom, margin: 8);
        for (var pass = 1; pass <= 2; pass++)
        {
            ct.ThrowIfCancellationRequested();
            var strokes = DrawCanvas.ShapeStrokes(expanded,
                dense: true);
            _log.Line("deep_draw_plan",
                $"stage=erase part={part.Name} pass={pass} " +
                $"color={canon} before={before.Count} " +
                $"box={expanded.Box.X},{expanded.Box.Y}," +
                $"{expanded.Box.Width}x{expanded.Box.Height} " +
                $"strokes={strokes.Count}");
            foreach (var stroke in strokes)
            {
                if (stroke.Count == 0) continue;
                _arrow?.GlideTo(stroke[0].X, stroke[0].Y,
                    "الممحاة");
                await Task.Delay(160, ct);
                NativeInput.DragPath(stroke, delayMs: 12);
                _arrow?.ClickPulse();
                await Task.Delay(120, ct);
            }
            // v95: eraser strokes have landed — drop the part
            // from the stored map NOW, before verify. A
            // partial erase that fails verify must not leave
            // the map demanding the deleted part back.
            onEraseStrokes?.Invoke();
            await Task.Delay(450, ct);
            var after = Evidence();
            var gone = DrawCanvas.EraseGone(before.Count,
                after.Count, after.Fill);
            _log.Line("deep_draw_plan",
                $"stage=erase_verify part={part.Name} " +
                $"pass={pass} color={canon} " +
                $"before={before.Count} after={after.Count} " +
                $"fill={after.Fill:F2} gone={gone}");
            if (gone) return true;
        }
        return false;
    }

    /// <summary>Deterministic house drawing (v69): model drags
    /// landed on Paint's left grey panel (478,307 etc.), canvas
    /// blank, visible_change=false, still success. Code detects
    /// the white canvas rect (screenshot + UIA), places
    /// body/roof/door inside it, selects each part colour via
    /// the exact-swatch path, drags, and done requires red+blue
    /// pixels INSIDE the canvas vs baseline. No model coords.
    /// Returns (done, ran, canvasMissing): ran=true with
    /// done=null is an honest failure — the model must not
    /// redraw with guessed coords. canvasMissing=true (v72:
    /// canvas=none after blobs, model fallback dragged blind)
    /// is terminal immediately: no model round at all.</summary>
    private async Task<(string? Done, bool Ran, bool CanvasMissing)>
        TryDrawWorkflow(RunState state, UiaSnapshot snapshot,
            CancellationToken ct,
            IReadOnlyList<PlanPart>? plan = null, bool clean = true,
            string recolorFrom = "", string tool = "pencil",
            Action? onPartsDrawn = null, bool repair = false)
    {
        var arabic = state.Request.Any(c =>
            c is >= '\u0600' and <= '\u06FF');
        var parts = plan?.Select(x => x.ToDrawPart(arabic)).ToList()
            ?? state.Draw.Parts;
        if (plan is null && !state.Draw.IsTemplate)
            return (null, false, false);
        var (sw, sh) = ScreenCapture.PrimarySize;
        // v89: a recolour is an edit — clean is forced off
        // even if a caller passes clean:true.
        if (recolorFrom.Length > 0) clean = false;
        if (clean &&
            !await EnsureCleanCanvasAsync(state, snapshot, ct))
            return (null, true, false);
        DrawCanvas.Rect? canvas = null;
        for (var attempt = 0; attempt < 3 && canvas is null;
             attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var fresh = UiaTree.ReadSnapshot(400, forceFresh: true);
            var (pixels, pw, ph) =
                ScreenCapture.CapturePixels(step: 4);
            // v80 component bbox first (no sidebar), row-run
            // only as fallback.
            var white = DrawCanvas.LargestWhiteComponent(
                    pixels, pw, ph, step: 4).Rect ??
                DrawCanvas.FindWhiteCanvas(
                    pixels, pw, ph, step: 4);
            var uia = DrawCanvas.FindCanvasElement(
                Bb(fresh), sw, sh);
            canvas = DrawCanvas.Combine(white, uia);
            _log.Line("deep_draw_workflow",
                $"stage=canvas attempt={attempt} white=" +
                (white is null ? "none" :
                    $"{white.X},{white.Y}," +
                    $"{white.Width}x{white.Height}") +
                " uia=" + (uia is null ? "none" :
                    $"{uia.X},{uia.Y},{uia.Width}x{uia.Height}") +
                " canvas=" + (canvas is null ? "none" :
                    $"{canvas.X},{canvas.Y}," +
                    $"{canvas.Width}x{canvas.Height}"));
            if (canvas is null && attempt < 2)
                await Task.Delay(500, ct);
        }
        if (canvas is null)
        {
            _log.Line("deep_draw_workflow",
                "stage=canvas_missing_no_model_drag attempts=3");
            return (null, true, true);
        }
        var required = parts.Select(p => p.Color)
            .Where(c => c.Length > 0).Distinct().ToList();
        Dictionary<string, int> Counts() => required.ToDictionary(
            c => c, c => ScreenCapture.CountColorPixels(canvas, c));
        var baseline = Counts();
        var geometry = plan is not null
            ? DrawPlanner.Geometry(canvas, plan)
            : DrawCanvas.GenericGeometry(canvas, parts);
        // v86 recolour: expanded region + dense hatch so the
        // old colour is fully covered, not fringed.
        var isRecolor = recolorFrom.Length > 0;
        if (isRecolor)
            geometry = geometry.Select(g =>
                DrawCanvas.Expanded(g)).ToList();

        // v70: pencil + thickness ~5 BEFORE any stroke, and
        // re-asserted after each colour click (opening Brushes
        // left the oil brush at thickness 50 selected; it
        // stamped 3 blobs that colour counts called a house).
        bool ClickEl(UiaSnapshot snap, BbElement el, string what)
        {
            _log.Line("deep_draw_workflow",
                $"stage=tool_click what={what} element={el.Role}:" +
                $"{PointerTag.Short(el.Name)} @{el.CenterX},{el.CenterY}");
            _arrow?.GlideTo(el.CenterX, el.CenterY, el.Name);
            Thread.Sleep(200);
            if (snap.ById(el.Id) is { } h &&
                snap.TryActivate(h) is not null)
            { _arrow?.ClickPulse(); return true; }
            if (!el.HasBounds) return false;
            NativeInput.ClickAt(el.CenterX, el.CenterY);
            _arrow?.ClickPulse();
            return true;
        }
        var targetThick = DrawCanvas.ToolTargetThickness(tool);
        async Task<bool> EnsurePencilThin(string when) // v87: named tool
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                var snap = UiaTree.ReadSnapshot(400, forceFresh: true);
                var els = Bb(snap);
                var pencil = DrawCanvas.FindTool(els, tool);
                var thick = DrawCanvas.FindThicknessControl(els);
                _log.Line("deep_draw_workflow",
                    $"stage=tool_check when={when} attempt={attempt} " +
                    $"tool={tool} element=" + (pencil is null ? "none" :
                        $"{PointerTag.Short(pencil.Name)}@" +
                        $"{pencil.CenterX},{pencil.CenterY}") +
                    " selected=" +
                    (DrawCanvas.SelectedTool(els) is { } sel
                        ? PointerTag.Short(sel.Name) : "none") +
                    " thickness=" + (thick is null ? "none" :
                        $"{PointerTag.Short(thick.Name)}=" +
                        $"{DrawCanvas.ThicknessValue(thick)}"));
                if (pencil is null)
                {
                    var opener = DrawTaskState.FindPaletteOpener(
                        els, sw, sh);
                    if (opener is null ||
                        !ClickEl(snap, opener, "brushes_open"))
                        return false;
                    await Task.Delay(600, ct);
                    continue;
                }
                if (attempt == 0 && !pencil.Selected)
                {
                    ClickEl(snap, pencil, tool);
                    await Task.Delay(450, ct);
                    continue; // re-read: thickness may now show
                }
                if (thick is null)
                {
                    _log.Line("deep_draw_workflow",
                        $"stage=tool_ready when={when} " +
                        $"thickness=absent tool={tool} " +
                        $"selected={pencil.Selected} " +
                        $"name={PointerTag.Short(pencil.Name)}");
                    return true; // pencil itself is thin
                }
                if (DrawCanvas.ThicknessOk(thick, targetThick))
                {
                    _log.Line("deep_draw_workflow",
                        $"stage=tool_ready when={when} tool={tool} " +
                        $"name={PointerTag.Short(pencil.Name)} " +
                        $"selected={pencil.Selected} " +
                        $"thickness={DrawCanvas.ThicknessValue(thick)}");
                    return pencil.Selected || pencil.Focused ||
                        tool == "pencil";
                }
                var set = snap.ById(thick.Id) is { } th &&
                    snap.TrySetRange(th, targetThick);
                _log.Line("deep_draw_workflow",
                    $"stage=thickness_set when={when} via=" +
                    (set ? "range_value" : "track_click") +
                    $" from={DrawCanvas.ThicknessValue(thick)} " +
                    $"target={targetThick}");
                if (!set)
                {
                    var pt = DrawCanvas.ThicknessPoint(thick, targetThick);
                    _arrow?.GlideTo(pt.X, pt.Y, "Thickness");
                    Thread.Sleep(200);
                    NativeInput.ClickAt(pt.X, pt.Y);
                }
                await Task.Delay(450, ct);
            }
            var finalSnap = UiaTree.ReadSnapshot(400,
                forceFresh: true);
            var finalThick = DrawCanvas.FindThicknessControl(
                Bb(finalSnap));
            var finalTool = DrawCanvas.FindTool(
                Bb(finalSnap), tool);
            var ok = (finalThick is null ||
                DrawCanvas.ThicknessOk(finalThick, targetThick)) &&
                finalTool is not null &&
                (finalTool.Selected || finalTool.Focused ||
                 tool == "pencil");
            _log.Line("deep_draw_workflow",
                $"stage=tool_ready when={when} ok={ok} tool={tool} " +
                "name=" + (finalTool is null ? "none"
                    : PointerTag.Short(finalTool.Name)) +
                $" selected={finalTool?.Selected} thickness=" +
                $"{DrawCanvas.ThicknessValue(finalThick)}");
            return ok;
        }
        // v88: colour click dispatch is not selection. Read the
        // SELECTED swatch back (exact canon: أصفر != أصفر فاتح);
        // on mismatch click the exact swatch element directly.
        async Task<bool> SelectColour(string canon, string label,
            string partName)
        {
            var fresh = UiaTree.ReadSnapshot(240, forceFresh: true);
            var outcome = Execute(new DesktopAction("click",
                Label: label), fresh, sw, sh, state, ct);
            await Task.Delay(350, ct);
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var snap = UiaTree.ReadSnapshot(400,
                    forceFresh: true);
                var els = Bb(snap);
                var selected =
                    DrawTaskState.SelectedSwatchCanon(els);
                _log.Line("deep_draw_workflow",
                    $"stage=colour_selected part={partName} " +
                    $"canon={canon} selected={selected ?? "none"} " +
                    $"attempt={attempt} click_ok={outcome.Ok}");
                if (selected == canon) return true;
                var el = DrawTaskState.FindColorElement(
                    els, canon, sw, sh);
                if (el is null) return outcome.Ok &&
                    selected is null;
                if (!ClickEl(snap, el, "colour_exact"))
                    return false;
                await Task.Delay(400, ct);
            }
            var finalEls = Bb(UiaTree.ReadSnapshot(400,
                forceFresh: true));
            return DrawTaskState.SelectedSwatchCanon(finalEls)
                == canon;
        }
        if (!await EnsurePencilThin("before_parts"))
        {
            _log.Line("deep_draw_workflow",
                "stage=tool_failed reason=pencil_or_thickness");
            return (null, true, false);
        }
        // v74 stroke probe FIRST: one short line along the body
        // top edge (redrawn by the body part, so no stray mark),
        // verified by pixels changing ALONG the segment vs the
        // before frame. v73 dragged with pencil+thickness ready
        // and painted nothing; without this gate the workflow
        // would drag all three parts into the void and only
        // learn at final verify. Probe failure = honest stop.
        {
            var first = parts[0];
            var geom0 = geometry.First(g => g.Name == first.Name);
            var canon0 = first.Color.Length > 0
                ? first.Color : "black";
            var label0 = first.ColorLabel.Length > 0
                ? first.ColorLabel : canon0;
            var colourOk0 = await SelectColour(canon0, label0,
                "probe");
            if (!await EnsurePencilThin("probe"))
            {
                _log.Line("deep_draw_workflow",
                    "stage=tool_failed part=probe");
                return (null, true, false);
            }
            var (from, to) = DrawCanvas.ProbeSegment(geom0);
            var (bpix, bpw, bph) =
                ScreenCapture.CapturePixels(step: 2);
            // v101: segment already in the target colour
            // (recolour retry over a painted centre) cannot
            // change — skip the probe stroke, don't abort.
            // Tool/colour selection above still ran; final
            // part + old-colour verify still gates done.
            var preColored = DragStroke.SegmentAlreadyColored(
                bpix, bpw, bph, 2, from, to, canon0);
            _log.Line("deep_draw_workflow",
                $"stage=stroke_probe canon={canon0} " +
                $"colour_ok={colourOk0} tool={tool} " +
                $"already={preColored.AlreadyColored}/" +
                $"{preColored.Samples} " +
                $"from={from.Item1},{from.Item2} " +
                $"to={to.Item1},{to.Item2}");
            if (preColored.SkipProbe)
            {
                _log.Line("deep_draw_workflow",
                    "stage=stroke_probe_skipped " +
                    "reason=already_colored " +
                    $"already={preColored.AlreadyColored}/" +
                    $"{preColored.Samples} " +
                    $"coverage={preColored.AlreadyCoverage:F2}");
            }
            else
            {
                _arrow?.GlideTo(from.Item1, from.Item2, "probe");
                await Task.Delay(220, ct);
                NativeInput.DragPath(new[] { from, to },
                    delayMs: 7);
                _arrow?.ClickPulse();
                await Task.Delay(450, ct);
                var (apix, _, _) =
                    ScreenCapture.CapturePixels(step: 2);
                var probe = DragStroke.AnalyzeSegment(
                    bpix, apix, bpw, bph, 2, from, to, canon0);
                _log.Line("deep_draw_workflow",
                    $"stage=stroke_probe_result samples={probe.Samples} " +
                    $"changed={probe.Changed} " +
                    $"already={probe.AlreadyColored} " +
                    $"coverage={probe.Coverage:F2} " +
                    $"verified={probe.Verified}");
                if (!probe.Verified)
                {
                    _log.Line("deep_draw_workflow",
                        "stage=stroke_probe_failed " +
                        "reason=no_pixels_along_segment");
                    return (null, true, false);
                }
            }
        }
        foreach (var part in parts)
        {
            ct.ThrowIfCancellationRequested();
            var geom = geometry.First(g => g.Name == part.Name);
            // Uncoloured body: black outline, never whatever
            // colour a previous task left selected.
            var canon = part.Color.Length > 0 ? part.Color : "black";
            var label = part.ColorLabel.Length > 0
                ? part.ColorLabel : canon;
            var colourOk = await SelectColour(canon, label,
                part.Name);
            _log.Line("deep_draw_workflow",
                $"stage=colour part={part.Name} canon={canon} " +
                $"label={PointerTag.Short(label)} ok={colourOk}");
            // v75: blue's preferred label is نيلي/dark blue.
            // If that name is not exposed/groundable at all,
            // retry once as plain blue; FindColorElement then
            // still prefers dark, then plain, then aqua/cyan.
            if (!colourOk && canon == "blue")
            {
                colourOk = await SelectColour(canon, "blue",
                    part.Name);
                _log.Line("deep_draw_workflow",
                    $"stage=colour_fallback part={part.Name} " +
                    $"canon={canon} label=blue ok={colourOk}");
            }
            if (!await EnsurePencilThin("part_" + part.Name))
            {
                _log.Line("deep_draw_workflow",
                    $"stage=tool_failed part={part.Name}");
                return (null, true, false);
            }
            // v84 filled strokes: outline + hatch fill (tree:
            // 3 filled foliage circles, filled trunk+branches).
            var strokes = DrawCanvas.ShapeStrokes(geom,
                dense: isRecolor);
            _log.Line("deep_draw_workflow",
                $"stage=drag part={part.Name} shape={geom.Shape} " +
                $"box={geom.Box.X},{geom.Box.Y}," +
                $"{geom.Box.Width}x{geom.Box.Height} " +
                $"canvas={canvas.X},{canvas.Y}," +
                $"{canvas.Width}x{canvas.Height} " +
                $"strokes={strokes.Count} " +
                $"points={strokes.Sum(x => x.Count)} delay_ms=7");
            foreach (var stroke in strokes)
            {
                if (stroke.Count == 0) continue;
                _arrow?.GlideTo(stroke[0].X, stroke[0].Y,
                    part.Name);
                await Task.Delay(160, ct);
                NativeInput.DragPath(stroke,
                    delayMs: isRecolor ? 12 : 7);
                _arrow?.ClickPulse();
                await Task.Delay(120, ct);
            }
            await Task.Delay(450, ct);
        }
        // v91: parts are on the canvas NOW. Persist the plan
        // immediately, before verification — a verify timeout /
        // failure must not leave the PREVIOUS drawing's map
        // stored, or the next edit's preserve check compares
        // against stale parts/colours and aborts as mismatch.
        onPartsDrawn?.Invoke();
        var after = Counts();
        var countsOk = DrawCanvas.ColorsVerified(
            baseline, after, required);
        // v70 distribution: perimeter coverage + span +
        // quadrants per part. Blobs fail even with big counts.
        var (vpix, vpw, vph) =
            ScreenCapture.CapturePixels(step: 2);
        var evidence = parts.Select(part =>
        {
            var geom = geometry.First(g => g.Name == part.Name);
            var canon = part.Color.Length > 0
                ? part.Color : "black";
            return (part.Name, canon, Geom: geom,
                Ev: DrawCanvas.AnalyzeShape(
                    vpix, vpw, vph, 2, geom, canon));
        }).ToList();
        // v98: repair of a lost SMALL part verifies on the
        // same scaled presence evidence that flagged it
        // lost (eye count=68 fill=0.10 vs presence floor 3),
        // not the generic fill>=0.20 gate. Initial drawing
        // and recolour keep ev.Verified unchanged.
        bool PartVerified(DrawCanvas.PartGeometry geom,
            DrawCanvas.ShapeEvidence ev) =>
            repair
                ? DrawCanvas.RepairVerified(ev, geom.Box,
                    geom.Shape)
                : ev.Verified;
        foreach (var (name, canon, geom, ev) in evidence)
            _log.Line("deep_draw_workflow",
                $"stage=shape_verify part={name} canon={canon} " +
                $"count={ev.Count} coverage={ev.Coverage:F2} " +
                $"span_x={ev.SpanX:F2} span_y={ev.SpanY:F2} " +
                $"quadrants={ev.Quadrants} " +
                $"fill={ev.FillRatio:F2} " +
                $"verified={ev.Verified}" +
                (repair
                    ? $" repair_verified={PartVerified(geom, ev)}" +
                      $" presence_floor={DrawCanvas.PresenceFloor(geom.Box, geom.Shape)}"
                    : ""));
        // v98: the global colour-gain floor (60, gain>=40)
        // is also unscaled for a tiny repair — its colour
        // (eye black) already exists elsewhere on canvas.
        // A repair made only of small parts stands on the
        // per-part presence evidence; any large part keeps
        // the global counts gate.
        var repairSmallOnly = repair && evidence.Count > 0 &&
            evidence.All(e =>
                DrawCanvas.IsSmallPart(e.Geom.Box));
        var verified = (repairSmallOnly || countsOk) &&
            evidence.All(e => PartVerified(e.Geom, e.Ev));
        // v86/v101 old-colour fringe, measured BEFORE the
        // second-pass decision: old_pixels>40 now triggers
        // the redraw instead of only failing verify.
        (int OldPixels, bool OldGone) RecolorOld()
        {
            if (!isRecolor || required.Count == 0 ||
                recolorFrom == required[0])
                return (-1, true);
            var px = geometry.Sum(g =>
                DrawCanvas.CountColor(vpix, vpw, vph, g.Box,
                    recolorFrom, step: 2));
            return (px,
                px <= DrawCanvas.RecolorOldPixelLimit);
        }
        var (oldPixels, oldGone) = RecolorOld();
        if (oldPixels >= 0)
            _log.Line("deep_draw_workflow",
                $"stage=recolor_verify pass=1 old={recolorFrom} " +
                $"old_pixels={oldPixels} gone={oldGone}");
        // v89+v101: tiny/partial recolour OR old-colour fringe
        // gets ONE full redraw pass at the same geometry
        // before honest failure — never accepted as done.
        var fullSize = evidence.All(e =>
            DrawCanvas.FullSizeRecolor(e.Ev));
        if (isRecolor &&
            DrawCanvas.RecolorNeedsSecondPass(fullSize,
                oldPixels))
        {
            _log.Line("deep_draw_workflow",
                "stage=recolor_second_pass reason=" +
                (!fullSize && !oldGone
                    ? "not_full_size+old_pixels"
                    : !fullSize ? "not_full_size"
                    : "old_pixels") +
                $" old_pixels={oldPixels} " +
                string.Join(" ", evidence.Select(e =>
                    $"{e.Name}:span={e.Ev.SpanX:F2}x{e.Ev.SpanY:F2}")));
            foreach (var part in parts)
            {
                var geom = geometry.First(g => g.Name == part.Name);
                var canon = part.Color.Length > 0
                    ? part.Color : "black";
                var label = part.ColorLabel.Length > 0
                    ? part.ColorLabel : canon;
                await SelectColour(canon, label, part.Name);
                if (!await EnsurePencilThin("recolor2_" + part.Name))
                    break;
                foreach (var stroke in
                         DrawCanvas.ShapeStrokes(geom, dense: true))
                {
                    if (stroke.Count == 0) continue;
                    _arrow?.GlideTo(stroke[0].X, stroke[0].Y,
                        part.Name);
                    await Task.Delay(160, ct);
                    NativeInput.DragPath(stroke,
                        delayMs: oldGone ? 12 : 16);
                    _arrow?.ClickPulse();
                    await Task.Delay(150, ct);
                }
            }
            await Task.Delay(450, ct);
            after = Counts();
            countsOk = DrawCanvas.ColorsVerified(
                baseline, after, required);
            (vpix, vpw, vph) = ScreenCapture.CapturePixels(step: 2);
            evidence = parts.Select(part =>
            {
                var geom = geometry.First(g => g.Name == part.Name);
                var canon = part.Color.Length > 0
                    ? part.Color : "black";
                return (part.Name, canon, Geom: geom,
                    Ev: DrawCanvas.AnalyzeShape(
                        vpix, vpw, vph, 2, geom, canon));
            }).ToList();
            foreach (var (name, canon, _, ev) in evidence)
                _log.Line("deep_draw_workflow",
                    $"stage=shape_verify2 part={name} canon={canon} " +
                    $"count={ev.Count} span_x={ev.SpanX:F2} " +
                    $"span_y={ev.SpanY:F2} fill={ev.FillRatio:F2} " +
                    $"verified={ev.Verified}");
            (oldPixels, oldGone) = RecolorOld();
            if (oldPixels >= 0)
                _log.Line("deep_draw_workflow",
                    $"stage=recolor_verify pass=2 old={recolorFrom} " +
                    $"old_pixels={oldPixels} gone={oldGone}");
            verified = countsOk && oldGone &&
                evidence.All(e =>
                    DrawCanvas.FullSizeRecolor(e.Ev));
        }
        else if (isRecolor)
        {
            // v86: recolour done only when the OLD colour is
            // near-zero inside the part region (live: red
            // fringe survived on blue wings and verified).
            verified = verified && oldGone;
        }
        _log.Line("deep_draw_workflow",
            "stage=verify verified=" + verified +
            $" counts_ok={countsOk} " +
            string.Join(" ", required.Select(c =>
                $"{c}={baseline.GetValueOrDefault(c)}->" +
                $"{after.GetValueOrDefault(c)}")));
        if (!verified) return (null, true, false);
        if (plan is null) state.Draw.MarkPixelVerified();
        state.DrawVisible = true;
        _log.Line("deep_draw_verified",
            "via=deterministic_house_canvas " +
            string.Join(" ", required.Select(c =>
                $"{c}_pixels={after.GetValueOrDefault(c)}")));
        return ("Done: drawing on the canvas" +
            (required.Count > 0
                ? " (" + string.Join(", ", required) +
                  " verified inside the canvas)" : "") + ".", true, false);
    }

    private static bool IsOfficeForeground(UiaSnapshot snapshot,
        bool excel)
    {
        var proc = excel ? "excel" : "winword";
        var title = excel ? "Excel" : "Word";
        return snapshot.ForegroundTitle.Contains(title,
                StringComparison.OrdinalIgnoreCase) ||
            (NativeInput.ForegroundInfo() is { } fg && !fg.IsSelf &&
             fg.ProcessName.Contains(proc,
                 StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>v62 deterministic Word/Excel: click Blank
    /// document/workbook on the start screen FIRST, wait for the
    /// editor/grid, type mechanically, verify from UIA. Returns
    /// Done only on readback; null = honest model fallback.</summary>
    private async Task<string?> TryOfficeWorkflow(RunState state,
        string policyText, CancellationToken ct)
    {
        var word = OfficeWorkflow.ParseWord(policyText);
        var excel = word is null
            ? OfficeWorkflow.ParseExcel(policyText) : null;
        if (word is null && excel is null) return null;
        var isExcel = excel is not null;

        async Task<List<BbElement>> Snap() =>
            Bb(UiaTree.ReadSnapshot(800, forceFresh: true,
                budgetMs: 1600, breadthFirst: true));
        async Task<bool> WaitReady()
        {
            for (var i = 0; i < 16; i++)
            {
                var els = await Snap();
                if (isExcel
                        ? OfficeWorkflow.ExcelGridReady(els)
                        : OfficeWorkflow.WordEditorReady(els))
                    return true;
                var blank = OfficeWorkflow.FindBlank(els, isExcel);
                if (blank is not null)
                {
                    _log.Line("deep_office_workflow",
                        $"stage=blank_click excel={isExcel} " +
                        $"x={blank.CenterX} y={blank.CenterY}");
                    _arrow?.GlideTo(blank.CenterX, blank.CenterY,
                        isExcel ? "Blank workbook" : "Blank document");
                    NativeInput.ClickAt(blank.CenterX, blank.CenterY);
                }
                await Task.Delay(500, ct);
            }
            return false;
        }

        if (!await WaitReady())
        {
            _log.Line("deep_office_workflow",
                $"stage=editor_not_ready excel={isExcel}");
            return null;
        }
        _log.Line("deep_office_workflow",
            $"stage=editor_ready excel={isExcel}");

        if (word is not null)
        {
            // v64: live title+paragraph were present but small/black
            // while the font-size edit read 28 — formatting applied
            // after typing hit an empty caret because the title
            // selection was lost. Order now: size+color at the caret
            // BEFORE typing the title; an existing title is
            // re-selected (triple-click its OCR word / Home+Shift+End)
            // before formatting. Verify title/body/height from OCR
            // words (Page 1 content Edit UIA value is empty live).
            async Task ApplyFormat(int size, string color, string stage)
            {
                if (size > 0)
                {
                    var els = await Snap();
                    var sizeEdit = OfficeWorkflow.FindFontSizeEdit(els);
                    if (sizeEdit is not null)
                    {
                        _log.Line("deep_office_workflow",
                            $"stage=font_size via=uia when={stage} " +
                            $"size={size}");
                        NativeInput.ClickAt(sizeEdit.CenterX,
                            sizeEdit.CenterY);
                        NativeInput.Press("ctrl+a");
                        NativeInput.TypeText(size.ToString());
                        NativeInput.Press("enter");
                        await Task.Delay(350, ct);
                    }
                    else if (size > OfficeWorkflow.BodySize)
                    {
                        for (var i = 0; i < 6; i++)
                            NativeInput.Press("ctrl+shift+.");
                        _log.Line("deep_office_workflow",
                            $"stage=font_size via=keyboard_grow when={stage}");
                    }
                }
                if (color.Length > 0)
                {
                    // v67: NEVER skip silently. v66 logged no
                    // font_color line at all (title 37px, body
                    // 12px, red_pixels=0): the old exact-name
                    // search missed the button and the only log
                    // was inside `if (fc is not null)`. Every
                    // step logs now; route is dropdown arrow ->
                    // swatch by UIA name/tooltip/geometry, with
                    // ribbon keytips (Alt+H, F, C) as fallback.
                    _log.Line("deep_office_workflow",
                        $"stage=font_color_start when={stage} " +
                        $"color={color}");
                    var applied = false;
                    var appliedVia = "none";

                    async Task<bool> ClickSwatch(int anchorX,
                        int anchorY, string route)
                    {
                        for (var poll = 0; poll < 5; poll++)
                        {
                            await Task.Delay(300, ct);
                            var els = await Snap();
                            var palette =
                                OfficeWorkflow.PaletteOpened(els);
                            var swatch =
                                OfficeWorkflow.FindColorSwatch(
                                    els, color, anchorX, anchorY);
                            var via = "uia_name";
                            if (swatch is null && color == "Red")
                            {
                                swatch = OfficeWorkflow
                                    .FindStandardRedByGeometry(
                                        els, anchorX, anchorY);
                                via = "geometry_standard_row";
                            }
                            _log.Line("deep_office_workflow",
                                $"stage=font_color_palette " +
                                $"when={stage} route={route} " +
                                $"poll={poll} open={palette} " +
                                $"swatch={(swatch is null ? "none" : $"{swatch.Name}|{swatch.Value}@{swatch.CenterX},{swatch.CenterY}")}");
                            if (swatch is not null)
                            {
                                _arrow?.GlideTo(swatch.CenterX,
                                    swatch.CenterY, color);
                                NativeInput.ClickAt(swatch.CenterX,
                                    swatch.CenterY);
                                await Task.Delay(400, ct);
                                appliedVia = $"{route}+{via}";
                                return true;
                            }
                            if (!palette && poll >= 1) break;
                        }
                        NativeInput.Press("esc");
                        await Task.Delay(250, ct);
                        return false;
                    }

                    var els0 = await Snap();
                    var fc = OfficeWorkflow.FindFontColorButton(els0);
                    _log.Line("deep_office_workflow",
                        $"stage=font_color_button when={stage} " +
                        $"found={fc is not null} " +
                        (fc is null
                            ? "candidates=[" + string.Join("; ",
                                OfficeWorkflow
                                    .RibbonColorCandidates(els0)) + "]"
                            : $"name={fc.Name} value={fc.Value} " +
                              $"role={fc.Role} enabled={fc.Enabled} " +
                              $"bounds={fc.X},{fc.Y},{fc.Width}x{fc.Height}"));
                    if (fc is not null && fc.Enabled && fc.HasBounds)
                    {
                        var arrow =
                            OfficeWorkflow.DropdownArrowPoint(fc);
                        _log.Line("deep_office_workflow",
                            $"stage=font_color_dropdown when={stage} " +
                            $"x={arrow.X} y={arrow.Y}");
                        _arrow?.GlideTo(arrow.X, arrow.Y,
                            "Font Color");
                        NativeInput.ClickAt(arrow.X, arrow.Y);
                        applied = await ClickSwatch(
                            fc.CenterX, fc.CenterY, "dropdown");
                    }
                    if (!applied)
                    {
                        // Ribbon keytips open the same gallery
                        // even when UIA never exposes the button.
                        _log.Line("deep_office_workflow",
                            $"stage=font_color_keyboard when={stage} " +
                            "keys=alt+h,f,c");
                        NativeInput.Press("alt+h");
                        await Task.Delay(350, ct);
                        NativeInput.Press("f");
                        await Task.Delay(250, ct);
                        NativeInput.Press("c");
                        applied = await ClickSwatch(
                            fc?.CenterX ?? 420, fc?.CenterY ?? 110,
                            "keytips");
                    }
                    _log.Line("deep_office_workflow",
                        $"stage=font_color_result when={stage} " +
                        $"color={color} applied={applied} " +
                        $"via={appliedVia}");
                }
            }

            Task ApplyTitleFormat(string stage) =>
                ApplyFormat(word.Enlarge ? word.TitleSize : 0,
                    word.Color, stage);

            async Task ReselectTitle()
            {
                var words = await Grounding.OcrWordsAsync(_log, ct);
                var tw = OfficeWorkflow.OcrTokenWords(words, word.Title)
                    .OrderByDescending(w => w.Height).FirstOrDefault();
                if (tw.Text is not null)
                {
                    _log.Line("deep_office_workflow",
                        $"stage=title_reselect via=ocr_triple_click " +
                        $"x={tw.CenterX} y={tw.CenterY}");
                    NativeInput.ClickAt(tw.CenterX, tw.CenterY, dbl: true);
                    NativeInput.ClickAt(tw.CenterX, tw.CenterY);
                }
                else
                {
                    _log.Line("deep_office_workflow",
                        "stage=title_reselect via=home_shift_end");
                    NativeInput.Press("ctrl+home");
                    NativeInput.Press("home");
                    NativeInput.Press("shift+end");
                }
                await Task.Delay(300, ct);
            }

            var before = await Snap();
            var doc = before
                .Where(e => e.Width > 300 && e.Height > 150 &&
                    (e.Role.Contains("Document",
                         StringComparison.OrdinalIgnoreCase) ||
                     e.Role.Contains("Edit",
                         StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(e => (long)e.Width * e.Height)
                .FirstOrDefault();
            if (doc is not null)
            {
                var fx = doc.X + Math.Min(140, doc.Width / 4);
                var fy = doc.Y + Math.Min(110, doc.Height / 4);
                _log.Line("deep_office_workflow",
                    $"stage=editor_focus x={fx} y={fy}");
                _arrow?.GlideTo(fx, fy, "Word document");
                NativeInput.ClickAt(fx, fy);
                await Task.Delay(250, ct);
            }
            var words0 = await Grounding.OcrWordsAsync(_log, ct);
            _log.Line("deep_office_workflow",
                $"stage=word_before title_height={OfficeWorkflow.TitleOcrHeight(words0, word)} " +
                $"body_height={OfficeWorkflow.BodyOcrHeight(words0, word)}");
            // v65: screenshot had old duplicate below + inherited
            // formatting. Task creates the document: start clean.
            // Ctrl+N new doc; if that did not blank it, select-all
            // delete. Never append to / reuse the old content.
            NativeInput.Press("ctrl+n");
            await Task.Delay(900, ct);
            if (!OfficeWorkflow.WordEditorReady(await Snap()))
                await WaitReady();
            NativeInput.Press("ctrl+a");
            NativeInput.Press("delete");
            NativeInput.Press("ctrl+home");
            await Task.Delay(300, ct);
            _log.Line("deep_office_workflow",
                "stage=clean_document via=ctrl_n_select_all_delete");
            // Format at caret BEFORE title: size28 + colour main btn.
            if (OfficeWorkflow.FormatBeforeTyping(word))
                await ApplyTitleFormat("before_typing");
            NativeInput.TypeText(word.Title);
            NativeInput.Press("enter");
            await Task.Delay(300, ct);
            if (word.Body.Length > 0)
            {
                // Explicit body format; Ctrl+Space was insufficient.
                await ApplyFormat(OfficeWorkflow.BodySize,
                    "Automatic", "before_body");
                NativeInput.TypeText(word.Body);
                await Task.Delay(300, ct);
            }

            var verified = false;
            var lastRed = 0;
            var lastTitlePresent = false;
            var lastWords = new List<CapCutWorkflow.OcrWord>();
            for (var fmtAttempt = 0; fmtAttempt < 3 && !verified;
                 fmtAttempt++)
            {
                for (var poll = 0; poll < 4 && !verified; poll++)
                {
                    await Task.Delay(500, ct);
                    var after = await Snap();
                    var words = await Grounding.OcrWordsAsync(_log, ct);
                    var region = OfficeWorkflow.TitleRegion(words, word);
                    var red = region is null ? 0
                        : ScreenCapture.CountRedPixels(region.Value.X,
                            region.Value.Y, region.Value.W, region.Value.H);
                    lastRed = red;
                    lastWords = words;
                    lastTitlePresent =
                        OfficeWorkflow.OcrTextPresentFuzzy(
                            words, word.Title);
                    var full = OfficeWorkflow.WordVerifiedFull(
                        after, words, word);
                    var redOk = OfficeWorkflow.TitleLooksRed(red, word);
                    // v68: composite visual accept — live title37
                    // body12 red721 was perfect but exact Arabic
                    // OCR said ocr=False/full=False and the format
                    // retry broke it. Fuzzy coverage + heights +
                    // red + status word count accept it as-is.
                    var visual = OfficeWorkflow.WordVerifiedVisual(
                        after, words, word, red);
                    verified = (full && redOk) || visual;
                    _log.Line("deep_office_workflow",
                        $"stage=verify app=word attempt={fmtAttempt} " +
                        $"poll={poll} verified={verified} " +
                        $"full={full} visual={visual} red_ok={redOk} " +
                        $"ocr={OfficeWorkflow.WordVerifiedOcr(words, word)} " +
                        $"ocr_fuzzy={OfficeWorkflow.OcrCoverage(words, word.Title):0.00} " +
                        $"heights_ok={OfficeWorkflow.HeightsOk(words, word)} " +
                        $"word_count={OfficeWorkflow.StatusWordCount(after)?.ToString() ?? "none"} " +
                        $"expected_words={OfficeWorkflow.ExpectedWordCount(word)} " +
                        $"title_height={OfficeWorkflow.TitleOcrHeight(words, word)} " +
                        $"body_height={OfficeWorkflow.BodyOcrHeight(words, word)} red_pixels={red}");
                }
                if (!verified && fmtAttempt < 2 &&
                    (word.Color.Length > 0 || word.Enlarge) &&
                    // v68: red+heights already right = document
                    // correct; re-formatting only breaks it.
                    OfficeWorkflow.ShouldFormatRetry(
                        lastWords, word, lastRed, verified))
                {
                    // v67: retry on the re-selected title line —
                    // including the v66 state (title large, body
                    // small, red_pixels=0), which must re-apply
                    // colour to the selection, not just re-poll.
                    var colorRetry = OfficeWorkflow.NeedsColorRetry(
                        lastRed, word, lastTitlePresent);
                    _log.Line("deep_office_workflow",
                        $"stage=format_retry attempt={fmtAttempt} " +
                        $"color_retry={colorRetry} " +
                        $"red_pixels={lastRed}");
                    await ReselectTitle();
                    await ApplyTitleFormat(
                        colorRetry ? "color_retry" : "verify_retry");
                    NativeInput.Press("ctrl+end");
                }
            }
            if (verified)
                _log.Line("deep_office_verified",
                    "via=deterministic_word_workflow");
            return verified
                ? $"Done: \"{word.Title}\" verified in Word."
                : null;
        }

        // Excel table (v63): live A1 was polluted by an old
        // formula-bar paste and the table sat below it, so exact
        // verification failed. Never write into a used sheet:
        // insert a NEW sheet (Shift+F11, old data preserved),
        // Ctrl+Home to A1, Tab/Enter rows, then exact-cell verify
        // with polling. One rewrite on a fresh sheet if needed.
        void Row(string a, string b)
        {
            NativeInput.TypeText(a);
            NativeInput.Press("tab");
            NativeInput.TypeText(b);
            NativeInput.Press("enter");
        }
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var beforeX = await Snap();
            if (OfficeWorkflow.ExcelVerified(beforeX, excel!))
                return "Done: table verified in Excel.";
            NativeInput.Press("esc");
            NativeInput.Press("ctrl+home");
            await Task.Delay(200, ct);
            NativeInput.Press("shift+f11");
            await Task.Delay(700, ct);
            NativeInput.Press("ctrl+home");
            await Task.Delay(250, ct);
            _log.Line("deep_office_workflow",
                $"stage=new_sheet attempt={attempt} " +
                $"missing_before={string.Join("|", OfficeWorkflow.ExcelMissing(beforeX, excel!))}");
            Row(excel!.Headers[0], excel.Headers[1]);
            foreach (var (label, amount) in excel.Rows)
                Row(label, amount.ToString());
            if (excel.Sum)
                Row(excel.SumLabel, excel.SumFormula);
            for (var poll = 0; poll < 6; poll++)
            {
                await Task.Delay(500, ct);
                var afterX = await Snap();
                var missing =
                    OfficeWorkflow.ExcelMissing(afterX, excel);
                var ok = missing.Count == 0;
                _log.Line("deep_office_workflow",
                    $"stage=verify app=excel attempt={attempt} " +
                    $"poll={poll} verified={ok} " +
                    $"total={excel.Total} " +
                    $"missing={string.Join("|", missing)}");
                if (ok)
                {
                    _log.Line("deep_office_verified",
                        "via=deterministic_excel_workflow");
                    return $"Done: table with total {excel.Total} " +
                           "verified in Excel.";
                }
            }
        }
        return null;
    }

    public async Task<string> RunAsync(string request,
        CancellationToken ct = default, string? fullRequest = null)
    {
        Journal.Event("TASK_START", $"request={request} full={fullRequest}");
        try
        {
            var result = await RunCoreAsync(request, ct, fullRequest);
            Journal.Event("TASK_END", result);
            return result;
        }
        catch (Exception ex)
        {
            Journal.Event("TASK_EXCEPTION", ex.ToString());
            throw;
        }
    }

    private async Task<string> RunCoreAsync(string request,
        CancellationToken ct, string? fullRequest)
    {
        var key = ModelClient.VisionKey(_settings);
        if (key is null) return "API key is not set (Settings > Models).";
        var gates = new ActionGates(_settings.DeepMaxRounds);
        var deadline = Stopwatch.StartNew();
        var history = new List<string>();
        long lastFingerprint = 0;
        byte[]? previousFrame = null;
        var gateRejections = 0;
        // Batch approval, once per task run: the first destructive/send
        // approval covers later same-task steps (log approval_batch).
        // Terminal/payment keeps its own scope when that setting is on:
        // a destructive OK does not silently cover a payment step.
        var approvedScopes = new HashSet<string>();
        // Repeat-loop budget: total repeat-feedback rounds per task, and
        // one automatic alternative per repeated signature.
        // Policies parse from the FULL compound request when given:
        // the clause alone («سوي مشروع جديد وزيد مكعب وسميه rocket
        // وكبره») has no app name and its rename target was lost.
        var policyText = fullRequest ?? request;
        var state = new RunState { Request = policyText,
            Draw = new DrawTaskState(policyText),
            Blockbench = new BlockbenchTaskState(policyText),
            CapCut = new CapCutTaskState(policyText),
            OfficeWord = OfficeWorkflow.ParseWord(policyText),
            OfficeExcel = OfficeWorkflow.ParseWord(policyText) is null
                ? OfficeWorkflow.ParseExcel(policyText) : null };
        if (state.Draw.IsDraw)
        {
            var partsNote = string.Join(",", state.Draw.Parts.Select(p =>
                p.Name + (p.Color.Length > 0 ? ":" + p.Color : "")));
            _log.Line("deep_draw_state",
                $"phase={state.Draw.Phase} colour={state.Draw.Color} " +
                $"shape={state.Draw.Shape} " +
                $"parts={state.Draw.Parts.Count} [{partsNote}]");
        }
        if (state.CapCut.IsEdit)
            _log.Line("deep_capcut_state",
                $"text_chars={state.CapCut.TargetText.Length} " +
                $"export={state.CapCut.ExportAsked} " +
                $"new_project={state.CapCut.NewProjectAsked}");
        if (state.Blockbench.IsEdit)
            _log.Line("deep_blockbench_state",
                $"rename={state.Blockbench.TargetName} " +
                $"resize={state.Blockbench.ResizeAsked} " +
                $"rocket={state.Blockbench.IsRocketDesign} " +
                $"size={string.Join("x", state.Blockbench.TargetSize)}");
        // v28: policy tasks finish ONLY on policy verification.
        // v63: Office writing is a policy task too — model done
        // is refused unless exact Word/Excel readback verifies.
        bool OfficeTask() =>
            state.OfficeWord is not null ||
            state.OfficeExcel is not null;
        bool PolicyTask() => Policies.PolicyTaskActive(
            state.Draw.IsDraw, state.Blockbench.IsEdit,
            state.CapCut.IsEdit) || OfficeTask();
        var drawRejections = 0;
        var repeatFeedbackRounds = 0;
        var alternativeTried = new HashSet<string>();
        var lastChangeNote = "no previous round yet";

        while (!gates.Ended)
        {
            if (deadline.Elapsed.TotalSeconds > _settings.DeepDeadlineSeconds)
            {
                _log.Line("deep_deadline", $"rounds={gates.Rounds}");
                return "Timed out before finishing. " + string.Join(" ", history);
            }
            ct.ThrowIfCancellationRequested();
            // Drawn + visible = success in code. Never spend a model
            // round asking the model to say done (v24 log: repeated
            // drags, then malformed JSON, after the shape was drawn).
            if (state.Draw.ShouldTerminate)
            {
                _log.Line("deep_draw_done_accepted",
                    "via=code_terminate evidence=drag_ok_visible_change");
                _log.Line("bench",
                    $"lane=deep rounds={gates.Rounds} " +
                    $"total_ms={deadline.ElapsedMilliseconds} success=true");
                return "Done: the drawing is visible on screen.";
            }

            var (sw, sh) = ScreenCapture.PrimarySize;
            // Blockbench (Electron) trees are deep: the outliner and
            // size fields sit past the default 120-element cap.
            // Draw too: a Paint palette is dozens of swatches
            // past the toolbar, and the exact colour element
            // must be inside the snapshot to be clicked (v33).
            var maxElements = state.Blockbench.IsEdit
                ? BlockbenchWorkflow.SnapshotMaxElements
                : state.CapCut.IsEdit || state.Draw.IsDraw
                    ? 240 : 120;
            // Special workflows keep their own reads; every other app
            // gets the model read (unnamed buttons, popups, marks).
            bool Generic() => _settings.UiaFirst && !state.Blockbench.IsEdit &&
                !state.CapCut.IsEdit && !state.Draw.IsDraw;
            var snapshot = Generic()
                ? _log.Time("deep_uia_model",
                    () => UiaTree.ReadForModel(maxElements))
                : _settings.UiaFirst
                ? _log.Time("deep_uia",
                    () => UiaTree.ReadSnapshot(maxElements,
                        budgetMs: state.Blockbench.IsEdit
                            ? BlockbenchWorkflow.SnapshotBudgetMs
                            : 800,
                        breadthFirst: state.Blockbench.IsEdit))
                : new UiaSnapshot();
            if (state.Blockbench.IsEdit)
            {
                state.BlockbenchBaseline ??=
                    BlockbenchTaskState.SizeFieldValues(Bb(snapshot));
                if (state.Blockbench.Verified(Bb(snapshot),
                        state.BlockbenchBaseline, sw, sh))
                {
                    var sizeNote = string.Join("x",
                        BlockbenchTaskState.SizeFieldValues(Bb(snapshot)));
                    _log.Line("deep_blockbench_verified",
                        $"name={state.Blockbench.TargetName} size={sizeNote}");
                    _log.Line("bench",
                        $"lane=deep rounds={gates.Rounds} " +
                        $"total_ms={deadline.ElapsedMilliseconds} success=true");
                    return "Done: verified in Blockbench" +
                        (state.Blockbench.RenameAsked
                            ? $" name=\"{state.Blockbench.TargetName}\"" : "") +
                        (state.Blockbench.ResizeAsked
                            ? " size=" + string.Join("x",
                                BlockbenchTaskState.SizeFieldValues(Bb(snapshot)))
                            : "") + ".";
                }
            }
            // Deterministic Blockbench workflow (v29): rename/resize
            // is mechanical, so code does it from the UIA snapshot
            // BEFORE spending a model round; the model is fallback
            // only (cube not created yet, elements absent). Attempts
            // are keyed by what is missing/found, so creation by the
            // model re-arms it but a failed attempt does not loop.
            // Cap 3 -> 6 (v37): the full chain splash -> new-project
            // dialog -> Confirm -> editor -> add_cube -> rename ->
            // resize legitimately passes through more distinct
            // states than 3 attempts allowed.
            if (state.Blockbench.IsEdit && _settings.UiaFirst &&
                state.BbWorkflowAttempts < 6 &&
                IsBlockbenchForeground(snapshot))
            {
                var bbEls = Bb(snapshot);
                var missingKey =
                    $"{!state.Blockbench.NameVerified(bbEls, sw, sh)}/" +
                    $"{!state.Blockbench.SizeVerified(bbEls, state.BlockbenchBaseline)}/" +
                    $"{BlockbenchWorkflow.FindOutlinerElement(bbEls, state.Blockbench.TargetName, sw, sh) is not null}/" +
                    $"{BlockbenchWorkflow.FindSizeFields(bbEls, sw, sh).Count}/" +
                    $"{BlockbenchWorkflow.PropertiesPanelOpen(bbEls, sw, sh)}/" +
                    $"{BlockbenchWorkflow.FindEditModeTab(bbEls, sw, sh) is not null}/" +
                    $"{BlockbenchWorkflow.IsNewProjectDialog(bbEls, sw, sh)}/" +
                    $"{BlockbenchWorkflow.FindConfirmButton(bbEls, sw, sh) is not null}/" +
                    $"{BlockbenchWorkflow.FindAddCubeButton(bbEls, sw, sh) is not null}/" +
                    // v76: each landed rocket part re-arms the
                    // deterministic loop; editor state too.
                    $"{BlockbenchWorkflow.EditorOpen(bbEls)}/" +
                    (state.Blockbench.IsRocketDesign
                        ? string.Join(",", BlockbenchRocket
                            .MissingParts(bbEls, sw, sh)
                            .Select(p => p.Name))
                        : "");
                if (missingKey != state.BbWorkflowLastMissing)
                {
                    state.BbWorkflowLastMissing = missingKey;
                    state.BbWorkflowAttempts++;
                    if (TryBlockbenchWorkflow(state, sw, sh, ct) is { } bbDone)
                    {
                        _log.Line("bench",
                            $"lane=deep rounds={gates.Rounds} " +
                            $"total_ms={deadline.ElapsedMilliseconds} success=true");
                        return bbDone;
                    }
                    // Fall through to the model with a fresh frame:
                    // the workflow may have partially landed (rename
                    // ok, size fields absent) — never act on the
                    // pre-workflow snapshot.
                    snapshot = UiaTree.ReadSnapshot(maxElements,
                        forceFresh: true);
                }
            }
            if (state.CapCut.IsEdit)
            {
                state.CapCutBaseline ??= snapshot.Elements
                    .Select(e => e.Name).Where(n => n.Length > 0)
                    .ToList();
                if (state.CapCut.TargetText.Length > 0 &&
                    state.CapCutWorkflowAttempts < 2 &&
                    IsCapCutForeground(snapshot))
                {
                    state.CapCutWorkflowAttempts++;
                    if (await TryCapCutTextWorkflow(state, ct)
                        is { } ccDone)
                    {
                        _log.Line("deep_capcut_verified",
                            "via=deterministic_text_workflow " +
                            $"text_chars={state.CapCut.TargetText.Length}");
                        _log.Line("bench",
                            $"lane=deep rounds={gates.Rounds} " +
                            $"total_ms={deadline.ElapsedMilliseconds} success=true");
                        return ccDone;
                    }
                    snapshot = UiaTree.ReadSnapshot(maxElements,
                        forceFresh: true);
                }
                if (state.CapCut.Verified(Bb(snapshot),
                        state.CapCutBaseline))
                {
                    _log.Line("deep_capcut_verified",
                        $"export={state.CapCut.ExportAsked} " +
                        $"new_project={state.CapCut.NewProjectAsked} " +
                        $"text_chars={state.CapCut.TargetText.Length}");
                    _log.Line("bench",
                        $"lane=deep rounds={gates.Rounds} " +
                        $"total_ms={deadline.ElapsedMilliseconds} success=true");
                    return "Done: verified in CapCut from UIA evidence.";
                }
            }
            // v62 deterministic Office before any model round:
            // Word/Excel writing is mechanical and the model
            // typed into start screens / formula bar (v61 log).
            if (state.OfficeWorkflowAttempts < 2 &&
                (OfficeWorkflow.ParseWord(policyText) is not null &&
                    IsOfficeForeground(snapshot, excel: false) ||
                 OfficeWorkflow.ParseExcel(policyText) is not null &&
                    IsOfficeForeground(snapshot, excel: true)))
            {
                state.OfficeWorkflowAttempts++;
                if (await TryOfficeWorkflow(state, policyText, ct)
                    is { } officeDone)
                {
                    _log.Line("bench",
                        $"lane=deep rounds={gates.Rounds} " +
                        $"total_ms={deadline.ElapsedMilliseconds} success=true");
                    return officeDone;
                }
                // v63: no model fallback / model-done acceptance
                // after office verify=False — honest failure.
                _log.Line("deep_office_workflow",
                    "stage=unverified_no_model_done verified=False");
                return "failed: office task could not be verified " +
                       "(verified=False); ask the user how to proceed.";
            }
            // v78: open the TARGET app first. Exploration ran
            // in VS Code (foreground) before Paint was opened,
            // wasting rounds learning the wrong app. Determine
            // the target, open/activate it deterministically,
            // and explore/learn ONLY when it is foreground.
            var targetApp = state.Draw.IsDraw ||
                (LoadDrawPlan() is { } map0 &&
                 DrawPlanner.ParseEdits(policyText, map0)
                     .Count > 0) ? "الرسام"
                : state.Blockbench.IsEdit ? "Blockbench"
                : state.CapCut.IsEdit ? "CapCut"
                : state.OfficeWord is not null ? "Microsoft Word"
                : state.OfficeExcel is not null
                    ? "Microsoft Excel"
                : AppKnowledge.TargetApp(policyText);
            bool TargetForeground()
            {
                var fg = NativeInput.ForegroundInfo();
                return AppKnowledge.IsForegroundTarget(targetApp,
                    fg?.Title ?? snapshot.ForegroundTitle,
                    fg?.ProcessName);
            }
            // "شغل أول فيديو" is not an app named "اول فيديو": only
            // pre-open names Windows actually knows.
            if (targetApp.Length > 0 && !TargetForeground() &&
                !state.TargetOpenAttempted &&
                AppResolver.Resolve(targetApp).Source != "shell")
            {
                state.TargetOpenAttempted = true;
                _log.Line("deep_app_target_first",
                    $"target={PointerTag.Short(targetApp)} " +
                    "foreground=" + PointerTag.Short(
                        NativeInput.ForegroundInfo()?.Title ??
                        snapshot.ForegroundTitle));
                var opened = OpenAppVerified(targetApp, state,
                    ct, via: "target_first");
                // A failed guess is not the end of the task: the model
                // still sees the screen and can continue.
                if (opened.Fatal is not null)
                    _log.Line("deep_target_first_skipped", $"reason={opened.Fatal}");
                await Task.Delay(600, ct);
                snapshot = Generic()
                    ? UiaTree.ReadForModel(maxElements)
                    : UiaTree.ReadSnapshot(maxElements, forceFresh: true);
            }
            // v82: clean BEFORE first model round (any new
            // drawing, template or not). Paint is foreground now
            // (target_first above); if clean cannot be verified,
            // honest failure — no model drag over the old picture.
            if (state.Draw.IsDraw &&
                AppKnowledge.CleanCanvasPending(policyText,
                    state.CleanCanvasDone) &&
                IsPaintForeground(snapshot))
            {
                if (!await EnsureCleanCanvasAsync(state, snapshot, ct))
                {
                    _log.Line("deep_draw_workflow",
                        "stage=clean_canvas_pre_model_failed " +
                        "verified=False");
                    return "failed: could not clean the Paint " +
                           "canvas before drawing; not drawing " +
                           "over the old picture. Ask the user " +
                           "how to proceed.";
                }
                _log.Line("deep_draw_workflow",
                    "stage=clean_canvas_pre_model verified=True");
                snapshot = UiaTree.ReadSnapshot(maxElements,
                    forceFresh: true);
            }
            // v69 deterministic house before any model round:
            // template geometry inside the detected canvas,
            // colour-pixel verification. Model opens Paint first
            // when it is not foreground; after 2 failed attempts
            // honest failure, never model-coordinate redraws.
            // v85/v87 edit of the stored drawing, compound:
            // EVERY step in order (recolour body purple, switch
            // oil brush, recolour head yellow with that brush),
            // each verified; stop at first unverified step.
            if (!state.Draw.IsDraw &&
                state.DrawWorkflowAttempts < 2 &&
                IsPaintForeground(snapshot) &&
                LoadDrawPlan() is { } storedPlan &&
                DrawPlanner.ParseEdits(policyText,
                    storedPlan) is { Count: > 0 } editSteps)
            {
                state.DrawWorkflowAttempts++;
                _log.Line("deep_draw_plan",
                    $"stage=compound_edit steps={editSteps.Count} [" +
                    string.Join(", ", editSteps.Select(s =>
                        s.Kind == "tool" ? "tool:" + s.Tool
                            : s.Kind == "erase"
                                ? "erase:" + s.Part!.Name
                                : s.Part!.Name + ":" + s.Color))
                    + "]");
                // v89 preservation: count every stored part's
                // colour in its own region BEFORE touching
                // anything. Wings/tail vanished live because
                // the canvas no longer held the stored drawing
                // (Paint reopened blank) and the edit happily
                // redrew body+head alone. Now: any substantial
                // part missing before = canvas mismatch, abort
                // honestly, draw nothing, clean nothing.
                Dictionary<string, int> PartCounts(
                    IReadOnlyList<PlanPart> planNow)
                {
                    var (pix, pw, ph) =
                        ScreenCapture.CapturePixels(step: 2);
                    var (sw2, sh2) = ScreenCapture.PrimarySize;
                    var white = DrawCanvas.LargestWhiteComponent(
                            pix, pw, ph, step: 2).Rect ??
                        DrawCanvas.FindWhiteCanvas(pix, pw, ph,
                            step: 2);
                    var fresh = UiaTree.ReadSnapshot(400,
                        forceFresh: true);
                    var canvasNow = DrawCanvas.Combine(white,
                        DrawCanvas.FindCanvasElement(Bb(fresh),
                            sw2, sh2)) ?? white;
                    var counts = new Dictionary<string, int>();
                    if (canvasNow is null) return counts;
                    var geoms = DrawPlanner.Geometry(canvasNow,
                        planNow);
                    foreach (var part in planNow)
                    {
                        var g = geoms.First(x =>
                            x.Name == part.Name);
                        counts[part.Name] = part.Color.Length == 0
                            ? int.MaxValue
                            : DrawCanvas.CountColor(pix, pw, ph,
                                g.Box, part.Color, step: 2);
                        counts[part.Name + "|floor"] =
                            DrawCanvas.PresenceFloor(g.Box, g.Shape);
                    }
                    return counts;
                }
                var targets = editSteps
                    .Where(x => x.Kind is "recolor" or "erase")
                    .Select(x => x.Part!.Name).ToHashSet();
                var beforeCounts = PartCounts(storedPlan);
                _log.Line("deep_draw_plan",
                    "stage=edit_preserve_before " +
                    string.Join(" ", storedPlan.Select(x =>
                        $"{x.Name}:{x.Color}=" +
                        $"{beforeCounts.GetValueOrDefault(x.Name)}" +
                        $"/{beforeCounts.GetValueOrDefault(x.Name + "|floor")}")));
                var floors = storedPlan.ToDictionary(x => x.Name,
                    x => beforeCounts.GetValueOrDefault(
                        x.Name + "|floor"));
                var missingBefore = DrawPlanner.MissingParts(
                    storedPlan, beforeCounts, floors);
                if (beforeCounts.Count == 0 ||
                    missingBefore.Count > 0)
                {
                    _log.Line("deep_draw_plan",
                        "stage=edit_canvas_mismatch missing=" +
                        string.Join(",", missingBefore) +
                        " action=abort_no_draw_no_clean");
                    return "failed: the canvas does not hold " +
                           "the stored drawing (missing: " +
                           string.Join(", ", missingBefore) +
                           "); not editing a blank/different " +
                           "canvas. Ask the user to redraw or " +
                           "reopen the drawing.";
                }
                var currentPlan = storedPlan;
                var currentTool = "pencil";
                var doneSteps = new List<string>();
                var allOk = true;
                foreach (var step in editSteps)
                {
                    if (step.Kind == "tool")
                    {
                        if (!await TrySelectDrawToolAsync(
                                step.Tool, ct))
                        { allOk = false; break; }
                        currentTool = step.Tool;
                        doneSteps.Add("tool " + step.Tool);
                        continue;
                    }
                    if (step.Kind == "erase")
                    {
                        var erasePart = currentPlan.FirstOrDefault(
                            x => x.Name == step.Part!.Name);
                        if (erasePart is null ||
                            !await TryEraseWorkflow(state, ct,
                                erasePart,
                                onEraseStrokes: () =>
                                {
                                    // v95: persist removal as
                                    // soon as strokes land,
                                    // even if erase verify
                                    // then fails.
                                    currentPlan =
                                        DrawPlanner.AfterEditStrokes(
                                            currentPlan,
                                            erasePart.Name, null);
                                    currentTool = "eraser";
                                    SaveDrawPlan(policyText,
                                        currentPlan);
                                    _log.Line("deep_draw_plan",
                                        "stage=map_saved_early " +
                                        "reason=erase_strokes_" +
                                        "before_verify part=" +
                                        erasePart.Name);
                                }))
                        { allOk = false; break; }
                        currentPlan = DrawPlanner.AfterEditStrokes(
                            currentPlan, erasePart.Name, null);
                        currentTool = "eraser";
                        SaveDrawPlan(policyText, currentPlan);
                        doneSteps.Add("erased " + erasePart.Name);
                        snapshot = UiaTree.ReadSnapshot(
                            maxElements, forceFresh: true);
                        continue;
                    }
                    var partNow = currentPlan.First(x =>
                        x.Name == step.Part!.Name);
                    var updated = DrawPlanner.AfterEditStrokes(
                        currentPlan, partNow.Name, step.Color);
                    var only = updated.Where(x =>
                        x.Name == partNow.Name).ToList();
                    _log.Line("deep_draw_plan",
                        $"stage=recolor part={partNow.Name} " +
                        $"color={step.Color} tool={currentTool}");
                    var (editDone, _, _) = await TryDrawWorkflow(
                        state, snapshot, ct, only, clean: false,
                        recolorFrom: partNow.Color,
                        tool: currentTool,
                        onPartsDrawn: () =>
                        {
                            // v95: strokes landed — persist
                            // the new colour NOW (TryDraw-
                            // Workflow fires this before
                            // verify), so a verify failure
                            // (fringe/partial) never leaves
                            // the map on the old colour.
                            currentPlan = updated;
                            SaveDrawPlan(policyText, currentPlan);
                            _log.Line("deep_draw_plan",
                                "stage=map_saved_early " +
                                "reason=recolor_strokes_" +
                                $"before_verify part={partNow.Name} " +
                                $"color={step.Color}");
                        });
                    if (editDone is null) { allOk = false; break; }
                    currentPlan = updated;
                    // v91: persist latest colours per step, so a
                    // later failed step / preserve check never
                    // compares against pre-edit colours.
                    SaveDrawPlan(policyText, currentPlan);
                    doneSteps.Add(
                        $"{partNow.Name} {step.Color}");
                    snapshot = UiaTree.ReadSnapshot(maxElements,
                        forceFresh: true);
                }
                if (allOk)
                {
                    // v89: non-target parts must still be
                    // there after the edit, colours counted
                    // in their regions vs before.
                    var afterCounts = PartCounts(currentPlan);
                    var lost = currentPlan.Where(x =>
                        !targets.Contains(x.Name) &&
                        x.Color.Length > 0 &&
                        !DrawCanvas.PreservationOk(
                            beforeCounts.GetValueOrDefault(x.Name),
                            afterCounts.GetValueOrDefault(x.Name)))
                        .ToList();
                    _log.Line("deep_draw_plan",
                        "stage=edit_preserve_after " +
                        string.Join(" ", currentPlan.Select(x =>
                            $"{x.Name}:{x.Color}=" +
                            $"{beforeCounts.GetValueOrDefault(x.Name)}->" +
                            $"{afterCounts.GetValueOrDefault(x.Name)}")) +
                        " lost=" + string.Join(",",
                            lost.Select(x => x.Name)));
                    if (lost.Count > 0)
                    {
                        // Repair: redraw ONLY the lost
                        // non-target parts in their stored
                        // colours, then re-verify.
                        _log.Line("deep_draw_plan",
                            "stage=edit_preserve_repair parts=" +
                            string.Join(",",
                                lost.Select(x => x.Name)));
                        var (repairDone, _, _) =
                            await TryDrawWorkflow(state, snapshot,
                                ct, lost, clean: false,
                                recolorFrom: "", tool: "pencil",
                                repair: true);
                        afterCounts = PartCounts(currentPlan);
                        lost = currentPlan.Where(x =>
                            !targets.Contains(x.Name) &&
                            x.Color.Length > 0 &&
                            !DrawCanvas.PreservationOk(
                                beforeCounts.GetValueOrDefault(
                                    x.Name),
                                afterCounts.GetValueOrDefault(
                                    x.Name))).ToList();
                        _log.Line("deep_draw_plan",
                            $"stage=edit_preserve_repaired " +
                            $"repair_done={repairDone is not null} " +
                            "still_lost=" + string.Join(",",
                                lost.Select(x => x.Name)));
                        if (lost.Count > 0)
                            return "failed: edit done but " +
                                   "non-target parts were lost (" +
                                   string.Join(", ",
                                       lost.Select(x => x.Name)) +
                                   ") and repair could not " +
                                   "verify them; ask the user.";
                    }
                    SaveDrawPlan(policyText, currentPlan);
                    return "Done: " + string.Join(", ", doneSteps) +
                           " (verified on canvas).";
                }
                if (state.DrawWorkflowAttempts >= 2)
                    return "failed: compound edit could not be " +
                           "verified on the canvas; ask the " +
                           "user how to proceed.";
                continue;
            }
            // v85 unknown subject: model parts plan ->
            // deterministic filled render + per-part verify.
            if (state.Draw.IsDraw && state.Draw.IsUnknownSubject &&
                state.DrawWorkflowAttempts < 2 &&
                IsPaintForeground(snapshot))
            {
                if (!state.DrawPlanAsked)
                {
                    state.DrawPlanAsked = true;
                    state.DrawPlan = await AskDrawPlanAsync(
                        key, policyText, ct) ??
                        DrawPlanner.Fallback(policyText);
                    if (state.DrawPlan is not null)
                        _log.Line("deep_draw_plan",
                            "stage=plan_ready parts=" +
                            state.DrawPlan.Count);
                }
                if (state.DrawPlan is { } plan)
                {
                    state.DrawWorkflowAttempts++;
                    var (planDone, planRan, planMissing) =
                        await TryDrawWorkflow(state, snapshot, ct,
                            plan, onPartsDrawn: () =>
                            {
                                SaveDrawPlan(policyText, plan);
                                _log.Line("deep_draw_plan",
                                    "stage=map_saved_early " +
                                    "reason=parts_drawn_before_verify");
                            });
                    if (planDone is not null)
                    {
                        SaveDrawPlan(policyText, plan);
                        state.DrawVisible = true;
                        return planDone;
                    }
                    if (planMissing)
                        return "failed: could not find the " +
                               "Paint canvas; not drawing blind.";
                    if (planRan &&
                        state.DrawWorkflowAttempts >= 2)
                        return "failed: planned drawing could " +
                               "not be verified inside the " +
                               "canvas; ask the user.";
                    if (planRan) continue;
                }
            }
            if (state.Draw.IsTemplate &&
                state.DrawWorkflowAttempts < 2 &&
                IsPaintForeground(snapshot))
            {
                state.DrawWorkflowAttempts++;
                var (drawDone, drawRan, canvasMissing) =
                    await TryDrawWorkflow(state, snapshot, ct);
                if (drawDone is not null)
                {
                    _log.Line("bench",
                        $"lane=deep rounds={gates.Rounds} " +
                        $"total_ms={deadline.ElapsedMilliseconds} success=true");
                    return drawDone;
                }
                if (canvasMissing)
                {
                    _log.Line("deep_draw_workflow",
                        "stage=canvas_missing_honest_fail " +
                        "verified=False");
                    return "failed: could not find the Paint " +
                           "canvas after maximizing and retrying; " +
                           "not drawing blind. Ask the user how " +
                           "to proceed.";
                }
                if (drawRan && state.DrawWorkflowAttempts >= 2)
                {
                    _log.Line("deep_draw_workflow",
                        "stage=unverified_no_model_coords verified=False");
                    return "failed: drawing could not be verified " +
                           "inside the Paint canvas " +
                           "(colour pixels missing); ask the user " +
                           "how to proceed.";
                }
                // v82: attempt 2 runs deterministically next
                // loop — no model round (and no model drag on a
                // half-drawn canvas) in between.
                if (drawRan) continue;
            }
            var targetReady = TargetForeground();
            if (targetApp.Length > 0 && !targetReady &&
                !state.ExploredUnknownApp)
                _log.Line("deep_app_explore_skip",
                    $"target={PointerTag.Short(targetApp)} " +
                    "reason=target_not_foreground");
            // v77 app knowledge: learn this app's tools from
            // the live UIA tree every round (cached per app).
            var appKey = NativeInput.ForegroundInfo()?.ProcessName
                ?? snapshot.ForegroundTitle;
            var learned = targetReady
                ? Tools.Observe(appKey, Bb(snapshot)) : 0;
            if (learned > 0)
                _log.Line("deep_app_tools",
                    $"app={PointerTag.Short(appKey)} " +
                    $"learned={learned} total={Tools.Count(appKey)}");
            // Unknown-app exploration, once per task, ONLY
            // when no catalog tool exactly matches a request
            // token: open up to 3 menus/tabs read-only,
            // enumerate what they reveal, Escape. Dangerous
            // names are excluded by construction.
            if (!Generic() && targetReady && !state.ExploredUnknownApp &&
                snapshot.Elements.Count > 0)
            {
                state.ExploredUnknownApp = true;
                var reqTokens = FastCommands.Normalize(request)
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var known = reqTokens.Any(t =>
                    Tools.FindExact(appKey, t) is not null);
                if (!known)
                    foreach (var target in
                        Tools.ExplorationTargets(appKey))
                    {
                        if (!Tools.MarkExplored(appKey, target))
                            continue;
                        var beforeCount = Tools.Count(appKey);
                        _log.Line("deep_app_explore",
                            $"app={PointerTag.Short(appKey)} " +
                            $"tool={PointerTag.Short(target.Name)} " +
                            $"role={target.Role}");
                        _arrow?.GlideTo(target.CenterX,
                            target.CenterY, target.Name);
                        await Task.Delay(200, ct);
                        if (snapshot.ById(target.Id) is { } th &&
                            snapshot.TryActivate(th) is null)
                            NativeInput.ClickAt(target.CenterX,
                                target.CenterY);
                        await Task.Delay(700, ct);
                        var revealed = UiaTree.ReadSnapshot(
                            maxElements, forceFresh: true);
                        var gained = Tools.Observe(appKey,
                            Bb(revealed));
                        var (effectOk, evidence) =
                            AppKnowledge.VerifyEffect(
                                snapshot.ForegroundTitle,
                                Bb(snapshot),
                                revealed.ForegroundTitle,
                                Bb(revealed));
                        _log.Line("deep_app_explore_result",
                            $"tool={PointerTag.Short(target.Name)} " +
                            $"gained={gained} " +
                            $"total={beforeCount}->" +
                            $"{Tools.Count(appKey)} " +
                            $"effect={effectOk} via={evidence}");
                        NativeInput.Press("escape");
                        await Task.Delay(350, ct);
                        snapshot = UiaTree.ReadSnapshot(
                            maxElements, forceFresh: true);
                        Tools.Observe(appKey, Bb(snapshot));
                    }
            }
            // Desktop icons by name+coords, not pixels only: icon labels
            // are what capture compression destroys first.
            var desktopIcons = _settings.UiaFirst &&
                    (!Generic() || NativeInput.IsDesktopForeground())
                ? _log.Time("deep_desktop_icons",
                    () => UiaTree.AppendDesktopIcons(snapshot, 80, _log))
                : 0;
            IReadOnlyList<MarkItem>? marks = null;
            if (Generic() && _settings.MarkElements)
            {
                var onDesktop = NativeInput.IsDesktopForeground();
                marks = Marks.Select(
                    snapshot.Elements
                        .Where(e => e.Enabled &&
                            (onDesktop || e.Role != "DesktopIcon"))
                        .Select(snapshot.ToMark),
                    snapshot.Popups, sw, sh);
            }
            var frame = _log.Time("deep_capture",
                () => ScreenCapture.Capture(_settings.CaptureMaxWidth, _settings.JpegQuality,
                    _settings.CaptureMethod, marks));
            var jpeg = frame.Jpeg;
            _log.Line("deep_frame",
                $"w={frame.Width} h={frame.Height} quality={frame.Quality} " +
                $"jpeg_bytes={jpeg.Length} uia={snapshot.Elements.Count} " +
                $"desktop_icons={desktopIcons} marks={marks?.Count ?? 0} " +
                $"popups={snapshot.Popups.Count}");

            Journal.Image("model-view", frame.Marked ?? jpeg);
            Journal.Event("ELEMENTS_PIXELS", string.Join("\n",
                snapshot.Elements.Select(e =>
                    $"@{e.Id} {e.Role} \"{e.Name}\" left={e.X} top={e.Y} " +
                    $"w={e.Width} h={e.Height} enabled={e.Enabled} popup={e.Popup}")));
            ActionBatch? batch;
            try
            {
                batch = await _log.TimeAsync("deep_model",
                    () => AskModelAsync(key, request, history, snapshot.Elements, sw, sh,
                        frame.Marked ?? jpeg, ct,
                        Tools.PromptCatalog(appKey, request) +
                        state.Draw.PromptNote() + " " +
                        state.Blockbench.PromptNote() + " " +
                        state.CapCut.PromptNote(),
                        previous: history.Count > 0 && previousFrame is not null
                            ? ScreenCapture.Shrink(previousFrame) : null,
                        drawHints: state.Draw.IsDraw ||
                            IsPaintForeground(snapshot),
                        blockbenchHints: state.Blockbench.IsEdit ||
                            IsBlockbenchForeground(snapshot),
                        extraActions: Generic()));
                previousFrame = jpeg;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Fail("model_call", ex.GetType().Name + ": " + ex.Message);
                return "failed: deep model call error (" + _lastError + ")";
            }
            if (batch is null && state.Draw.ShouldTerminate)
                return "Done: the drawing is visible on screen.";
            if (batch is null)
                return "failed: deep model returned no usable action (" +
                       (_lastError.Length > 0 ? _lastError : "unknown") + ")";

            // A click by element_id with no label: fill the label from
            // the snapshot, or the draw gate (colour label required)
            // and destructive-label checks see an anonymous click.
            if (batch.Actions.Any(a => a.Label.Length == 0 &&
                    a.ElementId > 0))
                batch = new ActionBatch(batch.Actions.Select(a =>
                    a.Label.Length == 0 && a.ElementId > 0 &&
                    snapshot.ById(a.ElementId) is { } el
                        ? a with { Label = el.Name } : a).ToList(),
                    batch.Expect);

            // Shape errors are corrective feedback, never task failure,
            // and never worth an approval prompt: fresh screenshot next
            // round, model fixes the batch shape, max 3 feedback rounds.
            if (ActionGates.ShapeError(batch.Actions) is { } shape)
            {
                _log.Line("deep_gate",
                    $"batch={batch.Actions.Count} kept=0 allowed=False reason={shape}");
                if (++gateRejections > 3)
                    return "Stopped: repeated malformed batches. " +
                           string.Join(" ", history);
                history.Add(ActionGates.ShapeFeedback(shape));
                _log.Line("deep_gate_feedback", shape);
                continue;
            }

            // Blockbench edit gate (v26): confirm clicks need an
            // exact UIA Button (OCR Confirm with no dialog looped),
            // name/size typing needs its field, and done needs UIA
            // name+size readback — screen change never counts.
            string? bbFeedback = null;
            foreach (var a in batch.Actions)
            {
                if (state.Blockbench.IsEdit &&
                    a.Kind.Trim().ToLowerInvariant() is
                        "click" or "double" or "right" &&
                    BlockbenchTaskState.IsConfirmLabel(a.Label) &&
                    BlockbenchTaskState.ConfirmButton(
                        Bb(snapshot), a.Label) is null)
                    bbFeedback =
                        "blocked:confirm_no_dialog no exact UIA " +
                        $"Button \"{a.Label}\" in the snapshot — " +
                        "there is no dialog to confirm; OCR/vision " +
                        "confirm clicks are forbidden";
                bbFeedback ??= state.Blockbench.Validate(a, Bb(snapshot), sw, sh);
                if (bbFeedback is not null) break;
            }
            if (bbFeedback is null && state.Blockbench.IsEdit &&
                batch.Actions.Any(a =>
                    a.Kind.Trim().ToLowerInvariant() == "done") &&
                !state.Blockbench.Verified(Bb(snapshot),
                    state.BlockbenchBaseline, sw, sh))
                bbFeedback = "blocked:blockbench_unverified done " +
                    "claimed but " + state.Blockbench.Missing(
                        Bb(snapshot), state.BlockbenchBaseline, sw, sh) +
                    "; keep working: outliner double-click/F2 " +
                    "rename, Size fields, then done";
            if (bbFeedback is not null)
            {
                _log.Line("deep_blockbench_gate",
                    PointerTag.Short(bbFeedback));
                if (++gateRejections > 6)
                    return "Stopped: Blockbench edit could not be " +
                           "verified (" + state.Blockbench.Missing(
                               Bb(snapshot),
                               state.BlockbenchBaseline, sw, sh) +
                           "); ask the user how to proceed. " +
                           string.Join(" ", history);
                history.Add(bbFeedback);
                continue;
            }

            // CapCut edit gate (v27): same discipline as
            // Blockbench — confirm needs exact UIA Button, target
            // text only into a text field, done only on UIA
            // evidence, never screen change.
            string? ccFeedback = null;
            foreach (var a in batch.Actions)
            {
                ccFeedback ??= state.CapCut.Validate(a, Bb(snapshot));
                if (ccFeedback is not null) break;
            }
            if (ccFeedback is null && state.CapCut.IsEdit &&
                batch.Actions.Any(a =>
                    a.Kind.Trim().ToLowerInvariant() == "done") &&
                !state.CapCut.Verified(Bb(snapshot),
                    state.CapCutBaseline))
                ccFeedback = "blocked:capcut_unverified done " +
                    "claimed but " + state.CapCut.Missing(
                        Bb(snapshot), state.CapCutBaseline) +
                    "; keep working in CapCut, then done";
            if (ccFeedback is not null)
            {
                _log.Line("deep_capcut_gate",
                    PointerTag.Short(ccFeedback));
                if (++gateRejections > 6)
                    return "Stopped: CapCut edit could not be " +
                           "verified (" + state.CapCut.Missing(
                               Bb(snapshot),
                               state.CapCutBaseline) +
                           "); ask the user how to proceed. " +
                           string.Join(" ", history);
                history.Add(ccFeedback);
                continue;
            }

            // Search first-result gate (v61): never a download/
            // install/ad entry; organic title link only.
            string? searchFeedback = null;
            foreach (var a in batch.Actions.Where(a =>
                         a.Kind.Trim().ToLowerInvariant() is
                             "click" or "double" or "ctrl_click"))
            {
                var el = a.ElementId > 0
                    ? snapshot.ById(a.ElementId) : null;
                searchFeedback = SearchResultPolicy.ValidateClick(
                    policyText, snapshot.ForegroundTitle, a.Label,
                    el?.Name, el?.Value);
                if (searchFeedback is not null) break;
            }
            if (searchFeedback is not null)
            {
                _log.Line("deep_search_gate",
                    PointerTag.Short(searchFeedback));
                if (++gateRejections > 6)
                    return "Stopped: first search result could " +
                           "not be identified safely. " +
                           string.Join(" ", history);
                history.Add(searchFeedback);
                continue;
            }

            // Draw phase gate (v24): after the colour click the ONLY
            // legal action is drag. Rejected whole with feedback —
            // this is the code that stops tool/toggle wandering,
            // which the prompt alone never did (33.7s log).
            if (state.Draw.Validate(batch.Actions) is { } drawFeedback)
            {
                drawRejections++;
                _log.Line("deep_draw_gate",
                    $"phase={state.Draw.Phase} rejected=" +
                    string.Join(",", batch.Actions.Select(a => a.Kind)) +
                    $" phase_rejections={state.Draw.PhaseRejections}");
                // Convert, don't just feed back: extraction of the
                // legal step is immediate, synthesis escalates at the
                // 2nd rejection in a phase. Feedback-only burned two
                // model rounds per phase in the v24 log.
                if (state.Draw.TryConvert(batch.Actions, out var note)
                        is { } converted)
                {
                    _log.Line("deep_draw_convert",
                        $"phase={state.Draw.Phase} note={note} " +
                        $"actions={string.Join(",", converted.Select(a => a.Kind))}");
                    batch = new ActionBatch(converted, batch.Expect);
                }
                else
                {
                    if (drawRejections > 4)
                        return "Stopped: draw steps kept violating " +
                               "the colour -> drag order; ask the " +
                               "user how to proceed. " +
                               string.Join(" ", history);
                    history.Add(drawFeedback);
                    continue;
                }
            }

            // v89: edit request — model may never reset the
            // canvas (Ctrl+N / New / discard stripped).
            if (AppKnowledge.IsEditRequest(policyText) &&
                batch.Actions.Any(a =>
                    AppKnowledge.IsCanvasResetAction(a.Kind,
                        a.Text + " " + a.Keys, a.Label)))
            {
                var keptEdit = batch.Actions.Where(a =>
                    !AppKnowledge.IsCanvasResetAction(a.Kind,
                        a.Text + " " + a.Keys, a.Label)).ToList();
                _log.Line("deep_edit_no_clean_gate",
                    $"batch={batch.Actions.Count} " +
                    $"kept={keptEdit.Count}");
                if (keptEdit.Count == 0)
                {
                    history.Add("blocked:edit_never_cleans " +
                        "edit the current drawing in place; " +
                        "never Ctrl+N / new canvas");
                    continue;
                }
                batch = new ActionBatch(keptEdit, batch.Expect);
            }

            // v82 clean-canvas gate: no model drag until the new
            // drawing's canvas is verified blank. Open/click may
            // proceed (Paint may still need opening); drags are
            // stripped, and a drag-only batch gets feedback.
            if (AppKnowledge.CleanCanvasPending(policyText,
                    state.CleanCanvasDone) &&
                batch.Actions.Any(a =>
                    !AppKnowledge.ModelActionAllowedBeforeClean(
                        policyText, state.CleanCanvasDone, a.Kind)))
            {
                var kept = batch.Actions.Where(a =>
                    AppKnowledge.ModelActionAllowedBeforeClean(
                        policyText, state.CleanCanvasDone,
                        a.Kind)).ToList();
                _log.Line("deep_clean_canvas_gate",
                    $"batch={batch.Actions.Count} kept={kept.Count} " +
                    "reason=drag_before_clean_verified");
                if (kept.Count == 0)
                {
                    history.Add("blocked:clean_canvas_pending " +
                        "the canvas is not verified blank yet; " +
                        "open Paint first, do not drag");
                    if (++gateRejections > 4)
                        return "Stopped: drawing kept starting " +
                               "before the canvas was cleaned; " +
                               "ask the user how to proceed. " +
                               string.Join(" ", history);
                    continue;
                }
                batch = new ActionBatch(kept, batch.Expect);
            }

            // Delete approval is PER RESOLVED PATH, never batch:
            // v23's one task approval covered later delete steps
            // (even a different file, even after a NOT FOUND prompt),
            // and a terminal/payment OK covered destructive steps.
            // Not found / ambiguous: no prompt at all, feedback with
            // the exact candidates, nothing executes.
            var deleteActions = batch.Actions
                .Where(a => a.Kind is "delete_file" or "delete_folder")
                .ToList();
            var deleteBlocked = false;
            foreach (var a in deleteActions)
            {
                var loc = FileOps.NormalizeLocation(a.App);
                if (loc.Length == 0) loc = "desktop";
                var delReq = new DeleteRequest(
                    a.Kind == "delete_folder", a.Text, loc);
                var r = DesktopWorkflows.ResolveDelete(delReq, _log);
                if (r.Path is null)
                {
                    _log.Line("delete_approval",
                        $"reached=False reason={(r.Ambiguous ? "ambiguous" : "not_found")} " +
                        $"candidates={string.Join("|", r.Candidates)}");
                    history.Add("blocked:delete_" +
                        (r.Ambiguous
                            ? $"ambiguous candidates=[{string.Join("; ", r.Candidates)}] " +
                              "ask the user which exact one; do not guess"
                            : $"not_found searched=[{string.Join(",", r.SearchedLocations)}]") +
                        " — nothing was deleted, no approval was asked");
                    deleteBlocked = true;
                    break;
                }
                if (_settings.AutoMode ||
                    !_settings.RequireApprovalForDestructive)
                {
                    _log.Line("delete_approval",
                        $"reached=False reason={(_settings.AutoMode ? "auto_mode" : "approval_setting_off")} " +
                        $"path={r.Path}");
                    state.ApprovedDeletePaths.Add(r.Path);
                    continue;
                }
                if (state.ApprovedDeletePaths.Contains(r.Path)) continue;
                var granted = await _approve(
                    $"Delete {(delReq.IsFolder ? "folder" : "file")} " +
                    $"\"{r.ItemName}\" ({r.Path})?" +
                    (r.FoundElsewhere
                        ? $" (not in {loc}; found in {r.Location})" : ""));
                _log.Line("delete_approval",
                    $"reached=True granted={granted} path={r.Path}");
                if (!granted)
                    return "Stopped: user did not approve deleting " +
                           $"\"{r.ItemName}\". " +
                           string.Join(" ", history);
                state.ApprovedDeletePaths.Add(r.Path);
            }
            if (deleteBlocked)
            {
                if (++gateRejections > 3)
                    return "Stopped: delete target not found or " +
                           "ambiguous; ask the user. " +
                           string.Join(" ", history);
                continue;
            }

            var approved = true;
            // Non-delete destructive/send/terminal approval, once per
            // scope per task. Scopes never cover each other, and
            // never cover delete (handled per-path above).
            var nonDelete = batch.Actions
                .Where(a => a.Kind is not ("delete_file" or "delete_folder"))
                .ToList();
            var needsApproval =
                !CloseWorkflow.HasCloseWithoutSaveIntent(request) &&
                Policies.ApprovalRequired(_settings, nonDelete);
            if (needsApproval)
            {
                var scope = !_settings.AutoMode &&
                            _settings.RequireApprovalTerminalPayment &&
                            Policies.NeedsTerminalPaymentApproval(nonDelete)
                    ? "terminal_payment" : "destructive_send";
                if (approvedScopes.Contains(scope))
                {
                    _log.Line("approval_batch",
                        $"scope={scope} covered_by_first_approval=True " +
                        $"prompts=1");
                }
                else
                {
                    approved = await _approve(
                        "Allow this task (one approval covers its " +
                        "remaining non-delete steps)? " + string.Join(", ",
                            nonDelete.Select(a =>
                                $"{a.Kind} {a.Text}{a.Keys} ({a.Note})")));
                    _log.Line("approval_batch",
                        $"scope={scope} granted={approved} prompts=1");
                    if (!approved)
                        return "Stopped: user did not approve this task. " +
                               string.Join(" ", history);
                    approvedScopes.Add(scope);
                }
            }

            var gate = gates.CheckBatch(batch.Actions, request, approved);
            _log.Line("deep_gate",
                $"batch={batch.Actions.Count} kept={gate.Actions.Count} " +
                $"allowed={gate.Allowed} reason={gate.Reason}");
            if (!gate.Allowed)
            {
                if (gate.EndTurn)
                    return gate.Reason.Contains("repeat")
                        ? "Stopped: the same action kept repeating; " +
                          "ask the user how to proceed. " +
                          string.Join(" ", history)
                        : $"Stopped: {gate.Reason}. " +
                          string.Join(" ", history);
                if (gate.Reason.Contains("repeat"))
                {
                    // Repeat loop breaker: feedback carries what
                    // changed/unchanged + the forbidden signatures.
                    // After the 2nd repeat of one signature, try ONE
                    // alternative (keyboard shortcut, else OCR label
                    // click) instead of another feedback round; with
                    // no safe alternative, ask the user. Total repeat
                    // feedback is capped so rounds are not burned.
                    if (++repeatFeedbackRounds > 4)
                        return "Stopped: repeated actions kept being " +
                               "blocked; ask the user how to proceed. " +
                               string.Join(" ", history);
                    if (state.Draw.ShouldTerminate &&
                        !state.Blockbench.IsEdit &&
                        !state.CapCut.IsEdit &&
                        gates.LastRejectedAction is { Kind: "drag" })
                    {
                        _log.Line("deep_draw_done_accepted",
                            "via=repeat_drag evidence=weak_visible_change");
                        _log.Line("bench",
                            $"lane=deep rounds={gates.Rounds} " +
                            $"total_ms={deadline.ElapsedMilliseconds} success=true");
                        return "Done: the drawing is visible on screen.";
                    }
                    if (state.TypeVisible && !PolicyTask() &&
                        gates.LastRejectedAction is { Kind: "type" })
                    {
                        _log.Line("deep_type_done_accepted",
                            "via=repeat_type evidence=type_landed");
                        _log.Line("bench",
                            $"lane=deep rounds={gates.Rounds} " +
                            $"total_ms={deadline.ElapsedMilliseconds} success=true");
                        return "Done: the text was typed.";
                    }
                    if (state.PressDone && !PolicyTask() &&
                        gates.LastRejectedAction is { Kind: "press" })
                    {
                        _log.Line("deep_press_done_accepted",
                            $"via=repeat_press keys={state.LastPressKeys}");
                        _log.Line("bench",
                            $"lane=deep rounds={gates.Rounds} " +
                            $"total_ms={deadline.ElapsedMilliseconds} success=true");
                        return "Done: the shortcut was pressed.";
                    }
                    var sig = gates.LastRejectedSignature ?? "";
                    if (gates.LastRepeatCount >= 2 &&
                        gates.LastRejectedAction is { } repeated &&
                        alternativeTried.Add(sig))
                    {
                        var altOk = TryAlternative(repeated, snapshot,
                            state, ct, out var altNote);
                        _log.Line("deep_repeat_alternative",
                            $"sig={PointerTag.Short(sig)} ok={altOk} " +
                            $"note={altNote}");
                        if (altOk)
                        {
                            history.Add(
                                $"alternative_tried:{altNote} for repeated " +
                                $"{repeated.Kind}; verify on the fresh " +
                                $"screenshot, do not repeat it. " +
                                $"Since the last round: {lastChangeNote}.");
                            gateRejections = 0;
                            continue;
                        }
                        return "Stopped: the same action repeated with " +
                               "no safe alternative; ask the user how " +
                               "to proceed. " + string.Join(" ", history);
                    }
                    history.Add(gates.RepeatFeedback(gate.Reason,
                        lastChangeNote));
                    _log.Line("deep_gate_feedback",
                        $"repeat count={gates.LastRepeatCount} " +
                        $"rounds={repeatFeedbackRounds}");
                    continue;
                }
                // Feedback round: next loop sends a FRESH screenshot + UIA,
                // so the model can choose a different step. Cap
                // consecutive rejections.
                if (++gateRejections > 3)
                    return "Stopped: repeated blocked actions. " + string.Join(" ", history);
                history.Add($"blocked:{gate.Reason} fix it using the fresh screenshot");
                continue;
            }
            gateRejections = 0;

            var first = gate.Actions[0];
            if (first.Kind is "done" or "ask")
            {
                // v28: a policy task's done is accepted ONLY on
                // policy verification (checked at loop top / after
                // execution, which return before a model round).
                // Reaching here with a policy active means NOT
                // verified — generic press/type/drag evidence and
                // an empty expect must not end it (Blockbench
                // press_done_accepted false success).
                if (first.Kind == "done" && PolicyTask() &&
                    !(state.Draw.ShouldTerminate &&
                      !state.Blockbench.IsEdit &&
                      !state.CapCut.IsEdit))
                {
                    _log.Line("deep_policy_done_refused",
                        $"draw={state.Draw.IsDraw} " +
                        $"blockbench={state.Blockbench.IsEdit} " +
                        $"capcut={state.CapCut.IsEdit} " +
                        $"office={OfficeTask()}");
                    if (++gateRejections > 3)
                        return "Stopped: done claimed without the " +
                               "requested result verified. " +
                               string.Join(" ", history);
                    history.Add("done_refused_policy_unverified: " +
                        "the requested result is not verified yet; " +
                        "keep working, do not reply done.");
                    continue;
                }
                // Done must be observed, not claimed: if an expectation was
                // stated and is not met, feed that back and keep working.
                if (first.Kind == "done" && batch.Expect.Kind != "none")
                {
                    var check = Verification.Evaluate(batch.Expect, snapshot.ToState());
                    if (!check.IsVerified &&
                        state.Draw.ShouldTerminate &&
                        !state.Blockbench.IsEdit &&
                        !state.CapCut.IsEdit)
                    {
                        _log.Line("deep_draw_done_accepted",
                            $"via=done_claim evidence=drag_ok expect={check.Reason}");
                        _log.Line("bench",
                            $"lane=deep rounds={gates.Rounds} " +
                            $"total_ms={deadline.ElapsedMilliseconds} success=true");
                        return first.Note.Length > 0 ? first.Note
                            : "Done: the drawing is visible on screen.";
                    }
                    if (!check.IsVerified && state.TypeVisible &&
                        !PolicyTask())
                    {
                        _log.Line("deep_type_done_accepted",
                            $"via=done_claim evidence=type_landed expect={check.Reason}");
                        _log.Line("bench",
                            $"lane=deep rounds={gates.Rounds} " +
                            $"total_ms={deadline.ElapsedMilliseconds} success=true");
                        return first.Note.Length > 0 ? first.Note
                            : "Done: the text was typed.";
                    }
                    if (!check.IsVerified && state.PressDone &&
                        !PolicyTask())
                    {
                        _log.Line("deep_press_done_accepted",
                            $"via=done_claim keys={state.LastPressKeys} expect={check.Reason}");
                        _log.Line("bench",
                            $"lane=deep rounds={gates.Rounds} " +
                            $"total_ms={deadline.ElapsedMilliseconds} success=true");
                        return first.Note.Length > 0 ? first.Note
                            : "Done: the shortcut was pressed.";
                    }
                    if (!check.IsVerified)
                    {
                        history.Add($"done_claimed_but_unverified:{check.Reason}");
                        _log.Line("deep_verify", $"status={check.Status} reason={check.Reason}");
                        continue;
                    }
                }
                _log.Line("bench",
                    $"lane=deep rounds={gates.Rounds} total_ms={deadline.ElapsedMilliseconds} success=true");
                return first.Note.Length > 0 ? first.Note : "Done.";
            }

            // Execute the truncated batch; stop at the first failure.
            var beforeSnapshot = snapshot;
            var executed = new List<string>();
            var executedOk = new List<bool>();
            foreach (var proposed in gate.Actions)
            {
                var action = proposed;
                // element_id refers to the frame the model saw. After an
                // earlier step re-read the tree, find that element again.
                if (!ReferenceEquals(snapshot, beforeSnapshot) &&
                    action.ElementId > 0 &&
                    beforeSnapshot.ById(action.ElementId) is { } seenEl)
                {
                    var newId = Marks.Rebind(beforeSnapshot.ToMark(seenEl),
                        snapshot.Elements.Select(snapshot.ToMark).ToList());
                    _log.Line("deep_rebind",
                        $"old={action.ElementId} new={newId ?? 0}");
                    // Not found: drop the number. A label can still match
                    // exactly; with no label the step fails and the model
                    // looks again.
                    if (newId is null && action.Label.Length == 0)
                    {
                        executed.Add($"{action.Kind}:failed");
                        executedOk.Add(false);
                        break;
                    }
                    action = action with { ElementId = newId ?? 0 };
                }
                Journal.Event("ACTION_START", JsonSerializer.Serialize(action));
                var outcome = _log.Time("deep_execute",
                    () => Execute(action, snapshot, sw, sh, state, ct),
                    action.Kind);
                executed.Add(
                    $"{action.Kind}:{(outcome.Ok ? "ok" : "failed")}");
                executedOk.Add(outcome.Ok);
                Journal.Event("ACTION_END",
                    $"{action.Kind} ok={outcome.Ok} {outcome.Fatal}");
                if (outcome.Fatal is { } fatal)
                {
                    // Stop and report (e.g. expected Blockbench,
                    // foreground is Explorer "love"): no further
                    // batch steps, no model round that could repeat
                    // the same double-click/open.
                    _log.Line("deep_result",
                        string.Join("+", executed) + ":fatal");
                    _log.Line("bench",
                        $"lane=deep rounds={gates.Rounds} " +
                        $"total_ms={deadline.ElapsedMilliseconds} " +
                        "success=false");
                    return fatal + " " + string.Join(" ", history);
                }
                if (!outcome.Ok) break;
                // Fresh snapshot after a mutation so the next step's UIA
                // handles/labels are current.
                if (action.Kind is "click" or "double" or "type" or "press" or "open" or "drag"
                    or "right" or "scroll" or "hover" or "ctrl_click")
                {
                    await Task.Delay(200, ct);
                    snapshot = Generic()
                        ? UiaTree.ReadForModel(maxElements)
                        : UiaTree.ReadSnapshot(maxElements, forceFresh: true);
                }
            }

            // Verify ONCE per batch against the expected result.
            await Task.Delay(250, ct);
            var after = Generic() ? UiaTree.ReadForModel(maxElements)
                : UiaTree.ReadSnapshot(
                state.Blockbench.IsEdit
                    ? BlockbenchWorkflow.SnapshotMaxElements
                    : state.CapCut.IsEdit ? 240 : 120,
                forceFresh: true,
                budgetMs: state.Blockbench.IsEdit
                    ? BlockbenchWorkflow.SnapshotBudgetMs : 800,
                breadthFirst: state.Blockbench.IsEdit);
            var fp = ScreenCapture.Fingerprint(
                ScreenCapture.CaptureJpeg(_settings.CaptureMaxWidth, _settings.JpegQuality));
            var changed = fp != lastFingerprint && fp != ScreenCapture.Fingerprint(jpeg);
            lastFingerprint = fp;
            var verify = Verification.Evaluate(batch.Expect, after.ToState(changed));
            foreach (var action in gate.Actions)
                gates.ObserveResult(action, changed);
            lastChangeNote = ChangeNote(beforeSnapshot, after, changed);
            state.Draw.Observe(gate.Actions, executedOk, changed);
            state.CapCut.Observe(gate.Actions, executedOk);
            if (state.Draw.IsDraw)
                _log.Line("deep_draw_state",
                    $"phase={state.Draw.Phase} " +
                    $"part={state.Draw.CompletedParts}/" +
                    $"{state.Draw.Parts.Count} " +
                    $"colour_attempts={state.Draw.ColorAttempts}");
            var entry = string.Join("+", executed) +
                        $":verify={verify.Status}:{verify.Reason}" +
                        (gate.Truncated ? ":truncated" : "") +
                        $":state={lastChangeNote}";
            history.Add(entry);
            // Only ALL parts drawn counts as draw evidence: one
            // part of a house must not accept a repeat drag as done.
            if (state.Draw.Phase == DrawPhase.Drawn &&
                state.Draw.DrawnVisible) state.DrawVisible = true;
            if (state.Draw.IsDraw &&
                gate.Actions.Any(a => a.Kind == "drag") &&
                executed.Any(e => e == "drag:ok"))
            {
                _log.Line("deep_draw_evidence",
                    $"visible={changed} verify={verify.Status}:{verify.Reason}");
                if (!changed)
                    history.Add("drag_executed_no_visible_change: " +
                        "look at the fresh screenshot; if the shape " +
                        "is on the canvas reply done ALONE, do NOT " +
                        "draw it again.");
            }
            if (gate.Actions.Any(a => a.Kind == "type") &&
                executed.Any(e => e == "type:ok") &&
                (state.LastTypeVerified || changed))
            {
                state.TypeVisible = true;
                if (!PolicyTask()) history.Add(
                    "type_landed: the text was typed and " +
                    (state.LastTypeVerified
                        ? "readback-verified in the field"
                        : "the screen changed") +
                    ". If that was the requested text, reply done " +
                    "ALONE now — do NOT type it again.");
                _log.Line("deep_type_evidence",
                    $"readback_verified={state.LastTypeVerified} " +
                    $"verify={verify.Status}:{verify.Reason}");
            }
            if (gate.Actions.Any(a => a.Kind == "press") &&
                executed.Any(e => e == "press:ok"))
            {
                state.PressDone = true;
                state.LastPressKeys = gate.Actions
                    .First(a => a.Kind == "press").Keys;
                if (!PolicyTask()) history.Add(
                    "press_done: the shortcut " +
                    $"{state.LastPressKeys} was pressed. If that was " +
                    "the requested action, reply done ALONE now — " +
                    "do NOT press it again.");
                _log.Line("deep_press_evidence",
                    $"keys={state.LastPressKeys} " +
                    $"verify={verify.Status}:{verify.Reason}");
            }
            // v77 verify-after-tool: a click with no observable
            // effect did not land; history names alternative
            // catalog tools instead of repeating it.
            if (gate.Actions.Any(a => a.Kind is "click" or
                    "double" or "right" or "ctrl_click"))
            {
                var (effectOk, evidence) =
                    AppKnowledge.VerifyEffect(
                        beforeSnapshot.ForegroundTitle,
                        Bb(beforeSnapshot), after.ForegroundTitle,
                        Bb(after));
                var clicked = gate.Actions.First(a =>
                    a.Kind is "click" or "double" or "right" or "ctrl_click");
                _log.Line("deep_tool_effect",
                    $"tool={PointerTag.Short(clicked.Label)} " +
                    $"verified={effectOk || changed} " +
                    $"via={(changed ? "pixels_changed" : evidence)}");
                if (!effectOk && !changed &&
                    clicked.Label.Length > 0)
                {
                    var alts = Tools.Alternatives(appKey,
                        clicked.Label);
                    history.Add("tool_no_effect:" +
                        clicked.Label + " alternatives=[" +
                        string.Join(",", alts.Select(a =>
                            a.Name)) + "] try an alternative " +
                        "tool or its menu/tab, do not repeat");
                }
            }
            _log.Line("deep_result", entry);
            _log.Line("deep_verify", $"status={verify.Status} reason={verify.Reason}");
            if (SearchResultPolicy.ShouldTerminate(policyText,
                    beforeSnapshot.ForegroundTitle,
                    after.ForegroundTitle,
                    executed.Any(e => e == "click:ok")))
            {
                _log.Line("deep_search_result_done",
                    "via=code_terminate " +
                    $"from={PointerTag.Short(beforeSnapshot.ForegroundTitle)} " +
                    $"to={PointerTag.Short(after.ForegroundTitle)}");
                _log.Line("bench",
                    $"lane=deep rounds={gates.Rounds} " +
                    $"total_ms={deadline.ElapsedMilliseconds} success=true");
                return "Done: opened the first search result " +
                       $"({after.ForegroundTitle}).";
            }
            if (state.Draw.ShouldTerminate)
            {
                _log.Line("deep_draw_done_accepted",
                    "via=code_terminate evidence=drag_ok_visible_change");
                _log.Line("bench",
                    $"lane=deep rounds={gates.Rounds} " +
                    $"total_ms={deadline.ElapsedMilliseconds} success=true");
                return "Done: the drawing is visible on screen.";
            }
        }
        _log.Line("bench",
            $"lane=deep rounds={gates.Rounds} total_ms={deadline.ElapsedMilliseconds} success=false");
        return $"Stopped: {gates.EndReason}. " + string.Join(" ", history);
    }

    /// <summary>What observably changed / did not change between the
    /// pre-batch and post-batch snapshots: quoted in history and in
    /// repeat feedback so the model stops re-proposing dead actions.</summary>
    private static string ChangeNote(UiaSnapshot before, UiaSnapshot after,
        bool screenChanged)
    {
        static HashSet<string> Labels(UiaSnapshot snap) => snap.Elements
            .Select(e => e.Name).Where(n => n.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var beforeLabels = Labels(before);
        var afterLabels = Labels(after);
        var added = afterLabels.Except(beforeLabels,
            StringComparer.OrdinalIgnoreCase).Take(4).ToList();
        var removed = beforeLabels.Except(afterLabels,
            StringComparer.OrdinalIgnoreCase).Take(4).ToList();
        var titleChanged = before.ForegroundTitle != after.ForegroundTitle;
        var changedParts = new List<string>();
        if (titleChanged)
            changedParts.Add(
                $"title '{PointerTag.Short(before.ForegroundTitle)}'->" +
                $"'{PointerTag.Short(after.ForegroundTitle)}'");
        if (added.Count > 0)
            changedParts.Add("appeared: " + string.Join(", ",
                added.Select(PointerTag.Short)));
        if (removed.Count > 0)
            changedParts.Add("gone: " + string.Join(", ",
                removed.Select(PointerTag.Short)));
        if (screenChanged) changedParts.Add("screen pixels changed");
        var unchangedParts = new List<string>();
        if (!titleChanged) unchangedParts.Add("window title same");
        if (added.Count == 0 && removed.Count == 0)
            unchangedParts.Add("same UIA labels");
        if (!screenChanged) unchangedParts.Add("screen unchanged");
        return $"changed=[{string.Join("; ", changedParts)}] " +
               $"unchanged=[{string.Join("; ", unchangedParts)}]";
    }

    /// <summary>One automatic alternative for a twice-repeated action:
    /// keyboard-shortcut equivalent first, else an OCR-grounded label
    /// click (different evidence than the UIA/vision click that kept
    /// failing). Destructive/send actions never get an automatic
    /// alternative — the caller asks the user instead.</summary>
    private bool TryAlternative(DesktopAction a, UiaSnapshot snapshot,
        RunState state, CancellationToken ct, out string note)
    {
        note = "none";
        // Blockbench policy: a repeat alternative must never
        // become the forbidden panel/offscreen click by another
        // route (OCR/shortcut).
        if (state.Blockbench.IsEdit)
        {
            var (asw, ash) = ScreenCapture.PrimarySize;
            if (BlockbenchWorkflow.ForbiddenModelClick(a,
                    Bb(snapshot), asw, ash) is { } forbiddenAlt)
            {
                _log.Line("deep_blockbench_click_refused",
                    PointerTag.Short(forbiddenAlt));
                note = "blockbench_forbidden_click";
                return false;
            }
        }
        if (a.Effect.Trim().ToLowerInvariant() is
            "destructive" or "delete" or "send" ||
            a.Kind is "delete_file" or "delete_folder")
        {
            note = "needs_user_approval";
            return false;
        }
        // A repeated app launch never gets an OCR icon double-click
        // as its "alternative" — that is the loop that opened the
        // wrong folder repeatedly. Redirect to open resolution, or
        // refuse and let the caller stop/report.
        var element = SnapshotElement(a, snapshot);
        var candidate = DeepOpenPolicy.CandidateAppName(a, element?.Name);
        if (candidate is not null &&
            DeepOpenPolicy.ShouldAttemptResolve(a, candidate,
                element?.Role, NativeInput.IsDesktopForeground()))
        {
            var resolved = AppResolver.Resolve(candidate);
            if (DeepOpenPolicy.IsKnownResolution(
                    resolved.Source, resolved.Target))
            {
                var outcome = OpenAppVerified(candidate, state, ct,
                    via: "repeat_alternative", preResolved: resolved);
                note = outcome.Ok
                    ? $"open_app '{candidate}' instead of repeated " +
                      $"{a.Kind} icon click"
                    : outcome.Fatal ?? "open_app failed";
                return outcome.Ok;
            }
            if (a.Kind == "double")
            {
                // Not a known app, but still a labelled double:
                // an OCR double-click would repeat the same double.
                note = "repeat_double_refused";
                return false;
            }
        }
        if (NativeInput.ForegroundInfo() is { IsSelf: true })
        {
            var focusGuard = TypeFocus.EnsureTargetAsync(_log, _arrow,
                a.App, hintRequired: a.App.Length > 0)
                .GetAwaiter().GetResult();
            if (!focusGuard.Ok)
            {
                note = "focus_guard_failed";
                return false;
            }
            if (_settings.UiaFirst)
                snapshot = UiaTree.ReadSnapshot(forceFresh: true);
        }
        var shortcut = ActionGates.AlternativeShortcut(a);
        if (shortcut is not null)
        {
            var guard = TypeFocus.EnsureTargetAsync(_log, _arrow, a.App,
                hintRequired: a.App.Length > 0)
                .GetAwaiter().GetResult();
            if (!guard.Ok) { note = "focus_guard_failed"; return false; }
            note = $"shortcut {shortcut} instead of {a.Kind} '{a.Label}'";
            return NativeInput.Press(shortcut);
        }
        if ((state.Blockbench.IsEdit || state.CapCut.IsEdit) &&
            BlockbenchTaskState.IsConfirmLabel(a.Label))
        {
            _log.Line("deep_confirm_refused",
                $"label={a.Label} reason=ocr_confirm_forbidden");
            note = "ocr_confirm_forbidden";
            return false;
        }
        if (a.Label.Length > 0 && _settings.UiaFirst)
        {
            var ground = Task.Run(() => Grounding.ResolveAsync(
                    _log, snapshot, a.Label, 0, null, allowOcr: true))
                .GetAwaiter().GetResult();
            // Only an OCR hit is a genuinely different route; a UIA hit
            // is the same element the repeated click already used,
            // unless the repeat was a raw coordinate click.
            var wasCoordClick = a.ElementId == 0 && a.X > 2 && a.Y > 2;
            if (ground.Found && ground.X >= 0 && ground.Y >= 0 &&
                (ground.Source == GroundSource.Ocr || wasCoordClick))
            {
                _log.Line("pointer_glide",
                    $"x={ground.X} y={ground.Y} " +
                    $"label={PointerTag.Short(ground.MatchedText)}");
                _arrow?.GlideTo(ground.X, ground.Y, ground.MatchedText);
                Thread.Sleep(280);
                NativeInput.ClickAt(ground.X, ground.Y,
                    a.Kind == "right", a.Kind == "double");
                _arrow?.ClickPulse();
                note = $"{ground.Source.ToString().ToLowerInvariant()} " +
                       $"click '{ground.MatchedText}' instead of " +
                       $"repeated {a.Kind}";
                return true;
            }
            note = "ocr_no_unique_hit";
        }
        return false;
    }

    /// <summary>The snapshot element an action points at: by
    /// element_id, else the unique exact-label match. Used to know
    /// whether a click/double targets a DesktopIcon (redirect /
    /// repeat guard) before any grounding or mouse work.</summary>
    private static UiaElement? SnapshotElement(DesktopAction a,
        UiaSnapshot snapshot)
    {
        if (a.ElementId > 0 && snapshot.ById(a.ElementId) is { } byId)
            return byId;
        var wanted = FastCommands.Normalize(
            DeepOpenPolicy.CleanAppName(a.Label));
        if (wanted.Length == 0) return null;
        var exact = snapshot.Elements.Where(e =>
            FastCommands.Normalize(
                DeepOpenPolicy.CleanAppName(e.Name)) == wanted).ToList();
        return exact.Count == 1 ? exact[0] : null;
    }

    /// <summary>
    /// Open an app the DirectExecutor way, with verification: resolve
    /// (AppResolver: alias / Start Menu / desktop shortcut / registry
    /// / PATH), switch to an already-open matching window instead of
    /// relaunching, otherwise launch and poll until the FOREGROUND
    /// window title matches the expected app (a matching window in
    /// the background is switched to and re-checked). One attempt
    /// per app per task: a mismatch (expected Blockbench, foreground
    /// Explorer "love") or no window at all is Fatal stop/report —
    /// the launch, and especially any icon double-click, is never
    /// repeated. Already foreground counts as verified without
    /// touching anything, so a compound step that re-opens the app
    /// step 1 opened simply proceeds.
    /// </summary>
    private ExecOutcome OpenAppVerified(string name, RunState state,
        CancellationToken ct, string via,
        AppResolver.Result? preResolved = null)
    {
        var clean = DeepOpenPolicy.CleanAppName(name);
        if (clean.Length == 0)
            return new ExecOutcome(false);
        var key = DeepOpenPolicy.AttemptKey(clean);
        var foreground = NativeInput.ForegroundInfo();
        if (foreground is { IsSelf: false } &&
            AppTitleMatch.Matches(foreground.Title, clean, clean))
        {
            _log.Line("deep_open_verify",
                $"status=already_foreground via={via} " +
                $"expected={PointerTag.Short(clean)} " +
                $"foreground={PointerTag.Short(foreground.Title)}");
            state.OpenAttempted.Add(key);
            return new ExecOutcome(true);
        }
        // Already open (any window, title OR process match — Paint
        // canvas titles can be empty, «الرسام ثلاثي» runs as
        // mspaint/PaintStudio): activate it and PROCEED with the
        // task (draw etc.). Never fatal, never relaunch.
        var already = NativeInput.ListWindowInfos().FirstOrDefault(w =>
            AppTitleMatch.Matches(w.Title, clean, clean) ||
            AppTitleMatch.ProcessMatches(w.ProcessName, clean, clean));
        if (already is not null)
        {
            NativeInput.ActivateWindow(already.Handle);
            _log.Line("deep_open_verify",
                $"status=existing_activated via={via} " +
                $"expected={PointerTag.Short(clean)} " +
                $"window={PointerTag.Short(already.Title)} " +
                $"process={already.ProcessName}");
            state.OpenAttempted.Add(key);
            return new ExecOutcome(true);
        }
        if (!state.OpenAttempted.Add(key))
        {
            _log.Line("deep_open_verify",
                $"status=repeat_refused via={via} " +
                $"expected={PointerTag.Short(clean)} " +
                $"foreground={PointerTag.Short(foreground?.Title)}");
            return new ExecOutcome(false,
                $"Stopped: \"{clean}\" was already opened once in " +
                "this task and is not the foreground window " +
                $"(\"{foreground?.Title}\"); not repeating the " +
                "open/double-click. Ask the user how to proceed.");
        }
        var resolved = preResolved ?? AppResolver.Resolve(clean);
        _log.Line("deep_open",
            $"via={via} name={PointerTag.Short(clean)} " +
            $"source={resolved.Source} " +
            $"target={PointerTag.Short(resolved.Target ?? "ambiguous")}");
        if (resolved.Target is null)
            return new ExecOutcome(false,
                resolved.Source == "not_installed"
                    ? $"Stopped: {(resolved.Candidates.FirstOrDefault() ?? clean)} " +
                      "does not appear to be installed (searched " +
                      "Start Menu, install folders, registry " +
                      "and PATH). Tell the user honestly; the " +
                      "desktop icon was not double-clicked."
                    : $"Stopped: several apps match \"{clean}\"; ask the " +
                      "user which one: " +
                      string.Join("; ", resolved.Candidates) +
                      ". The desktop icon was not double-clicked.");
        var target = resolved.Target;
        var existingWin = NativeInput.ListWindowInfos().FirstOrDefault(w =>
            AppTitleMatch.Matches(w.Title, clean, target) ||
            AppTitleMatch.ProcessMatches(w.ProcessName, clean, target));
        if (existingWin is not null)
        {
            NativeInput.ActivateWindow(existingWin.Handle);
            _log.Line("deep_open_verify",
                $"status=existing_activated via={via} " +
                $"expected={PointerTag.Short(clean)} " +
                $"window={PointerTag.Short(existingWin.Title)} " +
                $"process={existingWin.ProcessName}");
            return new ExecOutcome(true);
        }
        if (!FastExecutor.OpenTarget(target))
        {
            _log.Line("deep_open_verify",
                $"status=launch_failed via={via} " +
                $"expected={PointerTag.Short(clean)}");
            return new ExecOutcome(false,
                $"Stopped: could not open \"{clean}\" (tried " +
                $"{target} via {resolved.Source}); not falling " +
                "back to double-clicking its desktop icon.");
        }
        // Electron-class apps (Blockbench) need seconds, not the
        // direct lane's 2s: poll up to 6s for the foreground title.
        return PollOpenVerify(clean, target, via, ct,
            budgetMs: AdobeApps.IsAdobe(clean) ? 20000
                : KnownApps.Match(clean)?.LaunchBudgetMs is { } kb ? kb
                : target.StartsWith("ms-settings",
                    StringComparison.OrdinalIgnoreCase) ? 12000 : 6000);
    }

    private ExecOutcome PollOpenVerify(string name, string target,
        string via, CancellationToken ct, int budgetMs)
    {
        var clock = Stopwatch.StartNew();
        var switched = false;
        long lastWindowCheckMs = -250;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var foreground = NativeInput.ForegroundInfo();
            var expired = clock.ElapsedMilliseconds >= budgetMs;
            var status = OpenVerify.Classify(name, target,
                foreground?.Title,
                foreground is null || foreground.IsSelf ||
                    foreground.ClassName is "Progman" or "WorkerW",
                null, expired);
            if (status == OpenVerifyStatus.Verified)
            {
                _log.Line("deep_open_verify",
                    $"status=verified via={via} " +
                    $"expected={PointerTag.Short(name)} " +
                    $"foreground={PointerTag.Short(foreground?.Title)} " +
                    $"ms={clock.ElapsedMilliseconds}");
                return new ExecOutcome(true);
            }
            if (expired)
            {
                // Non-fatal rescue: a matching window exists (title
                // or process) even though the foreground title is
                // empty/other — activate it and let the task
                // proceed (drawing in Paint) instead of dying.
                var rescue = NativeInput.ListWindowInfos()
                    .FirstOrDefault(w =>
                        AppTitleMatch.Matches(w.Title, name, target) ||
                        AppTitleMatch.ProcessMatches(
                            w.ProcessName, name, target));
                if (rescue is not null)
                {
                    NativeInput.ActivateWindow(rescue.Handle);
                    _log.Line("deep_open_verify",
                        $"status=existing_activated via={via} " +
                        $"expected={PointerTag.Short(name)} " +
                        $"window={PointerTag.Short(rescue.Title)} " +
                        $"process={rescue.ProcessName} " +
                        $"ms={clock.ElapsedMilliseconds}");
                    return new ExecOutcome(true);
                }
                _log.Line("deep_open_verify",
                    $"status={status.ToString().ToLowerInvariant()} " +
                    $"via={via} expected={PointerTag.Short(name)} " +
                    $"foreground={PointerTag.Short(foreground?.Title)} " +
                    $"ms={clock.ElapsedMilliseconds}");
                return new ExecOutcome(false,
                    status == OpenVerifyStatus.Mismatch
                        ? $"Stopped: expected \"{name}\" in the " +
                          "foreground after opening it, but the " +
                          $"foreground window is " +
                          $"\"{foreground?.Title}\"; not repeating " +
                          "the open/double-click. Ask the user how " +
                          "to proceed."
                        : $"Stopped: opened \"{name}\" but no " +
                          "matching foreground window appeared " +
                          $"within {budgetMs / 1000}s (foreground " +
                          $"\"{foreground?.Title}\"); not repeating " +
                          "the open/double-click.");
            }
            // Matching window exists but is not foreground: switch
            // to it once, then keep verifying the foreground title.
            if (!switched &&
                clock.ElapsedMilliseconds - lastWindowCheckMs >= 250)
            {
                lastWindowCheckMs = clock.ElapsedMilliseconds;
                if (OpenVerify.MatchingWindow(name, target,
                        NativeInput.ListWindows()) is { } match)
                {
                    switched = true;
                    NativeInput.SwitchToWindow(match);
                }
            }
            Thread.Sleep(50);
        }
    }

    private ExecOutcome Execute(DesktopAction a, UiaSnapshot snapshot,
        int sw, int sh, RunState state, CancellationToken ct)
    {
        switch (a.Kind.ToLowerInvariant())
        {
            case "click":
            case "double":
            case "right":
            {
                // Blockbench policy defense at execution (gate
                // already checked): no Tools/Sessions/Resources
                // panels, no offscreen element/coords, ever.
                if (state.Blockbench.IsEdit &&
                    BlockbenchWorkflow.ForbiddenModelClick(a,
                        Bb(snapshot), sw, sh) is { } forbidden)
                {
                    _log.Line("deep_blockbench_click_refused",
                        PointerTag.Short(forbidden));
                    return new ExecOutcome(false);
                }
                // Confirm only with an exact UIA Button present;
                // OCR finding "Confirm" somewhere is not a dialog.
                if ((state.Blockbench.IsEdit || state.CapCut.IsEdit) &&
                    BlockbenchTaskState.IsConfirmLabel(a.Label) &&
                    BlockbenchTaskState.ConfirmButton(Bb(snapshot),
                        a.Label) is null)
                {
                    _log.Line("deep_confirm_refused",
                        $"label={a.Label} reason=no_exact_uia_button");
                    return new ExecOutcome(false);
                }
                var element = SnapshotElement(a, snapshot);
                // App launch by icon pixels is forbidden when the
                // name resolves to a known app: redirect click/
                // double on an app (desktop icon, known alias, or
                // model-named app) to open_app resolution + foreground
                // verification. A name that does not resolve (folder
                // "love", a file) falls through to the ordinary
                // double-click below; an ambiguous name stops and
                // asks instead of clicking the icon.
                var candidate =
                    DeepOpenPolicy.CandidateAppName(a, element?.Name);
                if (candidate is not null &&
                    DeepOpenPolicy.ShouldAttemptResolve(a, candidate,
                        element?.Role,
                        NativeInput.IsDesktopForeground()))
                {
                    var resolved = AppResolver.Resolve(candidate);
                    _log.Line("deep_open_redirect",
                        $"kind={a.Kind} label={PointerTag.Short(candidate)} " +
                        $"role={element?.Role ?? "none"} " +
                        $"source={resolved.Source} " +
                        $"known={DeepOpenPolicy.IsKnownResolution(resolved.Source, resolved.Target)}");
                    if (resolved.Target is null)
                        return new ExecOutcome(false,
                            resolved.Source == "not_installed"
                                ? $"Stopped: {(resolved.Candidates.FirstOrDefault() ?? candidate)} " +
                                  "does not appear to be installed " +
                                  "(searched Start Menu, install " +
                                  "folders, registry and PATH). " +
                                  "Tell the user honestly; the " +
                                  "desktop icon was not clicked."
                                : $"Stopped: several apps match " +
                                  $"\"{candidate}\"; ask the user which " +
                                  "one: " +
                                  string.Join("; ", resolved.Candidates) +
                                  ". The desktop icon was not clicked.");
                    if (DeepOpenPolicy.IsKnownResolution(
                            resolved.Source, resolved.Target))
                        return OpenAppVerified(candidate, state, ct,
                            via: $"{a.Kind}_redirect",
                            preResolved: resolved);
                    // source=shell: not a known app. Ordinary
                    // click/double below (folder/file/button).
                }
                // Never repeat the same labelled double-click in one
                // task, whatever coordinates the model varies: the
                // first double either worked (batch verification /
                // fresh screenshot shows it) or it did not, and
                // doubling again is the loop that kept opening the
                // wrong folder.
                if (a.Kind == "double")
                {
                    var doubleKey = DeepOpenPolicy.AttemptKey(
                        candidate ?? element?.Name ?? a.Label);
                    if (doubleKey.Length > 0 &&
                        !state.DoubleAttempted.Add(doubleKey))
                    {
                        _log.Line("deep_double_repeat_refused",
                            $"label={PointerTag.Short(candidate ?? a.Label)}");
                        return new ExecOutcome(false,
                            $"Stopped: \"{candidate ?? a.Label}\" " +
                            "was already double-clicked once in " +
                            "this task; not repeating the same " +
                            "double-click. Ask the user how to " +
                            "proceed.");
                    }
                }
                var titleBefore = NativeInput.ForegroundTitle();
                // Never click the capsule's own controls: if AeroPilot
                // holds focus, refocus the target app and re-read UIA
                // (the snapshot would otherwise describe the capsule).
                if (NativeInput.ForegroundInfo() is { IsSelf: true })
                {
                    var guard = TypeFocus.EnsureTargetAsync(_log, _arrow,
                        a.App, hintRequired: a.App.Length > 0)
                        .GetAwaiter().GetResult();
                    if (!guard.Ok)
                    {
                        _log.Line("deep_focus_guard", guard.Error);
                        return new ExecOutcome(false);
                    }
                    if (_settings.UiaFirst)
                        snapshot = UiaTree.ReadSnapshot(forceFresh: true);
                }
                // Draw colour click (v33): exact UIA swatch FIRST,
                // by canonical colour — the label may be «أحمر»
                // while Paint 3D names the swatch "Red", and OCR
                // for «أحمر» finds no such text on screen. If no
                // exact swatch is exposed the palette is closed:
                // click Brushes/فرش/الألوان to open it, re-read,
                // retry the exact swatch once. Only then fall
                // through to grounding/OCR/vision below.
                if (a.Kind == "click" &&
                    (state.Draw.IsDraw || IsPaintForeground(snapshot)) &&
                    DrawTaskState.CanonicalColorForLabel(a.Label)
                        is { } canon)
                {
                    bool ClickSnapshotElement(BbElement el,
                        UiaSnapshot snap, string stage)
                    {
                        _log.Line("deep_draw_colour",
                            $"stage={stage} canon={canon} " +
                            $"label={PointerTag.Short(a.Label)} " +
                            $"element={el.Role}:" +
                            $"{PointerTag.Short(el.Name)} " +
                            $"@{el.CenterX},{el.CenterY}");
                        if (el.HasBounds)
                        {
                            _log.Line("pointer_glide",
                                $"x={el.CenterX} y={el.CenterY} " +
                                $"label={PointerTag.Short(el.Name)}");
                            _arrow?.GlideTo(el.CenterX, el.CenterY,
                                el.Name);
                            Thread.Sleep(280);
                        }
                        if (snap.ById(el.Id) is { } handle &&
                            snap.TryActivate(handle) is { } method)
                        {
                            _log.Line("deep_uia_activate",
                                $"label={handle.Name} method={method}");
                            _arrow?.ClickPulse();
                            return true;
                        }
                        if (!el.HasBounds) return false;
                        NativeInput.ClickAt(el.CenterX, el.CenterY);
                        _arrow?.ClickPulse();
                        return true;
                    }
                    var colourEl = DrawTaskState.FindColorElement(
                        Bb(snapshot), canon, sw, sh);
                    if (colourEl is not null &&
                        ClickSnapshotElement(colourEl, snapshot,
                            "uia_exact"))
                        return new ExecOutcome(true);
                    if (colourEl is null)
                    {
                        var opener = DrawTaskState.FindPaletteOpener(
                            Bb(snapshot), sw, sh);
                        _log.Line("deep_draw_colour",
                            $"stage=palette_closed canon={canon} " +
                            $"label={PointerTag.Short(a.Label)} " +
                            "opener=" + (opener is null ? "none"
                                : $"{opener.Role}:" +
                                  $"{PointerTag.Short(opener.Name)} " +
                                  $"@{opener.CenterX},{opener.CenterY}"));
                        if (opener is not null &&
                            ClickSnapshotElement(opener, snapshot,
                                "palette_open"))
                        {
                            ct.ThrowIfCancellationRequested();
                            Thread.Sleep(500);
                            snapshot = UiaTree.ReadSnapshot(240,
                                forceFresh: true);
                            colourEl = DrawTaskState
                                .FindColorElement(Bb(snapshot),
                                    canon, sw, sh);
                            _log.Line("deep_draw_colour",
                                $"stage=palette_retry canon={canon} " +
                                $"found={colourEl is not null}");
                            if (colourEl is not null &&
                                ClickSnapshotElement(colourEl,
                                    snapshot,
                                    "uia_exact_after_palette"))
                                return new ExecOutcome(true);
                        }
                    }
                }
                // Grounding pipeline (GROUNDING.md): UIA element_id /
                // exact-unique label in the existing snapshot, then OCR
                // exact/unique, then vision coords ONLY after an
                // ElementFromPoint pre-click verify; mismatch aborts
                // (returns false, model re-plans from a fresh frame).
                // Label/id clicks carry unset 0,0 coords (see Gates):
                // those are not vision coordinates. Task.Run keeps the
                // WinRT OCR await off any synchronization context.
                (int X, int Y)? vision =
                    a.X <= 2 && a.Y <= 2 ? null : (a.X, a.Y);
                var ground = Task.Run(() => Grounding.ResolveAsync(
                        _log, _settings.UiaFirst ? snapshot : null,
                        a.Label, a.ElementId, vision,
                        allowOcr: _settings.UiaFirst &&
                            !((state.Blockbench.IsEdit ||
                               state.CapCut.IsEdit) &&
                              BlockbenchTaskState.IsConfirmLabel(a.Label))))
                    .GetAwaiter().GetResult();
                if (!ground.Found)
                {
                    _log.Line("deep_grounding_failed",
                        $"kind={a.Kind} label={PointerTag.Short(a.Label)} " +
                        $"reason={ground.Reason}");
                    return new ExecOutcome(false);
                }
                if (ground.X >= 0 && ground.Y >= 0)
                {
                    _log.Line("pointer_glide",
                        $"x={ground.X} y={ground.Y} " +
                        $"label={PointerTag.Short(ground.MatchedText)}");
                    _arrow?.GlideTo(ground.X, ground.Y, ground.MatchedText);
                    Thread.Sleep(280);
                }
                if (a.Kind == "click" && ground.Element is not null &&
                    snapshot.TryActivate(ground.Element) is { } method)
                {
                    _log.Line("deep_uia_activate",
                        $"label={ground.Element.Name} method={method}");
                    _arrow?.ClickPulse();
                    return new ExecOutcome(true);
                }
                if (ground.X < 0 || ground.Y < 0)
                {
                    _log.Line("deep_grounding_failed",
                        $"kind={a.Kind} reason=no_clickable_bounds " +
                        $"label={PointerTag.Short(ground.MatchedText)}");
                    return new ExecOutcome(false);
                }
                _log.Line("grounding_click",
                    $"source={ground.Source} kind={a.Kind} " +
                    $"label={PointerTag.Short(ground.MatchedText)}");
                NativeInput.ClickAt(ground.X, ground.Y,
                    a.Kind == "right", a.Kind == "double");
                _arrow?.ClickPulse();
                if (a.Kind == "double" &&
                    element?.Role == "DesktopIcon")
                {
                    // Non-app desktop item (folder/file): observe
                    // what actually came to the foreground and log
                    // it, so the next round's history shows e.g.
                    // expected "love", foreground "love" — or the
                    // mismatch — instead of blindly re-doubling.
                    // Non-fatal: a file may open in an app whose
                    // title does not contain the file name.
                    var clock = Stopwatch.StartNew();
                    while (clock.ElapsedMilliseconds < 1200)
                    {
                        ct.ThrowIfCancellationRequested();
                        var title = NativeInput.ForegroundTitle();
                        if (title.Length > 0 && title != titleBefore)
                            break;
                        Thread.Sleep(50);
                    }
                    _log.Line("deep_double_verify",
                        $"expected={PointerTag.Short(element.Name)} " +
                        $"foreground={PointerTag.Short(NativeInput.ForegroundTitle())}");
                }
                return new ExecOutcome(true);
            }
            case "hover":
            case "ctrl_click":
            {
                if (state.Blockbench.IsEdit || state.CapCut.IsEdit ||
                    state.Draw.IsDraw)
                    return new ExecOutcome(false);
                (int X, int Y)? vision =
                    a.X <= 2 && a.Y <= 2 ? null : (a.X, a.Y);
                var spot = Task.Run(() => Grounding.ResolveAsync(
                        _log, _settings.UiaFirst ? snapshot : null,
                        a.Label, a.ElementId, vision,
                        allowOcr: _settings.UiaFirst))
                    .GetAwaiter().GetResult();
                if (!spot.Found || spot.X < 0 || spot.Y < 0)
                    return new ExecOutcome(false);
                _arrow?.GlideTo(spot.X, spot.Y, spot.MatchedText);
                Thread.Sleep(280);
                if (a.Kind.Equals("hover", StringComparison.OrdinalIgnoreCase))
                    NativeInput.HoverSettleAt(spot.X, spot.Y);
                else
                {
                    NativeInput.CtrlClickAt(spot.X, spot.Y);
                    _arrow?.ClickPulse();
                }
                return new ExecOutcome(true);
            }
            case "type":
            {
                var typeKey = FastCommands.Normalize(
                    a.App.Length > 0 ? a.App : a.Label);
                var typeCount = state.TypeCounts.TryGetValue(
                    typeKey, out var tc) ? tc : 0;
                if (typeCount >= 2)
                {
                    _log.Line("deep_type_cap",
                        $"target={PointerTag.Short(typeKey)} count={typeCount}");
                    return new ExecOutcome(false,
                        "Stopped: already typed into " +
                        $"\"{(a.App.Length > 0 ? a.App : a.Label)}\" " +
                        "twice in this task; not typing again. " +
                        "Ask the user how to proceed.");
                }
                state.TypeCounts[typeKey] = typeCount + 1;
                // Guarded typing (TypeFocus), same as type_text: target
                // app window (app= when the model named it), editor
                // click, capsule never receives the text, paste for
                // long/Arabic, Value/Text readback verification.
                // Blockbench rename/size typing REPLACES the field
                // content (ctrl+a first): the model path appended
                // rocket onto rocket in the v30 log.
                var bbReplace = state.Blockbench.IsEdit &&
                    (FastCommands.Normalize(a.Text) ==
                        FastCommands.Normalize(
                            state.Blockbench.TargetName) ||
                     (state.Blockbench.ResizeAsked &&
                      a.Text.Length > 0 &&
                      a.Text.All(c => char.IsDigit(c) ||
                          c is '.' or '-' or ' ')));
                var result = TypeFocus.TypeAsync(_log, _arrow, a.Text,
                        targetHint: a.App, fieldLabel: a.Label,
                        hintRequired: a.App.Length > 0,
                        replace: bbReplace)
                    .GetAwaiter().GetResult();
                _log.Line("deep_type",
                    $"ok={result.Ok} verified={result.Verified} " +
                    $"method={result.Method} target={result.Target}");
                if (result.Ok && result.Verified)
                    state.LastTypeVerified = true;
                return new ExecOutcome(result.Ok);
            }
            case "press":
            {
                // Keys must not land in the capsule input either
                // (Enter would submit a phantom command).
                if (NativeInput.ForegroundInfo() is { IsSelf: true })
                {
                    var guard = TypeFocus.EnsureTargetAsync(_log, _arrow,
                        a.App, hintRequired: a.App.Length > 0)
                        .GetAwaiter().GetResult();
                    if (!guard.Ok)
                    {
                        _log.Line("deep_focus_guard", guard.Error);
                        return new ExecOutcome(false);
                    }
                }
                return new ExecOutcome(NativeInput.Press(a.Keys));
            }
            case "scroll":
            {
                var side = a.Text.Trim().ToLowerInvariant();
                if (side is "left" or "right")
                {
                    var r = NativeInput.ForegroundRect();
                    var px = r.X + r.Width / 2;
                    var py = r.Y + r.Height / 2;
                    if (SnapshotElement(a, snapshot) is
                        { Width: > 0, Height: > 0 } row)
                        (px, py) = (row.X + row.Width / 2, row.Y + row.Height / 2);
                    else if (a.X > 2)
                        (px, py) = (
                            (int)Math.Round(Math.Clamp(a.X, 0, 1000) * (sw - 1) / 1000.0),
                            (int)Math.Round(Math.Clamp(a.Y, 0, 1000) * (sh - 1) / 1000.0));
                    NativeInput.ScrollHorizontalAt(side == "right" ? 3 : -3, px, py);
                    return new ExecOutcome(true);
                }
                var notches = ActionGates.ScrollsDown(a) ? -3 : 3;
                if (SnapshotElement(a, snapshot) is { Width: > 0, Height: > 0 } area)
                    NativeInput.ScrollAt(notches, area.X + area.Width / 2,
                        area.Y + area.Height / 2);
                else if (a.X > 2)
                    NativeInput.ScrollAt(notches,
                        (int)Math.Round(Math.Clamp(a.X, 0, 1000) * (sw - 1) / 1000.0),
                        (int)Math.Round(Math.Clamp(a.Y, 0, 1000) * (sh - 1) / 1000.0));
                else
                    NativeInput.ScrollForeground(notches);
                return new ExecOutcome(true);
            }
            case "open":
            {
                // Full open_app handling (was alias-only, unverified):
                // AppResolver + already-open switch + foreground
                // title verification, one attempt per app per task.
                var name = a.App.Length > 0 ? a.App
                    : a.Label.Length > 0 ? a.Label : a.Text;
                if (DeepOpenPolicy.CleanAppName(name).Length == 0)
                {
                    _log.Line("deep_open", "via=open name=empty");
                    return new ExecOutcome(false);
                }
                return OpenAppVerified(name, state, ct, via: "open");
            }
            case "create_file":
            case "create_folder":
            {
                // Same deterministic GUI workflow as the direct tools:
                // pointer glides, right-click, New > Folder/Text
                // Document, inline rename, verify. IO only as fallback.
                var location = FileOps.NormalizeLocation(a.App);
                if (location.Length == 0) location = "desktop";
                var result = DesktopWorkflows.CreateAsync(
                    new CreateRequest(a.Kind == "create_folder",
                        a.Text, location, a.Note), _log, _arrow)
                    .GetAwaiter().GetResult();
                _log.Line("deep_create", result.StartsWith("done")
                    ? "verified" : "failed");
                return new ExecOutcome(result.StartsWith("done"));
            }
            case "delete_file":
            case "delete_folder":
            {
                // Deterministic GUI delete (icon -> right-click -> حذف),
                // never wandering clicks on task-text labels. Approval
                // already enforced by gates + host policy above.
                var delLocation = FileOps.NormalizeLocation(a.App);
                if (delLocation.Length == 0) delLocation = "desktop";
                var delReq = new DeleteRequest(
                    a.Kind == "delete_folder", a.Text, delLocation);
                // Re-resolve at execute time and require THIS path
                // to be the approved one: approval for file A must
                // never delete file B that resolution now returns.
                var delResolved = DesktopWorkflows.ResolveDelete(
                    delReq, _log);
                if (delResolved.Path is null)
                {
                    _log.Line("deep_delete",
                        $"refused reason={(delResolved.Ambiguous ? "ambiguous" : "not_found")}");
                    return new ExecOutcome(false);
                }
                if (!_settings.AutoMode &&
                    _settings.RequireApprovalForDestructive &&
                    !state.ApprovedDeletePaths.Contains(delResolved.Path))
                {
                    _log.Line("deep_delete",
                        $"refused reason=path_not_approved path={delResolved.Path}");
                    return new ExecOutcome(false,
                        $"Stopped: deleting \"{delResolved.ItemName}\" " +
                        "was not approved; not deleting it.");
                }
                var delResult = DesktopWorkflows.DeleteAsync(
                    delReq, _log, _arrow, delResolved)
                    .GetAwaiter().GetResult();
                _log.Line("deep_delete", delResult.StartsWith("done")
                    ? "verified" : "failed");
                return new ExecOutcome(delResult.StartsWith("done"));
            }
            case "drag":
            {
                // Drawing / sliders: real mouse stroke through points.
                // shape=circle: x,y = centre, x2,y2 = a point on the
                // circumference; code walks the ellipse so the model
                // never has to emit dozens of move steps. Otherwise a
                // straight drag x,y -> x2,y2 (interpolated).
                if (NativeInput.ForegroundInfo() is { IsSelf: true })
                {
                    var guard = TypeFocus.EnsureTargetAsync(_log, _arrow,
                        a.App, hintRequired: a.App.Length > 0)
                        .GetAwaiter().GetResult();
                    if (!guard.Ok)
                    {
                        _log.Line("deep_focus_guard", guard.Error);
                        return new ExecOutcome(false);
                    }
                }
                int Px(int v, int size) =>
                    (int)Math.Round(Math.Clamp(v, 0, 1000) * (size - 1) / 1000.0);
                var points = new List<(int, int)>();
                var dragShape = a.Shape.Trim().ToLowerInvariant();
                if (dragShape is "rectangle" or "square" or "rect" or
                    "triangle")
                {
                    var bx1 = Px(a.X, sw); var by1 = Px(a.Y, sh);
                    var bx2 = Px(a.X2, sw); var by2 = Px(a.Y2, sh);
                    var corners = dragShape == "triangle"
                        ? new[] { ((bx1 + bx2) / 2, Math.Min(by1, by2)),
                                  (Math.Min(bx1, bx2), Math.Max(by1, by2)),
                                  (Math.Max(bx1, bx2), Math.Max(by1, by2)),
                                  ((bx1 + bx2) / 2, Math.Min(by1, by2)) }
                        : new[] { (bx1, by1), (bx2, by1), (bx2, by2),
                                  (bx1, by2), (bx1, by1) };
                    for (var c = 0; c + 1 < corners.Length; c++)
                    {
                        var (sx, sy) = corners[c];
                        var (ex, ey) = corners[c + 1];
                        var seg = Math.Max(4, (int)(Math.Sqrt(
                            (ex - sx) * (ex - sx) +
                            (ey - sy) * (ey - sy)) / 12));
                        for (var i = c == 0 ? 0 : 1; i <= seg; i++)
                            points.Add((sx + (ex - sx) * i / seg,
                                        sy + (ey - sy) * i / seg));
                    }
                }
                else if (dragShape == "circle")
                {
                    var cx = Px(a.X, sw); var cy = Px(a.Y, sh);
                    var rx = Math.Max(8, Math.Abs(Px(a.X2, sw) - cx));
                    var ry = Math.Max(8, Math.Abs(Px(a.Y2, sh) - cy));
                    if (ry <= 8) ry = rx * sh / Math.Max(1, sw);
                    for (var i = 0; i <= 48; i++)
                    {
                        var t = 2 * Math.PI * i / 48;
                        points.Add((cx + (int)(rx * Math.Cos(t)),
                                    cy + (int)(ry * Math.Sin(t))));
                    }
                }
                else
                {
                    var x1 = Px(a.X, sw); var y1 = Px(a.Y, sh);
                    var x2 = Px(a.X2, sw); var y2 = Px(a.Y2, sh);
                    var steps = Math.Max(8,
                        (int)(Math.Sqrt((x2 - x1) * (x2 - x1) +
                                        (y2 - y1) * (y2 - y1)) / 12));
                    for (var i = 0; i <= steps; i++)
                        points.Add((x1 + (x2 - x1) * i / steps,
                                    y1 + (y2 - y1) * i / steps));
                }
                _log.Line("pointer_glide",
                    $"x={points[0].Item1} y={points[0].Item2} " +
                    $"label={PointerTag.Short(a.Label.Length > 0 ? a.Label : "drag")}");
                _arrow?.GlideTo(points[0].Item1, points[0].Item2,
                    a.Label.Length > 0 ? a.Label : "drag");
                Thread.Sleep(280);
                NativeInput.DragPath(points);
                _log.Line("deep_drag",
                    $"shape={(a.Shape.Length > 0 ? a.Shape : "line")} " +
                    $"points={points.Count} " +
                    $"from={points[0].Item1},{points[0].Item2} " +
                    $"to={points[^1].Item1},{points[^1].Item2}");
                return new ExecOutcome(true);
            }
            case "wait":
                Thread.Sleep(800);
                return new ExecOutcome(true);
            default:
                return new ExecOutcome(false);
        }
    }


    // v85 stored part map for recolour edits.
    private static string DrawPlanPath => Path.Combine(
        Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData),
        "AeroPilot", "draw-plan.json");
    private void SaveDrawPlan(string subject,
        IReadOnlyList<PlanPart> plan)
    {
        try
        {
            Directory.CreateDirectory(
                Path.GetDirectoryName(DrawPlanPath)!);
            File.WriteAllText(DrawPlanPath,
                DrawPlanner.SerializeMap(subject, plan));
            _log.Line("deep_draw_plan",
                $"stage=map_saved parts={plan.Count} " +
                $"[{string.Join(",", plan.Select(x => x.Name))}]");
        }
        catch (Exception ex)
        {
            _log.Line("deep_draw_plan",
                $"stage=map_save_failed {ex.GetType().Name}");
        }
    }
    private IReadOnlyList<PlanPart>? LoadDrawPlan()
    {
        try
        {
            return File.Exists(DrawPlanPath)
                ? DrawPlanner.ParseMap(
                    File.ReadAllText(DrawPlanPath)) : null;
        }
        catch { return null; }
    }

    /// <summary>v85: ask the deep model for a parts plan (text
    /// only, JSON) for an unknown drawing subject.</summary>
    private async Task<IReadOnlyList<PlanPart>?> AskDrawPlanAsync(
        string key, string request, CancellationToken ct)
    {
        var payload = new
        {
            contents = new[]
            {
                new { parts = new[]
                    { new { text = DrawPlanner.Prompt(request) } } },
            },
            generationConfig = new
            {
                responseMimeType = "application/json",
                temperature = 0,
            },
        };
        using var req = ModelClient.Request(_settings, key,
            JsonSerializer.Serialize(payload));
        try
        {
            using var cts = CancellationTokenSource
                .CreateLinkedTokenSource(ct);
            cts.CancelAfter(ModelRoundTimeoutMs);
            using var resp = await Http.SendAsync(req, cts.Token);
            var body = await resp.Content
                .ReadAsStringAsync(cts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                _log.Line("deep_draw_plan",
                    $"stage=model_http status={(int)resp.StatusCode}");
                return null;
            }
            using var doc = JsonDocument.Parse(ModelClient.Reply(_settings, body));
            var text = doc.RootElement
                .GetProperty("candidates")[0]
                .GetProperty("content").GetProperty("parts")[0]
                .GetProperty("text").GetString();
            var plan = DrawPlanner.Parse(text);
            _log.Line("deep_draw_plan",
                "stage=model_plan parts=" +
                (plan?.Count.ToString() ?? "invalid") +
                (plan is null ? "" : " [" + string.Join(",",
                    plan.Select(x =>
                        $"{x.Name}:{x.Shape}:{x.Color}")) + "]"));
            return plan;
        }
        catch (OperationCanceledException)
            when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _log.Line("deep_draw_plan",
                $"stage=model_failed {ex.GetType().Name}");
            return null;
        }
    }

    private async Task<ActionBatch?> AskModelAsync(string key, string request,
        List<string> history, IReadOnlyList<UiaElement> elements,
        int sw, int sh, byte[] jpeg, CancellationToken ct,
        string drawNote = "", byte[]? previous = null,
        bool drawHints = true, bool blockbenchHints = true,
        bool extraActions = false)
    {
        var prompt =
            "You control a Windows desktop. Reply with ONE JSON object only, no prose:\n" +
            "{\"actions\":[{\"kind\":\"click|double|right|" +
            (extraActions ? "hover|ctrl_click|" : "") +
            "drag|type|press|scroll|open|create_file|create_folder|delete_file|delete_folder|wait|done|ask\"," +
            "\"x\":0-1000,\"y\":0-1000,\"x2\":0-1000,\"y2\":0-1000,\"shape\":\"\",\"label\":\"\",\"element_id\":0,\"text\":\"\",\"keys\":\"\"," +
            "\"app\":\"\",\"effect\":\"none|destructive|send|delete\",\"note\":\"\"}]," +
            "\"expect\":{\"kind\":\"none|window_title|field_contains|toggle_label|element_present\"," +
            "\"value\":\"\"}}\n" +
            "Return a SHORT SAFE BATCH of 1-4 steps that belong together " +
            "(hard max 5; done/ask must be ALONE in its batch). " +
            "To create a file/folder use ONE create_file/create_folder action " +
            "(text=name with extension if it matters, app=desktop|documents|" +
            "downloads|home, note=optional file content): it runs the visible " +
            "context-menu workflow with the pointer. NEVER right-click through " +
            "menus yourself to create, and never web-search for it. " +
            "(e.g. click the search box, type the query, press enter). " +
            "Prefer label/element_id from the UIA list over coordinates. " +
            "Coordinate clicks are verified against the element actually " +
            "at the point: if you give a label, the point must be on that " +
            "label or the click is aborted. " +
            "Entries with role DesktopIcon are desktop icons with exact " +
            "names and coordinates: use their element_id/label for " +
            "desktop files/folders instead of guessing icon positions " +
            "from the screenshot. " +
            "OPENING APPS: use ONE open action (app=<app name>, expect " +
            "window_title=<app name>) to launch or switch to any app " +
            "(Blockbench, Word, Chrome, ...). NEVER click or " +
            "double-click a desktop app icon to launch it when open " +
            "is available — icon coordinates can land on a neighbouring " +
            "folder. double is only for files/folders/items inside a " +
            "window. After open, the foreground window title is " +
            "verified in code; if it does not match, the task stops " +
            "and reports instead of repeating the launch, so never " +
            "propose the same open/double twice. " +
            "Coordinates are 0-1000 relative to the screenshot. " +
            "SCROLL: set text to up, down, left or right, and point at " +
            "the area to scroll with element_id or x,y. " +
            (extraActions
                ? "hover opens hover menus and shows tooltips (hover an " +
                  "unnamed icon to learn what it is). ctrl_click adds to a " +
                  "selection. Numbered boxes on the screenshot are " +
                  "element_id values from the UIA list: click by number " +
                  "instead of guessing x,y. Numbers are only valid for " +
                  "this screenshot. An element with an empty name is an " +
                  "icon button: identify it from the picture at its number. "
                : "") +
            (previous is null ? ""
                : "You get two images: BEFORE your last actions and NOW. " +
                  "Compare them to see whether the step worked; act only " +
                  "on NOW. ") +
            "State in expect what must be true afterwards (window title words, " +
            "field text, toggle label like مشترك/Subscribed). " +
            "Do exactly what the user asked, nothing extra. " +
            "CAPABILITY: you CAN design, create and edit inside apps — " +
            "Blockbench models/textures/animations, drawing and photo " +
            "editors, documents, spreadsheets, presentations, code — by " +
            "driving the app step by step with click/type/press batches " +
            "(add/resize/paint elements, set fields, use menus and " +
            "shortcuts). NEVER reply done/ask claiming you cannot " +
            "design, draw, model or create; that is false. Break the " +
            "design into small visible steps and execute them. " +
            (drawNote.Length > 0 ? drawNote + " " : "") +
            (drawHints
                ? "DRAWING: use kind=drag, part by part in the order the " +
            "state line gives (house = body, roof, door). For EACH " +
            "part batch [click that part's colour, drag] together " +
            "(no colour click when the part has none); label each " +
            "drag with its part name. shape=\"circle\": x,y = centre, " +
            "x2,y2 = circumference point; shape=\"rectangle\" or " +
            "\"triangle\": x,y -> x2,y2 bounding-box corners; " +
            "shape=\"line\": straight x,y -> x2,y2. Never click " +
            "tool/view/toggle buttons between colour and drag. " +
            "Reply done ONLY after EVERY part is drawn. "
                : "drag moves from x,y to x2,y2 (sliders, selection, moving items). ") +
            (blockbenchHints
                ? "BLOCKBENCH rename/resize: click the cube in the " +
            "outliner, double-click it (or press f2), type the name " +
            "with label=\"name\", press enter; set each Size X/Y/Z " +
            "field by clicking it and typing with label=\"size\". " +
            "Click Confirm ONLY when an exact Confirm button is in " +
            "the UIA list; never type name/numbers into the canvas. "
                : "") +
            "EXECUTE DIRECTLY: no narration, no plan text, no asking " +
            "confirmation for ordinary steps — one approval already " +
            "covers this whole task. Reply JSON only. " +
            "TYPE ACTIONS: text goes into the TARGET app's editor " +
            "(set app= to that app and label= to its field when known, " +
            "expect field_contains with the typed text). Typing never " +
            "goes into the AeroPilot capsule; never type narration, " +
            "status or commands into any field — only the exact " +
            "content the user asked to write. Type the requested text ONCE, " +
            "then done ALONE next batch — never retype it. " +
            "REPEATS: history lists forbidden signatures and what " +
            "changed/unchanged; never re-propose a forbidden action — " +
            "use a different element, its keyboard shortcut, or ask. " +
            "You have full desktop access (apps, windows, files below). " +
            "NEVER open a browser or web-search unless the user explicitly " +
            "asked to search the web/a site. For close-without-save: press " +
            "alt+f4, then click the Don't Save / عدم الحفظ button by label. " +
            "Never delete or send unless the user explicitly asked. " +
            "To delete a file/folder use ONE delete_file/delete_folder action " +
            "(text=name, app=desktop|documents|downloads|home, effect=delete): " +
            "it runs the visible icon right-click workflow. Never click task " +
            "text or guess coordinates to delete. " +
            SearchResultPolicy.PromptNote(request) +
            Compound.SubgoalPrompt(Compound.SplitClauses(request)) + " " +
            "When the goal is achieved reply one action kind=done with expect set.\n" +
            $"User request: {request}\nHistory: {string.Join(" ", history)}\n" +
            $"Open windows: {string.Join(" | ", NativeInput.ListWindows().Take(30))}\n" +
            $"UIA elements:\n{UiaTree.Format(elements, sw, sh)}";

        Journal.Event("MODEL_PROMPT", prompt);
        // mediaResolution HIGH: without it Gemini may downscale the
        // frame internally, undoing the native-resolution capture.
        // Older vision models reject the field with 400, so retry once
        // without it rather than failing the task.
        string body = "";
        var timeoutRetried = false;
        var rateLimitRetried = false;
        var serverRetried = false;
        for (var attempt = 0; ; attempt++)
        {
            var payload = new
            {
                contents = new[]
                {
                    new
                    {
                        parts = ModelParts(prompt, previous, jpeg)
                    }
                },
                generationConfig = attempt == 0
                    ? (object)new
                    {
                        responseMimeType = "application/json", temperature = 0,
                        mediaResolution = "MEDIA_RESOLUTION_HIGH",
                    }
                    : new { responseMimeType = "application/json", temperature = 0 },
            };

            using var req = ModelClient.Request(_settings, key,
                JsonSerializer.Serialize(payload));

            HttpResponseMessage resp;
            try
            {
                // Per-round 15 s budget, retry once on timeout: a slow
                // round must not stop the whole task (the old flat
                // 25 s timeout did, silently).
                using var roundCts =
                    CancellationTokenSource.CreateLinkedTokenSource(ct);
                roundCts.CancelAfter(ModelRoundTimeoutMs);
                resp = await Http.SendAsync(req, roundCts.Token);
                body = await resp.Content.ReadAsStringAsync(roundCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                _log.Line("deep_model_timeout",
                    $"attempt={attempt} timeout_ms={ModelRoundTimeoutMs} " +
                    $"retry={!timeoutRetried}");
                if (timeoutRetried)
                    return Fail("model_timeout",
                        $"no reply in {ModelRoundTimeoutMs}ms twice");
                timeoutRetried = true;
                continue;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            { return Fail("http", ex.GetType().Name + ": " + ex.Message); }
            using (resp)
            {
                if (resp.IsSuccessStatusCode) break;
                _log.Line("deep_model_http", $"status={(int)resp.StatusCode}");
                if ((int)resp.StatusCode == 429 && !rateLimitRetried &&
                    RateLimitRetry.ParseDelayMs(body) is { } waitMs)
                {
                    // Free tier 15/min: wait the server's own delay
                    // ONCE (capped 45s) instead of failing the task
                    // and every command after it.
                    rateLimitRetried = true;
                    // A silent 45s wait looks like a freeze: say so.
                    if (waitMs > 5000)
                        return Fail("rate_limit",
                            $"Gemini quota reached; try again in {waitMs / 1000} seconds");
                    _log.Line("deep_model_429",
                        $"wait_ms={waitMs} retry=True");
                    await Task.Delay(waitMs, ct);
                    attempt--; // same attempt: keep mediaResolution
                    continue;
                }
                if ((int)resp.StatusCode is 502 or 503 &&
                    !serverRetried)
                {
                    // v62: transient 503 (high demand) killed the
                    // Excel task; retry once after a short wait.
                    serverRetried = true;
                    _log.Line("deep_model_503",
                        $"status={(int)resp.StatusCode} retry=True");
                    await Task.Delay(2000, ct);
                    attempt--;
                    continue;
                }
                if (attempt == 0 && (int)resp.StatusCode == 400 &&
                    body.Contains("mediaResolution", StringComparison.OrdinalIgnoreCase))
                {
                    _log.Line("deep_model_retry", "without mediaResolution");
                    continue;
                }
                return Fail("http_status", $"{(int)resp.StatusCode} {body}");
            }
        }
        string text;
        try
        {
            using var doc = JsonDocument.Parse(ModelClient.Reply(_settings, body));
            var root = doc.RootElement;
            if (root.TryGetProperty("promptFeedback", out var fb) &&
                fb.TryGetProperty("blockReason", out var block))
                return Fail("blocked", block.GetString() ?? "prompt blocked");
            if (!root.TryGetProperty("candidates", out var candidates) ||
                candidates.GetArrayLength() == 0)
                return Fail("no_candidates", body);
            var candidate = candidates[0];
            var finish = candidate.TryGetProperty("finishReason", out var fr)
                ? fr.GetString() ?? "" : "";
            if (!candidate.TryGetProperty("content", out var content) ||
                !content.TryGetProperty("parts", out var parts) ||
                parts.GetArrayLength() == 0)
                return Fail("no_parts", "finishReason=" + finish + " " + body);
            text = string.Join("", parts.EnumerateArray()
                .Where(part => part.TryGetProperty("text", out _))
                .Select(part => part.GetProperty("text").GetString() ?? ""));
            if (text.Trim().Length == 0)
                return Fail("empty_text", "finishReason=" + finish);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { return Fail("response_parse", ex.GetType().Name + ": " + ex.Message); }
        Journal.Event("MODEL_REPLY", text);
        var parsed = ParseBatch(text);
        return parsed ?? Fail("batch_parse",
            $"chars={text.Length} head={text[..Math.Min(120, text.Length)]}");
    }

    private static object[] ModelParts(string prompt, byte[]? before,
        byte[] now)
    {
        static object Image(byte[] data) => new
        {
            inlineData = new
            { mimeType = "image/jpeg", data = Convert.ToBase64String(data) }
        };
        return before is null
            ? new[] { new { text = prompt }, Image(now) }
            : new[]
            {
                new { text = prompt }, new { text = "BEFORE:" }, Image(before),
                new { text = "NOW:" }, Image(now),
            };
    }

    internal static ActionBatch? ParseBatch(string json) =>
        BatchParser.Parse(json);

}
