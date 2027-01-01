namespace AeroPilot.Core;

/// <summary>
/// Adobe app catalog (v26 root-cause fix). "Open Photoshop" failed
/// with shell target "photoshop" not found: there was no Adobe
/// alias, AppResolver fell through Start Menu/registry/PATH to the
/// bare-word shell guess, and Process.Start("photoshop") has no
/// App Paths entry to resolve. Adobe installs live under
/// Program Files\Adobe\Adobe Photoshop &lt;year&gt;\Photoshop.exe with
/// Start Menu entries like "Adobe Photoshop 2025" — neither matches
/// the bare word "photoshop" exactly, and Arabic «فوتوشوب» matched
/// nothing at all.
///
/// The catalog maps every spoken form (Arabic transliterations
/// included) to the canonical product, its exe name(s) and its
/// install-folder prefix. The host resolver searches, in order:
/// Start Menu (fuzzy on the canonical name), Program Files\Adobe
/// install folders for the exe, registry, PATH. When nothing is
/// found the result is an honest not_installed — never a shell
/// guess at a bare word that cannot launch.
/// </summary>
public sealed record AdobeApp(string Canonical, string[] Aliases,
    string[] ExeNames, string FolderPrefix, string ProcessName);

public static class AdobeApps
{
    public static readonly AdobeApp[] Catalog =
    {
        new("Adobe Photoshop",
            new[] { "photoshop", "فوتوشوب", "الفوتوشوب", "adobe photoshop" },
            new[] { "Photoshop.exe" }, "Adobe Photoshop", "Photoshop"),
        new("Adobe Illustrator",
            new[] { "illustrator", "اليستريتور", "الإليستريتور", "الستريتور", "adobe illustrator" },
            new[] { "Illustrator.exe" }, "Adobe Illustrator", "Illustrator"),
        new("Adobe Premiere Pro",
            new[] { "premiere", "premiere pro", "بريمير", "البريمير", "adobe premiere pro", "adobe premiere" },
            new[] { "Adobe Premiere Pro.exe" }, "Adobe Premiere Pro", "Adobe Premiere Pro"),
        new("Adobe After Effects",
            new[] { "after effects", "افتر افكتس", "أفتر إفكتس", "الافتر افكتس", "adobe after effects" },
            new[] { "AfterFX.exe" }, "Adobe After Effects", "AfterFX"),
        new("Adobe InDesign",
            new[] { "indesign", "ان ديزاين", "إنديزاين", "adobe indesign" },
            new[] { "InDesign.exe" }, "Adobe InDesign", "InDesign"),
        new("Adobe Acrobat",
            new[] { "acrobat", "اكروبات", "الأكروبات", "adobe acrobat", "acrobat reader", "adobe reader" },
            new[] { "Acrobat.exe", "AcroRd32.exe" }, "Adobe Acrobat", "Acrobat"),
        new("Adobe Audition",
            new[] { "audition", "اوديشن", "أوديشن", "adobe audition" },
            new[] { "Adobe Audition.exe" }, "Adobe Audition", "Adobe Audition"),
        new("Adobe Media Encoder",
            new[] { "media encoder", "ميديا انكودر", "adobe media encoder" },
            new[] { "Adobe Media Encoder.exe" }, "Adobe Media Encoder", "Adobe Media Encoder"),
        new("Adobe Lightroom",
            new[] { "lightroom", "لايت روم", "لايتروم", "adobe lightroom" },
            new[] { "Lightroom.exe" }, "Adobe Lightroom", "Lightroom"),
        new("Adobe XD",
            new[] { "adobe xd", "xd" },
            new[] { "XD.exe" }, "Adobe XD", "XD"),
        new("Adobe Animate",
            new[] { "animate", "انيميت", "adobe animate" },
            new[] { "Animate.exe" }, "Adobe Animate", "Animate"),
        new("Adobe Dreamweaver",
            new[] { "dreamweaver", "دريم ويفر", "adobe dreamweaver" },
            new[] { "Dreamweaver.exe" }, "Adobe Dreamweaver", "Dreamweaver"),
    };

    /// <summary>The Adobe product a spoken/typed name refers to, or
    /// null. Matches canonical, alias, exe stem and process name,
    /// normalized both sides (Arabic included).</summary>
    public static AdobeApp? Match(string? name)
    {
        var n = FastCommands.Normalize(name ?? "");
        if (n.Length == 0) return null;
        foreach (var app in Catalog)
        {
            if (FastCommands.Normalize(app.Canonical) == n ||
                FastCommands.Normalize(app.ProcessName) == n ||
                app.Aliases.Any(a => FastCommands.Normalize(a) == n) ||
                app.ExeNames.Any(e => FastCommands.Normalize(
                    Path.GetFileNameWithoutExtension(e)) == n))
                return app;
        }
        return null;
    }

    public static bool IsAdobe(string? name) => Match(name) is not null;

    /// <summary>Pick the exe from candidate paths the host found
    /// under Program Files\Adobe (pure, so it is unit-testable):
    /// exact exe name inside a folder starting with the product
    /// prefix wins; newest year folder first; helper/uninstaller
    /// exes never count.</summary>
    public static string? PickExe(AdobeApp app,
        IEnumerable<string> candidatePaths)
    {
        var hits = candidatePaths
            .Where(p => app.ExeNames.Any(e => string.Equals(
                Path.GetFileName(p), e,
                StringComparison.OrdinalIgnoreCase)))
            .Where(p =>
            {
                // Any ancestor folder: "Adobe Photoshop 2025",
                // "Adobe After Effects 2024\Support Files" (AfterFX
                // lives one level down), bare "Adobe Photoshop".
                var dir = Path.GetDirectoryName(p) ?? "";
                return dir.Split(new[] { '\\', '/' },
                        StringSplitOptions.RemoveEmptyEntries)
                    .Any(seg => seg.StartsWith(app.FolderPrefix,
                                    StringComparison.OrdinalIgnoreCase) ||
                                seg.Contains(app.ProcessName,
                                    StringComparison.OrdinalIgnoreCase));
            })
            .OrderByDescending(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return hits.FirstOrDefault();
    }

    /// <summary>Start Menu / registry display-name match for a
    /// canonical product: "Adobe Photoshop 2025" and "Adobe
    /// Photoshop CC" match; "Adobe Creative Cloud" does not.</summary>
    public static bool DisplayNameMatches(AdobeApp app,
        string? displayName)
    {
        var d = FastCommands.Normalize(
            Path.GetFileNameWithoutExtension(displayName ?? ""));
        if (d.Length == 0) return false;
        var canon = FastCommands.Normalize(app.Canonical);
        return d == canon ||
               d.StartsWith(canon + " ", StringComparison.Ordinal);
    }
}
