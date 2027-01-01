using System.Globalization;
using System.Text;

namespace AeroPilot.Core;

/// <summary>
/// Exact local commands: whole-utterance match, zero model, zero screenshot.
/// Arabic (dialects), English, French, Spanish. Anything not exact returns null
/// and falls through to the Live router / deep agent — never guessed.
/// </summary>
public static class FastCommands
{
    private static readonly Dictionary<string, string> AppAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        // Office/CapCut: canonical names, NOT bare exe words —
        // AppResolver searches Start Menu + install roots
        // (Microsoft Office\root, LocalAppData\CapCut) and
        // reports honest not_installed (v27, like Adobe v26).
        ["الوورد"] = "Microsoft Word", ["الورد"] = "Microsoft Word",
        ["وورد"] = "Microsoft Word", ["word"] = "Microsoft Word",
        ["winword"] = "Microsoft Word",
        ["microsoft word"] = "Microsoft Word",
        ["الاكسل"] = "Microsoft Excel", ["الإكسل"] = "Microsoft Excel",
        ["اكسل"] = "Microsoft Excel", ["excel"] = "Microsoft Excel",
        ["microsoft excel"] = "Microsoft Excel",
        ["الباوربوينت"] = "Microsoft PowerPoint",
        ["بوربوينت"] = "Microsoft PowerPoint",
        ["باوربوينت"] = "Microsoft PowerPoint",
        ["powerpoint"] = "Microsoft PowerPoint",
        ["microsoft powerpoint"] = "Microsoft PowerPoint",
        ["اوتلوك"] = "Microsoft Outlook",
        ["الأوتلوك"] = "Microsoft Outlook",
        ["outlook"] = "Microsoft Outlook",
        ["microsoft outlook"] = "Microsoft Outlook",
        ["ون نوت"] = "Microsoft OneNote",
        ["onenote"] = "Microsoft OneNote",
        ["microsoft onenote"] = "Microsoft OneNote",
        ["كاب كات"] = "CapCut", ["كابكات"] = "CapCut",
        ["الكاب كات"] = "CapCut", ["capcut"] = "CapCut",
        ["cap cut"] = "CapCut",
        ["المفكرة"] = "notepad", ["المفكره"] = "notepad", ["notepad"] = "notepad",
        ["النوت"] = "notepad", ["نوت"] = "notepad", ["النوت باد"] = "notepad",
        ["نوت باد"] = "notepad", ["نوتباد"] = "notepad",
        ["الكروم"] = "chrome", ["كروم"] = "chrome", ["chrome"] = "chrome",
        ["جوجل كروم"] = "chrome", ["جوجل"] = "chrome",
        ["google chrome"] = "chrome", ["متصفح كروم"] = "chrome",
        ["المتصفح"] = "chrome", ["browser"] = "chrome",
        ["الحاسبة"] = "calc", ["الاله الحاسبه"] = "calc", ["calculator"] = "calc", ["calc"] = "calc",
        ["الملفات"] = "explorer", ["المستكشف"] = "explorer", ["explorer"] = "explorer",
        ["مستكشف الملفات"] = "explorer", ["مستكشف"] = "explorer",
        ["file explorer"] = "explorer", ["files"] = "explorer", ["windows explorer"] = "explorer",
        ["الرسام"] = "mspaint", ["رسام"] = "mspaint", ["paint"] = "mspaint",
        ["microsoft paint"] = "mspaint", ["ms paint"] = "mspaint",
        ["الرسام ثلاثي"] = "mspaint", ["الرسام ثلاثي الابعاد"] = "mspaint",
        ["paint 3d"] = "mspaint",
        ["الواتساب"] = "whatsapp", ["واتساب"] = "whatsapp", ["whatsapp"] = "whatsapp",
        ["اليوتيوب"] = "https://www.youtube.com", ["يوتيوب"] = "https://www.youtube.com",
        ["youtube"] = "https://www.youtube.com",
        ["الاعدادات"] = "ms-settings:", ["الإعدادات"] = "ms-settings:",
        ["إعدادات"] = "ms-settings:", ["اعدادات"] = "ms-settings:",
        ["settings"] = "ms-settings:",
        // Adobe: canonical product names, NOT bare exe words —
        // AppResolver searches Start Menu / Program Files\Adobe
        // for these; "photoshop" alone launches nothing (v26).
        ["فوتوشوب"] = "Adobe Photoshop", ["الفوتوشوب"] = "Adobe Photoshop",
        ["photoshop"] = "Adobe Photoshop",
        ["اليستريتور"] = "Adobe Illustrator", ["الستريتور"] = "Adobe Illustrator",
        ["illustrator"] = "Adobe Illustrator",
        ["بريمير"] = "Adobe Premiere Pro", ["البريمير"] = "Adobe Premiere Pro",
        ["premiere"] = "Adobe Premiere Pro",
        ["premiere pro"] = "Adobe Premiere Pro",
        ["افتر افكتس"] = "Adobe After Effects",
        ["after effects"] = "Adobe After Effects",
        ["ان ديزاين"] = "Adobe InDesign", ["indesign"] = "Adobe InDesign",
        ["اكروبات"] = "Adobe Acrobat", ["acrobat"] = "Adobe Acrobat",
        ["اوديشن"] = "Adobe Audition", ["audition"] = "Adobe Audition",
        ["لايت روم"] = "Adobe Lightroom", ["lightroom"] = "Adobe Lightroom",
        ["media encoder"] = "Adobe Media Encoder",
        ["ميديا انكودر"] = "Adobe Media Encoder",
    };

    private static readonly (string[] Phrases, FastAction Action)[] Exact =
    {
        (new[] { "اغلق بدون حفظ", "أغلق بدون حفظ", "سكر بدون حفظ", "اخرج بدون حفظ", "اغلق النافذة بدون حفظ", "close without saving", "close and don't save", "ferme sans enregistrer", "cierra sin guardar" }, FastAction.CloseWithoutSave),
        (new[] { "كبر النافذة", "كبر النافذه", "تكبير النافذة", "maximize", "maximise", "agrandis la fenetre", "maximiza" }, FastAction.MaximizeWindow),
        (new[] { "صغر النافذة", "صغر النافذه", "تصغير النافذة", "minimize", "minimise", "reduis la fenetre", "minimiza" }, FastAction.MinimizeWindow),
        (new[] { "اغلق النافذة", "أغلق النافذة", "سكر النافذة", "close window", "close the window", "ferme la fenetre", "cierra la ventana" }, FastAction.CloseWindow),
        (new[] { "ارفع الصوت", "علي الصوت", "زود الصوت", "volume up", "louder", "monte le son", "sube el volumen" }, FastAction.VolumeUp),
        (new[] { "اخفض الصوت", "نقص الصوت", "وطي الصوت", "volume down", "quieter", "baisse le son", "baja el volumen" }, FastAction.VolumeDown),
        (new[] { "اكتم الصوت", "اسكت", "mute", "coupe le son", "silencia" }, FastAction.VolumeMute),
        (new[] { "انزل", "انزل تحت", "scroll down", "descends", "baja" }, FastAction.ScrollDown),
        (new[] { "اطلع", "اطلع فوق", "scroll up", "monte", "sube" }, FastAction.ScrollUp),
        (new[] { "تبويب جديد", "صفحة ويب جديدة", "new tab", "nouvel onglet", "nueva pestana" }, FastAction.NewTab),
        (new[] { "صفحة جديدة", "صفحه جديده", "new page", "nouvelle page", "nueva pagina" }, FastAction.NewPage),
        (new[] { "مستند جديد", "وثيقة جديدة", "new document", "nouveau document", "nuevo documento" }, FastAction.NewDocument),
        (new[] { "ارجع", "رجوع", "ارجع للخلف", "ارجع لورا", "ارجع ورا", "العودة", "go back", "back", "retour", "atras" }, FastAction.Back),
        (new[] { "حدث الصفحة", "تحديث", "refresh", "reload", "actualise", "recarga" }, FastAction.Refresh),
        (new[] { "احفظ", "سجل", "save", "enregistre", "guarda" }, FastAction.Save),
        (new[] { "قف", "وقف", "stop", "arrete", "para" }, FastAction.Stop),
    };

    // Keyboard shortcuts: whole utterance -> one chord, executed
    // locally at once. These used to fall to the deep agent, which
    // pressed alt+tab / ctrl+c / ctrl+v / ctrl+z correctly, then
    // re-proposed the same press (weak/no-change verify) until the
    // repeat gate stopped the task as failed. Arabic/EN/FR.
    // «ابحث» alone is ctrl+f; «ابحث عن X» stays web search below,
    // and «جديد» alone is ctrl+n (تبويب/مستند جديد keep their own).
    private static readonly (string[] Phrases, string Keys)[] Shortcuts =
    {
        (new[] { "بدل النافذة", "بدل النافذه", "غير النافذة", "النافذة التالية", "بدل بين النوافذ", "switch window", "next window", "change window", "change de fenetre", "fenetre suivante" }, "alt+tab"),
        (new[] { "انسخ", "نسخ", "copy", "copie", "copier" }, "ctrl+c"),
        (new[] { "الصق", "لصق", "paste", "colle", "coller" }, "ctrl+v"),
        (new[] { "قص", "اقطع", "cut", "coupe", "couper" }, "ctrl+x"),
        (new[] { "تراجع", "undo", "annule", "annuler" }, "ctrl+z"),
        (new[] { "اعادة", "إعادة", "redo", "retablir", "refais" }, "ctrl+y"),
        (new[] { "حدد الكل", "تحديد الكل", "select all", "tout selectionner", "selectionne tout" }, "ctrl+a"),
        (new[] { "ابحث", "بحث", "find", "search", "recherche", "chercher" }, "ctrl+f"),
        (new[] { "جديد", "new", "nouveau" }, "ctrl+n"),
        (new[] { "اطبع", "طباعة", "print", "imprime", "imprimer" }, "ctrl+p"),
    };

    private static readonly string[] OpenPrefixes =
        { "افتح لي", "افتحلي", "افتح", "شغل", "open", "launch", "ouvre", "lance", "abre" };

    private static readonly string[] ClosePrefixes =
        { "اغلق لي", "اغلق", "أغلق", "سكر", "اقفل", "close", "ferme", "cierra" };

    // «افتح مجلد X» / «افتح ملف X»: local file search (open_file
    // workflow), never a web search and never the Live model.
    private static readonly string[] FolderWords =
        { "المجلد", "مجلد", "folder", "dossier", "carpeta" };
    private static readonly string[] FileWords =
        { "الملف", "ملف", "file", "fichier", "archivo" };

    public static string Normalize(string text)
    {
        var s = text.Trim().Trim('.', '!', '?', '؟', '،', ',').ToLowerInvariant();
        // Strip Arabic diacritics/tatweel, unify alef/ya forms for matching only.
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            if (ch is >= 'ً' and <= 'ٟ' || ch == 'ٰ' || ch == 'ـ') continue;
            sb.Append(ch switch { 'إ' or 'أ' or 'آ' => 'ا', 'ى' => 'ي', 'ة' => 'ه', _ => ch });
        }
        s = sb.ToString();
        // Strip Latin accents (pestaña -> pestana, fenêtre -> fenetre).
        var formD = s.Normalize(NormalizationForm.FormD);
        sb.Clear();
        foreach (var ch in formD)
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) sb.Append(ch);
        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    public static FastCommand? TryParse(string? utterance, bool fuzzy = false)
    {
        if (string.IsNullOrWhiteSpace(utterance)) return null;

        // «سوي ملف على سطح المكتب وسميه اسحاق» / «انشئ مجلد اسمه X»:
        // deterministic GUI create workflow, no model round needed.
        // «احذف مجلد اسحاق من سطح المكتب»: deterministic GUI delete
        // workflow (approval in the host), never deep-agent wandering.
        if (FileOps.TryParseDelete(utterance) is { } delete)
            return new FastCommand(
                delete.IsFolder ? FastAction.DeleteFolder : FastAction.DeleteFile,
                delete.Name, Location: delete.Location);

        if (FileOps.TryParseCreate(utterance) is { } create)
            return new FastCommand(
                create.IsFolder ? FastAction.CreateFolder : FastAction.CreateFile,
                create.Name, Location: create.Location, Content: create.Content);

        var text = Normalize(utterance);

        foreach (var (phrases, action) in Exact)
            foreach (var p in phrases)
                if (text == Normalize(p)) return new FastCommand(action);

        foreach (var (phrases, keys) in Shortcuts)
            foreach (var p in phrases)
                if (text == Normalize(p))
                    return new FastCommand(FastAction.PressKeys, keys);

        if (fuzzy)
        {
            // Unique near-miss only (speech typos): never guess between two.
            FastAction? best = null; var bestDist = int.MaxValue; var tied = false;
            foreach (var (phrases, action) in Exact)
                foreach (var p in phrases)
                {
                    var target = Normalize(p);
                    var limit = target.Length >= 10 ? 2 : target.Length >= 5 ? 1 : 0;
                    if (limit == 0) continue;
                    var d = Distance(text, target);
                    if (d > limit) continue;
                    if (d < bestDist) { bestDist = d; best = action; tied = false; }
                    else if (d == bestDist && best != action) tied = true;
                }
            if (best is not null && !tied) return new FastCommand(best.Value);
        }

        // «افتح تبويب جديد»: an open prefix in front of an exact phrase
        // is still that exact phrase (ctrl+t), not an unknown app.
        foreach (var prefix in OpenPrefixes.Concat(ClosePrefixes))
        {
            var p = Normalize(prefix);
            if (!text.StartsWith(p + " ", StringComparison.Ordinal)) continue;
            var rest0 = text[(p.Length + 1)..].Trim();
            foreach (var (phrases, action) in Exact)
                foreach (var phrase in phrases)
                    if (rest0 == Normalize(phrase))
                        return new FastCommand(action);
        }

        // «ابحث في يوتيوب عن قرية العجائب» / «search youtube for X»:
        // direct navigation to the site's own results URL, verified
        // by title/URL in code — never a deep-agent wander through
        // the browser (8 rounds, results -> channel -> Google).
        if (TryParseType(utterance) is { } typeCmd)
            return typeCmd;
        if (TryParseSave(utterance) is { } saveCmd)
            return saveCmd;
        if (TryParseKnownFolder(utterance) is { } knownFolder)
            return knownFolder;
        if (TryParseSearch(utterance) is { } search)
            return search;

        foreach (var prefix in ClosePrefixes)
        {
            var p = Normalize(prefix);
            if (!text.StartsWith(p + " ", StringComparison.Ordinal)) continue;
            var rest = text[(p.Length + 1)..].Trim();
            if (rest.Length == 0) return null;
            // «اغلق الحاسبة» / «اغلق Blockbench»: close that app's
            // window (close_window workflow, title variants resolved
            // there). Known alias or a plain English app name — an
            // unknown Arabic name («اغلق الفيديو») stays deep.
            if (AliasTarget(rest) is { } closeTarget)
                return new FastCommand(FastAction.CloseApp, closeTarget);
            return EnglishAppName(rest) is { } closeName
                ? new FastCommand(FastAction.CloseApp, closeName)
                : null;
        }

        foreach (var prefix in OpenPrefixes)
        {
            var p = Normalize(prefix);
            if (text.StartsWith(p + " ", StringComparison.Ordinal))
            {
                var rest = text[(p.Length + 1)..].Trim();
                if (rest.Length == 0) return null;
                foreach (var (words, location) in new[]
                         { (FolderWords, "folder"), (FileWords, "file") })
                    foreach (var w in words)
                    {
                        var wn = Normalize(w);
                        if (rest == wn) return null;
                        if (rest.StartsWith(wn + " ", StringComparison.Ordinal))
                        {
                            var folderName = rest[(wn.Length + 1)..].Trim();
                            if (location == "folder" &&
                                KnownFolderKey(folderName) is { } knownKey)
                                return new FastCommand(
                                    FastAction.OpenKnownFolder, knownKey);
                            return new FastCommand(FastAction.OpenFile,
                                folderName, Location: location);
                        }
                    }
                // Known app alias -> launch target.
                if (AliasTarget(rest) is { } target)
                    return new FastCommand(FastAction.OpenApp, target);
                // Any plain English app name («افتح Blockbench»,
                // «open Visual Studio Code») is fast too: the
                // executor resolves it via Start Menu / registry /
                // PATH (AppResolver) and verifies the window — no
                // deep-agent model round just to open an app.
                if (EnglishAppName(rest) is { } appName)
                    return new FastCommand(FastAction.OpenApp, appName);
                if (fuzzy)
                {
                    string? hit = null; var tied = false;
                    foreach (var (alias, t) in AppAliases)
                        if (Distance(rest, Normalize(alias)) <= 1)
                        { if (hit is not null && hit != t) tied = true; hit = t; }
                    if (hit is not null && !tied)
                        return new FastCommand(FastAction.OpenApp, hit);
                }
                return null;
            }
        }
        return null;
    }


    private static readonly (string[] Names, string Key)[] KnownFolders =
    {
        (new[] { "التنزيلات", "تنزيلات", "downloads", "download" }, "downloads"),
        (new[] { "المستندات", "مستندات", "documents", "document" }, "documents"),
        (new[] { "سطح المكتب", "desktop" }, "desktop"),
        (new[] { "الصور", "صور", "pictures", "photos" }, "pictures"),
        (new[] { "الموسيقى", "موسيقى", "music" }, "music"),
        (new[] { "الفيديو", "فيديوهات", "videos", "video" }, "videos"),
        (new[] { "المجلد الرئيسي", "الرئيسية", "home" }, "home"),
    };

    internal static string? KnownFolderKey(string normalizedName)
    {
        foreach (var (names, key) in KnownFolders)
            foreach (var n in names)
                if (Normalize(n) == normalizedName) return key;
        return null;
    }

    /// <summary>«روح لمجلد التنزيلات» / «افتح التنزيلات» / "open downloads":
    /// known shell folders open directly in Explorer, no model round
    /// (deep hit the Gemini 429 quota just to navigate there).</summary>
    public static FastCommand? TryParseKnownFolder(string? utterance)
    {
        if (string.IsNullOrWhiteSpace(utterance)) return null;
        var text = Normalize(utterance);
        string[] prefixes =
        {
            "روح لمجلد", "روح الى مجلد", "روح إلى مجلد", "روح ل", "روح",
            "اذهب لمجلد", "اذهب الى", "اذهب إلى", "انتقل لمجلد",
            "انتقل الى", "انتقل إلى", "افتح مجلد", "افتح", "شغل",
            "go to folder", "go to", "open folder", "open",
        };
        foreach (var prefix in prefixes)
        {
            var p = Normalize(prefix);
            if (!text.StartsWith(p + " ", StringComparison.Ordinal)) continue;
            var rest = text[(p.Length + 1)..].Trim();
            foreach (var w in FolderWords)
            {
                var wn = Normalize(w);
                if (rest.StartsWith(wn + " ", StringComparison.Ordinal))
                    rest = rest[(wn.Length + 1)..].Trim();
            }
            if (KnownFolderKey(rest) is { } key)
                return new FastCommand(FastAction.OpenKnownFolder, key);
            // «روح لمجلد مشاريع»: unknown folder name, local search.
            if ((p.Contains(Normalize("مجلد")) || p.Contains("folder")) &&
                rest.Length > 0)
                return new FastCommand(FastAction.OpenFile, rest,
                    Location: "folder");
            return null;
        }
        return null;
    }

    /// <summary>«اكتب اختبار مركب» / «اكتب مرحبا في المفكرة» / "type hello":
    /// literal text typed directly into the foreground editor (or the
    /// named app) via TypeFocus, verified by readback — NO model round.
    /// Deep typing looped 15+ times on field_missing_text and burned
    /// the Gemini free-tier 15/min quota. Composition requests
    /// («اكتب رسالة/كود/مقال...») stay deep: the user wants content
    /// authored, not those words typed.</summary>
    public static FastCommand? TryParseType(string? utterance)
    {
        if (string.IsNullOrWhiteSpace(utterance)) return null;
        var raw = utterance.Trim().Trim('.', '!', '?', '؟');
        string[] verbs =
            { "اكتب لي", "اكتبلي", "اكتب", "type", "write" };
        string? rest = null;
        foreach (var v in verbs)
        {
            // Match the verb on normalized words, keep the user's
            // own spelling for the text that gets typed.
            var vWords = Normalize(v).Split(' ').Length;
            var words = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length <= vWords) continue;
            if (Normalize(string.Join(' ', words.Take(vWords))) !=
                Normalize(v)) continue;
            rest = string.Join(' ', words.Skip(vWords)).Trim();
            break;
        }
        if (string.IsNullOrWhiteSpace(rest)) return null;
        var norm = Normalize(rest);
        string[] compose =
        {
            "رسالة", "رساله", "ايميل", "إيميل", "كود", "برنامج", "مقال",
            "قصة", "قصه", "شعر", "موضوع", "بحث", "تقرير", "سيرة",
            "a message", "an email", "code", "a program", "an essay",
            "a story", "a poem", "a letter",
        };
        foreach (var c in compose)
        {
            var cn = Normalize(c);
            if (norm == cn || norm.StartsWith(cn + " ", StringComparison.Ordinal))
                return null;
        }
        if (norm.StartsWith(Normalize("في") + " ", StringComparison.Ordinal))
            return null; // «اكتب في المفكرة» alone: nothing to type
        // Strip leading pronoun/place fillers pointing to the open window
        // («اكتب فيها Hello World» -> «Hello World», never «فيها Hello World»).
        string[] leadFillers =
        {
            "بداخلها", "بداخله", "داخلها", "داخله", "جواتها", "جواته",
            "جواها", "جواه", "فيها", "فيه", "عليها", "عليه", "هنا",
            "inside it", "in it", "there", "here",
        };
        foreach (var f in leadFillers)
        {
            var fw = Normalize(f).Split(' ');
            var rw = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (rw.Length <= fw.Length) continue;
            if (Normalize(string.Join(' ', rw.Take(fw.Length))) == Normalize(f))
            {
                rest = string.Join(' ', rw.Skip(fw.Length)).Trim();
                break;
            }
        }
        if (string.IsNullOrWhiteSpace(rest)) return null;
        rest = StripQuotes(rest);
        if (string.IsNullOrWhiteSpace(rest)) return null;
        // Trailing «في <known app>»: target hint, not part of the text.
        var words2 = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var take = Math.Min(3, words2.Length - 2); take >= 1; take--)
        {
            var tail = string.Join(' ', words2.Skip(words2.Length - take));
            if (AliasTarget(Normalize(tail)) is null) continue;
            var before = words2[words2.Length - take - 1];
            if (Normalize(before) is not ("في" or "داخل" or "in")) continue;
            var text = StripQuotes(string.Join(' ',
                words2.Take(words2.Length - take - 1)).Trim());
            return text.Length > 0
                ? new FastCommand(FastAction.TypeText, text, Location: tail)
                : null;
        }
        return new FastCommand(FastAction.TypeText, rest);
    }

    private static string StripQuotes(string s)
    {
        s = s.Trim();
        while (s.Length >= 2)
        {
            var pair = (s[0], s[^1]);
            if (pair is ('"', '"') or ('\'', '\'') or ('«', '»') or ('“', '”') or ('‘', '’'))
                s = s[1..^1].Trim();
            else break;
        }
        return s;
    }

    /// <summary>«احفظها على سطح المكتب» / «احفظها باسم تقرير على سطح المكتب» /
    /// "save it to desktop" -> FastAction.Save with Location (and optional
    /// explicit filename in Argument). Plain «احفظ» stays ctrl+s.</summary>
    public static FastCommand? TryParseSave(string? utterance)
    {
        if (string.IsNullOrWhiteSpace(utterance)) return null;
        var raw = utterance.Trim().Trim('.', '!', '?', '؟', '،', ',');
        string[] verbs =
        {
            "احفظها", "احفظه", "احفظهم", "احفظ", "خزنها", "خزنه", "خزن",
            "save it", "save this", "save the file", "save file", "save",
        };
        string? rest = null;
        foreach (var v in verbs)
        {
            var vn = Normalize(v);
            var vw = vn.Split(' ').Length;
            var words = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length <= vw) continue;
            if (Normalize(string.Join(' ', words.Take(vw))) != vn) continue;
            rest = string.Join(' ', words.Skip(vw)).Trim();
            break;
        }
        if (string.IsNullOrWhiteSpace(rest)) return null;
        var norm = Normalize(rest);
        // Strip leading object noun («الملف» / «المستند» / «النوت»).
        foreach (var lead in new[] { "الملف", "ملف", "المستند", "مستند", "النص", "النوت", "المفكرة", "it", "this" })
        {
            var ln = Normalize(lead);
            if (norm.StartsWith(ln + " ", StringComparison.Ordinal))
            {
                var rw = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                rest = string.Join(' ', rw.Skip(1)).Trim();
                norm = Normalize(rest);
                break;
            }
        }
        var location = "";
        string namePart = rest;
        // Extract trailing location («على سطح المكتب» / «في التنزيلات» / «on desktop» / «to downloads»).
        var locations = new (string Phrase, string Key)[]
        {
            ("على سطح المكتب", "desktop"), ("في سطح المكتب", "desktop"), ("بسطح المكتب", "desktop"),
            ("على الديسكتوب", "desktop"), ("في الديسكتوب", "desktop"),
            ("on the desktop", "desktop"), ("to the desktop", "desktop"), ("in the desktop", "desktop"),
            ("on desktop", "desktop"), ("to desktop", "desktop"), ("in desktop", "desktop"), ("desktop", "desktop"),
            ("في المستندات", "documents"), ("على المستندات", "documents"), ("بالمستندات", "documents"),
            ("to documents", "documents"), ("in documents", "documents"), ("on documents", "documents"), ("documents", "documents"),
            ("في التنزيلات", "downloads"), ("على التنزيلات", "downloads"), ("في التحميلات", "downloads"),
            ("to downloads", "downloads"), ("in downloads", "downloads"), ("on downloads", "downloads"), ("downloads", "downloads"),
            ("في المجلد الرئيسي", "home"), ("to home", "home"), ("in home", "home"),
        };
        foreach (var (phrase, key) in locations)
        {
            var pn = Normalize(phrase);
            if (norm == pn) { location = key; namePart = ""; break; }
            if (norm.EndsWith(" " + pn, StringComparison.Ordinal))
            {
                location = key;
                var pWords = pn.Split(' ').Length;
                var rw = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                namePart = rw.Length > pWords ? string.Join(' ', rw.Take(rw.Length - pWords)).Trim() : "";
                break;
            }
            if (norm.StartsWith(pn + " ", StringComparison.Ordinal))
            {
                location = key;
                var pWords = pn.Split(' ').Length;
                var rw = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                namePart = rw.Length > pWords ? string.Join(' ', rw.Skip(pWords)).Trim() : "";
                break;
            }
        }
        // Extract explicit name if present («باسم X» / «اسمه X» / «as X»).
        var name = "";
        if (namePart.Length > 0)
        {
            var npNorm = Normalize(namePart);
            foreach (var marker in new[] { "باسم", "تحت اسم", "اسمه", "اسمها", "وسميه", "وسميها", "as", "named" })
            {
                var mn = Normalize(marker);
                if (!npNorm.StartsWith(mn + " ", StringComparison.Ordinal)) continue;
                var mw = mn.Split(' ').Length;
                var nw = namePart.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                name = StripQuotes(string.Join(' ', nw.Skip(mw)).Trim());
                break;
            }
        }
        // Require at least a location OR an explicit filename so unrelated phrases stay deep.
        if (location.Length == 0 && name.Length == 0) return null;
        return new FastCommand(FastAction.Save, name, Location: location);
    }

    // Known search sites (normalized name -> DirectTools site key).
    private static readonly (string[] Names, string Site)[] SearchSites =
    {
        (new[] { "يوتيوب", "اليوتيوب", "youtube" }, "youtube"),
        (new[] { "جوجل", "google" }, "google"),
        (new[] { "بينج", "bing" }, "bing"),
        (new[] { "جيت هب", "github" }, "github"),
        (new[] { "دك دك جو", "duckduckgo" }, "duckduckgo"),
    };

    private static string? SearchSiteKey(string normalizedSite)
    {
        foreach (var (names, site) in SearchSites)
            foreach (var n in names)
                if (Normalize(n) == normalizedSite) return site;
        // Bare domain («ابحث في example.com عن X»): site: query.
        if (normalizedSite.Contains('.') && !normalizedSite.Contains(' '))
            return normalizedSite;
        return null;
    }

    /// <summary>Explicit web/site search intent -> FastAction.SearchWeb
    /// (Argument=query verbatim, Location=site key). Patterns (ar/en):
    /// «ابحث في &lt;site&gt; عن &lt;q&gt;», «ابحث عن &lt;q&gt; في &lt;site&gt;»,
    /// «ابحث عن &lt;q&gt;» (google), «search &lt;site&gt; for &lt;q&gt;»,
    /// «search for &lt;q&gt; on &lt;site&gt;», «search &lt;q&gt;».
    /// A trailing compound («... واشترك فيها») is NOT a plain search:
    /// it stays deep/compound so the extra goal is not dropped.</summary>
    public static FastCommand? TryParseSearch(string? utterance)
    {
        if (string.IsNullOrWhiteSpace(utterance)) return null;
        var raw = utterance.Trim().Trim('.', '!', '?', '؟', '،', ',');
        var text = Normalize(raw);
        string[] verbs = { "ابحث لي", "ابحث", "دور لي", "دور", "فتش", "search for", "search", "cherche", "busca" };
        string? rest = null;
        foreach (var v in verbs)
        {
            var vn = Normalize(v);
            if (text.StartsWith(vn + " ", StringComparison.Ordinal))
            { rest = text[(vn.Length + 1)..].Trim(); break; }
        }
        if (rest is null || rest.Length == 0) return null;
        // Compound goal after the search: not a plain search.
        foreach (var extra in new[] { " واشترك", " واشتركوا", " وحمل", " ونزل", " وافتح", " ثم ", " وبعدين", " and subscribe", " and download" })
            if (rest.Contains(Normalize(extra))) return null;

        // Query text: recover the user's own words (original spelling)
        // by dropping the same number of leading words the pattern ate.
        string QueryFrom(int unused, string normalizedQuery)
        {
            // Find the query's word sequence inside the raw utterance
            // (normalized comparison) and return the user's spelling.
            var words = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var q = normalizedQuery.Split(' ',
                StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i + q.Length <= words.Length; i++)
                if (q.SequenceEqual(words.Skip(i).Take(q.Length)
                        .Select(w => Normalize(w))))
                    return string.Join(' ', words.Skip(i).Take(q.Length));
            return normalizedQuery;
        }

        // «في <site> عن <q>» / «on <site> for <q>» handled below;
        // «في <site> عن <q>»:
        foreach (var inWord in new[] { "في", "على", "on", "in", "sur", "en" })
        {
            var iw = Normalize(inWord);
            if (!rest.StartsWith(iw + " ", StringComparison.Ordinal)) continue;
            var after = rest[(iw.Length + 1)..].Trim();
            foreach (var about in new[] { "عن", "for", "about" })
            {
                var aw = Normalize(about);
                var marker = " " + aw + " ";
                var idx = after.IndexOf(marker, StringComparison.Ordinal);
                if (idx <= 0) continue;
                var site = SearchSiteKey(after[..idx].Trim());
                var query = after[(idx + marker.Length)..].Trim();
                if (site is not null && query.Length > 0)
                    return new FastCommand(FastAction.SearchWeb,
                        QueryFrom(0, query), Location: site);
            }
            // «ابحث في يوتيوب قرية العجائب» (no عن): first word(s) site.
            var parts = after.Split(' ');
            for (var take = Math.Min(3, parts.Length - 1); take >= 1; take--)
            {
                var site = SearchSiteKey(string.Join(' ', parts.Take(take)));
                if (site is null) continue;
                var query = string.Join(' ', parts.Skip(take)).Trim();
                if (query.Length > 0)
                    return new FastCommand(FastAction.SearchWeb,
                        QueryFrom(0, query), Location: site);
            }
            return null; // «ابحث في الملفات...» local: not web search
        }
        // «search youtube for X» / «ابحث يوتيوب عن X» (no leading in/في).
        foreach (var about in new[] { "عن", "for", "about" })
        {
            var marker = " " + Normalize(about) + " ";
            var idx = rest.IndexOf(marker, StringComparison.Ordinal);
            if (idx <= 0) continue;
            var site = SearchSiteKey(rest[..idx].Trim());
            var query = rest[(idx + marker.Length)..].Trim();
            if (site is not null && query.Length > 0)
                return new FastCommand(FastAction.SearchWeb,
                    QueryFrom(0, query), Location: site);
        }
        // «عن <q> في <site>» / «<q> on <site>» / plain «عن <q>» / «<q>».
        var body = rest;
        foreach (var about in new[] { "عن", "for", "about" })
        {
            var aw = Normalize(about);
            if (body.StartsWith(aw + " ", StringComparison.Ordinal))
            { body = body[(aw.Length + 1)..].Trim(); break; }
        }
        foreach (var inWord in new[] { "في", "على", "on", "in", "sur", "en" })
        {
            var marker = " " + Normalize(inWord) + " ";
            var idx = body.LastIndexOf(marker, StringComparison.Ordinal);
            if (idx <= 0) continue;
            var site = SearchSiteKey(body[(idx + marker.Length)..].Trim());
            var query = body[..idx].Trim();
            if (site is not null && query.Length > 0)
                return new FastCommand(FastAction.SearchWeb,
                    QueryFrom(0, query), Location: site);
        }
        // Plain search: google. But «ابحث عن ملف/مجلد X» is local.
        foreach (var local in new[] { "ملف", "مجلد", "file", "folder" })
            if (body == Normalize(local) ||
                body.StartsWith(Normalize(local) + " ", StringComparison.Ordinal))
                return null;
        return body.Length > 0
            ? new FastCommand(FastAction.SearchWeb, QueryFrom(0, body),
                Location: "google")
            : null;
    }

    internal static int Distance(string a, string b)
    {
        var prev = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var cur = new int[b.Length + 1]; cur[0] = i;
            for (var j = 1; j <= b.Length; j++)
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1),
                    prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            prev = cur;
        }
        return prev[b.Length];
    }

    /// <summary>Alias lookup on normalized forms both sides: the
    /// utterance is normalized (ة-&gt;ه, إ-&gt;ا) but dictionary keys are
    /// written naturally, so a raw TryGetValue missed «الحاسبة».</summary>
    // Generic nouns that are not app names («open the door»,
    // «افتح video»): those stay deep/conversational, never an
    // AppResolver hunt for an app called "door".
    private static readonly HashSet<string> NotAppNames = new()
    {
        "door", "window", "file", "folder", "tab", "page", "document",
        "video", "song", "music", "photo", "picture", "image", "link",
        "website", "site", "channel", "app", "application", "program",
        "it", "this", "that", "them", "menu", "settings page",
    };

    /// <summary>A plain English app name in normalized form:
    /// 1-4 words of Latin letters/digits and . + - _ (Blockbench,
    /// visual studio code, notepad++, 7-zip), optional leading
    /// "the"/"app". Anything else (Arabic unknown names, sentences)
    /// returns null and stays deep — the phrasing gap is closed for
    /// app names, not by guessing at arbitrary utterances.</summary>
    internal static string? EnglishAppName(string normalizedRest)
    {
        var rest = normalizedRest.Trim();
        foreach (var lead in new[] { "the ", "app ", "application " })
            if (rest.StartsWith(lead, StringComparison.Ordinal))
                rest = rest[lead.Length..].Trim();
        if (rest.Length < 2 || NotAppNames.Contains(rest)) return null;
        var words = rest.Split(' ');
        if (words.Length > 4) return null;
        var letters = 0;
        foreach (var ch in rest)
        {
            if (ch is >= 'a' and <= 'z') letters++;
            else if (ch is not ((>= '0' and <= '9') or ' ' or '.' or
                     '+' or '-' or '_' or '#'))
                return null;
        }
        return letters >= 2 ? rest : null;
    }

    internal static string? AliasTarget(string normalizedRest)
    {
        foreach (var (alias, target) in AppAliases)
            if (Normalize(alias) == normalizedRest) return target;
        return null;
    }

    public static bool IsKnownApp(string name) =>
        AliasTarget(Normalize(name)) is not null;

    /// <summary>Launch target for an app name in any language, or the name
    /// itself (shell resolves exe names / protocol URIs).</summary>
    public static string ResolveApp(string name) =>
        AliasTarget(Normalize(name)) ?? name.Trim();
}

