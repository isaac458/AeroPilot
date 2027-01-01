namespace AeroPilot.Core;

/// <summary>Approval + scheduling decisions, pure and unit-tested.</summary>
public static class Policies
{
    private static readonly string[] TerminalPaymentHints =
    {
        "powershell", "cmd.exe", "terminal", "الطرفية", "الترمينال",
        "payment", "checkout", "pay now", "الدفع", "ادفع", "شراء", "buy now",
        "card number", "رقم البطاقة",
    };

    public static bool NeedsTerminalPaymentApproval(IEnumerable<DesktopAction> actions) =>
        actions.Any(a => TerminalPaymentHints.Any(h =>
            FastCommands.Normalize($"{a.Kind} {a.Text} {a.Keys} {a.Note} {a.Label} {a.App}")
                .Contains(FastCommands.Normalize(h))));

    /// <summary>Auto mode skips approval prompts; delete-intent gates still apply.</summary>
    public static bool ApprovalRequired(AppSettings s, IEnumerable<DesktopAction> actions)
    {
        if (s.AutoMode) return false;
        var list = actions.ToList();
        // Effect is model-supplied text: "Delete"/"SEND" must not
        // slip past approval on casing (Gates already lowercases).
        if (s.RequireApprovalForDestructive &&
            list.Any(a => a.Effect.Trim().ToLowerInvariant()
                is "destructive" or "delete" or "send")) return true;
        return s.RequireApprovalTerminalPayment && NeedsTerminalPaymentApproval(list);
    }

    public static bool DailyDue(AppSettings s, DateTime now, bool justOpened)
    {
        if (!s.DailyTaskEnabled || string.IsNullOrWhiteSpace(s.DailyTaskText)) return false;
        if (!TimeSpan.TryParse(s.DailyTaskTime, out var at)) return false;
        if (s.LastDailyTaskRun == now.ToString("yyyy-MM-dd")) return false;
        if (!justOpened) return now.TimeOfDay >= at;
        // On startup, only catch up a missed task when explicitly enabled;
        // otherwise allow the normal one-minute due window.
        return now.TimeOfDay >= at &&
               (s.RunMissedOnOpen || now.TimeOfDay < at.Add(TimeSpan.FromMinutes(1)));
    }

    /// <summary>v28: a policy task (draw parts, Blockbench
    /// rename/resize, CapCut edit) may ONLY finish on its policy's
    /// own verification (all parts drawn+visible, UIA name/size
    /// readback, CapCut UIA evidence). Generic evidence — a press
    /// that ran, a type that landed, a repeated drag — must never
    /// accept done for it: the Blockbench log pressed a shortcut
    /// and press_done_accepted ended the task with the cube never
    /// renamed or resized.</summary>
    public static bool PolicyTaskActive(bool draw, bool blockbench,
        bool capcut) => draw || blockbench || capcut;

    public static bool GenericDoneAllowed(bool draw, bool blockbench,
        bool capcut) => !PolicyTaskActive(draw, blockbench, capcut);
}

/// <summary>v58 vision pre-click verification: some apps (CapCut)
/// expose NO specific UIA element under a real button -- ElementFromPoint
/// returns only the Window/container ("CapCut"). That is absence of
/// evidence, not evidence of mismatch: accept the vision point.
/// A specific element (Button/Text/Edit/ListItem...) with a different
/// name still aborts. Container = Window/Pane/Group/Custom/Document
/// types only, and the leaf must be large (window-sized), so a small
/// named group button never slips through.</summary>
public static class VisionVerifyPolicy
{
    private static readonly HashSet<string> ContainerTypes = new(
        StringComparer.OrdinalIgnoreCase)
        { "Window", "Pane", "Group", "Custom", "Document", "" };

    public static bool IsContainerOnly(
        IEnumerable<(string Name, string ControlType, int Width, int Height)> chain,
        int screenWidth, int screenHeight)
    {
        var list = chain.ToList();
        if (list.Count == 0) return false;
        if (!list.All(h => ContainerTypes.Contains(
                (h.ControlType ?? "").Trim())))
            return false;
        var leaf = list[0];
        // Window-sized leaf: at least half the screen in one axis
        // and a quarter of the area, or no bounds at all.
        if (leaf.Width <= 0 || leaf.Height <= 0) return true;
        if (screenWidth <= 0 || screenHeight <= 0) return false;
        return (leaf.Width >= screenWidth / 2 ||
                leaf.Height >= screenHeight / 2) &&
               (long)leaf.Width * leaf.Height >=
                   (long)screenWidth * screenHeight / 4;
    }
}
