using System.Windows.Automation;
using AeroPilot.Core;

namespace AeroPilot;

/// <summary>Outcome of one guarded typing attempt. Ok=false means nothing
/// was typed (focus could not be proven external); Verified=false means
/// text was sent but no Value/Text readback contained it.</summary>
public sealed record TypeFocusResult(bool Ok, bool Verified, string Method,
    string Target, string Focused, string Error);

/// <summary>Outcome of the focus guard alone (press/click lanes).</summary>
public sealed record FocusGuardResult(bool Ok, string Target,
    string Focused, string Error);

/// <summary>
/// THE type-focus guard, shared by DirectExecutor.type_text and the deep
/// agent's type action. Root cause it fixes: clicking the capsule input
/// activates AeroPilot, Enter submits the command, and focus stays in the
/// capsule — so unverified SendInput typed the "Notepad" text into the
/// capsule itself. Rules, enforced in code, not in the prompt:
///  1. The foreground window must not be AeroPilot's own process. If it
///     is, activate the named app window (when known) or the last
///     non-AeroPilot window the capsule watchdog noted.
///  2. Click the target's editor element (UIA Edit/Document) with the
///     pointer glide when focus is not already in an editor there.
///  3. Verify AutomationElement.FocusedElement belongs to the target
///     process and is not the capsule input; refocus ONCE, then abort
///     with a clear error — never type blind into AeroPilot.
///  4. Long/Arabic text goes via clipboard paste (clipboard text saved
///     and restored), short text via SendInput keys.
///  5. Read back via ValuePattern/TextPattern and verify the field
///     actually contains the typed text (normalized). One retry with
///     the other method when the readback is provably unchanged.
/// Every attempt logs: type_focus target= focused= method=paste|keys
/// verified=.
/// </summary>
public static class TypeFocus
{
    private sealed record FocusState(NativeInput.WindowInfo Target,
        string Focused, AutomationElement? Editor, bool IsPassword);

    private static string Tag(string? s) =>
        PointerTag.Short(s).Replace(' ', '_');

    private static bool IsArabic(string text) => text.Any(ch =>
        ch is >= '؀' and <= 'ۿ' or >= 'ݐ' and <= 'ݿ' or
              >= 'ࢠ' and <= 'ࣿ' or >= 'ﭐ' and <= '﷿' or
              >= 'ﹰ' and <= '﻿');

    /// <summary>Focus guard without typing (press_keys / click_label):
    /// proves the foreground/focused element is not AeroPilot, refocusing
    /// the last external window once if it is.</summary>
    public static async Task<FocusGuardResult> EnsureTargetAsync(
        StageLog log, ArrowOverlay? arrow, string? targetHint = null,
        bool hintRequired = false)
    {
        var (state, error) = await EnsureAsync(log, arrow, targetHint,
            fieldLabel: null, hintRequired, clickEditor: false);
        return state is null
            ? new FocusGuardResult(false, "", "", error)
            : new FocusGuardResult(true,
                $"{Tag(state.Target.Title)}:pid{state.Target.ProcessId}",
                state.Focused, "");
    }

    public static async Task<TypeFocusResult> TypeAsync(
        StageLog log, ArrowOverlay? arrow, string text,
        string? targetHint = null, string? fieldLabel = null,
        bool hintRequired = false, bool replace = false)
    {
        // The model read the capsule's own status off the screen and typed
        // it into a document.
        if (text.Trim() == "راني نخدم")
            return new TypeFocusResult(false, false, "none", targetHint ?? "", "",
                "failed: that is AeroPilot's status text, not user content");
        var (state, error) = await EnsureAsync(log, arrow, targetHint,
            fieldLabel, hintRequired, clickEditor: true);
        if (state is null)
        {
            log.Line("type_focus",
                $"target={Tag(targetHint ?? "none")} focused=capsule_or_none " +
                $"method=none verified=False error={Tag(error)}");
            return new TypeFocusResult(false, false, "none",
                targetHint ?? "", "", error);
        }

        var targetTag =
            $"{Tag(state.Target.Title)}:pid{state.Target.ProcessId}";
        Journal.Event("TYPE_REQUEST", $"window={state.Target.Title} " +
            $"field={fieldLabel} replace={replace} text=" +
            (state.IsPassword ? "<password>" : text));
        Journal.Hide = state.IsPassword;
        var before = state.IsPassword ? null : ReadBack(state);
        var method = text.Length > 24 || IsArabic(text) ||
                     text.Contains('\n') || text.Contains('\t')
            ? "paste" : "keys";
        string? savedClipboard = null;
        var hadClipboardText = false;
        var clipboardTouched = false;
        var verified = false;
        var retried = "";
        try
        {
            // Paste would destroy a non-text clipboard (image/files) we
            // cannot restore: fall back to keys for that attempt.
            if (method == "paste" && ClipboardHasNonTextOnly())
                method = "keys";
            if (replace)
            {
                // Rename/size fields already contain text: without
                // select-all the new value APPENDS (v30 log:
                // rocket -> rocketrocket). Ctrl+A, then Delete so
                // a failed selection still cannot silently append
                // onto a full field, then type into the empty field.
                NativeInput.Press("ctrl+a");
                await Task.Delay(80);
                NativeInput.Press("delete");
                await Task.Delay(50);
            }
            await SendAsync(method, text,
                () => (savedClipboard, hadClipboardText, clipboardTouched) =
                    SaveAndSetClipboard(text));
            await Task.Delay(200);
            verified = ContainsTyped(ReadBack(state), text);
            if (!verified && !state.IsPassword)
            {
                // Give slow apps one more read before deciding the send
                // provably did nothing (readback identical to before).
                await Task.Delay(250);
                var after = ReadBack(state);
                verified = ContainsTyped(after, text);
                if (!verified && after is not null && before is not null &&
                    after == before)
                {
                    var other = method == "paste" ? "keys" : "paste";
                    if (other == "keys" || !ClipboardHasNonTextOnly())
                    {
                        retried = other;
                        await SendAsync(other, text,
                            () => (savedClipboard, hadClipboardText,
                                clipboardTouched) = SaveAndSetClipboard(text));
                        method = other;
                        await Task.Delay(200);
                        verified = ContainsTyped(ReadBack(state), text);
                    }
                }
            }
        }
        finally
        {
            Journal.Hide = false;
            if (!state.IsPassword)
                Journal.Event("TYPE_READBACK",
                    $"verified={verified} field_now={ReadBack(state)}");
            if (clipboardTouched)
            {
                await Task.Delay(150); // let the target finish pasting
                RestoreClipboard(savedClipboard, hadClipboardText);
            }
        }
        var focused = DescribeFocused();
        log.Line("type_focus",
            $"target={targetTag} focused={Tag(focused)} method={method} " +
            $"verified={verified} replace={replace}" +
            (retried.Length > 0 ? $" retry={retried}" : "") +
            $" chars={text.Length}");
        arrow?.HideSoon();
        return new TypeFocusResult(true, verified, method,
            state.Target.Title, focused, "");
    }

    private static async Task SendAsync(string method, string text,
        Action prepareClipboard)
    {
        if (method == "paste")
        {
            prepareClipboard();
            await Task.Delay(60);
            NativeInput.Press("ctrl+v");
        }
        else NativeInput.TypeText(text);
    }

    // ---- focus establishment -------------------------------------------

    private static async Task<(FocusState? State, string Error)> EnsureAsync(
        StageLog log, ArrowOverlay? arrow, string? targetHint,
        string? fieldLabel, bool hintRequired, bool clickEditor)
    {
        NativeInput.NoteForeground();
        var hint = (targetHint ?? "").Trim();
        // Location words are not app names (deep type app=desktop etc.).
        if (hint.ToLowerInvariant() is "desktop" or "documents" or
            "downloads" or "home") hint = "";

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var fg = NativeInput.ForegroundInfo();
            NativeInput.WindowInfo? target;
            if (hint.Length > 0 && FindNamed(hint) is { } named)
            {
                // A remembered hint never yanks focus away from an
                // external app the user is already in; an explicit
                // named target (deep action app=) always wins.
                target = !hintRequired && fg is { IsSelf: false }
                    ? fg : named;
            }
            else if (hint.Length > 0 && hintRequired)
                return (null,
                    $"failed: no open window for \"{hint}\" to type into; " +
                    "open/switch to that app first, nothing was typed");
            else
                target = fg is { IsSelf: false }
                    ? fg
                    : NativeInput.LastExternalWindow() ??
                      NativeInput.ListWindowInfos().FirstOrDefault(w =>
                          w.ClassName is not ("Progman" or "WorkerW"));
            if (target is null)
                return (null,
                    "failed: no target app window to type into (only " +
                    "AeroPilot is foreground); open the app first, " +
                    "nothing was typed");

            if (fg is null || fg.Handle != target.Handle)
            {
                log.Line("type_focus_refocus",
                    $"attempt={attempt} from={Tag(fg?.Title ?? "none")} " +
                    $"to={Tag(target.Title)}:pid{target.ProcessId}");
                NativeInput.ActivateWindow(target.Handle);
                await Task.Delay(180);
                fg = NativeInput.ForegroundInfo();
            }
            if (fg is null || fg.IsSelf ||
                fg.ProcessId != target.ProcessId)
            {
                if (attempt == 0) continue; // refocus once, then abort
                return (null,
                    "failed: typing aborted — focus stayed in the " +
                    $"AeroPilot capsule, not in \"{target.Title}\"; " +
                    "click the target app and retry, nothing was typed");
            }
            NativeInput.NoteForeground();

            var editor = clickEditor
                ? await ClickEditorAsync(log, arrow, target, fieldLabel)
                : FindEditor(target, fieldLabel);
            var focused = FocusedElement();
            var focusedPid = PidOf(focused);
            if (focusedPid == Environment.ProcessId ||
                (focusedPid != 0 && focusedPid != target.ProcessId))
            {
                if (attempt == 0) continue; // refocus once, then abort
                return (null,
                    "failed: typing aborted — the focused element is " +
                    (focusedPid == Environment.ProcessId
                        ? "the AeroPilot capsule input"
                        : $"in another process (pid{focusedPid})") +
                    $", not in \"{target.Title}\"; click the target " +
                    "app's editor and retry, nothing was typed");
            }
            var isPassword = false;
            try { isPassword = focused?.Current.IsPassword ?? false; }
            catch { /* stale element */ }
            return (new FocusState(target, Describe(focused), editor,
                isPassword), "");
        }
        return (null, "failed: typing aborted — focus could not be " +
                      "verified outside AeroPilot, nothing was typed");
    }

    private static NativeInput.WindowInfo? FindNamed(string hint) =>
        NativeInput.ListWindowInfos().FirstOrDefault(w =>
            AppTitleMatch.Matches(w.Title, hint, hint) ||
            w.Title.Contains(hint, StringComparison.OrdinalIgnoreCase) ||
            (w.ProcessName.Length > 0 && FastCommands.Normalize(hint)
                .Contains(FastCommands.Normalize(w.ProcessName))));

    // ---- editor discovery / click --------------------------------------

    private static AutomationElement? FocusedElement()
    {
        try { return AutomationElement.FocusedElement; }
        catch { return null; }
    }

    private static int PidOf(AutomationElement? el)
    {
        try { return el?.Current.ProcessId ?? 0; }
        catch { return 0; }
    }

    private static string Describe(AutomationElement? el)
    {
        if (el is null) return "none";
        try
        {
            var c = el.Current;
            return $"{c.ControlType.ProgrammaticName.Replace("ControlType.", "")}" +
                   $":{Tag(c.Name)}:{Tag(c.ClassName)}:pid{c.ProcessId}";
        }
        catch { return "stale"; }
    }

    private static string DescribeFocused() => Describe(FocusedElement());

    private static bool IsEditor(AutomationElement el)
    {
        try
        {
            var type = el.Current.ControlType;
            return type == ControlType.Edit ||
                   type == ControlType.Document ||
                   type == ControlType.ComboBox;
        }
        catch { return false; }
    }

    /// <summary>Walk the TARGET window (not the focused window — that is
    /// how the capsule used to win) for Edit/Document elements, named or
    /// not: UiaTree's snapshot drops unnamed elements, and many editors
    /// are unnamed. Bounded walk, label match wins, then focused, then
    /// Edit over Document, then largest.</summary>
    private static AutomationElement? FindEditor(
        NativeInput.WindowInfo target, string? fieldLabel)
    {
        var focused = FocusedElement();
        if (focused is not null && PidOf(focused) == target.ProcessId &&
            IsEditor(focused) &&
            (string.IsNullOrWhiteSpace(fieldLabel) ||
             LabelMatches(focused, fieldLabel)))
            return focused;
        AutomationElement root;
        try { root = AutomationElement.FromHandle(target.Handle); }
        catch { return null; }
        var candidates = new List<AutomationElement>();
        var walker = TreeWalker.ControlViewWalker;
        var stack = new Stack<AutomationElement>();
        var clock = Stopwatch.StartNew();
        try
        {
            var first = walker.GetFirstChild(root);
            if (first is not null) stack.Push(first);
        }
        catch { return null; }
        var nodes = 0;
        while (stack.Count > 0 && nodes < 500 &&
               clock.ElapsedMilliseconds < 600)
        {
            var el = stack.Pop();
            nodes++;
            try
            {
                var sibling = walker.GetNextSibling(el);
                if (sibling is not null) stack.Push(sibling);
                var child = walker.GetFirstChild(el);
                if (child is not null) stack.Push(child);
                if (!el.Current.IsEnabled || el.Current.IsOffscreen)
                    continue;
                var rect = el.Current.BoundingRectangle;
                if (rect.Width <= 0 || rect.Height <= 0) continue;
                if (IsEditor(el)) candidates.Add(el);
            }
            catch { /* element vanished mid-walk */ }
        }
        if (candidates.Count == 0) return null;
        double Area(AutomationElement e)
        {
            try
            {
                var r = e.Current.BoundingRectangle;
                return r.Width * r.Height;
            }
            catch { return 0; }
        }
        bool IsType(AutomationElement e, ControlType type)
        {
            try { return e.Current.ControlType == type; }
            catch { return false; }
        }
        if (!string.IsNullOrWhiteSpace(fieldLabel))
        {
            var labelled = candidates
                .Where(e => LabelMatches(e, fieldLabel))
                .OrderByDescending(Area).FirstOrDefault();
            if (labelled is not null) return labelled;
        }
        // ComboBox only when there is no real editor (font dropdowns in
        // Word must never beat the document).
        var editors = candidates
            .Where(e => !IsType(e, ControlType.ComboBox)).ToList();
        if (editors.Count == 0) editors = candidates;
        var edits = editors.Where(e => IsType(e, ControlType.Edit))
            .OrderByDescending(Area).ToList();
        var docs = editors.Where(e => IsType(e, ControlType.Document))
            .OrderByDescending(Area).ToList();
        if (edits.Count == 0) return docs.FirstOrDefault() ?? editors[0];
        if (docs.Count == 0) return edits[0];
        // Largest editor wins (Word/Notepad document over ribbon Edit),
        // except a Document covering ~the whole window is a browser
        // page: typing there goes nowhere, the Edit field is the target.
        var windowArea = Area(root);
        var docIsPage = windowArea > 0 && Area(docs[0]) > 0.85 * windowArea;
        return docIsPage || Area(edits[0]) > Area(docs[0])
            ? edits[0] : docs[0];
    }

    private static bool LabelMatches(AutomationElement el, string label)
    {
        try
        {
            var wanted = FastCommands.Normalize(label);
            return wanted.Length > 0 &&
                FastCommands.Normalize(el.Current.Name ?? "")
                    .Contains(wanted);
        }
        catch { return false; }
    }

    private static async Task<AutomationElement?> ClickEditorAsync(
        StageLog log, ArrowOverlay? arrow, NativeInput.WindowInfo target,
        string? fieldLabel)
    {
        var editor = FindEditor(target, fieldLabel);
        if (editor is null) return null; // canvas/terminal: fg pid is proof
        var focused = FocusedElement();
        var alreadyFocused = focused is not null &&
            PidOf(focused) == target.ProcessId && IsEditor(focused) &&
            (string.IsNullOrWhiteSpace(fieldLabel) ||
             LabelMatches(focused, fieldLabel));
        try
        {
            var rect = editor.Current.BoundingRectangle;
            var x = (int)(rect.X + rect.Width / 2);
            var y = (int)(rect.Y + rect.Height / 2);
            log.Line("pointer_glide",
                $"x={x} y={y} label={Tag(editor.Current.Name)}");
            arrow?.GlideTo(x, y, editor.Current.Name ?? "");
            await Task.Delay(280); // let the user see it arrive
            if (!alreadyFocused)
            {
                // Preserve the caret when the editor already has focus;
                // click only to MOVE focus into the target editor.
                NativeInput.ClickAt(x, y);
                await Task.Delay(120);
                var now = FocusedElement();
                if (PidOf(now) != target.ProcessId)
                {
                    try { editor.SetFocus(); } catch { /* not focusable */ }
                    await Task.Delay(80);
                }
            }
        }
        catch { /* stale editor: pid checks after this still gate typing */ }
        return editor;
    }

    // ---- readback verification ------------------------------------------

    private static string? ReadBack(FocusState state)
    {
        foreach (var el in new[] { FocusedElement(), state.Editor })
        {
            if (el is null || PidOf(el) != state.Target.ProcessId)
                continue;
            try
            {
                if (el.TryGetCurrentPattern(ValuePattern.Pattern, out var vp))
                    return ((ValuePattern)vp).Current.Value ?? "";
                if (el.TryGetCurrentPattern(TextPattern.Pattern, out var tp))
                    return ((TextPattern)tp).DocumentRange.GetText(20000);
            }
            catch { /* pattern vanished: try the next element */ }
        }
        // Fallback: any field value in the (now external) foreground
        // snapshot. Still observed text, never assumed.
        try
        {
            var fields = UiaTree.ReadSnapshot(forceFresh: true).ToState()
                .Fields;
            return fields.Count > 0 ? string.Join("\n", fields) : null;
        }
        catch { return null; }
    }

    private static bool ContainsTyped(string? readback, string text)
    {
        if (readback is null) return false;
        // Whitespace-insensitive: pasted \n reads back as \r\n in
        // Notepad/Word, and editors may reflow spaces.
        static string Norm(string s) => string.Join(' ',
            FastCommands.Normalize(s).Split(
                new[] { ' ', '\t', '\r', '\n' },
                StringSplitOptions.RemoveEmptyEntries));
        var wanted = Norm(text);
        return wanted.Length > 0
            ? Norm(readback).Contains(wanted)
            : readback.Contains(text, StringComparison.Ordinal);
    }

    // ---- clipboard (STA: deep lane runs on a background thread) ---------

    private static T OnSta<T>(Func<T> work)
    {
        T result = default!;
        var thread = new Thread(() =>
        {
            try { result = work(); } catch { /* clipboard busy */ }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(2));
        return result;
    }

    private static bool ClipboardHasNonTextOnly() => OnSta(() =>
    {
        if (System.Windows.Forms.Clipboard.ContainsText()) return false;
        var formats = System.Windows.Forms.Clipboard.GetDataObject()
            ?.GetFormats() ?? Array.Empty<string>();
        return formats.Length > 0;
    });

    private static (string? Saved, bool HadText, bool Touched)
        SaveAndSetClipboard(string text) => OnSta(() =>
        {
            var had = System.Windows.Forms.Clipboard.ContainsText();
            var saved = had
                ? System.Windows.Forms.Clipboard.GetText() : null;
            System.Windows.Forms.Clipboard.SetText(text);
            return (saved, had, true);
        });

    private static void RestoreClipboard(string? saved, bool hadText) =>
        OnSta(() =>
        {
            if (hadText && saved is not null)
                System.Windows.Forms.Clipboard.SetText(saved);
            else System.Windows.Forms.Clipboard.Clear();
            return true;
        });
}
