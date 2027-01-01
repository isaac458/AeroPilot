using System.Windows.Automation;
using AeroPilot.Core;

namespace AeroPilot;

/// <summary>Change one piece of text in place: find it, select exactly it,
/// replace or delete it. The rest of the document is never retyped.</summary>
public static class EditText
{
    private static int Count(string text, string part)
    {
        var n = 0;
        for (var i = text.IndexOf(part, StringComparison.Ordinal); i >= 0;
             i = text.IndexOf(part, i + part.Length, StringComparison.Ordinal))
            n++;
        return n;
    }

    public static async Task<string> ReplaceAsync(string find, string replace, StageLog log)
    {
        var window = NativeInput.ForegroundInfo();
        if (window is null || window.IsSelf || ShellSafety.IsShellSurface(window.ClassName))
            return "failed: no editor window in front";

        var element = AutomationElement.FocusedElement;
        if (element is null || element.Current.ProcessId != window.ProcessId ||
            !element.TryGetCurrentPattern(TextPattern.Pattern, out var raw))
            return "failed: the focused control does not support text selection; nothing changed";
        var document = ((TextPattern)raw).DocumentRange;
        var before = document.GetText(-1);
        var count = Count(before, find);
        if (count == 0)
            return $"failed: \"{find}\" is not in the text; nothing changed";
        if (count > 1)
            return $"failed: \"{find}\" appears {count} times; call again with " +
                   "more surrounding words. Nothing changed";
        var match = document.FindText(find, false, false);
        if (match is null) return "failed: could not select the text; nothing changed";
        match.Select();
        await Task.Delay(150);
        var selected = ((TextPattern)raw).GetSelection();
        if (selected.Length != 1 || selected[0].GetText(-1) != find)
            return "failed: the selection does not match; nothing changed";

        if (replace.Length == 0) NativeInput.Press("delete");
        else NativeInput.TypeText(replace);
        await Task.Delay(300);

        var index = before.IndexOf(find, StringComparison.Ordinal);
        var expected = before.Remove(index, find.Length).Insert(index, replace);
        var after = ((TextPattern)raw).DocumentRange.GetText(-1);
        // Editors report line breaks differently before and after.
        static string Flat(string t) =>
            new(t.Where(c => !char.IsControl(c)).ToArray());
        var ok = Flat(after) == Flat(expected);
        log.Line("edit_text_verify", $"ok={ok} find_chars={find.Length} new_chars={replace.Length}");
        return ok
            ? "done: changed only that part"
            : "edited, but the result could not be verified; tell the user to check it";
    }
}
