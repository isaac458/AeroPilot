namespace AeroPilot.Core;

/// <summary>
/// Fast/deep split. The voice model is a router, never the executor of record:
/// exact local commands run with no model; conversation/questions stay on the
/// Live stream; anything that must touch the desktop goes to the deep agent
/// on a background thread so voice/UI never freeze.
/// </summary>
public static class Router
{
    private static readonly string[] QuestionHints =
    {
        "وش مكتوب", "واش مكتوب", "ما هذا", "وش هذا", "اشرح", "علاش", "لماذا", "كيفاش",
        "what is", "what's", "explain", "why", "how does", "que vois", "explique",
        "que ves", "explica",
    };

    private static readonly string[] DesktopHints =
    {
        "اضغط", "انقر", "اكتب", "ابحث", "اشترك", "الغاء الاشتراك", "حمل", "ارسل",
        "رتب", "احذف", "انسخ", "الصق", "اختر", "شغل الفيديو", "اوقف الفيديو",
        "افتح", "اغلق", "سكر", "اقفل", "ارسم", "تبويب", "ارجع", "مجلد",
        "click", "type", "search", "subscribe", "download", "send", "delete",
        "open", "close", "draw", "paint", "tab",
        "سوي ملف", "سوي مجلد", "انشئ ملف", "انشئ مجلد", "create a file", "create a folder",
        "copy", "paste", "select", "play", "pause",
        "clique", "ecris", "cherche", "envoie", "supprime",
        "haz clic", "escribe", "busca", "envia", "borra",
    };

    /// <param name="typed">Typed/headless text: there is no Live
    /// conversation to fall back to, so unknown/question text goes to
    /// the deep agent (which can act or answer done/ask) — never
    /// LiveConversation, which typed mode cannot execute and used to
    /// swallow commands like «افتح جوجل كروم» / «ارسم دائرة».</param>
    public static RouteDecision Decide(string? utterance, AppSettings? settings = null,
        bool typed = false)
    {
        if (string.IsNullOrWhiteSpace(utterance))
            return new RouteDecision(RouteKind.AskUser, "empty");

        var fast = settings?.FastLaneEnabled == false ? null
            : FastCommands.TryParse(utterance, settings?.FuzzyMatching ?? false);
        if (fast is not null)
            return new RouteDecision(RouteKind.FastLocal, "exact_local", fast);

        var text = FastCommands.Normalize(utterance);
        var isQuestion = QuestionHints.Any(h => text.Contains(FastCommands.Normalize(h)));
        var isDesktop = DesktopHints.Any(h => text.Contains(FastCommands.Normalize(h)));

        if (isDesktop && !isQuestion)
            return new RouteDecision(RouteKind.DeepAgent, "desktop_task");
        if (isQuestion && !isDesktop)
            return typed
                ? new RouteDecision(RouteKind.DeepAgent, "typed_question_deep")
                : new RouteDecision(RouteKind.LiveConversation, "question");
        if (isDesktop && isQuestion)
            return new RouteDecision(RouteKind.DeepAgent, "desktop_task_with_question");

        // Unknown: voice lets the Live model decide via its delegate
        // tool; typed/headless has no Live, so deep is the default.
        return typed
            ? new RouteDecision(RouteKind.DeepAgent, "typed_default_deep")
            : new RouteDecision(RouteKind.LiveConversation, "model_decides");
    }
}
