namespace AeroPilot.Core;

/// <summary>
/// Draw-task state machine (v24 root-cause fix, v26 multi-part).
/// The 23:11 log drew a red circle in 33.7s by wandering through
/// tool/toggle clicks: nothing in code knew a draw task has phases.
/// v25 then terminated after ONE drag — correct for "red circle",
/// wrong for "house, red roof, blue door": the first line satisfied
/// the single colour+drag state and the task ended with no house.
///
/// v26: the request is parsed into PARTS, each with its own colour
/// (possibly none) and shape. Known subjects expand to their parts
/// (house = body rectangle, roof triangle, door rectangle; tree =
/// trunk + foliage; car = body + wheels; flower = stem + petals +
/// centre) and named colours attach to the named part («سقف أحمر»,
/// "red roof"). Any other multi-colour / multi-shape request is one
/// part per colour/shape in request order. The machine then runs
/// colour -> drag PER PART, in order:
///  - NeedColor (current part): the only click allowed is that
///    part's colour swatch; it may batch with its drag, and a batch
///    may continue into later parts ([drag body, click red,
///    drag roof, click blue, drag door]) as long as every part's
///    colour click precedes its drag. Tool/toggle clicks and a
///    later part's colour early are rejected whole.
///  - NeedDrag: colour selected (or part has none): the next work
///    action must be that part's drag. No clicks at all.
///  - Drawn: ALL parts dragged. Drawn + visible change terminates
///    in CODE; one part of several NEVER terminates the task.
/// Rejections are counted per phase and CONVERTED (legal subsequence
/// extracted, missing colour prepended, shape fixed; synthesis at
/// the 2nd rejection) instead of burning model rounds on feedback.
/// A colour click failing grounding twice gives up on that colour
/// and moves to the drag — shape on canvas beats looping a swatch.
/// </summary>
public enum DrawPhase { NotDraw, NeedColor, NeedDrag, Drawn }

/// <summary>One drawable part: name as the user called it (roof/سقف,
/// or part1), canonical colour ("" = current colour), drag shape
/// (circle|line|rectangle|triangle|"" freeform).</summary>
public sealed record DrawPart(string Name, string Color,
    string ColorLabel, string Shape);

public sealed class DrawTaskState
{
    // canonical -> aliases (ar/en/fr/es), matched after Normalize.
    private static readonly (string Canon, string[] Aliases)[] Colors =
    {
        ("red", new[] { "red", "أحمر", "احمر", "حمراء", "rouge", "rojo", "roja" }),
        // v75: Paint's plain blue request must select نيلي /
        // dark blue when exposed. أزرق مائي (aqua/cyan) remains
        // only a swatch fallback below; it is not the preferred
        // interpretation of «أزرق» / "blue".
        ("blue", new[] { "blue", "dark blue", "indigo", "navy",
            "أزرق", "ازرق", "زرقاء", "نيلي", "أزرق داكن",
            "ازرق داكن", "أزرق غامق", "ازرق غامق", "bleu",
            "bleu fonce", "azul", "azul oscuro" }),
        ("green", new[] { "green", "أخضر", "اخضر", "خضراء", "vert", "verde" }),
        ("black", new[] { "black", "أسود", "اسود", "سوداء", "noir", "negro", "negra" }),
        ("white", new[] { "white", "أبيض", "ابيض", "بيضاء", "blanc", "blanco", "blanca" }),
        ("yellow", new[] { "yellow", "أصفر", "اصفر", "صفراء", "jaune", "amarillo", "amarilla" }),
        ("orange", new[] { "orange", "برتقالي", "برتقالية", "naranja" }),
        ("purple", new[] { "purple", "بنفسجي", "بنفسجية", "أرجواني", "قرنفلي", "violet", "morado", "morada" }),
        ("pink", new[] { "pink", "وردي", "وردية", "rose", "rosa" }),
        ("brown", new[] { "brown", "بني", "بنية", "marron", "marrón" }),
        ("gray", new[] { "gray", "grey", "رمادي", "رمادية", "gris" }),
    };

    private static readonly string[] DrawWords =
        { "ارسم", "رسم", "draw", "dessine", "dibuja", "paint a", "paint an" };

    private static readonly (string Shape, string[] Words)[] ShapeWords =
    {
        ("circle", new[] { "دائرة", "دائره", "circle", "cercle", "circulo", "círculo" }),
        ("rectangle", new[] { "مستطيل", "مربع", "rectangle", "square", "rectangulo", "cuadrado" }),
        ("triangle", new[] { "مثلث", "triangle", "triangulo", "triángulo" }),
        ("line", new[] { "خط", "line", "ligne", "linea", "línea" }),
    };

    // Subject -> parts (name aliases ar/en, shape). Colours named in
    // the request attach by part name; uncoloured parts draw in the
    // current colour. This is composition, not a picture library:
    // the model still chooses every drag's coordinates.
    private static readonly (string[] Subject, (string Name, string[] Aliases, string Shape)[] Parts)[]
        Subjects =
    {
        (new[] { "house", "home", "بيت", "منزل", "دار" }, new[]
        {
            ("body", new[] { "body", "walls", "wall", "جدران", "جسم", "حائط" }, "rectangle"),
            ("roof", new[] { "roof", "سقف" }, "triangle"),
            ("door", new[] { "door", "باب" }, "rectangle"),
        }),
        (new[] { "tree", "شجرة", "شجره" }, new[]
        {
            ("trunk", new[] { "trunk", "جذع" }, "rectangle"),
            ("foliage", new[] { "foliage", "leaves", "leaf", "أوراق", "اوراق", "ورق" }, "circle"),
        }),
        (new[] { "car", "سيارة", "سياره" }, new[]
        {
            ("body", new[] { "body", "جسم" }, "rectangle"),
            ("wheels", new[] { "wheels", "wheel", "عجلات", "عجلة", "اطارات", "إطارات" }, "circle"),
        }),
        (new[] { "flower", "زهرة", "زهره", "وردة", "ورده" }, new[]
        {
            ("stem", new[] { "stem", "ساق" }, "line"),
            ("petals", new[] { "petals", "petal", "بتلات" }, "circle"),
            ("centre", new[] { "centre", "center", "وسط", "قلب" }, "circle"),
        }),
        // v77: more subjects compose from the same part
        // machinery — any drawing, not only the house.
        (new[] { "sun", "شمس" }, new[]
        {
            ("disc", new[] { "disc", "قرص" }, "circle"),
            ("rays", new[] { "rays", "ray", "أشعة", "اشعة" }, "triangle"),
        }),
        (new[] { "boat", "ship", "قارب", "سفينة", "سفينه" }, new[]
        {
            ("hull", new[] { "hull", "هيكل" }, "rectangle"),
            ("sail", new[] { "sail", "شراع" }, "triangle"),
            ("mast", new[] { "mast", "سارية", "ساريه" }, "line"),
        }),
        (new[] { "rocket", "صاروخ" }, new[]
        {
            ("body", new[] { "body", "جسم" }, "rectangle"),
            ("nose", new[] { "nose", "رأس", "راس", "مقدمة" }, "triangle"),
            ("fins", new[] { "fins", "fin", "زعانف", "زعنفة" }, "triangle"),
            ("window", new[] { "window", "نافذة", "نافذه" }, "circle"),
        }),
        (new[] { "star", "نجمة", "نجمه" }, new[]
        {
            ("star", new[] { "star", "نجمة", "نجمه" }, "triangle"),
            ("core", new[] { "core", "قلب", "وسط" }, "circle"),
        }),
        (new[] { "mountain", "جبل" }, new[]
        {
            ("peak", new[] { "peak", "قمة", "قمه" }, "triangle"),
            ("base", new[] { "base", "قاعدة", "قاعده" }, "line"),
        }),
    };

    private static readonly HashSet<string> StopTokens = new(
        new[] { "و", "ثم", "في", "على", "من", "الى", "إلى", "مع", "a", "an",
            "the", "and", "with", "in", "on", "of", "et", "y", "con",
            "الرسام", "paint", "mspaint" }
        .Select(FastCommands.Normalize));

    public bool IsDraw { get; }
    public IReadOnlyList<DrawPart> Parts { get; } = Array.Empty<DrawPart>();
    /// <summary>Index of the part being drawn; == Parts.Count when done.</summary>
    public int CurrentPart { get; private set; }
    public int CompletedParts => Math.Min(CurrentPart, Parts.Count);
    public DrawPart? Part => CurrentPart < Parts.Count
        ? Parts[CurrentPart] : null;
    /// <summary>Canonical colour of the CURRENT part, "" if none/done.</summary>
    public string Color => Part?.Color ?? "";
    /// <summary>Shape of the CURRENT part.</summary>
    public string Shape => Part?.Shape ?? "";
    public string ColorLabel => Part?.ColorLabel ?? "";
    public DrawPhase Phase { get; private set; }
    public int ColorAttempts { get; private set; }
    public int DragRejections { get; private set; }
    /// <summary>Rejections in the CURRENT phase (reset on advance).</summary>
    public int PhaseRejections { get; private set; }
    /// <summary>All parts dragged and at least the final batch
    /// visibly changed the screen.</summary>
    public bool DrawnVisible { get; private set; }
    /// <summary>v69: house template done requires requested
    /// colour pixels inside the detected canvas (DrawCanvas),
    /// set only by the deterministic workflow's pixel check.</summary>
    public bool PixelVerified { get; private set; }
    public bool IsHouseTemplate => IsDraw && Parts.Count == 3 &&
        Parts[0].Name == "body" && Parts[1].Name == "roof" &&
        Parts[2].Name == "door";
    /// <summary>v77: any multi-part drawing runs the
    /// deterministic canvas workflow (clean canvas, generic
    /// geometry, colour/shape pixel verify), not only house.</summary>
    public bool IsTemplate => IsDraw && Parts.Count >= 2;
    /// <summary>v85: no known subject template matched — the
    /// generic planner (model parts JSON) owns this drawing.</summary>
    public bool IsUnknownSubject { get; private set; }
    public void MarkPixelVerified()
    {
        PixelVerified = true;
        CurrentPart = Parts.Count;
        Phase = DrawPhase.Drawn;
        DrawnVisible = true;
    }
    private bool _colorSelected;
    private bool _anyVisible;
    /// <summary>Code-side success: ALL parts drawn + visible. One
    /// part of several can never terminate the task.</summary>
    public bool ShouldTerminate =>
        Phase == DrawPhase.Drawn && DrawnVisible &&
        // v69: a house dragged on the grey panel with
        // visible_change=false counted success; template house
        // terminates ONLY on in-canvas colour pixels.
        (!IsTemplate || PixelVerified);

    public DrawTaskState(string? request)
    {
        var raw = request ?? "";
        var n = FastCommands.Normalize(raw);
        IsDraw = n.Length > 0 && DrawWords.Any(w =>
            n.Contains(FastCommands.Normalize(w)));
        if (!IsDraw) { Phase = DrawPhase.NotDraw; return; }
        Parts = ParseParts(raw, n);
        Phase = Part is { Color.Length: > 0 }
            ? DrawPhase.NeedColor : DrawPhase.NeedDrag;
    }

    private static bool ContainsToken(string normalized, string token) =>
        token.Length > 0 &&
        (" " + normalized + " ").Contains(" " + token + " ");

    public static string ColorLabelFor(string canon, bool arabic) =>
        new DrawTaskState("").LabelFor(canon, arabic);

    private string LabelFor(string canon, bool arabic)
    {
        // The deterministic/model click label names the preferred
        // swatch. FindColorElement still falls back to plain
        // blue and then aqua/cyan when dark blue is absent.
        if (canon == "blue") return arabic ? "نيلي" : "dark blue";
        // v87: Paint 3D Arabic palette names the purple swatch
        // «قرنفلي», never «بنفسجي» — clicking the user's word
        // found no swatch. Preferred label = palette name.
        if (canon == "purple") return arabic ? "قرنفلي" : "purple";
        var aliases = Colors.First(c => c.Canon == canon).Aliases;
        return aliases.FirstOrDefault(a =>
            a.Any(c => c is >= '\u0600' and <= '\u06FF') == arabic) ?? canon;
    }

    private IReadOnlyList<DrawPart> ParseParts(string raw, string n)
    {
        var arabic = raw.Any(c => c is >= '\u0600' and <= '\u06FF');
        var tokens = n.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // Arabic clitics attach to nouns/colours: «بسقف أحمر وباب
        // أزرق» tokenizes as بسقف/وباب, «بالسقف الأحمر» as
        // بالسقف/الاحمر — none equal the template/colour aliases
        // سقف/باب/احمر, so coloured parts were APPENDED to the
        // template (5 parts). Strip valid clitic prefixes for
        // colour, shape and part matching (see StripClitics).
        // Known vocabulary: a token that IS a colour/shape/part/
        // subject word is never stripped further — «باب» (door)
        // starts with ب but the ب is the root, not a preposition.
        // v28: وباب -> و stripped -> باب -> ب stripped again -> اب,
        // so the door part never merged and the house had 4 parts
        // [body,roof:red,door,اب:blue].
        var knownWords = new HashSet<string>(Colors
            .SelectMany(c => c.Aliases)
            .Concat(ShapeWords.SelectMany(w => w.Words))
            .Concat(Subjects.SelectMany(x => x.Subject))
            .Concat(Subjects.SelectMany(x => x.Parts)
                .SelectMany(x => x.Aliases))
            .Select(FastCommands.Normalize));
        string StripClitics(string token)
        {
            // Valid Arabic prefix order, each category at most
            // once: conjunction و/ف, then preposition ب/ل, then
            // article ال. A preposition strips ONLY when what
            // follows is a known word or ال («بسقف» -> سقف,
            // «بالسقف» -> السقف -> سقف); «وباب» strips و and
            // stops at the known word باب. Unknown nouns keep
            // their root letters («بنت» stays بنت).
            var t = token;
            var conjunction = false;
            var preposition = false;
            for (var guard = 0; guard < 4; guard++)
            {
                if (knownWords.Contains(t)) break;
                if (t.Length > 3 && t.StartsWith("ال",
                        StringComparison.Ordinal))
                    t = t[2..];
                else if (!conjunction && t.Length > 2 &&
                    t[0] is 'و' or 'ف')
                { t = t[1..]; conjunction = true; }
                else if (!preposition && t.Length > 2 &&
                    t[0] is 'ب' or 'ل' &&
                    (knownWords.Contains(t[1..]) ||
                     t[1..].StartsWith("ال",
                         StringComparison.Ordinal)))
                { t = t[1..]; preposition = true; }
                else break;
            }
            return t;
        }
        // Colour hits in request order (token index, canonical).
        var hits = new List<(int At, string Canon)>();
        for (var i = 0; i < tokens.Length; i++)
            foreach (var (canon, aliases) in Colors)
                if (aliases.Any(a =>
                        FastCommands.Normalize(a) ==
                        StripClitics(tokens[i])))
                { hits.Add((i, canon)); break; }

        string ShapeNear(int from, int to)
        {
            for (var i = Math.Max(0, from);
                 i < Math.Min(tokens.Length, to); i++)
                foreach (var (shape, words) in ShapeWords)
                    if (words.Any(w =>
                            FastCommands.Normalize(w) ==
                            StripClitics(tokens[i])))
                        return shape;
            return "";
        }
        bool IsNameToken(string t) =>
            t.Length > 1 && !StopTokens.Contains(t) &&
            !DrawWords.Any(w => FastCommands.Normalize(w) == t) &&
            !Colors.Any(c => c.Aliases.Any(a =>
                FastCommands.Normalize(a) == t)) &&
            !ShapeWords.Any(s => s.Words.Any(w =>
                FastCommands.Normalize(w) == t));
        // Part name next to its colour: Arabic puts the noun first
        // («سقف أحمر»), English the colour first ("red roof").
        string NameNear(int at)
        {
            var order = arabic ? new[] { -1, 1 } : new[] { 1, -1 };
            foreach (var d in order)
            {
                var j = at + d;
                if (j >= 0 && j < tokens.Length && IsNameToken(tokens[j]))
                    return StripClitics(tokens[j]);
            }
            return "";
        }

        var coloured = new List<DrawPart>();
        for (var h = 0; h < hits.Count; h++)
        {
            var (at, canon) = hits[h];
            var from = h == 0 ? 0 : hits[h - 1].At + 1;
            var to = h + 1 < hits.Count ? hits[h + 1].At : tokens.Length;
            var name = NameNear(at);
            coloured.Add(new DrawPart(
                name.Length > 0 ? name : $"part{h + 1}", canon,
                LabelFor(canon, arabic), ShapeNear(from, to)));
        }

        // Known subject: template parts in drawing order, colours
        // attached by part name (extra named parts appended).
        foreach (var (subject, template) in Subjects)
        {
            if (!subject.Any(s => ContainsToken(n,
                    FastCommands.Normalize(s))))
                continue;
            var parts = new List<DrawPart>();
            var used = new HashSet<int>();
            foreach (var (name, aliases, shape) in template)
            {
                var idx = -1;
                for (var i = 0; i < coloured.Count; i++)
                    if (!used.Contains(i) && aliases.Any(a =>
                            FastCommands.Normalize(a) ==
                            StripClitics(FastCommands.Normalize(
                                coloured[i].Name))))
                    { idx = i; break; }
                if (idx >= 0)
                {
                    used.Add(idx);
                    parts.Add(new DrawPart(name, coloured[idx].Color,
                        coloured[idx].ColorLabel, shape));
                }
                else parts.Add(new DrawPart(name, "", "", shape));
            }
            // A colour naming the subject itself («بيت أحمر» / "red
            // house") colours the first part, not a phantom extra.
            for (var i = 0; i < coloured.Count; i++)
            {
                if (used.Contains(i)) continue;
                if (subject.Any(s => FastCommands.Normalize(s) ==
                        StripClitics(FastCommands.Normalize(
                            coloured[i].Name))) &&
                    parts[0].Color.Length == 0)
                    parts[0] = parts[0] with
                    {
                        Color = coloured[i].Color,
                        ColorLabel = coloured[i].ColorLabel,
                    };
                else parts.Add(coloured[i]);
            }
            // v78 tree semantics: trunk is brown, foliage is
            // green — by default, and when the two colours were
            // named without part names in the other order
            // («شجرة خضراء وبنية») they must not land reversed.
            // Explicit part-named colours already attached
            // above stay as the user said.
            if (parts.Count >= 2 && parts[0].Name == "trunk" &&
                parts[1].Name == "foliage")
            {
                // Subject-named colours («شجرة خضراء وبنية»)
                // arrive as trunk=green + an extra brown part.
                if (parts.Count > 2 && parts[0].Color == "green" &&
                    parts.Skip(2).Any(x => x.Color == "brown"))
                {
                    parts.RemoveAll(x => x.Color == "brown" &&
                        x.Name != "trunk" && x.Name != "foliage");
                    parts[0] = parts[0] with { Color = "brown",
                        ColorLabel = LabelFor("brown", arabic) };
                    parts[1] = parts[1] with { Color = "green",
                        ColorLabel = LabelFor("green", arabic) };
                }
                else if (parts[0].Color == "green" &&
                    parts[1].Color.Length == 0)
                {
                    parts[0] = parts[0] with { Color = "",
                        ColorLabel = "" };
                    parts[1] = parts[1] with { Color = "green",
                        ColorLabel = LabelFor("green", arabic) };
                }
                var explicitParts = coloured.Any(c =>
                    new[] { "trunk", "جذع", "foliage", "leaves",
                        "أوراق", "اوراق" }.Any(a =>
                        FastCommands.Normalize(a) ==
                        StripClitics(FastCommands.Normalize(c.Name))));
                if (!explicitParts &&
                    parts[0].Color == "green" &&
                    parts[1].Color == "brown")
                    (parts[0], parts[1]) = (
                        parts[0] with { Color = "brown",
                            ColorLabel = LabelFor("brown", arabic) },
                        parts[1] with { Color = "green",
                            ColorLabel = LabelFor("green", arabic) });
                if (parts[0].Color.Length == 0)
                    parts[0] = parts[0] with { Color = "brown",
                        ColorLabel = LabelFor("brown", arabic) };
                if (parts[1].Color.Length == 0)
                    parts[1] = parts[1] with { Color = "green",
                        ColorLabel = LabelFor("green", arabic) };
            }
            return parts.Take(8).ToList();
        }

        IsUnknownSubject = true;
        if (coloured.Count > 0) return coloured.Take(8).ToList();
        // No colours: one part per named shape, else one freeform part.
        var shapes = new List<DrawPart>();
        for (var i = 0; i < tokens.Length; i++)
            foreach (var (shape, words) in ShapeWords)
                if (words.Any(w => FastCommands.Normalize(w) == tokens[i]))
                    shapes.Add(new DrawPart(shape, "", "", shape));
        return shapes.Count > 0
            ? shapes.Take(8).ToList()
            : new[] { new DrawPart("drawing", "", "", "") };
    }

    /// <summary>True when a click label names the CURRENT part's
    /// colour («أحمر», "اللون الأحمر", "Red"). A bare coordinate click
    /// is NOT a colour click — that is how tool/toggle clicks
    /// disguised themselves in the log.</summary>
    public bool IsColorClick(DesktopAction a) =>
        Part is { } p && IsColorClickFor(a, p);

    private static bool IsColorClickFor(DesktopAction a, DrawPart part) =>
        part.Color.Length > 0 && CanonicalColorForLabel(a.Label) == part.Color;

    /// <summary>Canonical colour a click label names, in ANY
    /// language («أحمر», "اللون الأحمر", "Red", "dark red"), or
    /// null when the label names no colour. Derived from the
    /// label itself, not the current part: a batch may carry a
    /// later part's colour click ([drag body, click red, drag
    /// roof]) while the state machine still sits on part 1.</summary>
    public static string? CanonicalColorForLabel(string? label)
    {
        var n = FastCommands.Normalize(label ?? "");
        if (n.Length == 0) return null;
        var tokens = n.Split(n.Where(c => !char.IsLetterOrDigit(c))
            .Distinct().ToArray(), StringSplitOptions.RemoveEmptyEntries);
        static IEnumerable<string> Stems(string t)
        {
            yield return t;
            foreach (var p in new[] { "وال", "فال", "بال", "كال", "لل", "ال" })
                if (t.StartsWith(p, StringComparison.Ordinal) && t.Length - p.Length >= 3)
                {
                    yield return t[p.Length..];
                    break;
                }
            if (t.Length >= 4 && t[0] is 'و' or 'ف' or 'ب' or 'ل')
                yield return t[1..];
        }
        foreach (var (canon, aliases) in Colors)
            foreach (var al in aliases)
            {
                var na = FastCommands.Normalize(al);
                if (na.Contains(' '))
                {
                    if (ContainsToken(n, na)) return canon;
                }
                else if (tokens.Any(tok => Stems(tok).Contains(na)))
                    return canon;
            }
        return null;
    }

    /// <summary>v87: every colour mention with its position, for
    /// compound edits («الجسم بنفسجي والرأس أصفر» pairs each part
    /// with ITS colour, not the first colour in the request).
    /// Longest alias wins on overlap («أزرق مائي» over «أزرق»,
    /// «بنفسجي» exact); duplicates at one spot collapse.</summary>
    public static IReadOnlyList<(string Canon, int Pos, int Len)>
        ColorMentions(string? request)
    {
        var n = FastCommands.Normalize(request ?? "");
        var hits = new List<(string, int, int)>();
        foreach (var (canon, aliases) in Colors)
            foreach (var alias in aliases.Append(canon))
            {
                var a = FastCommands.Normalize(alias);
                if (a.Length == 0) continue;
                for (var i = n.IndexOf(a, StringComparison.Ordinal);
                     i >= 0;
                     i = n.IndexOf(a, i + 1,
                         StringComparison.Ordinal))
                    hits.Add((canon, i, a.Length));
            }
        var kept = new List<(string, int, int)>();
        foreach (var h in hits.OrderByDescending(x => x.Item3)
                     .ThenBy(x => x.Item2))
            if (!kept.Any(k => h.Item2 < k.Item2 + k.Item3 &&
                    k.Item2 < h.Item2 + h.Item3))
                kept.Add(h);
        return kept.OrderBy(x => x.Item2).ToList();
    }

    // Swatch-only fallbacks for blue. These names may be the
    // only blue-family swatch Paint exposes, but they must not
    // beat نيلي/dark blue (or plain blue) when those exist.
    private static readonly string[] BlueFallbackSwatches =
    {
        "أزرق مائي", "ازرق مائي", "سماوي", "فيروزي",
        "aqua", "cyan", "turquoise", "bleu turquoise",
    };

    private static readonly HashSet<string> PreferredBlueSwatches =
        new(new[]
        {
            "نيلي", "dark blue", "indigo", "navy",
            "أزرق داكن", "ازرق داكن", "أزرق غامق",
            "ازرق غامق", "bleu fonce", "azul oscuro",
        }.Select(FastCommands.Normalize));

    private static int SwatchPreference(string canon, BbElement e)
    {
        if (canon != "blue") return 0;
        var name = FastCommands.Normalize(e.Name);
        if (PreferredBlueSwatches.Contains(name)) return 0;
        if (BlueFallbackSwatches.Any(a =>
                FastCommands.Normalize(a) == name)) return 2;
        return 1; // plain blue / أزرق / bleu / azul
    }

    /// <summary>Every name a colour swatch may carry in UIA:
    /// the canonical name plus all ar/en/fr/es aliases. Blue
    /// additionally accepts aqua/cyan swatch names as a last
    /// fallback (see SwatchPreference).</summary>
    public static IReadOnlyList<string> ColorAliases(string canon) =>
        Colors.Where(c => c.Canon == canon)
            .SelectMany(c => new[] { c.Canon }.Concat(c.Aliases)
                .Concat(canon == "blue"
                    ? BlueFallbackSwatches
                    : Array.Empty<string>()))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static bool OnScreen(BbElement e, int screenWidth,
        int screenHeight) =>
        !e.HasBounds ||
        ((screenWidth <= 0 || (e.CenterX >= 0 &&
                e.CenterX < screenWidth)) &&
         (screenHeight <= 0 || (e.CenterY >= 0 &&
                e.CenterY < screenHeight)));

    /// <summary>The colour swatch in the UIA snapshot, EXACT name
    /// match against any alias of the canonical colour (v33 log:
    /// the click label was «أحمر», Paint 3D's swatch is named
    /// "Red" in UIA and carries no Arabic text, so OCR hunted
    /// for «أحمر» on screen and found nothing). Exact only — a
    /// contains-match would click "Reddish brown" for red.
    /// Sized, clickable, small (a swatch, not the large current-
    /// colour preview) wins; disabled/offscreen never qualify.
    /// For blue, نيلي/dark blue beats plain blue, which beats
    /// أزرق مائي/aqua/cyan. Null = palette closed or swatch
    /// absent: the host opens the palette (FindPaletteOpener)
    /// and retries this.</summary>
    public static BbElement? FindColorElement(
        IReadOnlyList<BbElement> elements, string canon,
        int screenWidth = 0, int screenHeight = 0)
    {
        var aliases = new HashSet<string>(
            ColorAliases(canon).Select(FastCommands.Normalize));
        if (aliases.Count == 0) return null;
        static int RoleRank(BbElement e) => e.Role switch
        {
            "Button" or "RadioButton" or "CheckBox" => 0,
            "ListItem" or "TabItem" or "MenuItem" => 1,
            _ => 2,
        };
        return elements
            .Where(e => e.Enabled &&
                aliases.Contains(FastCommands.Normalize(e.Name)) &&
                OnScreen(e, screenWidth, screenHeight))
            .OrderBy(e => e.HasBounds ? 0 : 1)
            .ThenBy(RoleRank)
            .ThenBy(e => SwatchPreference(canon, e))
            .ThenBy(e => e.HasBounds
                ? (long)e.Width * e.Height : long.MaxValue)
            .ThenBy(e => e.Y).ThenBy(e => e.X)
            .FirstOrDefault();
    }

    /// <summary>v88 exact swatch canon: «أصفر فاتح» (light
    /// yellow) is NOT «أصفر» — token matching conflated them,
    /// so a wrong-swatch click read back as correct. Selected
    /// swatch readback uses exact alias equality only.</summary>
    public static string? ExactColorCanon(string? name)
    {
        var n = FastCommands.Normalize(name ?? "");
        if (n.Length == 0) return null;
        foreach (var (canon, aliases) in Colors)
            if (canon == n || aliases.Any(al =>
                    FastCommands.Normalize(al) == n))
                return canon;
        return null;
    }

    public static string? SelectedSwatchCanon(
        IReadOnlyList<BbElement> elements) =>
        elements.Where(e => e.Selected && e.HasBounds &&
                e.Width <= 80 && e.Height <= 80)
            .Select(e => ExactColorCanon(e.Name))
            .FirstOrDefault(c => c is not null);

    // Toolbar controls that open the colour palette when no
    // swatch is exposed (Paint 3D: the palette lives inside the
    // Brushes panel; Arabic UI: «الفرش» / «الألوان»). Brushes
    // ranks before Colors: in Paint 3D the Brushes panel is
    // what actually contains the swatches.
    private static readonly string[][] PaletteOpenerNames =
    {
        new[] { "brushes", "brush", "فرش", "الفرش", "فرشاة",
                "الفرشاة" },
        new[] { "الألوان", "ألوان", "الوان", "colors", "colours",
                "color", "colour", "palette", "لوحة الألوان" },
    };

    /// <summary>The Brushes/فرش/الألوان toolbar control to click
    /// when the palette is closed (no exact swatch in the
    /// snapshot), or null when no such control is exposed.
    /// Exact name first, then a name carrying the word as a
    /// token; enabled, on-screen, clickable roles only — never
    /// an Edit/Document/canvas.</summary>
    public static BbElement? FindPaletteOpener(
        IReadOnlyList<BbElement> elements, int screenWidth = 0,
        int screenHeight = 0)
    {
        static int RoleRank(BbElement e) => e.Role switch
        {
            "Button" or "TabItem" or "MenuItem" => 0,
            "ListItem" or "Group" => 1,
            "Text" => 2,
            _ => 3,
        };
        int Score(BbElement e)
        {
            var n = FastCommands.Normalize(e.Name);
            for (var group = 0; group < PaletteOpenerNames.Length;
                 group++)
                foreach (var name in PaletteOpenerNames[group])
                {
                    var wanted = FastCommands.Normalize(name);
                    if (n == wanted) return group * 10;
                    if (ContainsToken(n, wanted))
                        return group * 10 + 1;
                }
            return int.MaxValue;
        }
        return elements
            .Where(e => e.Enabled && e.HasBounds &&
                RoleRank(e) < 3 &&
                OnScreen(e, screenWidth, screenHeight) &&
                Score(e) != int.MaxValue)
            .OrderBy(Score)
            .ThenBy(RoleRank)
            .ThenBy(e => e.Y).ThenBy(e => e.X)
            .FirstOrDefault();
    }

    private static string Kind(DesktopAction a) =>
        a.Kind.Trim().ToLowerInvariant();

    private static bool ShapeOk(DrawPart part, DesktopAction drag)
    {
        var shape = drag.Shape.Trim().ToLowerInvariant();
        return part.Shape switch
        {
            "circle" => shape == "circle",
            "rectangle" => shape is "rectangle" or "square" or "rect",
            "triangle" => shape == "triangle",
            "line" => shape is "" or "line",
            _ => true,
        };
    }

    /// <summary>Validate a proposed batch against the part sequence.
    /// Null = allowed; otherwise corrective feedback (rejected whole).</summary>
    public string? Validate(IReadOnlyList<DesktopAction> actions)
    {
        var feedback = ValidateCore(actions);
        if (feedback is not null) PhaseRejections++;
        return feedback;
    }

    private string? ValidateCore(IReadOnlyList<DesktopAction> actions)
    {
        if (!IsDraw || actions.Count == 0) return null;
        var kinds = actions.Select(Kind).ToList();
        if (kinds.All(k => k is "ask" or "wait")) return null;
        if (kinds.All(k => k == "done"))
            return Phase == DrawPhase.Drawn ? null
                : $"blocked:draw_state done claimed with " +
                  $"{CompletedParts}/{Parts.Count} parts drawn " +
                  $"({Remaining()}); draw every part first";
        if (Phase == DrawPhase.Drawn)
            return "blocked:draw_state phase=drawn all parts are " +
                   "drawn; reply done ALONE, do not draw again";

        // Simulate the part sequence over the batch.
        var idx = CurrentPart;
        var selected = _colorSelected;
        for (var i = 0; i < actions.Count; i++)
        {
            var a = actions[i];
            var kind = kinds[i];
            if (kind == "open" && i == 0 && CompletedParts == 0 &&
                !selected)
                continue;
            if (idx >= Parts.Count)
                return "blocked:draw_state extra action after the " +
                       "last part; reply done ALONE";
            var part = Parts[idx];
            if (kind == "click")
            {
                if (part.Color.Length > 0 && !selected &&
                    IsColorClickFor(a, part))
                { selected = true; continue; }
                return $"blocked:draw_state part {idx + 1}/{Parts.Count} " +
                       $"({part.Name}) " +
                       (part.Color.Length > 0 && !selected
                           ? $"click ONLY the {part.Color} colour swatch " +
                             "for this part, batched with its drag; "
                           : "colour is selected; the NEXT action must " +
                             "be this part's drag. ") +
                       "No tool/view/toggle clicks, no later part's " +
                       $"colour yet. Remaining: {Remaining()}";
            }
            if (kind == "drag")
            {
                if (part.Color.Length > 0 && !selected)
                    return $"blocked:draw_state part {idx + 1}/" +
                           $"{Parts.Count} ({part.Name}) drag before " +
                           $"its {part.Color} colour click; batch " +
                           "[click colour, drag] for this part first";
                if (!ShapeOk(part, a))
                    return $"blocked:draw_state part {idx + 1}/" +
                           $"{Parts.Count} ({part.Name}) send ONE drag " +
                           $"shape=\"{part.Shape}\" for this part";
                idx++;
                selected = false;
                continue;
            }
            return $"blocked:draw_state part {idx + 1}/{Parts.Count} " +
                   $"({part.Name}) only [click colour, drag] per part, " +
                   $"in order. Remaining: {Remaining()}";
        }
        return null;
    }

    private string Remaining() => string.Join(", ",
        Parts.Skip(CurrentPart).Select(p =>
            p.Name + (p.Color.Length > 0 ? $"({p.Color})" : "") +
            (p.Shape.Length > 0 ? $"[{p.Shape}]" : "")));

    /// <summary>Advance from what actually executed, part by part.</summary>
    public void Observe(IReadOnlyList<DesktopAction> actions,
        IReadOnlyList<bool> ok, bool visibleChange = false)
    {
        if (!IsDraw) return;
        if (visibleChange) _anyVisible = true;
        for (var i = 0; i < actions.Count && i < ok.Count; i++)
        {
            if (Part is not { } part) break;
            var kind = Kind(actions[i]);
            if (kind == "click" && IsColorClickFor(actions[i], part) &&
                !_colorSelected)
            {
                ColorAttempts++;
                if (ok[i] || ColorAttempts >= 2)
                {
                    _colorSelected = true;
                    Phase = DrawPhase.NeedDrag;
                    PhaseRejections = 0;
                }
                continue;
            }
            if (kind == "drag" && ok[i])
            {
                CurrentPart++;
                ColorAttempts = 0;
                _colorSelected = false;
                PhaseRejections = 0;
                Phase = CurrentPart >= Parts.Count
                    ? DrawPhase.Drawn
                    : Part!.Color.Length > 0
                        ? DrawPhase.NeedColor : DrawPhase.NeedDrag;
                if (Phase == DrawPhase.Drawn && _anyVisible)
                    DrawnVisible = true;
            }
        }
    }

    private DesktopAction FixShape(DesktopAction drag, DrawPart part) =>
        part.Shape.Length == 0 ? drag : drag with { Shape = part.Shape };

    private DesktopAction SynthColorClick(DrawPart part) =>
        new("click", Label: part.ColorLabel);

    private DesktopAction SynthDrag(DrawPart part) => part.Shape switch
    {
        "line" => new("drag", X: 400, Y: 550, X2: 600, Y2: 550,
            Label: part.Name),
        "rectangle" => new("drag", X: 350, Y: 350, X2: 650, Y2: 650,
            Shape: "rectangle", Label: part.Name),
        "triangle" => new("drag", X: 350, Y: 650, X2: 650, Y2: 650,
            Shape: "triangle", Label: part.Name),
        _ => new("drag", X: 500, Y: 550, X2: 600, Y2: 550,
            Shape: "circle", Label: part.Name),
    };

    /// <summary>Convert a REJECTED batch into the legal step sequence
    /// instead of spending another model round on feedback: extract
    /// colour clicks / drags that fit the part order (missing colour
    /// prepended, shape fixed, drag labelled with its part);
    /// synthesis escalates at the 2nd rejection in a phase. The
    /// converted batch still passes the host's normal gates.</summary>
    public IReadOnlyList<DesktopAction>? TryConvert(
        IReadOnlyList<DesktopAction> actions, out string note)
    {
        note = "";
        if (!IsDraw || actions.Count == 0) return null;
        if (Phase == DrawPhase.Drawn)
        {
            note = "drawn_to_done";
            return new[] { new DesktopAction("done") };
        }
        var kept = new List<DesktopAction>();
        var idx = CurrentPart;
        var selected = _colorSelected;
        var prepended = false;
        foreach (var a in actions)
        {
            if (idx >= Parts.Count) break;
            var part = Parts[idx];
            var kind = Kind(a);
            if (kind == "click" && part.Color.Length > 0 &&
                !selected && IsColorClickFor(a, part))
            { kept.Add(a); selected = true; continue; }
            if (kind == "drag")
            {
                if (part.Color.Length > 0 && !selected)
                {
                    kept.Add(SynthColorClick(part));
                    prepended = true;
                }
                var drag = FixShape(a, part);
                if (drag.Label.Length == 0)
                    drag = drag with { Label = part.Name };
                kept.Add(drag);
                idx++;
                selected = false;
            }
        }
        if (kept.Count > 0)
        {
            note = prepended ? "prepend_colour_click"
                : kept.Count == 1 && Kind(kept[0]) == "drag"
                    ? "extract_drag"
                    : kept.Any(a => Kind(a) == "drag")
                        ? "extract_part_sequence" : "extract_colour";
            return kept;
        }
        if (PhaseRejections >= 2 && Part is { } current)
        {
            if (current.Color.Length > 0 && !_colorSelected)
            {
                note = "synth_colour_click";
                return new[] { SynthColorClick(current) };
            }
            note = "synth_drag";
            return new[] { SynthDrag(current) };
        }
        return null;
    }

    /// <summary>One-line state injected into every model round.</summary>
    public string PromptNote() => !IsDraw ? "" :
        $"DRAW_STATE phase={Phase.ToString().ToLowerInvariant()} " +
        $"part={Math.Min(CurrentPart + 1, Parts.Count)}/{Parts.Count} " +
        $"remaining=[{Remaining()}]: " + Phase switch
        {
            DrawPhase.NeedColor =>
                $"click ONLY the {Color} swatch for part " +
                $"\"{Part?.Name}\", batched with its drag " +
                $"(shape=\"{Shape}\", label=\"{Part?.Name}\") and " +
                "later parts in order; no tool/view/toggle clicks " +
                "(if the palette is closed, code opens Brushes/" +
                "الفرش itself — never click it yourself). " +
                "Done is allowed only after EVERY part is drawn.",
            DrawPhase.NeedDrag =>
                $"send the drag for part \"{Part?.Name}\" NOW " +
                $"(shape=\"{Shape}\", label=\"{Part?.Name}\"), then " +
                "continue with the next part's colour+drag in the " +
                "same batch if it fits; no other clicks. Done only " +
                "after EVERY part.",
            DrawPhase.Drawn => "all parts drawn; reply done ALONE.",
            _ => "",
        };
}
