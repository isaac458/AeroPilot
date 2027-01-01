using System.Text.RegularExpressions;

namespace AeroPilot.Core;

/// <summary>
/// Compound multi-step requests in ONE utterance: «افتح المفكرة ثم اكتب
/// مرحبا وبعدين احفظ» / "open notepad then type hello and save".
/// Splitting is conservative: explicit sequence markers (ثم / وبعدين /
/// بعدين / بعدها / then / and then / after that / ;) always split;
/// a bare و / and splits ONLY when the next clause starts with a known
/// action verb, so names and phrases («ملف اسمه بحث وتطوير») stay intact.
/// The queue executor runs every clause sequentially — never stops after
/// the first and never waits for the next user command.
/// </summary>
public static class Compound
{
    private static readonly string[] ActionVerbs =
    {
        "افتح", "اغلق", "أغلق", "سكر", "احذف", "امسح", "سوي", "انشئ", "أنشئ",
        "اعمل", "اصنع", "اكتب", "اضغط", "انقر", "ابحث", "اشترك", "الغ",
        "كبر", "صغر", "احفظ", "خزن", "ارسل", "شغل", "اوقف", "وقف", "انزل", "اطلع",
        "حدث", "ارجع", "سمي", "غير", "انقل", "انسخ", "الصق", "اختر",
        "open", "close", "delete", "remove", "create", "make", "type",
        "write", "click", "search", "subscribe", "save", "send", "play",
        "pause", "scroll", "refresh", "rename", "move", "copy", "paste",
        "maximize", "minimize", "press", "switch", "download",
        "ouvre", "ferme", "supprime", "cree", "ecris", "clique", "cherche",
        "abre", "cierra", "borra", "crea", "escribe", "busca",
    };

    private static readonly Regex SequenceMarker = new(
        @"\s*(?:;|؛|\bثم\b|\bوبعدين\b|\bبعدين\b|\bبعدها\b|\bوبعدها\b|" +
        @"\band\s+then\b|\bthen\b|\bafter\s+that\b|\bensuite\b|\bluego\b)\s*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Split into ordered clauses. One clause = not compound.</summary>
    public static IReadOnlyList<string> SplitClauses(string? utterance)
    {
        if (string.IsNullOrWhiteSpace(utterance))
            return Array.Empty<string>();
        var text = utterance.Trim().Trim('.', '!', '?', '؟');
        var parts = new List<string>();
        foreach (var chunk in SequenceMarker.Split(text))
            parts.AddRange(SplitOnConjunction(chunk));
        var clauses = parts.Select(p => p.Trim().Trim('.', '،', ','))
            .Where(p => p.Length > 0).ToList();
        return clauses.Count > 0 ? clauses : new[] { text };
    }

    private static IEnumerable<string> SplitOnConjunction(string chunk)
    {
        // و / and + known action verb starts a new clause. The verb check
        // is on normalized text; clause text keeps original spelling.
        var words = chunk.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var current = new List<string>();
        for (var i = 0; i < words.Length; i++)
        {
            var word = words[i];
            var isConjunction = word == "و" ||
                FastCommands.Normalize(word) == "and" ||
                (word.StartsWith('و') && word.Length > 1 &&
                 IsActionVerb(word[1..]));
            if (current.Count > 0 && isConjunction)
            {
                // «واكتب» attached form: verb is the rest of this word.
                if (word.StartsWith('و') && word.Length > 1 && word != "و")
                {
                    yield return string.Join(' ', current);
                    current = new List<string> { word[1..] };
                    continue;
                }
                // Bare و / and: next word must be an action verb.
                if (i + 1 < words.Length && IsActionVerb(words[i + 1]))
                {
                    yield return string.Join(' ', current);
                    current = new List<string>();
                    continue; // skip the conjunction itself
                }
            }
            current.Add(word);
        }
        if (current.Count > 0) yield return string.Join(' ', current);
    }

    private static bool IsActionVerb(string word)
    {
        var n = FastCommands.Normalize(word.Trim('.', '،', ','));
        if (ActionVerbs.Any(v => FastCommands.Normalize(v) == n)) return true;
        // Also check pronoun-suffixed Arabic verbs («احفظها», «اكتبه», «خزنها»),
        // excluding «سمي» because «وسميه X» modifies the preceding create clause.
        foreach (var suffix in new[] { "ها", "هم", "هن", "ه" })
        {
            if (n.EndsWith(suffix, StringComparison.Ordinal) &&
                n.Length - suffix.Length >= 3)
            {
                var stem = n[..^suffix.Length];
                if (stem != "سمي" &&
                    ActionVerbs.Any(v => FastCommands.Normalize(v) == stem))
                    return true;
            }
        }
        return false;
    }

    public static bool IsCompound(string? utterance) =>
        SplitClauses(utterance).Count >= 2;

    /// <summary>Outcome class of ONE finished compound step, for the
    /// compound_step result log line that must be written before the
    /// next step starts. Clause results are "done: ..."/"failed: ..."
    /// (fast/create/delete) or the deep agent's report ("Done.", a
    /// note, "Stopped: ...", "Timed out ...", "failed: ..."). A
    /// stopped/failed step is reported and the queue still proceeds
    /// to the next clause once this one has finished — only a user
    /// stop (cancellation, handled by the host) breaks the queue.</summary>
    public static string StepStatus(string? result)
    {
        var text = (result ?? "").Trim();
        if (text.Length == 0) return "failed";
        if (text.StartsWith("failed", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("verified=False",
                StringComparison.OrdinalIgnoreCase))
            return "failed";
        if (text.StartsWith("Stopped", StringComparison.OrdinalIgnoreCase) ||
            text.StartsWith("Timed out", StringComparison.OrdinalIgnoreCase))
            return "stopped";
        return "ok";
    }

    /// <summary>Subgoal list fed to the deep agent: done is only allowed
    /// when EVERY subgoal is verified, in order.</summary>
    public static string SubgoalPrompt(IReadOnlyList<string> clauses) =>
        clauses.Count < 2 ? "" :
        "COMPOUND REQUEST with " + clauses.Count + " subgoals, in order: " +
        string.Join(" | ", clauses.Select((c, i) => $"{i + 1}. {c}")) +
        ". Complete ALL subgoals sequentially; do not reply done until " +
        "every subgoal is verified. After each subgoal, continue with " +
        "the next without waiting for another user command.";
}
