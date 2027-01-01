namespace AeroPilot.Core;

/// <summary>Detect the AI provider from an API key's prefix/format so the
/// user can paste any provider's key and AeroPilot knows whose it is.
/// Only Gemini is wired for Live voice + deep vision today; other keys are
/// stored per-provider and reported honestly as unsupported, never sent
/// to the wrong endpoint.</summary>
public sealed record ProviderInfo(string Id, string Name, bool Supported, string Note);

public static class ProviderDetect
{
    public static ProviderInfo Detect(string? key)
    {
        var k = (key ?? "").Trim();
        if (k.Length == 0) return new("", "—", false, "no key");
        if (k.StartsWith("AIza", StringComparison.Ordinal) ||
            k.StartsWith("AQ.", StringComparison.Ordinal))
            return new("gemini", "Google Gemini", true, "Live voice + deep vision");
        if (k.StartsWith("sk-or-", StringComparison.OrdinalIgnoreCase))
            return new("openrouter", "OpenRouter", false, "detected and stored; not wired yet");
        if (k.StartsWith("sk-ant-", StringComparison.OrdinalIgnoreCase))
            return new("anthropic", "Anthropic Claude", false,
                "detected and stored; Claude voice/vision is not wired yet");
        if (k.StartsWith("sk-proj-", StringComparison.OrdinalIgnoreCase) ||
            k.StartsWith("sk-", StringComparison.OrdinalIgnoreCase))
            return new("openai", "OpenAI", false,
                "detected and stored; OpenAI voice/vision is not wired yet");
        if (k.StartsWith("xai-", StringComparison.OrdinalIgnoreCase))
            return new("xai", "xAI Grok", false, "detected and stored; not wired yet");
        if (k.StartsWith("gsk_", StringComparison.OrdinalIgnoreCase))
            return new("groq", "Groq", false, "detected and stored; not wired yet");
        if (k.StartsWith("pplx-", StringComparison.OrdinalIgnoreCase))
            return new("perplexity", "Perplexity", false, "detected and stored; not wired yet");
        if (k.StartsWith("hf_", StringComparison.OrdinalIgnoreCase))
            return new("huggingface", "Hugging Face", false, "detected and stored; not wired yet");
        return new("unknown", "Unknown provider", false,
            "key format not recognized; stored but not used");
    }
}

/// <summary>Close-without-save vocabulary + intent, shared by fast lane,
/// direct tools and the deep agent. Generic across apps/languages.</summary>
public static class CloseWorkflow
{
    public static readonly string[] DontSaveLabels =
    {
        "Don't Save", "Dont Save", "Do Not Save", "عدم الحفظ", "بدون حفظ",
        "لا تحفظ", "تجاهل", "Discard", "Ne pas enregistrer", "Sans enregistrer",
        "No guardar", "Descartar", "Nicht speichern", "Verwerfen",
    };

    public static bool IsDontSaveLabel(string? label)
    {
        var n = FastCommands.Normalize(label ?? "");
        return n.Length > 0 && DontSaveLabels.Any(l => FastCommands.Normalize(l) == n);
    }

    private static readonly string[] CloseWords =
        { "اغلق", "أغلق", "سكر", "اخرج", "close", "quit", "exit", "ferme", "cierra", "schliesse" };
    private static readonly string[] WithoutSaveWords =
        { "بدون حفظ", "دون حفظ", "لا تحفظ", "عدم الحفظ", "without saving",
          "don't save", "dont save", "do not save", "sans enregistrer",
          "ne pas enregistrer", "sin guardar", "no guardar", "nicht speichern" };

    public static bool HasCloseIntent(string? text)
    {
        var n = FastCommands.Normalize(text ?? "");
        return CloseWords.Any(w => n.Contains(FastCommands.Normalize(w)));
    }

    public static bool HasCloseWithoutSaveIntent(string? text)
    {
        var n = FastCommands.Normalize(text ?? "");
        return HasCloseIntent(text) &&
               WithoutSaveWords.Any(w => n.Contains(FastCommands.Normalize(w)));
    }
}

/// <summary>Local file search scoring: filename tokens, never the web.</summary>
public static class FileSearch
{
    public static int Score(string fileName, string query)
    {
        var name = FastCommands.Normalize(Path.GetFileNameWithoutExtension(fileName));
        var q = FastCommands.Normalize(query);
        if (q.Length == 0 || name.Length == 0) return 0;
        if (name == q) return 100;
        if (name.Contains(q)) return 80;
        var tokens = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var hits = tokens.Count(t => name.Contains(t));
        return hits == 0 ? 0 : 40 + 40 * hits / tokens.Length;
    }
}


/// <summary>Pure app-candidate scoring for open_app resolution.</summary>
public static class AppSearch
{
    public static int Score(string candidate, string query)
    {
        var name = FastCommands.Normalize(
            Path.GetFileNameWithoutExtension(candidate ?? ""));
        var q = FastCommands.Normalize(query ?? "");
        if (name.Length == 0 || q.Length == 0) return 0;
        if (name == q) return 100;
        if (name.StartsWith(q) || q.StartsWith(name)) return 88;
        if (name.Contains(q) || q.Contains(name)) return 80;
        var tokens = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var hits = tokens.Count(t => t.Length > 1 && name.Contains(t));
        if (hits > 0) return 45 + 35 * hits / tokens.Length;
        var d = FastCommands.Distance(name, q);
        var limit = Math.Max(name.Length, q.Length) >= 8 ? 2 : 1;
        return d <= limit ? 72 - d * 6 : 0;
    }

    /// <summary>Best candidate only when clearly ahead; close rivals are
    /// returned as ambiguous so the model/user chooses, never a guess.</summary>
    public static (string? Best, List<string> Ambiguous) Pick(
        IEnumerable<string> candidates, string query)
    {
        var scored = candidates.Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(c => (Name: c, Score: Score(c, query)))
            .Where(x => x.Score >= 60)
            .OrderByDescending(x => x.Score).ThenBy(x => x.Name.Length)
            .ToList();
        if (scored.Count == 0) return (null, new());
        var rivals = scored.Where(x => x.Score >= scored[0].Score - 5)
            .Select(x => x.Name).Take(6).ToList();
        return rivals.Count == 1 ? (scored[0].Name, new()) : (null, rivals);
    }
}
