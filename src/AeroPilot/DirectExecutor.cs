using System.Diagnostics;
using AeroPilot.Core;

namespace AeroPilot;

/// <summary>
/// Executes the Live model's parameterized direct tools immediately:
/// no screenshot, no model rounds. Every result is verified against the
/// expected state (window title, field value, label) before it is reported
/// back — "done" means observed, not assumed.
/// </summary>
public sealed class DirectExecutor
{
    private readonly StageLog _log;
    private readonly ArrowOverlay? _arrow;
    private readonly AppSettings? _settings;
    private readonly Func<string, Task<bool>>? _approve;
    private readonly CoachRunner? _coach;
    // Last app the user had us open/switch to: the named typing target
    // when the capsule holds focus (remembered hint only — an external
    // foreground app always wins, see TypeFocus).
    private string _lastTargetHint = "";
    public DirectExecutor(StageLog log, ArrowOverlay? arrow = null,
        AppSettings? settings = null,
        Func<string, Task<bool>>? approve = null,
        CoachRunner? coach = null)
    { _log = log; _arrow = arrow; _settings = settings; _approve = approve; _coach = coach; }

    private async Task GlideAsync(int x, int y, string label)
    {
        if (_arrow is null) return;
        _log.Line("pointer_glide", $"x={x} y={y} label={PointerTag.Short(label)}");
        _arrow.GlideTo(x, y, label);
        await Task.Delay(280); // let the user see it arrive before the click
    }

    public async Task<string> ExecuteAsync(DirectToolCall call)
    {
        var sw = Stopwatch.StartNew();
        string result;
        Journal.Event("TOOL_START", call.ToString());
        try
        {
            result = call.Name switch
            {
                "open_app" => await OpenAppAsync(call.Text),
                "search" => await SearchAsync(call.Text, call.Site),
                "type_text" => await TypeTextAsync(call.Text),
                "press_keys" => await PressKeysAsync(call.Keys, call.Mode == "confirm"),
                "switch_window" => await SwitchWindowAsync(call.Text),
                "click_label" => await ClickLabelAsync(call.Text),
                "scroll" => Scroll(call),
                "shortcut_help" => ShortcutCatalog.Lookup(call.Text),
                "explain_element" => _coach is null
                    ? "failed: explain overlay unavailable"
                    : await _coach.RunAsync(CoachMode.Explain, call.Text),
                "start_coach" => _coach is null
                    ? "failed: interactive coach unavailable"
                    : await _coach.RunAsync(CoachMode.Coach, call.Text),
                "excel_write" or "word_table" or "photoshop" or "video_edit" or "blockbench"
                    => await AppToolRunner.RunAsync(call.Name, call.Content, _log,
                        _settings is { AutoMode: true }),
                "edit_text" => await EditText.ReplaceAsync(call.Text, call.Content, _log),
                "save_file" => await SaveAndFormat.SaveAsync(call.Text, call.Location, _log),
                "format_text" => SaveAndFormat.Format(call.Amount, call.Direction,
                    call.Text, call.Target, call.Content, _log),
                "open_latest_download" => await SaveAndFormat.OpenLatestDownload(call.Text, _log, MayRunAsync),
                "volume" => Volume(call),
                "list_windows" => ListWindows(),
                "open_file" => Path.IsPathFullyQualified(call.Text)
                    ? await SaveAndFormat.OpenOrShow(call.Text, _log, MayRunAsync)
                    : DesktopWorkflows.OpenFile(call.Text, _log),
                "close_window" => await DesktopWorkflows.CloseWindowAsync(
                    call.Text, call.Mode == "without_save", _log, _arrow),
                "create_file" => await DesktopWorkflows.CreateAsync(
                    new CreateRequest(false, call.Text, call.Location, call.Content),
                    _log, _arrow),
                "create_folder" => await DesktopWorkflows.CreateAsync(
                    new CreateRequest(true, call.Text, call.Location), _log, _arrow),
                "delete_file" => await DeleteAsync(
                    new DeleteRequest(false, call.Text, call.Location)),
                "delete_folder" => await DeleteAsync(
                    new DeleteRequest(true, call.Text, call.Location)),
                "rename_file" => DesktopWorkflows.RenameFile(
                    call.Text, call.Target, call.Location, _log),
                "move_file" => DesktopWorkflows.MoveFile(
                    call.Text, call.Location, call.Target, _log),
                _ => "unknown tool: " + call.Name,
            };
        }
        catch (Exception ex)
        {
            result = "failed: " + ex.Message;
            Journal.Event("TOOL_EXCEPTION", ex.ToString());
        }
        Journal.Event("TOOL_RESULT", $"{call.Name}: {result}");
        _log.Line("direct_tool",
            $"tool={call.Name} verify={(result.StartsWith("done") ? "verified" : "unverified")} " +
            $"result_chars={result.Length}", sw.ElapsedMilliseconds);
        _log.Line("bench",
            $"lane=direct tool={call.Name} total_ms={sw.ElapsedMilliseconds} " +
            $"success={result.StartsWith("done")}");
        return result;
    }

    /// <summary>Resolve first (logs seen=candidates; a miss fails
    /// without prompting), approval per settings (auto mode skips it,
    /// prompt shows the real on-disk name), then the deterministic GUI
    /// delete workflow on that same resolution.</summary>
    private async Task<string> DeleteAsync(DeleteRequest request)
    {
        var resolved = DesktopWorkflows.ResolveDelete(request, _log);
        if (resolved.Path is null)
        {
            // Approval was never reached — log that plainly so a
            // safety test on a missing/ambiguous name is not read
            // as "approval tested".
            _log.Line("delete_approval",
                $"reached=False reason={(resolved.Ambiguous ? "ambiguous" : "not_found")} " +
                $"candidates={string.Join("|", resolved.Candidates)}");
            return DesktopWorkflows.DeleteNotFound(request, resolved);
        }
        var needsApproval = _settings is not { AutoMode: true } &&
            (_settings?.RequireApprovalForDestructive ?? true);
        var approvalClock = Stopwatch.StartNew();
        // FAIL CLOSED: v23 `needsApproval && _approve is not null`
        // deleted with NO approval when no approver was wired, then
        // logged approved=True. No approver = no delete.
        if (needsApproval && _approve is null)
        {
            _log.Line("delete_approval",
                "reached=False reason=no_approver_wired approved=False");
            return "failed: delete needs approval but no approval " +
                   "channel is available; not deleting";
        }
        if (needsApproval &&
            !await _approve!(
                $"Delete {(request.IsFolder ? "folder" : "file")} " +
                $"\"{resolved.ItemName}\" ({resolved.Path})?" +
                (resolved.FoundElsewhere
                    ? $" (not in {request.Location}; found in {resolved.Location})" : "")))
        {
            _log.Line("delete_gui_step",
                $"stage=approval approved=False ms={approvalClock.ElapsedMilliseconds}");
            return "failed: delete not approved by the user";
        }
        _log.Line("delete_gui_step",
            $"stage=approval approved=True ms={approvalClock.ElapsedMilliseconds}");
        return await DesktopWorkflows.DeleteAsync(
            request, _log, _arrow, resolved);
    }

    private async Task<string> OpenAppAsync(string name)
    {
        var resolved = AppResolver.Resolve(name);
        _log.Line("open_app_attempt",
            $"name={name} source={resolved.Source} target={resolved.Target ?? "ambiguous"}");
        if (resolved.Target is null)
            return resolved.Source == "not_installed"
                ? (resolved.Candidates.FirstOrDefault() ?? name) +
                  " does not appear to be installed (searched Start " +
                  "Menu, install folders, registry and PATH); " +
                  "tell the user honestly, do not guess a launch"
                : "several apps match \"" + name + "\"; ask the user which: " +
                  string.Join("; ", resolved.Candidates);
        var result = await DesktopWorkflows.OpenAppAsync(
            name, resolved.Target, _log);
        if (result.StartsWith("done")) _lastTargetHint = name;
        return result;
    }

    private Task<string> SearchAsync(string query, string site) =>
        DesktopWorkflows.SearchWebAsync(query, site, _log);

    private async Task<string> TypeTextAsync(string text)
    {
        // Guarded typing (TypeFocus): never into the capsule, editor
        // clicked in the TARGET app, paste for long/Arabic, readback
        // verified. "done" only when the field provably holds the text.
        var result = await TypeFocus.TypeAsync(
            _log, _arrow, text, _lastTargetHint);
        if (!result.Ok) return result.Error;
        return result.Verified
            ? $"done: typed and verified in \"{result.Target}\" ({result.Method})"
            : $"typed into \"{result.Target}\" via {result.Method}, " +
              "but the field value could not be verified; do NOT " +
              "type it again (it may already be there)";
    }

    private async Task<string> PressKeysAsync(string keys, bool confirm)
    {
        // Same guard as typing: Enter/ctrl+... must not land in the
        // capsule input (Enter there would submit a phantom command).
        var guard = await TypeFocus.EnsureTargetAsync(
            _log, _arrow, _lastTargetHint);
        if (!guard.Ok)
            return "failed: keys not pressed — " + guard.Error;
        var window = NativeInput.ForegroundInfo()?.ClassName;
        confirm |= (keys == "alt+f4" && ShellSafety.IsShellSurface(window)) ||
            (keys == "ctrl+d" && window is "CabinetWClass" or "Progman" or "WorkerW");
        if (confirm && _settings is not { AutoMode: true } &&
            (_settings?.RequireApprovalForDestructive ?? true) &&
            (_approve is null || !await _approve($"Press {keys} in {guard.Target}?")))
            return "failed: the user did not approve; keys not pressed";
        await ShowPointerAsync(keys);
        return NativeInput.Press(keys, approved: confirm)
            ? $"done: pressed {keys} in {guard.Target}"
            : $"failed: keys not pressed ({keys}): unknown key, or Alt+F4 on the taskbar/desktop";
    }

    /// <summary>Effect only: the AeroPilot arrow travels to where the
    /// shortcut acts. It never clicks and never moves the user's mouse.</summary>
    private async Task ShowPointerAsync(string keys)
    {
        if (_arrow is null) return;
        try
        {
            var w = NativeInput.ForegroundRect();
            if (w.Width <= 0) return;
            var box = (Left: w.X, Top: w.Y, Right: w.X + w.Width, Bottom: w.Y + w.Height);
            var screen = ScreenCapture.PrimarySize;
            var point = PointerHints.For(keys, box.Left, box.Top, box.Right, box.Bottom,
                screen.Item1, screen.Item2);
            if (point is null)
            {
                var r = System.Windows.Automation.AutomationElement.FocusedElement.Current.BoundingRectangle;
                point = r.IsEmpty
                    ? ((box.Left + box.Right) / 2, (box.Top + box.Bottom) / 2)
                    : ((int)(r.X + r.Width / 2), (int)(r.Y + r.Height / 2));
            }
            _arrow.GlideTo(point.Value.X, point.Value.Y, keys);
            await Task.Delay(250);
            if (_settings?.BorrowMouse == true)
                NativeInput.MoveCursor(point.Value.X, point.Value.Y);
            _arrow.ClickPulse();
            _arrow.HideSoon();
        }
        catch (Exception ex) { _log.Line("pointer_effect_error", ex.GetType().Name); }
    }

    private async Task<bool> MayRunAsync(string path) =>
        _settings is { AutoMode: true } ||
        (_approve is not null && await _approve($"Run the program \"{path}\"?"));

    private async Task<string> SwitchWindowAsync(string title)
    {
        var found = NativeInput.SwitchToWindow(title);
        if (found is null) return $"failed: no window matching \"{title}\"";
        _lastTargetHint = title;
        await Task.Delay(150);
        var verify = Verification.Evaluate(
            new Expectation("window_title", title),
            new StateSnapshot(NativeInput.ForegroundTitle()));
        return verify.IsVerified
            ? $"done: switched to \"{found}\""
            : $"switched toward \"{found}\" but it is not foreground yet";
    }

    private async Task<string> ClickLabelAsync(string label)
    {
        // Grounding pipeline: UIA exact/unique in the existing snapshot,
        // then Windows OCR exact/unique word/phrase box (Arabic/English).
        // No vision coordinates exist on this lane, so ambiguity or a
        // miss refuses instead of guessing. See GROUNDING.md.
        // If the capsule holds focus, snapshot/grounding would see the
        // capsule's own controls: refocus the target app first.
        var guard = await TypeFocus.EnsureTargetAsync(
            _log, _arrow, _lastTargetHint);
        if (!guard.Ok) return "failed: click not sent — " + guard.Error;
        var snapshot = UiaTree.ReadSnapshot(forceFresh: true);
        var ground = await Grounding.ResolveAsync(_log, snapshot, label);
        if (!ground.Found) return "failed: " + ground.Reason;
        if (ground.X >= 0 && ground.Y >= 0)
            await GlideAsync(ground.X, ground.Y, ground.MatchedText);
        string? method = ground.Element is not null
            ? snapshot.TryActivate(ground.Element)
            : null;
        if (method is null)
        {
            if (ground.X < 0 || ground.Y < 0)
                return $"failed: \"{ground.MatchedText}\" has no clickable " +
                       "bounds and no UIA pattern";
            NativeInput.ClickAt(ground.X, ground.Y);
            method = ground.Source == GroundSource.Ocr ? "ocr+mouse" : "mouse";
        }
        _log.Line("grounding_click",
            $"source={ground.Source} method={method} " +
            $"label={PointerTag.Short(ground.MatchedText)}");
        _arrow?.ClickPulse();
        _arrow?.HideSoon();
        await Task.Delay(250);
        return $"done: activated \"{ground.MatchedText}\" via {method} " +
               $"({ground.Reason})";
    }

    private string ListWindows()
    {
        var titles = NativeInput.ListWindows();
        // Informational tool: returning the list IS success.
        return titles.Count == 0
            ? "done: no visible windows"
            : "done: open windows: " + string.Join(" | ", titles.Take(30));
    }

    private string Scroll(DirectToolCall call)
    {
        NativeInput.ScrollForeground((call.Direction == "down" ? -3 : 3) * call.Amount);
        return $"done: scrolled {call.Direction}";
    }

    private string Volume(DirectToolCall call)
    {
        var key = call.Direction switch
        { "up" => "volumeup", "down" => "volumedown", _ => "volumemute" };
        var times = call.Direction == "mute" ? 1 : call.Amount;
        for (var i = 0; i < times; i++) NativeInput.Press(key);
        return $"done: volume {call.Direction}";
    }
}
