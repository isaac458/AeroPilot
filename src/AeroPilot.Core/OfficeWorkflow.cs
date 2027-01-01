using System.Text.RegularExpressions;

namespace AeroPilot.Core;

/// <summary>v65 Word: screenshot title+paragraph large/white with old duplicate below — colour never applied, paragraph inherited 28pt, Ctrl+Space insufficient. Fix: clean document (Ctrl+N / select-all-delete), size+colour at caret before title via Font Colour MAIN button when its value is the colour, then size12+automatic/black before paragraph; verify OCR title large + paragraph small + red pixels in title region. v64 Word: live screenshot had title+paragraph present
/// but small/black, font-size edit read 28 and Font Color button
/// value red — formatting was applied AFTER typing while the
/// title selection was lost, so it hit an empty caret. Fix order:
/// set size+color at the caret BEFORE typing the title (or
/// re-select an existing title line and verify), and verify
/// title/body + title height from OCR words, because the Page 1
/// content Edit UIA value is empty. v62 deterministic Microsoft Office workflows. Live
/// failures: Word model typed into the "Blank document" start-screen
/// list (verified=False yet counted ok) and Excel model sent a
/// 24-action batch (batch_too_long), pasted 102 chars into the
/// formula bar twice, then hit 503. Writing a title/table is
/// mechanical: code clicks Blank document/workbook first, waits for
/// the editor/grid, types with Tab/Enter navigation, formats via
/// ribbon UIA/keyboard, and verifies document/cell text from UIA
/// before saying done. Pure parse/verify helpers here; DeepAgent
/// owns clicks/keys.</summary>
public static class OfficeWorkflow
{
    private static string N(string? s) =>
        FastCommands.Normalize(s ?? "");

    public sealed record WordTask(string Title, string Body,
        int TitleSize, string Color, bool Enlarge);
    public sealed record ExcelTask(string[] Headers,
        (string Label, int Amount)[] Rows, bool Sum,
        string SumLabel = "المجموع")
    {
        public int Total => Rows.Sum(r => r.Amount);
        public string SumFormula =>
            $"=SUM(B2:B{Rows.Length + 1})";
    }

    private static readonly (string Ar, string En)[] Colors =
    {
        ("احمر", "Red"), ("ازرق", "Blue"), ("اخضر", "Green"),
        ("اصفر", "Yellow"), ("اسود", "Black"), ("برتقالي", "Orange"),
        ("بنفسجي", "Purple"),
    };

    /// <summary>Parse a Word write task (ar/en): «اكتب عنوان تقرير
    /// اليوم وكبره ولونه احمر واكتب فقرة تحته» / "write title Daily
    /// report, make it bigger and red, add a paragraph". Null when
    /// no title/text can be extracted (model fallback).</summary>
    public static WordTask? ParseWord(string request)
    {
        var n = N(request);
        var isWord = n.Contains("وورد") || n.Contains("word") ||
            n.Contains("مستند") || n.Contains("document");
        if (!isWord) return null;
        if (!(n.Contains("اكتب") || n.Contains("write") ||
              n.Contains("عنوان") || n.Contains("title")))
            return null;

        string title = "";
        var m = Regex.Match(request,
            @"(?:عنوان|title)\s+(.+?)(?=\s+(?:و?كبر|و?لون|و?اكتب|و?حط|make|and\s|،|,|$))",
            RegexOptions.IgnoreCase);
        if (m.Success) title = m.Groups[1].Value.Trim(' ', '،', ',');
        if (title.Length == 0)
        {
            m = Regex.Match(request,
                @"(?:اكتب|write)\s+(.+?)(?=\s+(?:في|in)\s+(?:الوورد|word)|$)",
                RegexOptions.IgnoreCase);
            if (m.Success)
                title = m.Groups[1].Value.Trim(' ', '،', ',');
        }
        if (title.Length == 0 || title.Length > 80) return null;

        var enlarge = n.Contains("كبر") || n.Contains("bigger") ||
            n.Contains("larger") || n.Contains("عنوان");
        var size = 28;
        var sm = Regex.Match(n, @"(?:حجم|size|خط)\s*(\d{1,2})");
        if (sm.Success &&
            int.TryParse(sm.Groups[1].Value, out var parsed) &&
            parsed is >= 8 and <= 72)
            size = parsed;

        var color = "";
        foreach (var (ar, en) in Colors)
            if (n.Contains(ar) || n.Contains(en.ToLowerInvariant()))
                color = en;

        var wantsBody = n.Contains("فقره") || n.Contains("paragraph") ||
            n.Contains("تحته") || n.Contains("below");
        var arabic = request.Any(c => c is >= '؀' and <= 'ۿ');
        var body = !wantsBody ? "" : arabic
            ? "هذه فقرة مكتوبة تحت العنوان كما طلبت، ويمكن تعديلها بحرية."
            : "This paragraph was written below the title as requested, and it can be edited freely.";
        return new WordTask(title, body, size, color, enlarge);
    }

    private static readonly Dictionary<string, int> RowCounts = new()
    {
        ["صف"] = 1, ["صفين"] = 2, ["ثلاث"] = 3, ["ثلاثه"] = 3,
        ["اربعه"] = 4, ["اربع"] = 4, ["خمسه"] = 5, ["خمس"] = 5,
        ["one"] = 1, ["two"] = 2, ["three"] = 3, ["four"] = 4,
        ["five"] = 5,
    };

    /// <summary>Parse an Excel table task (ar/en): «جدول مصاريف فيه
    /// الاسم والمبلغ وحط ثلاث صفوف واحسب المجموع». Headers from
    /// «فيه X وY» when present, else الاسم/المبلغ; sample rows are
    /// generated when the user gave no data (amounts 100,200,… so
    /// the SUM is independently checkable).</summary>
    public static ExcelTask? ParseExcel(string request)
    {
        var n = N(request);
        var isExcel = n.Contains("اكسل") || n.Contains("excel") ||
            n.Contains("جدول") || n.Contains("table") ||
            n.Contains("spreadsheet");
        if (!isExcel) return null;
        if (!(n.Contains("جدول") || n.Contains("table") ||
              n.Contains("مجموع") || n.Contains("sum") ||
              n.Contains("صفوف") || n.Contains("rows")))
            return null;

        var arabic = request.Any(c => c is >= '؀' and <= 'ۿ');
        string[] headers = arabic
            ? new[] { "الاسم", "المبلغ" }
            : new[] { "Name", "Amount" };
        var hm = Regex.Match(request,
            @"(?:فيه|فيها|columns?|headers?)\s+(.+?)\s+(?:و|and)\s+(\S+)",
            RegexOptions.IgnoreCase);
        if (hm.Success)
        {
            var h1 = hm.Groups[1].Value.Trim();
            var h2 = hm.Groups[2].Value.Trim(' ', '،', ',');
            // «فيه الاسم والمبلغ»: the و is glued to the second
            // header in Arabic; the regex above needs a spaced و,
            // so also try the glued form.
            if (h1.Length is > 0 and <= 30 && h2.Length is > 0 and <= 30)
                headers = new[] { h1, h2 };
        }
        else
        {
            var gm = Regex.Match(request,
                @"فيه\s+(\S+)\s+و(\S+)");
            if (gm.Success)
                headers = new[]
                {
                    gm.Groups[1].Value,
                    gm.Groups[2].Value.Trim(' ', '،', ','),
                };
        }

        var rows = 3;
        foreach (var (word, count) in RowCounts)
            if (n.Split(' ').Contains(word) &&
                (n.Contains("صف") || n.Contains("row")))
                rows = count;
        var dm = Regex.Match(n, @"(\d+)\s*(?:صفوف|صف|rows?)");
        if (dm.Success &&
            int.TryParse(dm.Groups[1].Value, out var d) &&
            d is >= 1 and <= 20)
            rows = d;

        var labels = arabic
            ? new[] { "طعام", "مواصلات", "تسوق", "فواتير", "أخرى" }
            : new[] { "Food", "Transport", "Shopping", "Bills", "Other" };
        var data = Enumerable.Range(0, rows)
            .Select(i => (labels[i % labels.Length], (i + 1) * 100))
            .ToArray();
        var sum = n.Contains("مجموع") || n.Contains("sum") ||
            n.Contains("total") || n.Contains("احسب");
        return new ExcelTask(headers, data, sum,
            arabic ? "المجموع" : "Total");
    }

    /// <summary>v63: a compound Word/Excel request must be routed
    /// as ONE office task from the full text. Splitting first turned
    /// «اكتب عنوان…» into a fast_type clause that typed into the
    /// Blank-document list and never reached this workflow.</summary>
    public static bool IsOfficeTask(string? request) =>
        !string.IsNullOrWhiteSpace(request) &&
        (ParseWord(request) is not null ||
         ParseExcel(request) is not null);

    public static bool IsWordTask(string? request) =>
        !string.IsNullOrWhiteSpace(request) &&
        ParseWord(request) is not null;

    /// <summary>Clauses that belong to the office task itself
    /// (open/write/title/body/format/table/sum), as opposed to an
    /// unrelated compound step that must still run afterwards.</summary>
    public static bool IsOfficeClause(string clause)
    {
        var n = N(clause);
        return new[]
        {
            "وورد", "word", "اكسل", "excel", "اكتب", "write",
            "عنوان", "title", "فقره", "paragraph", "جدول", "table",
            "مجموع", "sum", "total", "صفوف", "rows", "كبر", "لون",
            "احمر", "red", "bigger", "larger",
        }.Any(h => n.Contains(N(h)));
    }

    public static readonly string[] BlankDocumentLabels =
        { "Blank document", "مستند فارغ", "Blank Document" };
    public static readonly string[] BlankWorkbookLabels =
        { "Blank workbook", "مصنف فارغ", "Blank Workbook" };

    public static BbElement? FindBlank(IReadOnlyList<BbElement> els,
        bool excel) =>
        els.FirstOrDefault(e => e.Enabled && e.Width > 0 &&
            (excel ? BlankWorkbookLabels : BlankDocumentLabels)
                .Any(l => N(e.Name) == N(l) ||
                          N(e.Name).StartsWith(N(l))));

    /// <summary>Word editor ready: a large Document/Edit surface and
    /// no Blank-document start list. Typing before this is the v61
    /// failure (text into the template list).</summary>
    public static bool WordEditorReady(IReadOnlyList<BbElement> els) =>
        FindBlank(els, excel: false) is null &&
        els.Any(e => e.Width > 300 && e.Height > 150 &&
            (e.Role.Contains("Document",
                 StringComparison.OrdinalIgnoreCase) ||
             e.Role.Contains("Edit",
                 StringComparison.OrdinalIgnoreCase)));

    /// <summary>Excel grid ready: Name Box / formula bar present and
    /// no Blank-workbook start screen.</summary>
    public static bool ExcelGridReady(IReadOnlyList<BbElement> els) =>
        FindBlank(els, excel: true) is null &&
        els.Any(e => N(e.Name).Contains("name box") ||
                     N(e.Name).Contains("مربع الاسم") ||
                     N(e.Name).Contains("formula") ||
                     e.Role.Contains("DataGrid",
                         StringComparison.OrdinalIgnoreCase) ||
                     e.Role.Contains("Table",
                         StringComparison.OrdinalIgnoreCase));

    private static bool AnyText(IReadOnlyList<BbElement> els,
        string text) =>
        els.Any(e => N(e.Name).Contains(N(text)) ||
                     N(e.Value).Contains(N(text)));

    public static bool WordTitlePresent(
        IReadOnlyList<BbElement> els, WordTask task) =>
        WordEditorReady(els) && AnyText(els, task.Title);

    public static bool WordBodyPresent(
        IReadOnlyList<BbElement> els, WordTask task) =>
        task.Body.Length == 0 ||
        (WordEditorReady(els) && AnyText(els, task.Body[..20]));

    /// <summary>Word done only when the editor (not the Blank
    /// start list) is ready and title/body read back from UIA.</summary>
    public static bool WordVerified(IReadOnlyList<BbElement> els,
        WordTask task) =>
        WordTitlePresent(els, task) && WordBodyPresent(els, task);

    private static bool IsCell(BbElement e)
    {
        var role = e.Role ?? "";
        return role.Contains("DataItem",
                   StringComparison.OrdinalIgnoreCase) ||
               role.Contains("Cell",
                   StringComparison.OrdinalIgnoreCase) ||
               role.Equals("DataGridCell",
                   StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Exact cell texts only. The live A1 was polluted by
    /// an old formula-bar paste («الاسمالاسالمبلغ…{tab}…»): a
    /// substring search finds الاسم inside that garbage, so headers
    /// must equal a whole cell value, in a cell role — never the
    /// formula bar / name box (Edit) or a container.</summary>
    public static HashSet<string> ExactCellTexts(
        IReadOnlyList<BbElement> els) =>
        els.Where(IsCell)
            .SelectMany(e => new[] { e.Name, e.Value })
            .Select(v => N(v).Trim())
            .Where(v => v.Length > 0)
            .ToHashSet();

    public static IReadOnlyList<string> ExcelMissing(
        IReadOnlyList<BbElement> els, ExcelTask task)
    {
        var cells = ExactCellTexts(els);
        var wanted = task.Headers
            .Concat(task.Rows.Select(r => r.Label))
            .Concat(task.Rows.Select(r => r.Amount.ToString()))
            .Concat(task.Sum
                ? new[] { task.SumLabel, task.Total.ToString() }
                : Array.Empty<string>());
        return wanted.Where(w => !cells.Contains(N(w).Trim()))
            .Distinct().ToList();
    }

    /// <summary>Excel done only when exact header cells, every row
    /// label+amount cell and the sum label+total cell read back.</summary>
    public static bool ExcelVerified(IReadOnlyList<BbElement> els,
        ExcelTask task) => ExcelMissing(els, task).Count == 0;

    /// <summary>Ribbon font-size edit: small Edit whose value is a
    /// plain number in the top ribbon band.</summary>
    public static BbElement? FindFontSizeEdit(
        IReadOnlyList<BbElement> els) =>
        els.FirstOrDefault(e => e.Enabled && e.Y < 220 &&
            e.Width is > 20 and < 90 &&
            e.Role.Contains("Edit", StringComparison.OrdinalIgnoreCase) &&
            double.TryParse(e.Value, out var v) && v is >= 6 and <= 72);

    public static BbElement? FindRibbonButton(
        IReadOnlyList<BbElement> els, params string[] names) =>
        els.FirstOrDefault(e => e.Enabled && e.Width > 0 &&
            names.Any(nm => N(e.Name) == N(nm) ||
                            N(e.Name).StartsWith(N(nm))));

    /// <summary>v64: format must be set at the caret BEFORE the
    /// title is typed; applying it after typing lost the selection
    /// live (size edit read 28, title stayed 12pt black).</summary>
    public static bool FormatBeforeTyping(WordTask task) =>
        task.Enlarge || task.Color.Length > 0;

    private static string[] Tokens(string text) =>
        N(text).Split(new[] { ' ', '،', ',', '.', '؛', ';' },
            StringSplitOptions.RemoveEmptyEntries);

    // ---- v68: visually perfect Word was rejected and the format
    // retry broke it. Live: title_height=37 body_height=12
    // red_pixels=721 (large red title + small body, screenshot
    // perfect) but ocr=False full=False — exact-token OCR missed
    // an Arabic word (joined تقريراليوم, dropped ة, ي/ى, one
    // misread letter), so the host re-selected and re-formatted a
    // correct document. Verification is now composite: fuzzy/
    // partial Arabic OCR coverage + title/body heights + red
    // pixels + UIA status-bar word count. When red+heights are
    // already right, accept — and never format-retry.

    /// <summary>OCR token cleanup beyond Normalize: strip RTL/
    /// bidi marks and punctuation OCR glues to Arabic words.</summary>
    private static string OcrClean(string? s) =>
        N(new string((s ?? "").Where(c =>
            c is not ('\u200e' or '\u200f' or '\u202a' or '\u202b'
                or '\u202c' or '\ufeff') &&
            !char.IsPunctuation(c)).ToArray()));

    private static int EditDistance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (var j = 0; j <= b.Length; j++) d[0, j] = j;
        for (var i = 1; i <= a.Length; i++)
            for (var j = 1; j <= b.Length; j++)
                d[i, j] = Math.Min(
                    Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1),
                    d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        return d[a.Length, b.Length];
    }

    /// <summary>One expected token vs one OCR word, tolerant of
    /// Arabic OCR errors: exact, joined words (تقريراليوم
    /// contains تقرير), dropped ال, one misread letter (تحث for
    /// تحت, مكتوب for مكتوبة), two for long words.</summary>
    public static bool OcrTokenFuzzyMatch(string token, string ocrWord)
    {
        var t = OcrClean(token);
        var w = OcrClean(ocrWord);
        if (t.Length == 0 || w.Length == 0) return false;
        if (t == w) return true;
        if (t.Length >= 3 && w.Contains(t)) return true;
        if (w.Length >= 3 && t.Contains(w) &&
            w.Length >= t.Length - 1) return true;
        var tNoAl = t.StartsWith("ال") && t.Length > 4 ? t[2..] : t;
        var wNoAl = w.StartsWith("ال") && w.Length > 4 ? w[2..] : w;
        if (tNoAl == wNoAl) return true;
        var limit = t.Length >= 7 ? 2 : t.Length >= 3 ? 1 : 0;
        return limit > 0 &&
            (EditDistance(t, w) <= limit ||
             EditDistance(tNoAl, wNoAl) <= limit);
    }

    /// <summary>Fraction of expected tokens found in OCR words
    /// (fuzzy). Partial evidence: one misread Arabic word no
    /// longer zeroes the whole verification.</summary>
    public static double OcrCoverage(
        IReadOnlyList<CapCutWorkflow.OcrWord> words, string text)
    {
        var tokens = Tokens(text);
        if (tokens.Length == 0) return 1;
        var hit = tokens.Count(t =>
            words.Any(w => OcrTokenFuzzyMatch(t, w.Text)));
        return (double)hit / tokens.Length;
    }

    public static bool OcrTextPresentFuzzy(
        IReadOnlyList<CapCutWorkflow.OcrWord> words, string text) =>
        OcrCoverage(words, text) >= 0.5;

    /// <summary>OCR words matching any token of the text, fuzzy
    /// (order-free: Arabic RTL OCR may read اليوم before تقرير).
    /// Heights/region/reselect use this, so a misread letter does
    /// not lose the title box.</summary>
    public static List<CapCutWorkflow.OcrWord> OcrTokenWords(
        IReadOnlyList<CapCutWorkflow.OcrWord> words, string text)
    {
        var tokens = Tokens(text);
        return words.Where(w => tokens.Any(t =>
            OcrTokenFuzzyMatch(t, w.Text))).ToList();
    }

    public static bool OcrTextPresent(
        IReadOnlyList<CapCutWorkflow.OcrWord> words, string text)
    {
        var tokens = Tokens(text);
        if (tokens.Length == 0) return true;
        var seen = words.Select(w => N(w.Text)).ToHashSet();
        return tokens.All(seen.Contains);
    }

    /// <summary>Title/body verified from OCR: every title token and
    /// the first body tokens on screen. UIA Page-content value is
    /// empty live, so UIA-only verification is not enough.</summary>
    public static bool WordVerifiedOcr(
        IReadOnlyList<CapCutWorkflow.OcrWord> words, WordTask task) =>
        OcrTextPresent(words, task.Title) &&
        (task.Body.Length == 0 || OcrTextPresent(words,
            string.Join(" ", Tokens(task.Body).Take(4))));

    /// <summary>Largest OCR box height among title tokens; a 28pt
    /// title is ~35px+, the failed 12pt title ~16px.</summary>
    public static int TitleOcrHeight(
        IReadOnlyList<CapCutWorkflow.OcrWord> words, WordTask task) =>
        OcrTokenWords(words, task.Title)
            .Select(w => w.Height).DefaultIfEmpty(0).Max();

    public static bool TitleLooksLarge(
        IReadOnlyList<CapCutWorkflow.OcrWord> words, WordTask task) =>
        !task.Enlarge || TitleOcrHeight(words, task) >= 26;

    /// <summary>Full Word verification: OCR title/body present and,
    /// when enlargement was asked, title boxes actually tall.
    /// Font-size edit value alone never verifies (it read 28 while
    /// the title was 12pt).</summary>
    public static bool WordVerifiedFull(
        IReadOnlyList<BbElement> els,
        IReadOnlyList<CapCutWorkflow.OcrWord> words, WordTask task) =>
        WordEditorReady(els) && WordVerifiedOcr(words, task) &&
        TitleLooksLarge(words, task) && ParagraphLooksSmall(words, task);

    /// <summary>v65: paragraph size after a large title. Ctrl+Space
    /// alone left the body at 28pt live; size must be set explicitly.</summary>
    public const int BodySize = 12;

    public static int BodyOcrHeight(
        IReadOnlyList<CapCutWorkflow.OcrWord> words, WordTask task) =>
        task.Body.Length == 0 ? 0
            : OcrTokenWords(words,
                  string.Join(" ", Tokens(task.Body).Take(6)))
                .Select(w => w.Height).DefaultIfEmpty(0).Max();

    /// <summary>Body small: OCR boxes clearly shorter than title
    /// (12pt ~15px vs 28pt ~38px) and under the large threshold.</summary>
    public static bool ParagraphLooksSmall(
        IReadOnlyList<CapCutWorkflow.OcrWord> words, WordTask task)
    {
        if (task.Body.Length == 0) return true;
        var body = BodyOcrHeight(words, task);
        if (body == 0) return false;
        if (body >= 26) return false;
        var title = TitleOcrHeight(words, task);
        return !task.Enlarge || title == 0 || body * 3 <= title * 2;
    }

    /// <summary>Bounding box of title OCR words, padded, for the
    /// red-pixel check. Null when title not on screen.</summary>
    public static (int X, int Y, int W, int H)? TitleRegion(
        IReadOnlyList<CapCutWorkflow.OcrWord> words, WordTask task)
    {
        var tw = OcrTokenWords(words, task.Title);
        if (tw.Count == 0) return null;
        var x = Math.Max(0, tw.Min(w => w.X) - 6);
        var y = Math.Max(0, tw.Min(w => w.Y) - 6);
        var r = tw.Max(w => w.X + w.Width) + 6;
        var b = tw.Max(w => w.Y + w.Height) + 6;
        return (x, y, r - x, b - y);
    }

    /// <summary>Strong red text pixel (Word red ~255,0,0; white
    /// page and black text never match, spellcheck squiggle is
    /// thin so a count threshold separates real red title).</summary>
    public static bool IsRedPixel(int r, int g, int b) =>
        r >= 150 && r - g >= 80 && r - b >= 80;

    public const int RedPixelThreshold = 60;

    public static bool TitleLooksRed(int redPixels, WordTask task) =>
        task.Color != "Red" || redPixels >= RedPixelThreshold;

    /// <summary>Font Colour split button: main part applies the
    /// colour shown in its Value (live Value=Red); clicking the
    /// dropdown arrow only opened a palette that never applied.
    /// True when main-button click applies the wanted colour.</summary>
    public static bool FontColorMainApplies(BbElement? fc, string color) =>
        fc is not null && color.Length > 0 &&
        N(fc.Value).Contains(N(color));

    // ---- v67: colour path must never skip silently. Live v66:
    // title_height=37 body_height=12 (size path worked) but
    // red_pixels=0 and NO font_color log line at all — the old
    // code only logged inside `if (fc is not null)`, so a
    // Font Color button the exact-name search missed (different
    // UIA name / disabled / zero bounds / snapshot truncation)
    // skipped colour with zero evidence. Host now logs every
    // step, opens the dropdown arrow, clicks the swatch by
    // UIA name/tooltip/geometry, falls back to ribbon keytips
    // (Alt+H, F, C), verifies red pixels and retries on the
    // re-selected title.

    /// <summary>Synonyms for a colour in palette UIA names
    /// (en/ar), including Automatic for the body reset.</summary>
    public static string[] ColorSynonyms(string color) => color switch
    {
        "Red" => new[] { "red", "احمر" },
        "Blue" => new[] { "blue", "ازرق" },
        "Green" => new[] { "green", "اخضر" },
        "Yellow" => new[] { "yellow", "اصفر" },
        "Black" => new[] { "black", "اسود" },
        "Orange" => new[] { "orange", "برتقالي" },
        "Purple" => new[] { "purple", "بنفسجي" },
        "Automatic" => new[] { "automatic", "تلقائي" },
        _ => new[] { N(color) },
    };

    /// <summary>Font Color split button, tolerant of UIA naming:
    /// "Font Color", "Font Colour", "Text Color", «لون الخط»,
    /// with or without a trailing colour/tooltip suffix, in the
    /// ribbon band. When UIA exposes main + arrow as two
    /// elements with the same name, the rightmost (arrow) wins —
    /// the host clicks its right edge to open the palette.
    /// Disabled/zero-bound matches are still returned so the
    /// host can log them instead of skipping silently.</summary>
    public static BbElement? FindFontColorButton(
        IReadOnlyList<BbElement> els)
    {
        bool IsMatch(BbElement e)
        {
            var n = N(e.Name);
            return e.Y < 280 &&
                ((n.Contains("font") &&
                  (n.Contains("color") || n.Contains("colour"))) ||
                 (n.Contains("text") &&
                  (n.Contains("color") || n.Contains("colour"))) ||
                 n.Contains("لون الخط") || n.Contains("لون النص"));
        }
        var matches = els.Where(IsMatch).ToList();
        if (matches.Count == 0) return null;
        // Prefer enabled with bounds; among those, rightmost.
        return matches
            .OrderByDescending(e => e.Enabled && e.HasBounds)
            .ThenByDescending(e => e.X)
            .First();
    }

    /// <summary>Diagnostic candidates for the log when the button
    /// is not found: ribbon-band elements mentioning font/colour
    /// so the next live run shows what UIA actually exposed.</summary>
    public static IReadOnlyList<string> RibbonColorCandidates(
        IReadOnlyList<BbElement> els) =>
        els.Where(e => e.Y < 280 &&
                new[] { "font", "color", "colour", "لون", "red",
                        "احمر", "automatic" }
                    .Any(h => N(e.Name).Contains(h) ||
                              N(e.Value).Contains(h)))
            .Take(12)
            .Select(e => $"{e.Name}|{e.Value}|{e.Role}" +
                         $"@{e.X},{e.Y},{e.Width}x{e.Height}" +
                         (e.Enabled ? "" : "|disabled"))
            .ToList();

    /// <summary>Dropdown-arrow click point: right edge of the
    /// split button, vertically centred. Clicking the centre
    /// would apply the main-button colour instead of opening
    /// the palette.</summary>
    public static (int X, int Y) DropdownArrowPoint(BbElement fc) =>
        (fc.X + Math.Max(2, fc.Width - 4), fc.CenterY);

    /// <summary>Palette open evidence: Theme/Standard/More
    /// Colors labels (en/ar) or a grid of small swatches below
    /// the ribbon.</summary>
    public static bool PaletteOpened(IReadOnlyList<BbElement> els) =>
        els.Any(e => new[] { "theme colors", "standard colors",
                             "more colors", "الوان النسق",
                             "الوان قياسيه", "الوان اضافيه" }
                .Any(h => N(e.Name).Contains(N(h)))) ||
        els.Count(e => e.Width is >= 10 and <= 36 &&
                       e.Height is >= 10 and <= 36 &&
                       e.Y >= 90) >= 20;

    private static bool SwatchNameMatches(BbElement e, string color)
    {
        var syns = ColorSynonyms(color);
        foreach (var raw in new[] { e.Name, e.Value })
        {
            var n = N(raw);
            if (n.Length == 0) continue;
            // "Dark Red" / "Light Red" / «أحمر داكن» are NOT Red.
            if (n.Contains("dark") || n.Contains("light") ||
                n.Contains("داكن") || n.Contains("فاتح"))
                continue;
            var tokens = n.Split(new[] { ' ', ',', '،', '(', ')' },
                StringSplitOptions.RemoveEmptyEntries);
            if (syns.Any(s => tokens.Contains(N(s)))) return true;
        }
        return false;
    }

    /// <summary>Colour swatch in the open palette by UIA
    /// name/tooltip (Name or Value), exact token only — Dark
    /// Red never satisfies Red. Small square preferred, then
    /// nearest the anchor (the dropdown button). Automatic is
    /// the wide row at the palette top, so size is not required
    /// for it.</summary>
    public static BbElement? FindColorSwatch(
        IReadOnlyList<BbElement> els, string color,
        int anchorX, int anchorY) =>
        els.Where(e => e.Enabled && e.HasBounds &&
                       e.Y >= anchorY - 20 &&
                       SwatchNameMatches(e, color))
            .OrderByDescending(e => color == "Automatic" ||
                (e.Width is >= 8 and <= 48 &&
                 e.Height is >= 8 and <= 48))
            .ThenBy(e => Math.Abs(e.CenterX - anchorX) +
                         Math.Abs(e.CenterY - anchorY))
            .FirstOrDefault();

    /// <summary>Geometry fallback for Red when swatches expose
    /// no names: the palette is a 10-wide Theme grid (6 rows)
    /// above a 10-wide Standard row; Standard order is Dark
    /// Red, Red, Orange, Yellow, Light Green, Green, Light
    /// Blue, Blue, Dark Blue, Purple. With >=7 full rows of
    /// small squares below the anchor, Red is the 2nd square
    /// of the 7th row. Null on any other shape — never guess.</summary>
    public static BbElement? FindStandardRedByGeometry(
        IReadOnlyList<BbElement> els, int anchorX, int anchorY)
    {
        var squares = els.Where(e => e.Enabled &&
                e.Width is >= 10 and <= 36 &&
                e.Height is >= 10 and <= 36 &&
                e.Y > anchorY &&
                e.X >= anchorX - 120 && e.X <= anchorX + 420)
            .OrderBy(e => e.Y).ThenBy(e => e.X).ToList();
        var rows = new List<List<BbElement>>();
        foreach (var s in squares)
        {
            var row = rows.LastOrDefault();
            if (row is null || Math.Abs(s.Y - row[0].Y) > 8)
                rows.Add(row = new List<BbElement>());
            row.Add(s);
        }
        var full = rows.Where(r => r.Count >= 8)
            .Select(r => r.OrderBy(e => e.X).ToList()).ToList();
        return full.Count >= 7 ? full[6][1] : null;
    }

    /// <summary>Retry colour on the re-selected title when the
    /// title is on screen, large enough, but red pixels are
    /// missing — the exact v66 state (37px title, 0 red).</summary>
    public static bool NeedsColorRetry(int redPixels,
        WordTask task, bool titlePresent) =>
        titlePresent && task.Color == "Red" &&
        redPixels < RedPixelThreshold;

    /// <summary>Expected document word count (title + body) for
    /// the status-bar cross-check. The workflow starts from a
    /// clean document, so the count should match closely.</summary>
    public static int ExpectedWordCount(WordTask task) =>
        Tokens(task.Title).Length + Tokens(task.Body).Length;

    /// <summary>Word count from the UIA status bar («11 words» /
    /// «11 كلمة», Arabic-Indic digits included). Null when the
    /// status bar exposes none — absence never blocks by itself.</summary>
    public static int? StatusWordCount(IReadOnlyList<BbElement> els)
    {
        foreach (var e in els)
        foreach (var raw in new[] { e.Name, e.Value })
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var s = new string(raw.Select(c =>
                c is >= '٠' and <= '٩' ? (char)('0' + c - '٠') : c)
                .ToArray());
            var m = Regex.Match(N(s),
                @"(\d+)\s*(?:words?|كلمه|كلمات)\b|(?:words?|كلمات)\s*[:：]?\s*(\d+)");
            if (!m.Success) continue;
            var g = m.Groups[1].Success ? m.Groups[1] : m.Groups[2];
            if (int.TryParse(g.Value, out var n) && n > 0)
                return n;
        }
        return null;
    }

    public static bool WordCountMatches(
        IReadOnlyList<BbElement> els, WordTask task) =>
        StatusWordCount(els) is { } n &&
        Math.Abs(n - ExpectedWordCount(task)) <= 2;

    /// <summary>Title large (when asked) and body small (when
    /// present), from OCR box heights — the v68 live shape
    /// title 37 / body 12.</summary>
    public static bool HeightsOk(
        IReadOnlyList<CapCutWorkflow.OcrWord> words, WordTask task) =>
        TitleLooksLarge(words, task) &&
        ParagraphLooksSmall(words, task);

    /// <summary>Composite visual verification (v68): editor ready
    /// + heights right + red pixels (when red was asked; other
    /// colours have no pixel check, so this path does not accept
    /// them) + partial fuzzy OCR coverage, with the status-bar
    /// word count substituting for body coverage. Exact OCR is
    /// NOT required — that rejected a perfect document live.</summary>
    public static bool WordVerifiedVisual(
        IReadOnlyList<BbElement> els,
        IReadOnlyList<CapCutWorkflow.OcrWord> words,
        WordTask task, int redPixels)
    {
        if (!WordEditorReady(els) || !HeightsOk(words, task))
            return false;
        if (task.Color == "Red")
        {
            if (redPixels < RedPixelThreshold) return false;
        }
        else if (task.Color.Length > 0) return false;
        if (OcrCoverage(words, task.Title) < 0.5) return false;
        if (task.Body.Length == 0) return true;
        var bodyHead = string.Join(" ", Tokens(task.Body).Take(4));
        return OcrCoverage(words, bodyHead) >= 0.5 ||
               WordCountMatches(els, task);
    }

    /// <summary>Format retry only when something is actually
    /// wrong. Red+heights already right (v68 live) means the
    /// document is correct and re-selecting/re-formatting can
    /// only break it — poll/accept instead, never retry.</summary>
    public static bool ShouldFormatRetry(
        IReadOnlyList<CapCutWorkflow.OcrWord> words,
        WordTask task, int redPixels, bool verified)
    {
        if (verified) return false;
        var colorOk = task.Color.Length == 0 ||
            (task.Color == "Red" &&
             redPixels >= RedPixelThreshold);
        return !(colorOk && HeightsOk(words, task));
    }
}
