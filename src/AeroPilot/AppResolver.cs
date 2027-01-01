using Microsoft.Win32;
using AeroPilot.Core;

namespace AeroPilot;

/// <summary>Resolve an app name beyond aliases: Start Menu shortcuts,
/// Adobe install folders, installed-apps registry (DisplayName -> exe),
/// then PATH. Fuzzy scoring is pure (AppSearch); close rivals are
/// listed, never guessed.
///
/// Adobe (v26): "photoshop" / «فوتوشوب» used to fall through to the
/// bare-word shell guess, which launches nothing. Adobe products now
/// resolve by canonical name against Start Menu display names
/// ("Adobe Photoshop 2025"), then Program Files\Adobe install
/// folders for the real exe, then registry/PATH — and report an
/// honest not_installed instead of guessing.</summary>
public static class AppResolver
{
    public sealed record Result(string? Target, string Source, List<string> Candidates);

    public static Result Resolve(string name)
    {
        var alias = FastCommands.ResolveApp(name);
        var adobe = AdobeApps.Match(name) ?? AdobeApps.Match(alias);
        // Office/CapCut (v27): same discipline as Adobe — canonical
        // name, install-root search, honest not_installed.
        var known = KnownApps.Match(name) ?? KnownApps.Match(alias);
        if (adobe is null && known is null &&
            (FastCommands.IsKnownApp(name) || alias.Contains("://") ||
             alias.EndsWith(':')))
            return new(alias, "alias", new());
        var query = adobe?.Canonical ?? known?.Canonical ?? name;
        var catalogTag = adobe is not null ? "adobe"
            : known?.SourceTag;

        // 1) Start Menu shortcuts (user + common) + Desktop, recursive.
        var shortcuts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                @"Microsoft\Windows\Start Menu\Programs"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                @"Microsoft\Windows\Start Menu\Programs"),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        })
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                foreach (var lnk in Directory.EnumerateFiles(root, "*.lnk",
                    new EnumerationOptions { RecurseSubdirectories = true,
                        MaxRecursionDepth = 4, IgnoreInaccessible = true }))
                    shortcuts.TryAdd(Path.GetFileNameWithoutExtension(lnk), lnk);
            }
            catch { }
        }
        foreach (var key in shortcuts.Keys
                     .Where(k => ShellSafety.IsRiskyShortcut(k, name)).ToList())
            shortcuts.Remove(key);
        if (adobe is not null)
        {
            // "Adobe Photoshop 2025" / "... CC" display names, newest
            // first; Creative Cloud and other Adobe apps never match.
            var adobeShortcut = shortcuts
                .Where(kv => AdobeApps.DisplayNameMatches(adobe, kv.Key))
                .OrderByDescending(kv => kv.Key,
                    StringComparer.OrdinalIgnoreCase)
                .Select(kv => kv.Value).FirstOrDefault();
            if (adobeShortcut is not null)
                return new(adobeShortcut, "adobe", new());
        }
        if (known is not null)
        {
            var knownShortcut = shortcuts
                .Where(kv => KnownApps.DisplayNameMatches(known, kv.Key))
                .OrderByDescending(kv => kv.Key,
                    StringComparer.OrdinalIgnoreCase)
                .Select(kv => kv.Value).FirstOrDefault();
            if (knownShortcut is not null)
                return new(knownShortcut, known.SourceTag, new());
        }
        var (best, rivals) = AppSearch.Pick(shortcuts.Keys, query);
        if (best is not null)
            return new(shortcuts[best],
                catalogTag ?? "start_menu", new());
        if (rivals.Count > 0 && adobe is null && known is null)
            return new(null, "start_menu", rivals);

        // 2) Adobe install folders: Program Files\Adobe\<Product
        // Year>\<exe> (AfterFX one level down in Support Files).
        if (adobe is not null)
        {
            var found = new List<string>();
            foreach (var programFiles in new[]
            {
                Environment.GetFolderPath(
                    Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(
                    Environment.SpecialFolder.ProgramFilesX86),
            })
            {
                var adobeRoot = Path.Combine(programFiles, "Adobe");
                if (!Directory.Exists(adobeRoot)) continue;
                try
                {
                    foreach (var dir in Directory.EnumerateDirectories(
                                 adobeRoot))
                    {
                        if (!Path.GetFileName(dir).StartsWith(
                                adobe.FolderPrefix,
                                StringComparison.OrdinalIgnoreCase))
                            continue;
                        foreach (var exe in adobe.ExeNames)
                            try
                            {
                                found.AddRange(Directory.EnumerateFiles(
                                    dir, exe,
                                    new EnumerationOptions
                                    {
                                        RecurseSubdirectories = true,
                                        MaxRecursionDepth = 2,
                                        IgnoreInaccessible = true,
                                    }));
                            }
                            catch { }
                    }
                }
                catch { }
            }
            if (AdobeApps.PickExe(adobe, found) is { } exePath)
                return new(exePath, "adobe", new());
        }

        // 2b) Office/CapCut install roots: Microsoft Office\root\
        // Office16\WINWORD.EXE, LocalAppData\CapCut\Apps\<ver>\
        // CapCut.exe (newest version folder wins via PickExe).
        if (known is not null)
        {
            var found = new List<string>();
            foreach (var (installBase, relative) in known.Roots)
            {
                var baseDir = installBase switch
                {
                    InstallBase.ProgramFiles => Environment
                        .GetFolderPath(Environment.SpecialFolder
                            .ProgramFiles),
                    InstallBase.ProgramFilesX86 => Environment
                        .GetFolderPath(Environment.SpecialFolder
                            .ProgramFilesX86),
                    _ => Environment.GetFolderPath(
                        Environment.SpecialFolder.LocalApplicationData),
                };
                var rootDir = Path.Combine(baseDir, relative);
                if (!Directory.Exists(rootDir)) continue;
                foreach (var exe in known.ExeNames)
                    try
                    {
                        found.AddRange(Directory.EnumerateFiles(
                            rootDir, exe,
                            new EnumerationOptions
                            {
                                RecurseSubdirectories = true,
                                MaxRecursionDepth = 3,
                                IgnoreInaccessible = true,
                            }));
                    }
                    catch { }
            }
            if (KnownApps.PickExe(known, found) is { } knownExe)
                return new(knownExe, known.SourceTag, new());
        }

        // 3) Installed apps registry: DisplayName -> DisplayIcon/InstallLocation exe.
        var installed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (hive, view) in new[]
        {
            (RegistryHive.CurrentUser, RegistryView.Default),
            (RegistryHive.LocalMachine, RegistryView.Registry64),
            (RegistryHive.LocalMachine, RegistryView.Registry32),
        })
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var uninstall = baseKey.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (uninstall is null) continue;
                foreach (var subName in uninstall.GetSubKeyNames())
                {
                    try
                    {
                        using var sub = uninstall.OpenSubKey(subName);
                        var display = sub?.GetValue("DisplayName") as string;
                        if (string.IsNullOrWhiteSpace(display)) continue;
                        var exe = ExeFromRegistry(sub!);
                        if (exe is not null) installed.TryAdd(display.Trim(), exe);
                    }
                    catch { }
                }
            }
            catch { }
        }
        if (adobe is not null)
        {
            var registryHit = installed
                .Where(kv => AdobeApps.DisplayNameMatches(adobe, kv.Key))
                .OrderByDescending(kv => kv.Key,
                    StringComparer.OrdinalIgnoreCase)
                .Select(kv => kv.Value).FirstOrDefault();
            if (registryHit is not null)
                return new(registryHit, "adobe", new());
        }
        if (known is not null)
        {
            var knownRegistry = installed
                .Where(kv => KnownApps.DisplayNameMatches(known, kv.Key))
                .OrderByDescending(kv => kv.Key,
                    StringComparer.OrdinalIgnoreCase)
                .Select(kv => kv.Value).FirstOrDefault();
            if (knownRegistry is not null)
                return new(knownRegistry, known.SourceTag, new());
        }
        (best, rivals) = AppSearch.Pick(installed.Keys, query);
        if (best is not null)
            return new(installed[best],
                catalogTag ?? "registry", new());
        if (rivals.Count > 0 && adobe is null && known is null)
            return new(null, "registry", rivals);

        // 4) PATH executables (name, name.exe / Adobe exe stems).
        var pathDirs = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries);
        var exeNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in pathDirs)
        {
            try
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var exe in Directory.EnumerateFiles(dir, "*.exe"))
                    exeNames.TryAdd(Path.GetFileNameWithoutExtension(exe), exe);
            }
            catch { }
        }
        if (adobe is not null)
            foreach (var exe in adobe.ExeNames)
                if (exeNames.TryGetValue(
                        Path.GetFileNameWithoutExtension(exe), out var p))
                    return new(p, "adobe", new());
        if (known is not null)
            foreach (var exe in known.ExeNames)
                if (exeNames.TryGetValue(
                        Path.GetFileNameWithoutExtension(exe), out var kp))
                    return new(kp, known.SourceTag, new());
        (best, rivals) = AppSearch.Pick(exeNames.Keys, query);
        if (best is not null)
            return new(exeNames[best],
                catalogTag ?? "path", new());
        if (rivals.Count > 0 && adobe is null && known is null)
            return new(null, "path", rivals);

        // Adobe searched everywhere: honest not-installed, never a
        // bare-word shell guess that cannot launch.
        if (adobe is not null)
            return new(null, "not_installed",
                new List<string> { adobe.Canonical });
        if (known is not null)
            return new(null, "not_installed",
                new List<string> { known.Canonical });

        // Last resort: shell may resolve it (App Paths / protocol).
        return new(alias, "shell", new());
    }

    private static string? ExeFromRegistry(RegistryKey sub)
    {
        var icon = sub.GetValue("DisplayIcon") as string;
        if (!string.IsNullOrWhiteSpace(icon))
        {
            var path = icon.Split(',')[0].Trim().Trim('"');
            path = Environment.ExpandEnvironmentVariables(path);
            if (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(path)) return path;
        }
        var location = sub.GetValue("InstallLocation") as string;
        if (!string.IsNullOrWhiteSpace(location))
        {
            location = Environment.ExpandEnvironmentVariables(location.Trim().Trim('"'));
            try
            {
                if (Directory.Exists(location))
                {
                    var exes = Directory.EnumerateFiles(location, "*.exe",
                        SearchOption.TopDirectoryOnly)
                        .Where(e => !Path.GetFileName(e).Contains("unins",
                            StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    if (exes.Count == 1) return exes[0];
                }
            }
            catch { }
        }
        return null;
    }
}
