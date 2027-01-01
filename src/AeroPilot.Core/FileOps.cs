using System.Text.RegularExpressions;

namespace AeroPilot.Core;

/// <summary>A parsed "create a file/folder" request. Location is a key:
/// desktop | documents | downloads | home.</summary>
public sealed record CreateRequest(
    bool IsFolder, string Name, string Location = "desktop", string Content = "");

/// <summary>A parsed "delete a file/folder" request (GUI workflow).</summary>
public sealed record DeleteRequest(
    bool IsFolder, string Name, string Location = "desktop");

/// <summary>
/// Pure filesystem-request logic: name sanitizing, location keys, unique
/// naming (never overwrite), and create-phrase parsing in Arabic dialects /
/// English / French / Spanish. Creating a file is System.IO work — it must
/// never go through the desktop right-click context menu GUI, open_file,
/// web search, or the deep agent's screenshot rounds.
/// </summary>
public static class FileOps
{
    public static readonly string[] Locations =
        { "desktop", "documents", "downloads", "home" };

    private static readonly Dictionary<string, string> LocationAliases = new()
    {
        ["desktop"] = "desktop", ["سطح المكتب"] = "desktop",
        ["bureau"] = "desktop", ["escritorio"] = "desktop",
        ["documents"] = "documents", ["document"] = "documents",
        ["المستندات"] = "documents", ["مستندات"] = "documents",
        ["documentos"] = "documents",
        ["downloads"] = "downloads", ["download"] = "downloads",
        ["التنزيلات"] = "downloads", ["تنزيلات"] = "downloads",
        ["التحميلات"] = "downloads", ["telechargements"] = "downloads",
        ["descargas"] = "downloads",
        ["home"] = "home", ["البيت"] = "home", ["المنزل"] = "home",
        ["المجلد الرئيسي"] = "home", ["dossier personnel"] = "home",
        ["inicio"] = "home",
    };

    /// <summary>Canonical location key, or "" when unknown. Empty input
    /// defaults to desktop (the common "سوي ملف وسميه X" case).</summary>
    public static string NormalizeLocation(string? location)
    {
        var n = FastCommands.Normalize(location ?? "");
        if (n.Length == 0) return "desktop";
        return LocationAliases.TryGetValue(n, out var key) ? key : "";
    }

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Make a user/model-supplied name safe as ONE path segment.
    /// Arabic names pass through untouched; separators and Windows-invalid
    /// characters are removed, so the result can never escape the target
    /// folder. Returns "" when nothing usable remains.</summary>
    public static string SanitizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Trim()
            .Select(ch => invalid.Contains(ch) || char.IsControl(ch) ? ' ' : ch)
            .ToArray());
        cleaned = string.Join(' ',
            cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        cleaned = cleaned.Trim('.', ' ');
        if (cleaned.Length == 0) return "";
        var stem = Path.GetFileNameWithoutExtension(cleaned);
        if (Reserved.Contains(stem))
            cleaned = stem + "_" + Path.GetExtension(cleaned);
        return cleaned.Length > 120 ? cleaned[..120].TrimEnd('.', ' ') : cleaned;
    }

    private static readonly Regex TrailingSave = new(
        @"[\s,،]+(?:و?احفظه|و?احفظها|و?احفظ|احفظه|احفظها|save it|save|enregistre(?:-le)?|guárdalo|guardalo)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Strip a trailing save instruction mistakenly captured in
    /// the name: «اسحاق واحفظه» -> «اسحاق», also before an extension
    /// («اسحاق واحفظه.txt» -> «اسحاق.txt»).</summary>
    public static string CleanCreateName(string? name)
    {
        var cleaned = SanitizeName(name);
        if (cleaned.Length == 0) return "";
        var ext = Path.GetExtension(cleaned);
        var stem = ext.Length > 0 ? cleaned[..^ext.Length] : cleaned;
        var stripped = TrailingSave.Replace(stem, "").Trim();
        // Also «اسحاق واحفظه» with no extension / repeated suffix.
        while (stripped != stem) { stem = stripped; stripped = TrailingSave.Replace(stem, "").Trim(); }
        return SanitizeName(stem + ext);
    }

    /// <summary>Identity for dedupe: kind+location+core name, ignoring
    /// hamza/alef variants (Normalize), extension and save suffix, so
    /// fast-lane «اسحاق واحفظه.txt» and model «إسحاق.txt» collide.</summary>
    public static string CreateClaimKey(bool isFolder, string? location, string? name)
    {
        var clean = CleanCreateName(name);
        var core = FastCommands.Normalize(Path.GetFileNameWithoutExtension(clean));
        core = TrailingSave.Replace(core, "").Trim();
        var loc = NormalizeLocation(location);
        return $"create:{(isFolder ? "folder" : "file")}:{(loc.Length > 0 ? loc : "desktop")}:{core}";
    }

    /// <summary>Files get .txt when no extension was specified; the model
    /// is told to include the real extension when it matters.</summary>
    public static string EnsureFileExtension(string name) =>
        Path.HasExtension(name) ? name : name + ".txt";

    /// <summary>First free name: "اسحاق.txt", then "اسحاق (2).txt", ...
    /// Creation NEVER overwrites an existing file/folder.</summary>
    public static string UniqueName(string name, Func<string, bool> exists)
    {
        if (!exists(name)) return name;
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (var i = 2; ; i++)
        {
            var candidate = $"{stem} ({i}){ext}";
            if (!exists(candidate)) return candidate;
        }
    }

    private static readonly string[] CreateWords =
    {
        "سوي", "اعمل", "انشئ", "أنشئ", "انشاء", "إنشاء", "اصنع", "خلق", "سوّي",
        "create", "make", "cree", "crée", "crear", "crea",
    };
    private static readonly string[] FileWords =
        { "ملف", "file", "fichier", "archivo" };
    private static readonly string[] FolderWords =
        { "مجلد", "فولدر", "folder", "directory", "dossier", "carpeta" };

    /// <summary>True when the user asked to create a file/folder — used to
    /// ban open_file/search/GUI-context-menu detours for such requests.</summary>
    public static bool HasCreateIntent(string? text)
    {
        var n = FastCommands.Normalize(text ?? "");
        if (n.Length == 0) return false;
        bool Any(string[] words) =>
            words.Any(w => n.Contains(FastCommands.Normalize(w)));
        return Any(CreateWords) && (Any(FileWords) || Any(FolderWords));
    }

    // Name markers: وسميه X / اسمه X / باسم X / named X / appelé X ...
    private static readonly Regex NameMarker = new(
        @"(?:وسميه|وسمّيه|سميه|سمّيه|اسمه|اسمها|باسم|يسمى|تسمى|named|called|name it|appelé|appele|llamado|llamada)\s+(.+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ContentMarker = new(
        @"(?:واكتب فيه|اكتب فيه|محتواه|ومحتواه|with content|containing|contenu|con contenido)\s+(.+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly (Regex Pattern, string Location)[] LocationPatterns =
    {
        (new Regex(@"(?:على|في|ب)?\s*(?:سطح المكتب)|on (?:the )?desktop|sur le bureau|en el escritorio",
            RegexOptions.IgnoreCase), "desktop"),
        (new Regex(@"(?:في|ب)?\s*(?:المستندات)|in (?:the )?documents|dans les documents|en documentos",
            RegexOptions.IgnoreCase), "documents"),
        (new Regex(@"(?:في|ب)?\s*(?:التنزيلات|التحميلات)|in (?:the )?downloads|dans les téléchargements|en descargas",
            RegexOptions.IgnoreCase), "downloads"),
        (new Regex(@"(?:في|ب)?\s*(?:المجلد الرئيسي|البيت|المنزل)|in (?:the )?home(?: folder)?",
            RegexOptions.IgnoreCase), "home"),
    };

    /// <summary>
    /// Parse «سوي ملف على سطح المكتب وسميه اسحاق», «انشئ مجلد اسمه مشاريع
    /// في المستندات», "create a file on the desktop named isaac", etc.
    /// The name is taken from the ORIGINAL text (spelling preserved).
    /// Returns null when it is not a create request or no name is given —
    /// then the Live model / deep lane decides, code never guesses a name.
    /// </summary>
    public static CreateRequest? TryParseCreate(string? utterance)
    {
        if (string.IsNullOrWhiteSpace(utterance)) return null;
        var text = utterance.Trim().Trim('.', '!', '?', '؟');
        if (!HasCreateIntent(text)) return null;

        var normalized = FastCommands.Normalize(text);
        var isFolder = FolderWords.Any(w =>
            normalized.Contains(FastCommands.Normalize(w)));

        // Optional content: «... واكتب فيه مرحبا» (files only).
        var content = "";
        var contentMatch = ContentMarker.Match(text);
        if (contentMatch.Success && !isFolder)
        {
            content = contentMatch.Groups[1].Value.Trim().Trim('.', '؟');
            text = text[..contentMatch.Index].Trim();
        }

        var location = "desktop";
        foreach (var (pattern, key) in LocationPatterns)
            if (pattern.IsMatch(text)) { location = key; break; }

        var nameMatch = NameMarker.Match(text);
        if (!nameMatch.Success) return null;
        var rawName = nameMatch.Groups[1].Value.Trim();
        // Cut a trailing location phrase: "اسمه اسحاق على سطح المكتب".
        foreach (var (pattern, _) in LocationPatterns)
        {
            var m = pattern.Match(rawName);
            if (m.Success && m.Index > 0) rawName = rawName[..m.Index].Trim();
        }
        rawName = rawName.Trim('"', '\'', '«', '»', '.', '،', ',');
        var name = CleanCreateName(rawName);
        if (name.Length == 0) return null;
        return new CreateRequest(isFolder, name, location, content);
    }
    private static readonly string[] DeleteWords =
    {
        "احذف", "احذفي", "حذف", "امسح", "امسحي", "شيل", "شيلي",
        "delete", "remove", "erase",
        "supprime", "efface", "borra", "elimina", "losche", "entferne",
    };

    /// <summary>True for an explicit file/folder delete request — used to
    /// route to the deterministic GUI delete workflow instead of letting
    /// the deep agent wander the screen clicking labels.</summary>
    public static bool HasDeleteFileIntent(string? text)
    {
        var n = FastCommands.Normalize(text ?? "");
        if (n.Length == 0) return false;
        bool Any(string[] words) =>
            words.Any(w => n.Contains(FastCommands.Normalize(w)));
        return Any(DeleteWords) && (Any(FileWords) || Any(FolderWords) ||
            n.Contains(FastCommands.Normalize("سطح المكتب")) ||
            n.Contains("desktop"));
    }

    // «احذف مجلد اسحاق من سطح المكتب» / «احذف ملف اسمه تقرير من المستندات»
    // "delete the folder isaac from the desktop" / "delete file notes.txt"
    private static readonly Regex DeletePattern = new(
        @"^\s*(?:لو سمحت\s+|من فضلك\s+|please\s+)?(?:احذف|احذفي|حذف|امسح|امسحي|شيل|شيلي|delete|remove|erase|supprime|efface|borra|elimina)(?:\s+لي)?\s+" +
        @"(?:ال|the\s+)?(مجلد|فولدر|ملف|folder|directory|file|dossier|fichier|carpeta|archivo)?\s*" +
        @"(?:اسمه|اسمها|named|called)?\s*(.+?)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Filler words around a delete target name, as whole tokens only:
    // «الملف تبع إسحاق واحفظه», «rocket.txt الملف», «المجلد تبع مشروع».
    // «مجلد» sits beside «المجلد» for the same reason «ملف» sits beside
    // «الملف». A token carrying an extension («الملف.txt») is a real
    // filename and is never stripped.
    private static readonly HashSet<string> DeleteNameFiller = new()
    {
        "تبع", "الملف", "ملف", "المجلد", "مجلد",
    };

    // Explicit "any extension" markers: «rocket.txt بأي امتداد»,
    // "rocket any extension", "rocket.*". Without one of these, a
    // requested extension is binding (see MatchItemNameDetailed).
    private static readonly Regex AnyExtensionSuffix = new(
        @"\s+(?:ب)?(?:أي|اي)\s+امتداد\s*$" +
        @"|\s+(?:with\s+)?any\s+extension\s*$" +
        @"|\.\*\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string StripDeleteNameFiller(string name)
    {
        var tokens = name.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .ToList();
        string Bare(string token) =>
            token.Trim('"', '\'', '«', '»', '.', '،', ',');
        // Never strip the last token: a bare «ملف»/«تبع» stays as-is so
        // the caller can reject it as "not a name" instead of matching
        // whatever happens to be in the folder.
        while (tokens.Count > 1 &&
               DeleteNameFiller.Contains(Bare(tokens[0])))
            tokens.RemoveAt(0);
        while (tokens.Count > 1 &&
               DeleteNameFiller.Contains(Bare(tokens[^1])))
            tokens.RemoveAt(tokens.Count - 1);
        return string.Join(' ', tokens);
    }

    /// <summary>Clean a delete target name as spoken / passed by the
    /// model: strip تبع/الملف/ملف/المجلد filler tokens at either end
    /// («تبع إسحاق واحفظه» -> «إسحاق واحفظه» — the واحفظه is part of
    /// the name the user said, so it stays), and normalize an explicit
    /// any-extension marker to a trailing ".*" («rocket.txt بأي
    /// امتداد» -> «rocket.*») so MatchItemNameDetailed can tell
    /// "extension is binding" from "any extension will do" even for
    /// multi-dot stems («archive.tar.*»). Idempotent.</summary>
    public static string CleanDeleteName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var cleaned = StripDeleteNameFiller(name.Trim()
            .Trim('"', '\'', '«', '»'));
        var anyExtension = false;
        var markerIsWildcard = false;
        var marker = AnyExtensionSuffix.Match(cleaned);
        // A marker with nothing before it is not a marker («أي امتداد»
        // alone, or a file literally named that): keep it untouched.
        if (marker.Success && marker.Index > 0)
        {
            anyExtension = true;
            markerIsWildcard = marker.Value.Trim() == ".*";
            cleaned = StripDeleteNameFiller(
                cleaned[..marker.Index].Trim());
        }
        // Sanitize BEFORE re-attaching ".*": on Windows '*' is an
        // invalid filename character and SanitizeName would eat it.
        cleaned = SanitizeName(cleaned);
        if (cleaned.Length == 0) return SanitizeName(name);
        if (!anyExtension) return cleaned;
        // «rocket.txt بأي امتداد»: drop the named extension, keep the
        // stem. «archive.tar.*» already IS a stem — dropping another
        // extension would turn it into «archive.*» and match wrongly.
        var stem = markerIsWildcard
            ? cleaned
            : Path.GetFileNameWithoutExtension(cleaned);
        return (stem.Length > 0 ? stem : cleaned) + ".*";
    }

    /// <summary>Parse a delete request; name from the ORIGINAL text.
    /// Null when not a delete request or no name — never guessed.</summary>
    public static DeleteRequest? TryParseDelete(string? utterance)
    {
        if (string.IsNullOrWhiteSpace(utterance)) return null;
        var text = utterance.Trim().Trim('.', '!', '?', '؟');
        if (!HasDeleteFileIntent(text)) return null;
        var m = DeletePattern.Match(text);
        if (!m.Success) return null;
        var kindWord = FastCommands.Normalize(m.Groups[1].Value);
        var isFolder = FolderWords.Any(w =>
            kindWord == FastCommands.Normalize(w));
        var rawName = m.Groups[2].Value.Trim();
        var location = "desktop";
        foreach (var (pattern, key) in LocationPatterns)
            if (pattern.IsMatch(text)) { location = key; break; }
        // Cut trailing location phrase: «اسحاق من سطح المكتب» / "isaac from the desktop".
        rawName = Regex.Replace(rawName,
            @"\s+(?:من|على|في|from|on|in|de|del|du|des)\s+(?:ال)?(?:سطح المكتب|المستندات|التنزيلات|التحميلات|المجلد الرئيسي|the\s+)?(?:desktop|documents|downloads|home|bureau|escritorio)?\s*$",
            "", RegexOptions.IgnoreCase).Trim();
        foreach (var (pattern, _) in LocationPatterns)
        {
            var lm = pattern.Match(rawName);
            if (lm.Success && lm.Index > 0) rawName = rawName[..lm.Index].Trim();
        }
        rawName = rawName.Trim('"', '\'', '«', '»', '.', '،', ',');
        // «احذف المجلد اللي اسمه اسحاق»: drop relative-clause filler.
        rawName = Regex.Replace(rawName,
            @"^(?:اللي|الذي|that is|named|called)\s+(?:اسمه|اسمها)?\s*",
            "", RegexOptions.IgnoreCase).Trim();
        // Kind word the pattern did not capture because filler stood
        // in between («احذف تبع المجلد مشروع», «احذف مشروع المجلد»):
        // it still says folder, so don't lose it when stripping.
        if (m.Groups[1].Value.Length == 0)
        {
            var tokens = rawName.Split(' ',
                StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Any(t => t is "المجلد" or "مجلد") &&
                !tokens.Any(t => t is "الملف" or "ملف"))
                isFolder = true;
        }
        // «الملف تبع إسحاق واحفظه» -> «إسحاق واحفظه».
        var name = CleanDeleteName(rawName);
        if (name.Length == 0) return null;
        // A bare kind/filler word is not a name («احذف المجلد» alone).
        var bareName = FastCommands.Normalize(name);
        if (bareName.StartsWith("ال")) bareName = bareName[2..];
        if (bareName == FastCommands.Normalize("تبع") ||
            FolderWords.Concat(FileWords).Any(w =>
                bareName == FastCommands.Normalize(w)))
            return null;
        return new DeleteRequest(isFolder, name, location);
    }

    /// <summary>How a delete name matched one folder's entries. Ambiguous
    /// is distinct from absent: the caller must not keep searching other
    /// folders and delete a different copy than the one the user meant.</summary>
    public enum DeleteMatchKind { None, Unique, Ambiguous }

    /// <summary>Resolve a delete name against actual directory entries,
    /// strongest evidence first, never guessed:
    /// 1. Exact full name (as requested, or after filler stripping —
    ///    «الملف تبع rocket.txt» still exact-matches «rocket.txt», and
    ///    a file literally named with filler words exact-matches too).
    /// 2. Literal core: normalized stem, واحفظه kept — an explicit
    ///    «إسحاق واحفظه» picks «اسحاق واحفظه.txt» even when
    ///    «اسحاق.txt» also exists.
    /// 3. Save-stripped core: «إسحاق» finds «اسحاق واحفظه.txt».
    /// Extension rule, all tiers below exact: a requested extension is
    /// BINDING — «rocket.txt» must never match «rocket.bbmodel» (the
    /// downloads log bug) nor a bare «rocket»; the candidate extension
    /// must equal it, case-insensitively. Only an explicit
    /// any-extension marker («rocket.*», «rocket.txt بأي امتداد») or a
    /// request with no extension at all may match any extension, and
    /// then only when unique: «rocket» with «rocket.txt» +
    /// «rocket.md» present is ambiguous, as is «اسحاق» with
    /// «اسحاق.txt» + «إسحاق».</summary>
    /// <summary>Full match outcome: on Ambiguous, Candidates carries
    /// the exact similar names so the user can be ASKED which one —
    /// v23 said only "several items match" and listed nothing, so
    /// neither user nor model could disambiguate safely.</summary>
    public sealed record DeleteMatch(
        DeleteMatchKind Kind, string? Name,
        IReadOnlyList<string> Candidates);

    public static DeleteMatch MatchItemNameFull(
        string? requested, IEnumerable<string> existingNames)
    {
        var names = existingNames.ToList();
        var req = CleanDeleteName(requested);
        if (req.Length == 0)
            return new DeleteMatch(DeleteMatchKind.None, null,
                Array.Empty<string>());
        foreach (var probe in new[] { SanitizeName(requested), req })
        {
            var exact = names.FirstOrDefault(n =>
                string.Equals(n, probe, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
                return new DeleteMatch(DeleteMatchKind.Unique, exact,
                    new[] { exact });
        }

        var anyExtension = req.EndsWith(".*", StringComparison.Ordinal);
        var stem = anyExtension ? req[..^2] : req;
        // "" = no extension requested (or any-extension said aloud):
        // any candidate extension may match, if the core is unique.
        var wantedExt = anyExtension ? "" : Path.GetExtension(stem);
        bool ExtensionOk(string candidate) =>
            wantedExt.Length == 0 ||
            string.Equals(Path.GetExtension(candidate), wantedExt,
                StringComparison.OrdinalIgnoreCase);

        string LiteralCore(string n) => FastCommands.Normalize(
            Path.GetFileNameWithoutExtension(n));
        string StrippedCore(string n) => FastCommands.Normalize(
            Path.GetFileNameWithoutExtension(CleanCreateName(n)));

        DeleteMatch Tier(Func<string, string> coreOf, string wanted)
        {
            if (wanted.Length == 0)
                return new DeleteMatch(DeleteMatchKind.None, null,
                    Array.Empty<string>());
            var hits = names
                .Where(n => ExtensionOk(n) && coreOf(n) == wanted)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();
            return hits.Count switch
            {
                1 => new DeleteMatch(DeleteMatchKind.Unique, hits[0], hits),
                > 1 => new DeleteMatch(DeleteMatchKind.Ambiguous, null, hits),
                _ => new DeleteMatch(DeleteMatchKind.None, null, hits),
            };
        }

        // With an any-extension marker the stem already IS the core
        // («archive.tar.*» -> core «archive.tar»); running it through
        // GetFileNameWithoutExtension again would eat «.tar» too.
        var literal = Tier(LiteralCore, anyExtension
            ? FastCommands.Normalize(stem) : LiteralCore(stem));
        if (literal.Kind != DeleteMatchKind.None) return literal;
        return Tier(StrippedCore, anyExtension
            ? FastCommands.Normalize(CleanCreateName(stem))
            : StrippedCore(stem));
    }

    public static (DeleteMatchKind Kind, string? Name)
        MatchItemNameDetailed(
            string? requested, IEnumerable<string> existingNames)
    {
        var m = MatchItemNameFull(requested, existingNames);
        return (m.Kind, m.Name);
    }

    public static string? MatchItemName(string? requested,
        IEnumerable<string> existingNames) =>
        MatchItemNameDetailed(requested, existingNames).Name;

    /// <summary>Fallback locations for a delete target, in search order
    /// after the requested one: Desktop, Documents, Downloads. The log's
    /// «delete rocket.txt» failed on the desktop while the file sat in
    /// another of these — a miss in the requested folder is not proof
    /// the item does not exist.</summary>
    public static readonly string[] DeleteFallbackLocations =
        { "desktop", "documents", "downloads" };

    /// <summary>Full delete search order: the requested location first
    /// (a copy there is the one the user meant, even if another copy
    /// exists elsewhere), then Desktop/Documents/Downloads in that
    /// order, skipping the requested one. Unknown/empty requested
    /// location defaults to desktop, matching LocationPath.</summary>
    public static IReadOnlyList<string> DeleteSearchOrder(
        string? requestedLocation)
    {
        var requested = NormalizeLocation(requestedLocation);
        if (requested.Length == 0) requested = "desktop";
        var order = new List<string> { requested };
        foreach (var key in DeleteFallbackLocations)
            if (key != requested) order.Add(key);
        return order;
    }

    /// <summary>Outcome of a cross-location delete search. Location is
    /// where the item actually is ("" when not found); SearchedLocations
    /// is every location checked, in order, up to and including the hit
    /// (or the ambiguous folder, where the search stops).</summary>
    public sealed record DeleteLocationMatch(
        string? Location, string? ItemName, string RequestedLocation,
        IReadOnlyList<string> SearchedLocations, bool Ambiguous)
    {
        /// <summary>Exact similar names when Ambiguous (ask, never
        /// guess); the single hit when Found.</summary>
        public IReadOnlyList<string> Candidates { get; init; } =
            Array.Empty<string>();
        public bool Found => Location is not null && ItemName is not null;
        /// <summary>Found, but not where the user/model said — the
        /// approval prompt and result must name the real location.</summary>
        public bool FoundElsewhere =>
            Found && Location != RequestedLocation;
    }

    /// <summary>Search for a delete target across locations: requested
    /// first, then Desktop/Documents/Downloads. Stops at the first
    /// unique match; stops (Ambiguous) at a folder with 2+ core matches
    /// instead of deleting a same-named copy elsewhere. Pure: the caller
    /// supplies each location's entry names, so this is unit-testable
    /// without touching a real disk.</summary>
    public static DeleteLocationMatch ResolveDeleteAcrossLocations(
        string? requestedName, string? requestedLocation,
        Func<string, IReadOnlyList<string>> namesInLocation)
    {
        var order = DeleteSearchOrder(requestedLocation);
        var searched = new List<string>();
        foreach (var location in order)
        {
            searched.Add(location);
            IReadOnlyList<string> names;
            try { names = namesInLocation(location); }
            catch { names = Array.Empty<string>(); }
            var match = MatchItemNameFull(requestedName, names);
            if (match.Kind == DeleteMatchKind.Unique)
                return new DeleteLocationMatch(
                    location, match.Name, order[0], searched,
                    Ambiguous: false)
                    { Candidates = match.Candidates };
            if (match.Kind == DeleteMatchKind.Ambiguous)
                return new DeleteLocationMatch(
                    null, null, order[0], searched, Ambiguous: true)
                    { Candidates = match.Candidates };
        }
        return new DeleteLocationMatch(
            null, null, order[0], searched, Ambiguous: false);
    }

    /// <summary>Kind-aware search: a delete_file request must never
    /// resolve to a FOLDER of the same name (and vice versa) — v23
    /// resolution enumerated every entry and ignored IsFolder, so
    /// «احذف ملف X» with X a folder would delete the folder. Entries
    /// carry their kind; only the requested kind can match.</summary>
    public static DeleteLocationMatch ResolveDeleteAcrossLocations(
        string? requestedName, string? requestedLocation, bool isFolder,
        Func<string, IReadOnlyList<(string Name, bool IsFolder)>>
            entriesInLocation) =>
        ResolveDeleteAcrossLocations(requestedName, requestedLocation,
            location => entriesInLocation(location)
                .Where(e => e.IsFolder == isFolder)
                .Select(e => e.Name).ToList());
}

/// <summary>Wall-clock budget for one GUI delete, shared by
/// DesktopWorkflows (enforcement) and the tests (arithmetic). The log
/// showed stage=delete_key at 12150ms: the confirm poll counted
/// ITERATIONS (24) while each UIA snapshot inside it cost ~500ms, so
/// the nominal 24x50ms cap was fiction. Every delete wait is now a
/// deadline, polled every PollMs, and stage caps shrink as earlier
/// stages overrun, so the whole delete stays under 5s with the
/// recycle-bin fallback still in hand. Synchronous calls that cannot
/// be interrupted (one UIA scan, SHFileOperation) are bounded by
/// starting them only inside the budget and by the headroom between
/// TotalMs and 5000.</summary>
public static class DeleteBudget
{
    /// <summary>Whole DeleteAsync, surface to verified-gone.</summary>
    public const int TotalMs = 4500;
    /// <summary>Poll interval for gone/dialog/menu waits.</summary>
    public const int PollMs = 50;
    /// <summary>Delete-key fallback wait before recycle fallback.</summary>
    public const int DeleteKeyWaitMs = 2000;
    /// <summary>Confirm-dialog wait after clicking Delete in the menu.</summary>
    public const int ConfirmWaitMs = 1000;
    /// <summary>Context-menu wait after right-clicking the icon.</summary>
    public const int MenuWaitMs = 800;
    /// <summary>Time kept in hand for the recycle-bin fallback +
    /// verification; GUI stages may not spend it.</summary>
    public const int RecycleReserveMs = 700;
    /// <summary>Post-recycle gone-poll, inside TotalMs.</summary>
    public const int RecyclePollMs = 1000;

    /// <summary>How long a stage may still wait: its own cap, further
    /// limited so the recycle reserve survives inside TotalMs. 0 means
    /// skip the stage and fall back now.</summary>
    public static int WaitCapMs(long elapsedMs, int stageCapMs,
        int reserveMs = RecycleReserveMs) =>
        (int)Math.Clamp(
            Math.Min(stageCapMs, TotalMs - reserveMs - elapsedMs),
            0, stageCapMs);

    /// <summary>Milliseconds left inside TotalMs (never negative).</summary>
    public static int RemainingMs(long elapsedMs) =>
        (int)Math.Clamp(TotalMs - elapsedMs, 0, TotalMs);
}

/// <summary>Window-title variants for open_app verification: asking for
/// «المفكرة» opens a window titled "Untitled - Notepad" (or the reverse),
/// so probing only the spoken name burned the full 2s poll unverified.</summary>
public static class AppTitleMatch
{
    private static readonly string[][] Groups =
    {
        new[] { "notepad", "المفكرة", "المفكره" },
        new[] { "word", "winword", "الوورد", "وورد", "microsoft word" },
        new[] { "excel", "الاكسل", "اكسل", "microsoft excel" },
        new[] { "powerpoint", "powerpnt", "الباوربوينت", "بوربوينت",
                "microsoft powerpoint" },
        new[] { "outlook", "اوتلوك", "microsoft outlook" },
        new[] { "onenote", "ون نوت", "microsoft onenote" },
        new[] { "capcut", "كاب كات", "كابكات" },
        new[] { "chrome", "الكروم", "كروم", "google chrome" },
        // Explorer's foreground title is the folder name ("Home",
        // "This PC"), never the word Explorer — without these an
        // open-explorer verify always read as a mismatch.
        new[] { "explorer", "مستكشف الملفات", "الملفات", "file explorer",
                "this pc", "home" },
        new[] { "calculator", "الحاسبة", "حاسبة", "calc", "calculatorapp" },
        new[] { "paint", "الرسام", "رسام", "mspaint", "paint 3d",
                "الرسام ثلاثي", "الرسام ثلاثي الابعاد", "paintstudio" },
        // Windows titles it «إعدادات» (no ال) on Isaac's PC while
        // the command says «الإعدادات» — both, plus the process.
        new[] { "settings", "الإعدادات", "الاعدادات", "إعدادات",
                "اعدادات", "systemsettings", "ms-settings" },
        new[] { "terminal", "الطرفية", "windows terminal" },
        new[] { "edge", "microsoft edge" },
        new[] { "firefox", "فايرفوكس" },
        new[] { "whatsapp", "واتساب" },
        new[] { "telegram", "تيليجرام", "تلغرام" },
        new[] { "spotify", "سبوتيفاي" },
        new[] { "blockbench" },
        // Adobe: window titles carry the product (+ year/document),
        // processes are Photoshop/Illustrator/AfterFX/... (v26).
        new[] { "adobe photoshop", "photoshop", "فوتوشوب" },
        new[] { "adobe illustrator", "illustrator", "اليستريتور" },
        new[] { "adobe premiere pro", "premiere pro", "بريمير" },
        new[] { "adobe after effects", "after effects", "afterfx",
                "افتر افكتس" },
        new[] { "adobe indesign", "indesign", "ان ديزاين" },
        new[] { "adobe acrobat", "acrobat", "acrord32", "اكروبات" },
        new[] { "adobe audition", "audition", "اوديشن" },
        new[] { "adobe lightroom", "lightroom", "لايت روم" },
        new[] { "adobe media encoder", "media encoder" },
    };

    // Windows' own text-input host window ("Microsoft Text Input
    // Application", process TextInputHost) is NEVER the app the
    // user asked to open. v28 false success: opening Word/Excel
    // "verified" against it because the probe list added the FIRST
    // token of "Microsoft Word" ("microsoft") and substring-matched
    // the title. Excluded unconditionally, title and process.
    private static bool IsExcludedWindow(string normalized) =>
        normalized.Contains("text input") ||
        normalized is "textinputhost" or "ctfmon";

    private static string[] Tokens(string normalized) =>
        normalized.Split(new[] { ' ', '-', '–', '—', '|', ':', ';',
                ',', '.', '(', ')', '[', ']', '/', '\\', '_', '•' },
            StringSplitOptions.RemoveEmptyEntries);

    // Whole-token phrase match: probe tokens must appear as a
    // contiguous token run in the title. "word" matches
    // "Document1 - Word" but not "Password"; "microsoft word"
    // never matches "Microsoft Text Input Application".
    private static bool TitleHasPhrase(string[] titleTokens,
        string probe)
    {
        var pt = Tokens(probe);
        if (pt.Length == 0 || pt.Length > titleTokens.Length)
            return false;
        for (var i = 0; i + pt.Length <= titleTokens.Length; i++)
        {
            var ok = true;
            for (var j = 0; j < pt.Length; j++)
                if (titleTokens[i + j] != pt[j]) { ok = false; break; }
            if (ok) return true;
        }
        return false;
    }

    public static bool Matches(string? title, string? name, string? target)
    {
        var t = FastCommands.Normalize(title ?? "");
        if (t.Length == 0 || IsExcludedWindow(t)) return false;
        var probes = new List<string>();
        void Add(string? s)
        {
            // "ms-settings:" -> "ms-settings": the protocol colon
            // kept the probe from ever equalling its title group,
            // so «إعدادات» never matched the settings open.
            // NO first-token probe: "Microsoft Word" must not
            // degrade to "microsoft" (v28 Text Input false hit).
            var n = FastCommands.Normalize(s ?? "").TrimEnd(':');
            if (n.Length > 0) probes.Add(n);
            // «الإعدادات» probe must also match title «إعدادات».
            if (n.StartsWith("ال", StringComparison.Ordinal) &&
                n.Length > 4)
                probes.Add(n[2..]);
        }
        Add(name);
        if (!string.IsNullOrEmpty(target))
            Add(Path.GetFileNameWithoutExtension(target));
        foreach (var group in Groups)
            if (group.Any(g => probes.Contains(FastCommands.Normalize(g))))
                probes.AddRange(group.Select(FastCommands.Normalize));
        var titleTokens = Tokens(t);
        return probes.Distinct().Any(p => p.Length > 1 &&
            TitleHasPhrase(titleTokens, p));
    }

    /// <summary>Process-name match for windows whose title is empty
    /// or localized (Paint canvas, Settings, Calculator UWP):
    /// asking for «الرسام ثلاثي» / ms-settings: must recognize the
    /// already-open mspaint/PaintStudio/SystemSettings process
    /// instead of declaring the open fatal.</summary>
    public static bool ProcessMatches(string? process, string? name,
        string? target)
    {
        var p = FastCommands.Normalize(process ?? "");
        if (p.Length == 0 || IsExcludedWindow(p)) return false;
        var probes = new[] { name, target,
                Path.GetFileNameWithoutExtension(target ?? "") }
            .Select(s => FastCommands.Normalize(s ?? "").TrimEnd(':'))
            .Where(s => s.Length > 0).ToList();
        if (probes.Contains(p)) return true;
        foreach (var group in Groups)
        {
            var g = group.Select(FastCommands.Normalize).ToList();
            if (g.Contains(p) && probes.Any(g.Contains)) return true;
        }
        return false;
    }
}

/// <summary>Context-menu labels for the GUI create workflow (Windows UI
/// languages). Exact match only: "Rich Text Document" must never be
/// mistaken for "Text Document".</summary>
public static class CreateMenuLabels
{
    public static readonly string[] New =
        { "New", "جديد", "Nouveau", "Nuevo", "Neu", "Nuovo" };
    public static readonly string[] Folder =
        { "Folder", "مجلد", "Dossier", "Carpeta", "Ordner", "Cartella" };
    public static readonly string[] TextDocument =
    {
        "Text Document", "New Text Document", "Text Document (.txt)",
        "مستند نصي", "مستند نصي جديد", "مستند نصي (.txt)",
        "مستند نص", "مستند نص جديد", "مستند نص (.txt)",
        "Document texte", "Nouveau document texte",
        "Documento de texto", "Nuevo documento de texto",
        "Textdokument", "Neues Textdokument", "Documento di testo",
    };
    public static readonly string[] Delete =
    {
        "Delete", "حذف", "Supprimer", "Eliminar", "Borrar",
        "Löschen", "Loschen", "Elimina", "إزالة",
    };
    /// <summary>Confirmation-dialog accept buttons (recycle-bin delete).</summary>
    public static readonly string[] ConfirmYes =
    {
        "Yes", "نعم", "Oui", "Sí", "Si", "Ja", "Sì",
        "Delete", "حذف", "Move to Recycle Bin", "نقل إلى سلة المحذوفات",
    };

    /// <summary>Normalize a menu label for EXACT comparison: strip the
    /// accelerator '&', trailing ellipsis (… or ...), and the (.txt)
    /// suffix some shells append. Nothing else is forgiven.</summary>
    public static string NormalizeMenuLabel(string? label)
    {
        var n = FastCommands.Normalize((label ?? "").Replace("&", ""));
        n = n.Replace("(.txt)", "").Trim();
        while (n.EndsWith("...") || n.EndsWith("…") || n.EndsWith("."))
            n = n[..^1].TrimEnd();
        return n;
    }

    /// <summary>EXACT normalized equality only. Contains/prefix/suffix
    /// matching is what made «جديد» match «تراجع عن جديد» (Undo New) in
    /// the v10 log — the seen list had a real «جديد» right there. Short
    /// labels are the most dangerous to contains-match, so no label,
    /// short or long, ever contains-matches a menu item.</summary>
    public static bool Matches(string? label, string[] candidates)
    {
        var n = NormalizeMenuLabel(label);
        if (n.Length == 0) return false;
        // Undo entries («تراجع عن جديد», "Undo Delete") never match,
        // whatever the candidate list.
        if (n.Contains(FastCommands.Normalize("تراجع")) ||
            n.StartsWith("undo") || n.Contains("annuler") ||
            n.Contains("deshacer") || n.Contains("ruckgangig"))
            return false;
        // Rich Text / WordPad must never pass as plain Text Document.
        if (n.Contains("rich") || n.Contains("غني") || n.Contains("منسق"))
            return false;
        return candidates.Any(c => NormalizeMenuLabel(c) == n);
    }
}
