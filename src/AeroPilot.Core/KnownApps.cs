namespace AeroPilot.Core;

/// <summary>Where a known app's install tree lives, relative to a
/// well-known base folder the host resolves.</summary>
public enum InstallBase { ProgramFiles, ProgramFilesX86, LocalAppData }

/// <summary>
/// Microsoft Office + CapCut catalog (v27, same root cause as Adobe
/// v26): «افتح وورد» mapped to the bare word "winword", «افتح كاب كات»
/// matched nothing at all. Office installs live under
/// Program Files\Microsoft Office\root\Office16\WINWORD.EXE (older:
/// Microsoft Office\Office15 etc.); CapCut installs per-user under
/// LocalAppData\CapCut\Apps\&lt;version&gt;\CapCut.exe. Neither is found
/// by a bare-word shell guess reliably, and a missing install must
/// be reported honestly (not_installed), never guessed.
/// The host resolver searches Start Menu display names, then these
/// install roots for the exe, then registry/PATH.
/// </summary>
public sealed record KnownApp(string Canonical, string[] Aliases,
    string[] ExeNames, string ProcessName, string SourceTag,
    int LaunchBudgetMs, (InstallBase Base, string Relative)[] Roots);

public static class KnownApps
{
    private static (InstallBase, string)[] OfficeRoots() => new[]
    {
        (InstallBase.ProgramFiles, @"Microsoft Office\root"),
        (InstallBase.ProgramFiles, "Microsoft Office"),
        (InstallBase.ProgramFilesX86, @"Microsoft Office\root"),
        (InstallBase.ProgramFilesX86, "Microsoft Office"),
    };

    public static readonly KnownApp[] Catalog =
    {
        new("Microsoft Word",
            new[] { "word", "winword", "وورد", "الوورد", "الورد",
                    "microsoft word", "مايكروسوفت وورد" },
            new[] { "WINWORD.EXE" }, "WINWORD", "office", 20000,
            OfficeRoots()),
        new("Microsoft Excel",
            new[] { "excel", "اكسل", "الاكسل", "إكسل", "الإكسل",
                    "microsoft excel", "مايكروسوفت اكسل" },
            new[] { "EXCEL.EXE" }, "EXCEL", "office", 20000,
            OfficeRoots()),
        new("Microsoft PowerPoint",
            new[] { "powerpoint", "powerpnt", "بوربوينت",
                    "الباوربوينت", "باوربوينت",
                    "microsoft powerpoint" },
            new[] { "POWERPNT.EXE" }, "POWERPNT", "office", 20000,
            OfficeRoots()),
        new("Microsoft Outlook",
            new[] { "outlook", "اوتلوك", "الأوتلوك", "الاوتلوك",
                    "microsoft outlook" },
            new[] { "OUTLOOK.EXE" }, "OUTLOOK", "office", 20000,
            OfficeRoots()),
        new("Microsoft OneNote",
            new[] { "onenote", "one note", "ون نوت", "الون نوت",
                    "microsoft onenote" },
            new[] { "ONENOTE.EXE" }, "ONENOTE", "office", 20000,
            OfficeRoots()),
        new("CapCut",
            new[] { "capcut", "cap cut", "كاب كات", "كابكات",
                    "الكاب كات", "كاب كت" },
            new[] { "CapCut.exe" }, "CapCut", "capcut", 20000,
            new[]
            {
                (InstallBase.LocalAppData, @"CapCut\Apps"),
                (InstallBase.LocalAppData, "CapCut"),
                (InstallBase.LocalAppData, @"Programs\CapCut"),
            }),
    };

    public static KnownApp? Match(string? name)
    {
        var n = FastCommands.Normalize(name ?? "");
        if (n.Length == 0) return null;
        foreach (var app in Catalog)
            if (FastCommands.Normalize(app.Canonical) == n ||
                FastCommands.Normalize(app.ProcessName) == n ||
                app.Aliases.Any(a => FastCommands.Normalize(a) == n) ||
                app.ExeNames.Any(e => FastCommands.Normalize(
                    Path.GetFileNameWithoutExtension(e)) == n))
                return app;
        return null;
    }

    public static bool IsKnown(string? name) => Match(name) is not null;

    /// <summary>Pick the exe from candidate paths under the app's
    /// install roots (pure/unit-testable): exact exe name, inside a
    /// folder path mentioning the product/process (Office16,
    /// CapCut version folder); newest path first so the highest
    /// CapCut version / Office16 beats Office15.</summary>
    public static string? PickExe(KnownApp app,
        IEnumerable<string> candidatePaths)
    {
        var hits = candidatePaths
            .Where(p => app.ExeNames.Any(e => string.Equals(
                Path.GetFileName(p), e,
                StringComparison.OrdinalIgnoreCase)))
            .Where(p =>
            {
                var dir = Path.GetDirectoryName(p) ?? "";
                var segs = dir.Split(new[] { '\\', '/' },
                    StringSplitOptions.RemoveEmptyEntries);
                // Office: ...\Microsoft Office\root\Office16\...
                // CapCut: ...\CapCut\Apps\8.1.0.1234\CapCut.exe
                return segs.Any(seg =>
                    seg.Contains("Microsoft Office",
                        StringComparison.OrdinalIgnoreCase) ||
                    seg.Contains("Office1",
                        StringComparison.OrdinalIgnoreCase) ||
                    seg.Equals("CapCut",
                        StringComparison.OrdinalIgnoreCase) ||
                    seg.Contains(app.ProcessName,
                        StringComparison.OrdinalIgnoreCase));
            })
            .OrderByDescending(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return hits.FirstOrDefault();
    }

    /// <summary>Start Menu / registry display-name match: "Word",
    /// "Microsoft Word", "Excel 2016", "CapCut" match their product;
    /// "Microsoft Office" alone and other products do not.</summary>
    public static bool DisplayNameMatches(KnownApp app,
        string? displayName)
    {
        var d = FastCommands.Normalize(
            Path.GetFileNameWithoutExtension(displayName ?? ""));
        if (d.Length == 0) return false;
        var canon = FastCommands.Normalize(app.Canonical);
        if (d == canon || d.StartsWith(canon + " ",
                StringComparison.Ordinal))
            return true;
        // Office shortcuts are often just "Word"/"Excel"/"Outlook";
        // CapCut's is "CapCut". Exact alias only, no prefix games.
        return app.Aliases.Any(a =>
            FastCommands.Normalize(a) == d &&
            !d.Contains("office"));
    }
}
