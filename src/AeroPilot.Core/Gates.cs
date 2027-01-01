namespace AeroPilot.Core;

/// <summary>
/// Code gates for the deep agent. Reliability lives here, not in the prompt:
/// short safe batches validated whole, repeat suppression, no-change click
/// stop, destructive actions need explicit user intent + approval, hard caps.
/// </summary>
public sealed class ActionGates
{
    private readonly int _maxRounds;
    private readonly HashSet<string> _seen = new();
    private readonly List<(int X, int Y)> _noChangeClicks = new();
    private int _backspaces;
    private bool _selectAllArmed;
    private int _repeatStrikes;
    // Repeat-loop state: every signature that already ran is forbidden
    // to run again; counts say how often the model re-proposed it, so
    // the host can try ONE alternative after the 2nd repeat instead of
    // burning rounds on feedback. LastChangeNote is what the previous
    // round observably changed (or did not), fed back verbatim.
    private readonly Dictionary<string, int> _sigAttempts = new();
    private readonly HashSet<string> _forbidden = new();

    public string? LastRejectedSignature { get; private set; }
    public DesktopAction? LastRejectedAction { get; private set; }
    public int LastRepeatCount { get; private set; }
    public string LastChangeNote { get; private set; } =
        "no previous round yet";
    public IReadOnlyCollection<string> ForbiddenSignatures =>
        _forbidden.ToList();

    /// <summary>The repeat-suppression signature of an action.</summary>
    public static string Signature(DesktopAction a)
    {
        var kind = a.Kind.Trim().ToLowerInvariant();
        var keys = a.Keys.Replace(" ", "").ToLowerInvariant();
        return $"{kind}|{a.X},{a.Y}->{a.X2},{a.Y2}{a.Shape}|{a.Text}|{keys}|{a.App}|{a.Label}|{a.ElementId}";
    }

    private GateResult Repeat(DesktopAction a, string reason)
    {
        var sig = Signature(a);
        LastRejectedSignature = sig;
        LastRejectedAction = a;
        // Repeats of this signature so far (1 = first re-proposal).
        // _repeatStrikes covers the no-change-click path, which is
        // rejected before the signature attempt is counted.
        var attempts = _sigAttempts.TryGetValue(sig, out var n) ? n : 1;
        LastRepeatCount = Math.Max(attempts - 1, _repeatStrikes + 1);
        _forbidden.Add(sig);
        return ++_repeatStrikes >= 3
            ? End(reason == "repeat_action_feedback"
                ? "repeat_action_cap" : "no_change_click_repeat_cap")
            : new GateResult(false, reason);
    }

    /// <summary>Corrective feedback for a repeat rejection: what changed
    /// / did not change since the last round, the forbidden signatures
    /// (never propose these again), and the ways out — a different
    /// element, a keyboard shortcut, an OCR label click, or ask. The
    /// host caps total repeat-feedback rounds and, after the 2nd repeat
    /// of one signature, tries an alternative itself (see DeepAgent).</summary>
    public string RepeatFeedback(string reason, string? changeNote = null)
    {
        static string Short(string sig) =>
            sig.Length <= 90 ? sig : sig[..90] + "…";
        var forbidden = string.Join("; ",
            _forbidden.Take(8).Select(Short));
        return $"blocked:{reason} that exact action already ran and " +
               $"must not run again. Since the last round: " +
               $"{changeNote ?? LastChangeNote}. " +
               $"Forbidden signatures (never repeat): [{forbidden}]. " +
               "Look at the fresh screenshot and choose a DIFFERENT " +
               "step: another element/label, the keyboard shortcut " +
               "equivalent, or done/ask if the goal is already met " +
               "or genuinely blocked.";
    }

    /// <summary>Scroll direction from text "up"/"down"; older replies
    /// without it encoded the direction in y.</summary>
    public static bool ScrollsDown(DesktopAction a) =>
        a.Text.Trim().ToLowerInvariant() switch
        {
            "up" => false,
            "down" => true,
            _ => a.Y >= 500,
        };

    /// <summary>Keyboard-shortcut equivalent for a repeated click, when
    /// one is well known (Save/Open/New/... in English/Arabic/French).
    /// Null when there is no safe equivalent — the host then tries an
    /// OCR label click once, or asks the user. Destructive/send clicks
    /// never get an automatic alternative.</summary>
    public static string? AlternativeShortcut(DesktopAction a)
    {
        if (a.Effect.Trim().ToLowerInvariant() is
            "destructive" or "delete" or "send") return null;
        var kind = a.Kind.Trim().ToLowerInvariant();
        if (kind == "scroll" &&
            a.Text.Trim().ToLowerInvariant() is not ("left" or "right"))
            return ScrollsDown(a) ? "pagedown" : "pageup";
        if (kind is not ("click" or "double")) return null;
        var label = FastCommands.Normalize(a.Label);
        if (label.Length == 0) return null;
        (string[] Words, string Keys)[] map =
        {
            (new[] { "save", "حفظ", "احفظ", "enregistrer" }, "ctrl+s"),
            (new[] { "open", "فتح", "افتح", "ouvrir" }, "ctrl+o"),
            (new[] { "new", "جديد", "nouveau" }, "ctrl+n"),
            (new[] { "find", "search", "بحث", "ابحث", "rechercher" }, "ctrl+f"),
            (new[] { "copy", "نسخ", "copier" }, "ctrl+c"),
            (new[] { "paste", "لصق", "coller" }, "ctrl+v"),
            (new[] { "undo", "تراجع", "annuler" }, "ctrl+z"),
            (new[] { "redo", "إعادة", "اعادة" }, "ctrl+y"),
            (new[] { "print", "طباعة", "imprimer" }, "ctrl+p"),
            (new[] { "refresh", "تحديث", "actualiser" }, "f5"),
            (new[] { "back", "رجوع", "retour" }, "alt+left"),
            (new[] { "forward", "تقدم", "suivant" }, "alt+right"),
            (new[] { "enter", "إدخال", "ادخال", "ok", "موافق" }, "enter"),
        };
        var tokens = label.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var (words, keys) in map)
            if (words.Any(w => tokens.Contains(FastCommands.Normalize(w))))
                return keys;
        return null;
    }

    public int Rounds { get; private set; }
    public bool Ended { get; private set; }
    public string EndReason { get; private set; } = "";

    public ActionGates(int maxRounds = 20) => _maxRounds = Math.Max(1, maxRounds);

    private static readonly string[] DeleteIntent =
    {
        "احذف", "امسح", "استبدل", "delete", "erase", "remove", "replace",
        "supprime", "efface", "remplace", "borra", "elimina", "reemplaza",
        "losche", "entferne", "ersetze",
    };

    public static bool HasDeleteIntent(string? userText) =>
        !string.IsNullOrWhiteSpace(userText) &&
        DeleteIntent.Any(w => FastCommands.Normalize(userText)
            .Contains(FastCommands.Normalize(w)));

    private GateResult End(string reason)
    {
        Ended = true; EndReason = reason;
        return new GateResult(false, reason, EndTurn: true);
    }

    public sealed record BatchResult(
        bool Allowed, IReadOnlyList<DesktopAction> Actions, string Reason,
        bool Truncated = false, bool EndTurn = false);

    /// <summary>
    /// Validate a short batch WHOLE before anything runs: one hard-invalid
    /// step (bad coords, destructive without intent/approval, repeat)
    /// rejects the entire batch, nothing executes. A valid batch is then
    /// truncated at the first click that follows a mutation (type/press/
    /// open/scroll): after the screen changes, coordinates from the old
    /// frame are stale, so the model must re-look. Verification happens
    /// once, after the truncated batch.
    /// </summary>
    /// <summary>Pure shape check, no state touched: empty / too long /
    /// done-or-ask not alone. These are CORRECTIVE feedback, never task
    /// failure — the model gets a fresh screenshot, fixes the shape, and
    /// retries (DeepAgent caps consecutive rejections at 3 feedback
    /// rounds). Checked before any approval prompt and before CheckCore,
    /// because CheckCore on a done step sets Ended — a rejected
    /// done+click batch used to end the whole task as "Stopped: done".</summary>
    public static string? ShapeError(IReadOnlyList<DesktopAction> actions)
    {
        if (actions.Count == 0) return "empty_batch";
        if (actions.Count > 5) return "batch_too_long";
        if (actions.Count > 1 && actions.Any(a =>
                a.Kind.Trim().ToLowerInvariant() is "done" or "ask"))
            return "done_must_be_alone";
        return null;
    }

    /// <summary>Corrective instruction fed back to the model per shape error.</summary>
    public static string ShapeFeedback(string reason) => reason switch
    {
        "batch_too_long" =>
            "blocked:batch_too_long send at most 5 actions, preferably 1-4 " +
            "that belong together; split the rest into later rounds after " +
            "looking at the fresh screenshot",
        "done_must_be_alone" =>
            "blocked:done_must_be_alone done/ask must be the ONLY action in " +
            "the batch; either send done alone with expect set, or send the " +
            "work steps without done",
        "empty_batch" =>
            "blocked:empty_batch send 1-4 actions, or done/ask alone",
        _ => $"blocked:{reason} fix it using the fresh screenshot",
    };

    public BatchResult CheckBatch(IReadOnlyList<DesktopAction> actions,
        string userText, bool approved)
    {
        var none = Array.Empty<DesktopAction>();
        if (Ended) return new(false, none, "turn_ended:" + EndReason, EndTurn: true);
        if (Rounds >= _maxRounds) { End("round_limit"); return new(false, none, "round_limit", EndTurn: true); }
        if (ShapeError(actions) is { } shape)
            return new(false, none, shape); // feedback, EndTurn=false, no state mutated

        // Pass 1: validate every step without mutating gate state that a
        // rejected batch would pollute (seen-sigs are rolled back on reject).
        var addedSigs = new List<string>();
        foreach (var a in actions)
        {
            var r = CheckCore(a, userText, approved, countRound: false, addedSigs);
            if (!r.Allowed)
            {
                foreach (var sig in addedSigs)
                {
                    _seen.Remove(sig);
                    _forbidden.Remove(sig);
                    if (_sigAttempts.ContainsKey(sig) &&
                        --_sigAttempts[sig] <= 0)
                        _sigAttempts.Remove(sig);
                }
                return new(false, none, r.Reason, EndTurn: r.EndTurn);
            }
            if (r.EndTurn) // done/ask must stand alone
                return actions.Count == 1
                    ? new(true, actions, r.Reason, EndTurn: true)
                    : new(false, none, "done_must_be_alone");
        }

        // Pass 2: truncate at first click after a mutation.
        var kept = new List<DesktopAction>();
        var mutated = false;
        var truncated = false;
        foreach (var a in actions)
        {
            var kind = a.Kind.Trim().ToLowerInvariant();
            if (mutated && kind is "click" or "double" or "right" or "drag" or
                    "ctrl_click")
            { kept.Add(a); truncated = kept.Count < actions.Count; break; }
            kept.Add(a);
            if (kind is "type" or "press" or "open" or "scroll" or "drag" or "hover" or
                "create_file" or "create_folder" or
                "delete_file" or "delete_folder") mutated = true;
        }
        // Truncated steps never execute: roll their signatures back,
        // or re-proposing them next round reads as a repeat (this
        // killed multi-part draw batches: [drag body, click red,
        // drag roof] truncated, then drag roof was "forbidden").
        if (truncated)
            foreach (var dropped in actions.Skip(kept.Count))
            {
                var sig = Signature(dropped);
                _seen.Remove(sig);
                _forbidden.Remove(sig);
                if (_sigAttempts.ContainsKey(sig) &&
                    --_sigAttempts[sig] <= 0)
                    _sigAttempts.Remove(sig);
            }
        Rounds++;
        return new(true, kept, truncated ? "truncated_after_mutation_click" : "ok", truncated);
    }

    /// <summary>Validate one proposed action before it runs.</summary>
    public GateResult Check(DesktopAction a, string userText, bool approved) =>
        CheckCore(a, userText, approved, countRound: true, addedSigs: null);

    private GateResult CheckCore(DesktopAction a, string userText, bool approved,
        bool countRound, List<string>? addedSigs)
    {
        if (Ended) return new GateResult(false, "turn_ended:" + EndReason, true);
        if (countRound && Rounds >= _maxRounds) return End("round_limit");

        var kind = a.Kind.Trim().ToLowerInvariant();
        if (kind is "done" or "ask") { Ended = true; EndReason = kind; return new GateResult(true, kind, true); }

        // Label/element clicks resolve through UIA, not coordinates:
        // X/Y are unset (0,0) and must not trip coord/corner checks.
        var byLabel = !string.IsNullOrWhiteSpace(a.Label) || a.ElementId > 0;
        if (kind == "drag")
        {
            if (a.X is < 0 or > 1000 || a.Y is < 0 or > 1000 ||
                a.X2 is < 0 or > 1000 || a.Y2 is < 0 or > 1000)
                return new GateResult(false, "coords_out_of_frame");
            if (a.Shape.Trim().ToLowerInvariant() is not ("" or "line" or "circle"
                    or "rectangle" or "square" or "rect" or "triangle"))
                return new GateResult(false, "bad_drag_shape");
            if (a.X == a.X2 && a.Y == a.Y2)
                return new GateResult(false, "drag_no_distance");
        }
        if ((kind is "click" or "double" or "right" or "move" or "scroll" or
                "hover" or "ctrl_click") && !byLabel)
        {
            if (a.X is < 0 or > 1000 || a.Y is < 0 or > 1000)
                return new GateResult(false, "coords_out_of_frame"); // feedback, not fatal
            if (a.X <= 2 && a.Y <= 2)
                return new GateResult(false, "corner_click");
            if (kind is "click" or "double")
                foreach (var (x, y) in _noChangeClicks)
                    if (Math.Abs(x - a.X) <= 25 && Math.Abs(y - a.Y) <= 25)
                        // Feedback, not a stall: model gets a fresh
                        // screenshot next round and must choose differently.
                        return Repeat(a, "no_change_click_repeat_feedback");
        }

        if (kind == "type" && a.Text.Length > 5000)
            return new GateResult(false, "type_too_long");

        var keys = a.Keys.Replace(" ", "").ToLowerInvariant();
        var destructiveKey = keys is "backspace" or "delete" or "ctrl+x" or "shift+delete";
        if (kind == "press" && destructiveKey)
        {
            if (!HasDeleteIntent(userText)) return End("destructive_guard");
            if (keys == "backspace" && ++_backspaces > 2) return End("backspace_cap");
        }
        if (kind == "press" && keys == "ctrl+a") _selectAllArmed = true;
        if (_selectAllArmed && kind is "type" && !HasDeleteIntent(userText))
            return End("select_all_replace_guard");
        if (kind is "click" or "open") _selectAllArmed = false;

        // delete_file/delete_folder are destructive whatever effect the
        // model claims: explicit user delete intent + approval required.
        if (kind is "delete_file" or "delete_folder")
        {
            if (!HasDeleteIntent(userText)) return End("destructive_guard");
            if (!approved) return new GateResult(false, "approval_required");
        }

        var effect = a.Effect.Trim().ToLowerInvariant();
        if (effect is "destructive" or "delete" or "send")
        {
            // Closing a window / clicking Don't Save at the user's explicit
            // request is not content deletion.
            var closeFlow = CloseWorkflow.HasCloseWithoutSaveIntent(userText) &&
                (keys == "alt+f4" || CloseWorkflow.IsDontSaveLabel(a.Label));
            if (!closeFlow && !HasDeleteIntent(userText) && effect != "send")
                return End("destructive_guard");
            if (!approved) return new GateResult(false, "approval_required");
        }

        // Destructive presses are governed by intent + the backspace cap
        // above, not repeat suppression: deleting two chars is two
        // identical BackSpaces, and the cap (2) is the stop.
        if (!(kind == "press" && destructiveKey))
        {
            var sig = Signature(a);
            _sigAttempts[sig] = _sigAttempts.TryGetValue(sig, out var tries)
                ? tries + 1 : 1;
            if (!_seen.Add(sig))
                // Repeat = feedback round with a fresh screenshot, not an
                // instant stall. The host tries ONE alternative after
                // the 2nd repeat; three repeats in a row end the turn.
                return Repeat(a, "repeat_action_feedback");
            _forbidden.Add(sig);
            addedSigs?.Add(sig);
        }

        _repeatStrikes = 0;
        if (countRound) Rounds++;
        return new GateResult(true, "ok");
    }

    /// <summary>Feed back whether the screen visibly changed after an
    /// action; also records the changed/unchanged note that repeat
    /// feedback quotes back to the model.</summary>
    public void ObserveResult(DesktopAction a, bool visibleChange)
    {
        var what = a.Label.Length > 0 ? $"{a.Kind} '{a.Label}'" : a.Kind;
        LastChangeNote = visibleChange
            ? $"changed: screen visibly changed after {what}"
            : $"unchanged: no visible change after {what} " +
              "(repeating it will not help)";
        if (!visibleChange && a.Kind is "click" or "double")
            _noChangeClicks.Add((a.X, a.Y));
        if (visibleChange) _noChangeClicks.Clear();
    }
}
