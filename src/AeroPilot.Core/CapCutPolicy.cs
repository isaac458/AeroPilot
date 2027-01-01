namespace AeroPilot.Core;

/// <summary>
/// CapCut edit-task state (v27, same discipline as Blockbench v26):
/// an edit is never "done" on screen-change or the model's claim.
/// Done requires UIA evidence after a mutating action actually ran:
///  - add-text: the exact text read back from a UIA element
///    name/value (timeline text clip / text field);
///  - export: an element saying the export finished
///    (export complete / تم التصدير / 100% with export context);
///  - new project: timeline/media elements present that were not
///    on the home screen baseline;
///  - generic edit (cut/trim/speed/...): UIA label set changed from
///    the pre-task baseline AND a mutating action executed — pixels
///    alone never count.
/// Typing the target text requires a text-field label, and Confirm
/// clicks require an exact UIA Button (Blockbench guard reused):
/// OCR finding "Confirm"/"تأكيد" somewhere is not a dialog.
/// </summary>
public sealed class CapCutTaskState
{
    public bool IsEdit { get; }
    public string TargetText { get; } = "";
    public bool ExportAsked { get; }
    public bool NewProjectAsked { get; }
    private bool _mutated;

    public CapCutTaskState(string? request)
    {
        var raw = (request ?? "").Trim();
        var n = FastCommands.Normalize(raw);
        if (n.Length == 0) return;
        var mentions = n.Contains("capcut") ||
            n.Contains("cap cut") ||
            n.Contains(FastCommands.Normalize("كاب كات")) ||
            n.Contains(FastCommands.Normalize("كابكات"));
        if (!mentions) return;
        ExportAsked = new[] { "export", "تصدير", "صدر", "صدّر",
                "احفظ الفيديو", "save the video" }
            .Any(w => n.Contains(FastCommands.Normalize(w)));
        NewProjectAsked = new[] { "new project", "مشروع جديد",
                "مشروعا جديدا" }
            .Any(w => n.Contains(FastCommands.Normalize(w)));
        var editVerb = ExportAsked || NewProjectAsked || new[]
            { "edit", "cut", "trim", "split", "add text", "caption",
              "subtitle", "speed", "transition", "filter", "مقدمة",
              "قص", "اقص", "عدل", "تعديل", "ضيف", "أضيف", "اضيف",
              "نص", "ترجمة", "سرعة", "انتقال", "فلتر", "موسيقى",
              "صوت", "حذف جزء", "تقسيم" }
            .Any(w => n.Contains(FastCommands.Normalize(w)));
        // Plain "open CapCut" is an open, not an edit.
        IsEdit = editVerb;
        if (!IsEdit) return;
        TargetText = ParseTargetText(raw);
    }

    private static string ParseTargetText(string raw)
    {
        // Quoted text wins: ضيف نص "مرحبا" / add text "hello".
        foreach (var (open, close) in new[]
                 { ('"', '"'), ('«', '»'), ('\'', '\'') })
        {
            var i = raw.IndexOf(open);
            if (i < 0) continue;
            var j = raw.IndexOf(close, i + 1);
            if (j > i + 1) return raw[(i + 1)..j].Trim();
        }
        var words = raw.Split(' ',
            StringSplitOptions.RemoveEmptyEntries);
        var markers = new[] { "نص", "text", "caption", "عنوان" }
            .Select(FastCommands.Normalize).ToHashSet();
        var stop = new[] { "و", "ثم", "and", "then", "export",
                "تصدير", "صدر" }
            .Select(FastCommands.Normalize).ToHashSet();
        for (var i = 0; i < words.Length - 1; i++)
        {
            var w = FastCommands.Normalize(words[i])
                .TrimStart('و', 'ف');
            if (!markers.Contains(w)) continue;
            var text = new List<string>();
            for (var j = i + 1; j < words.Length && text.Count < 6; j++)
            {
                var t = words[j].Trim('.', ',', '،', '!', '?', '؟');
                if (t.Length == 0 ||
                    stop.Contains(FastCommands.Normalize(t)
                        .TrimStart('و', 'ف')))
                    break;
                text.Add(t);
            }
            if (text.Count > 0) return string.Join(' ', text);
        }
        return "";
    }

    /// <summary>Record executed actions: verification requires a
    /// mutating action (click/double/type/press/drag) that ran OK,
    /// so a pre-existing label can never verify a fresh task.</summary>
    public void Observe(IReadOnlyList<DesktopAction> actions,
        IReadOnlyList<bool> ok)
    {
        for (var i = 0; i < actions.Count && i < ok.Count; i++)
            if (ok[i] && actions[i].Kind.Trim().ToLowerInvariant()
                    is "click" or "double" or "type" or "press"
                    or "drag" or "right")
                _mutated = true;
    }

    public bool Verified(IReadOnlyList<BbElement> elements,
        IReadOnlyCollection<string>? baselineLabels = null)
    {
        if (!IsEdit) return true;
        if (!_mutated) return false;
        if (TargetText.Length > 0)
        {
            var wanted = FastCommands.Normalize(TargetText);
            return elements.Any(e =>
                FastCommands.Normalize(e.Name).Contains(wanted) ||
                FastCommands.Normalize(e.Value).Contains(wanted));
        }
        if (ExportAsked)
            return elements.Any(e =>
            {
                var name = FastCommands.Normalize(e.Name + " " + e.Value);
                return name.Contains("export complete") ||
                    name.Contains("exported") ||
                    name.Contains(FastCommands.Normalize("تم التصدير")) ||
                    name.Contains(FastCommands.Normalize("اكتمل التصدير")) ||
                    (name.Contains("100%") &&
                     (name.Contains("export") ||
                      name.Contains(FastCommands.Normalize("تصدير"))));
            });
        // New project / generic edit: the UIA label set must have
        // moved from the pre-task baseline (timeline/media/edit
        // controls appeared), not just pixels.
        if (baselineLabels is null || baselineLabels.Count == 0)
            return false;
        var now = elements.Select(e =>
                FastCommands.Normalize(e.Name))
            .Where(s => s.Length > 0).ToHashSet();
        var before = baselineLabels
            .Select(FastCommands.Normalize).ToHashSet();
        var appeared = now.Except(before).ToList();
        if (NewProjectAsked)
            return appeared.Any(s =>
                s.Contains("timeline") || s.Contains("media") ||
                s.Contains("import") ||
                s.Contains(FastCommands.Normalize("استيراد")) ||
                s.Contains(FastCommands.Normalize("الخط الزمني")));
        return appeared.Count > 0 || before.Except(now).Any();
    }

    public string Missing(IReadOnlyList<BbElement> elements,
        IReadOnlyCollection<string>? baselineLabels = null)
    {
        if (!_mutated) return "no edit action has executed yet";
        if (TargetText.Length > 0)
            return $"text \"{TargetText}\" not read back from any " +
                   "UIA element (timeline clip / text field)";
        if (ExportAsked)
            return "no export-complete element in UIA yet";
        return "UIA state unchanged from the pre-task baseline";
    }

    public string? Validate(DesktopAction a,
        IReadOnlyList<BbElement> elements)
    {
        if (!IsEdit) return null;
        var kind = a.Kind.Trim().ToLowerInvariant();
        if (kind is "click" or "double" or "right" &&
            BlockbenchTaskState.IsConfirmLabel(a.Label) &&
            BlockbenchTaskState.ConfirmButton(elements, a.Label)
                is null)
            return "blocked:capcut_confirm no exact UIA Button " +
                   $"\"{a.Label}\" — no dialog to confirm; " +
                   "OCR/vision confirm clicks are forbidden";
        if (kind == "type" && TargetText.Length > 0 &&
            FastCommands.Normalize(a.Text).Contains(
                FastCommands.Normalize(TargetText)))
        {
            var label = FastCommands.Normalize(a.Label);
            var textField = label.Contains("text") ||
                label.Contains("caption") ||
                label.Contains(FastCommands.Normalize("نص")) ||
                label.Contains(FastCommands.Normalize("عنوان"));
            if (!textField)
                return "blocked:capcut_text type the text only " +
                       "into the text/caption field — set " +
                       "label=\"text\"; typing into the canvas/" +
                       "preview adds nothing";
        }
        return null;
    }

    public string PromptNote() => !IsEdit ? "" :
        "CAPCUT_EDIT " +
        (NewProjectAsked ? "new project; " : "") +
        (TargetText.Length > 0
            ? $"add text \"{TargetText}\" via the text tool, " +
              "label=\"text\"; " : "") +
        (ExportAsked ? "export and wait for export-complete; " : "") +
        "click Confirm ONLY if an exact Confirm button is in the " +
        "UIA list. Done is verified in code from UIA evidence " +
        "(text readback / export complete / timeline state) — " +
        "screen change alone never counts.";
}
