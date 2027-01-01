namespace AeroPilot.Core;

public enum VerifyStatus { Verified, Weak, Unverified }

public sealed record VerifyResult(VerifyStatus Status, string Reason)
{
    public bool IsVerified => Status == VerifyStatus.Verified;
}

/// <summary>Observable state after an action, gathered without a screenshot:
/// foreground window title, UIA field values, UIA labels. VisibleChange is
/// the old fingerprint signal, kept only as a weak hint.</summary>
public sealed record StateSnapshot(
    string ForegroundTitle = "",
    IReadOnlyList<string>? FieldValues = null,
    IReadOnlyList<string>? Labels = null,
    bool VisibleChange = false)
{
    public IReadOnlyList<string> Fields => FieldValues ?? Array.Empty<string>();
    public IReadOnlyList<string> LabelList => Labels ?? Array.Empty<string>();
}

/// <summary>
/// Expected-result verification. "The screen changed" is not success: a
/// video or a blinking cursor changes it. A step counts only when the
/// expected state is observed — the window opened, the field holds the
/// text, the toggle now reads the desired label.
/// </summary>
public static class Verification
{
    public static VerifyResult Evaluate(Expectation expect, StateSnapshot state)
    {
        var kind = (expect.Kind ?? "none").Trim().ToLowerInvariant();
        var value = FastCommands.Normalize(expect.Value ?? "");

        switch (kind)
        {
            case "window_title":
                if (value.Length > 0 &&
                    FastCommands.Normalize(state.ForegroundTitle).Contains(value))
                    return new(VerifyStatus.Verified, "window_title_match");
                return Fail(state, "window_title_mismatch");

            case "field_contains":
                if (value.Length > 0 && state.Fields.Any(f =>
                        FastCommands.Normalize(f).Contains(value)))
                    return new(VerifyStatus.Verified, "field_contains_text");
                return Fail(state, "field_missing_text");

            case "toggle_label":
            case "element_present":
                if (value.Length > 0 && state.LabelList.Any(l =>
                        FastCommands.Normalize(l).Contains(value)))
                    return new(VerifyStatus.Verified, kind + "_present");
                return Fail(state, kind + "_absent");

            default: // none / unknown: nothing specific was promised
                return state.VisibleChange
                    ? new(VerifyStatus.Weak, "visible_change_only")
                    : new(VerifyStatus.Unverified, "no_expectation_no_change");
        }
    }

    private static VerifyResult Fail(StateSnapshot state, string reason) =>
        // Expected state absent. A visible change does not rescue it; it is
        // reported as weak evidence so the model re-looks instead of
        // declaring done.
        state.VisibleChange
            ? new(VerifyStatus.Weak, reason + "+visible_change")
            : new(VerifyStatus.Unverified, reason);
}
