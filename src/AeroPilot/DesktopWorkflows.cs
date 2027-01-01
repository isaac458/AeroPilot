using AeroPilot.Core;

namespace AeroPilot;

/// <summary>Generic desktop workflows shared by fast lane, direct tools and
/// deep agent: close (without save) and local file search. No web fallback.</summary>
public static class DesktopWorkflows
{
    /// <summary>Close a window and VERIFY it is gone. UWP apps
    /// (Calculator) live in an ApplicationFrameHost frame: one
    /// WM_CLOSE to the foreground used to be reported as sent while
    /// the window stayed open. Now: resolve the exact window handle,
    /// WM_CLOSE it, poll handle/window-list (save dialog handled),
    /// then activate + Alt+F4 as the second method, poll again.
    /// "done" only when the handle is dead and no matching window
    /// remains; the host process may outlive a UWP window, so window
    /// absence is the criterion (process state is logged).</summary>
    public static async Task<string> CloseWindowAsync(
        string title, bool withoutSave, StageLog log, ArrowOverlay? arrow = null)
    {
        var target = title.Length > 0
            ? NativeInput.FindWindow(title)
            : NativeInput.ForegroundInfo();
        if (target is null || target.IsSelf)
            return title.Length > 0
                ? $"failed: no window matching \"{title}\""
                : "failed: no foreground window to close";
        var before = target.Title;
        // UWP: target may be the CoreWindow; close its
        // ApplicationFrameWindow ancestor instead (WM_CLOSE/Alt+F4
        // to the CoreWindow left Calculator open in the log).
        var frame = NativeInput.FrameOf(target);
        var handle = frame.Handle;
        if (ShellSafety.IsShellSurface(frame.ClassName))
            return "failed: no open window in front (taskbar/desktop is focused); " +
                   "nothing was closed";
        if (handle != target.Handle)
            log.Line("close_frame_resolved",
                $"from_class={target.ClassName} frame_class={frame.ClassName} " +
                $"title={PointerTag.Short(before)}");
        bool Gone() => !NativeInput.IsAlive(handle) &&
            !NativeInput.IsAlive(target.Handle) &&
            NativeInput.ListWindowInfos().All(w => w.Handle != handle);
        bool ProcessAlive()
        {
            try { return !System.Diagnostics.Process
                .GetProcessById(target.ProcessId).HasExited; }
            catch { return false; }
        }
        async Task<string?> PollGoneAsync(int timeoutMs, string method)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                if (Gone())
                {
                    log.Line("close_window_verify",
                        $"method={method} gone=True " +
                        $"process_alive={ProcessAlive()} " +
                        $"title={PointerTag.Short(before)}");
                    return $"done: closed \"{before}\"" +
                           (withoutSave ? " without saving" : "");
                }
                // Save dialog may appear instead of closing.
                var snapshot = UiaTree.ReadSnapshot(120, forceFresh: true,
                    budgetMs: 250);
                var dontSave = snapshot.Elements.FirstOrDefault(e =>
                    e.Enabled && CloseWorkflow.IsDontSaveLabel(e.Name));
                if (dontSave is not null)
                {
                    if (!withoutSave)
                        return "save dialog is open; ask the user whether to save";
                    var cx = dontSave.X + dontSave.Width / 2;
                    var cy = dontSave.Y + dontSave.Height / 2;
                    if (arrow is not null)
                    {
                        log.Line("pointer_glide",
                            $"x={cx} y={cy} label={PointerTag.Short(dontSave.Name)}");
                        arrow.GlideTo(cx, cy, dontSave.Name);
                        await Task.Delay(280);
                    }
                    if (snapshot.TryActivate(dontSave) is null)
                        NativeInput.ClickAt(cx, cy);
                    arrow?.ClickPulse();
                }
                await Task.Delay(120);
            }
            log.Line("close_window_verify",
                $"method={method} gone={Gone()} " +
                $"process_alive={ProcessAlive()} " +
                $"title={PointerTag.Short(before)}");
            return Gone()
                ? $"done: closed \"{before}\"" +
                  (withoutSave ? " without saving" : "")
                : null;
        }

        log.Line("close_window",
            $"title_chars={before.Length} without_save={withoutSave} " +
            $"pid={target.ProcessId} process={target.ProcessName} " +
            $"class={target.ClassName} frame_class={frame.ClassName}");
        // Method 1: WM_CLOSE to the FRAME handle.
        NativeInput.CloseWindow(handle);
        if (await PollGoneAsync(2000, "wm_close_frame") is { } first)
            return first;
        // Method 2: UIA WindowPattern.Close on the frame.
        if (UiaWindowClose.TryClose(handle) &&
            await PollGoneAsync(2000, "uia_window_close") is { } uia)
            return uia;
        // Method 3: click the frame's X button (top-right caption),
        // pointer gliding there first so the user sees it.
        var rect = NativeInput.RectOf(handle);
        if (rect.Width > 80 && rect.Height > 40)
        {
            var x = rect.X + rect.Width - 24;
            var y = rect.Y + 16;
            NativeInput.ActivateWindow(handle);
            await Task.Delay(200);
            if (arrow is not null)
            {
                log.Line("pointer_glide", $"x={x} y={y} label=إغلاق");
                arrow.GlideTo(x, y, "إغلاق");
                await Task.Delay(280);
            }
            NativeInput.ClickAt(x, y);
            arrow?.ClickPulse();
            if (await PollGoneAsync(2000, "x_button") is { } xbtn)
                return xbtn;
        }
        // Method 4: activate (retry — foreground rules), Alt+F4.
        for (var i = 0; i < 5 && NativeInput.ForegroundInfo()?.Handle != handle; i++)
        {
            NativeInput.ActivateWindow(handle);
            await Task.Delay(150);
        }
        if (NativeInput.ForegroundInfo()?.Handle == handle)
            NativeInput.Press("alt+f4");
        else
            NativeInput.CloseWindow(handle); // never Alt+F4 another app
        if (await PollGoneAsync(2500, "alt_f4") is { } second)
            return second;
        return $"failed: close sent to \"{before}\" (frame WM_CLOSE + " +
               "UIA WindowPattern + X button + Alt+F4) but the " +
               "window is still open (dialog?)";
    }

    /// <summary>Open/switch to an app and verify a matching window
    /// EXISTS (any window, not only foreground). Existing window:
    /// activate with retries (SetForegroundWindow rules meant Chrome
    /// stayed behind Notepad and the open was reported failed while
    /// Chrome was in fact open). New launch: poll for any matching
    /// window, activate it, done when it exists.</summary>
    public static async Task<string> OpenAppAsync(string name,
        string target, StageLog log)
    {
        // Fast lane hands a plain English app name («Blockbench»)
        // as both name and target: resolve it here (Start Menu /
        // registry / PATH) instead of shell-guessing the bare word.
        if (target == name &&
            (AdobeApps.IsAdobe(name) || KnownApps.IsKnown(name) ||
             !FastCommands.IsKnownApp(name)) &&
            !target.Contains("://") && !target.EndsWith(':') &&
            !target.Contains('\\') && !target.Contains('/'))
        {
            var resolved = AppResolver.Resolve(name);
            log.Line("open_app_resolve",
                $"name={name} source={resolved.Source} " +
                $"target={PointerTag.Short(resolved.Target ?? "ambiguous")}");
            if (resolved.Target is null)
                return resolved.Source == "not_installed"
                    ? $"failed: {resolved.Candidates.FirstOrDefault() ?? name} " +
                      "does not appear to be installed (searched Start " +
                      "Menu, install folders, registry and PATH)"
                    : $"failed: several apps match \"{name}\"; " +
                      "ask the user which: " +
                      string.Join("; ", resolved.Candidates);
            target = resolved.Target;
        }
        NativeInput.WindowInfo? Match()
        {
            // UWP Settings: the foreground CoreWindow is titled
            // «إعدادات» while its top-level frame may be untitled,
            // so the foreground window itself is a candidate too —
            // without it the open verified False with Settings
            // visibly in front (v20 log).
            var candidates = NativeInput.ListWindowInfos();
            if (NativeInput.ForegroundInfo() is { IsSelf: false } fg &&
                candidates.All(w => w.Handle != fg.Handle))
                candidates.Insert(0, fg);
            return candidates.FirstOrDefault(w =>
                AppTitleMatch.Matches(w.Title, name, target) ||
                AppTitleMatch.ProcessMatches(w.ProcessName, name, target) ||
                w.ProcessName.Equals(
                    Path.GetFileNameWithoutExtension(target),
                    StringComparison.OrdinalIgnoreCase));
        }
        async Task<string> ActivateAndReport(
            NativeInput.WindowInfo win, string how)
        {
            var foreground = false;
            for (var i = 0; i < 6; i++)
            {
                if (NativeInput.ForegroundInfo()?.Handle == win.Handle)
                { foreground = true; break; }
                NativeInput.ActivateWindow(win.Handle);
                await Task.Delay(150);
            }
            foreground = foreground ||
                NativeInput.ForegroundInfo()?.Handle == win.Handle;
            log.Line("open_app_verify",
                $"app={name} how={how} exists=True foreground={foreground} " +
                $"window={PointerTag.Short(win.Title)}");
            return $"done: {name} is open (window \"{win.Title}\"";
        }
        if (Match() is { } existing)
            return await ActivateAndReport(existing, "existing");
        if (!FastExecutor.OpenTarget(target, out var reason))
            return $"failed: could not open {name}: {reason}";
        // Settings (SystemSettings) and other UWP frames can take
        // well over 6s to title themselves الإعدادات/Settings.
        var budgetMs = target.StartsWith("ms-settings",
            StringComparison.OrdinalIgnoreCase) ? 12000
            : AdobeApps.IsAdobe(name) ? 20000
            : KnownApps.Match(name)?.LaunchBudgetMs ?? 6000;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < budgetMs)
        {
            await Task.Delay(100);
            if (Match() is { } appeared)
                return await ActivateAndReport(appeared, "launched");
        }
        log.Line("open_app_verify",
            $"app={name} how=launched exists=False foreground=False " +
            $"foreground_now={PointerTag.Short(NativeInput.ForegroundTitle())}");
        return $"failed: {name} started but no matching window appeared " +
               $"(foreground: {NativeInput.ForegroundTitle()})";
    }

    /// <summary>Direct site search: navigate straight to the site's
    /// results URL (youtube.com/results?search_query=...), then
    /// verify by window title or address-bar URL. No typing into
    /// search boxes, no deep rounds, no wandering to Google.</summary>
    public static async Task<string> SearchWebAsync(string query,
        string site, StageLog log)
    {
        var url = DirectTools.SearchUrl(query, site);
        log.Line("search_web", $"site={site} query_chars={query.Length}");
        if (!FastExecutor.OpenTarget(url, out var reason))
            return $"failed: could not open browser for search: {reason}";
        var host = site switch
        {
            "youtube" => "youtube.com", "google" => "google.",
            "bing" => "bing.com", "github" => "github.com",
            "duckduckgo" => "duckduckgo.com", _ => site,
        };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 8000)
        {
            await Task.Delay(200);
            var title = NativeInput.ForegroundTitle();
            var snapshot = UiaTree.ReadSnapshot(60, forceFresh: true,
                budgetMs: 300);
            var address = string.Join(" ", snapshot.Elements
                .Select(e => e.Value));
            var titleHit = title.Contains(query,
                    StringComparison.OrdinalIgnoreCase) ||
                FastCommands.Normalize(title).Contains(
                    FastCommands.Normalize(query));
            var urlHit = address.Contains(host,
                    StringComparison.OrdinalIgnoreCase) &&
                (address.Contains("search", StringComparison.OrdinalIgnoreCase) ||
                 address.Contains("results", StringComparison.OrdinalIgnoreCase));
            if (titleHit || urlHit)
            {
                log.Line("search_web_verify",
                    $"verified=True via={(titleHit ? "title" : "url")} " +
                    $"ms={clock.ElapsedMilliseconds} " +
                    $"title={PointerTag.Short(title)}");
                return $"done: search results for \"{query}\" on {site} are open";
            }
        }
        log.Line("search_web_verify",
            $"verified=False ms={clock.ElapsedMilliseconds} " +
            $"title={PointerTag.Short(NativeInput.ForegroundTitle())}");
        return $"failed: opened {site} search for \"{query}\" " +
               "but could not verify the results page";
    }

    /// <summary>Search Desktop/Documents/Downloads/Start Menu by filename.
    /// Unique best match opens; several matches are listed, never guessed;
    /// none is an honest failure — never a web search.</summary>
    public static string OpenFile(string query, StageLog log,
        bool folderOnly = false)
    {
        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Path.Combine(Environment.GetFolderPath(
                Environment.SpecialFolder.UserProfile), "Downloads"),
            Path.Combine(Environment.GetFolderPath(
                Environment.SpecialFolder.ApplicationData),
                @"Microsoft\Windows\Start Menu\Programs"),
            Path.Combine(Environment.GetFolderPath(
                Environment.SpecialFolder.CommonApplicationData),
                @"Microsoft\Windows\Start Menu\Programs"),
        };
        var hits = new List<(int Score, string Path)>();
        // «افتح مجلد X»: folders only, in the user roots (Start Menu
        // folder names would tie with real folders).
        if (folderOnly)
        {
            foreach (var root in roots.Take(3))
            {
                if (!Directory.Exists(root)) continue;
                try
                {
                    foreach (var path in Directory.EnumerateDirectories(root, "*",
                                 new EnumerationOptions
                                 {
                                     RecurseSubdirectories = true,
                                     MaxRecursionDepth = 3,
                                     IgnoreInaccessible = true,
                                 }))
                    {
                        var score = FileSearch.Score(
                            Path.GetFileName(path), query);
                        if (score >= 60) hits.Add((score, path));
                        if (hits.Count > 200) break;
                    }
                }
                catch { /* inaccessible root: skip */ }
            }
            log.Line("open_file_search",
                $"hits={hits.Count} folder_only=True");
            if (hits.Count == 0)
                return $"failed: no local folder matching \"{query}\" " +
                       "on Desktop/Documents/Downloads";
            hits.Sort((a, b) => b.Score.CompareTo(a.Score));
            if (hits.Count(h => h.Score == hits[0].Score) > 1)
                return "several local folders match; candidates: " +
                       string.Join("; ", hits.Take(5).Select(h => h.Path)) +
                       ". Ask the user which one.";
            return FastExecutor.OpenTarget(hits[0].Path)
                ? $"done: opened folder {Path.GetFileName(hits[0].Path)}"
                : $"failed: could not open folder {Path.GetFileName(hits[0].Path)}";
        }
        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                foreach (var path in Directory.EnumerateFiles(root, "*",
                             new EnumerationOptions
                             {
                                 RecurseSubdirectories = true,
                                 MaxRecursionDepth = 3,
                                 IgnoreInaccessible = true,
                             }))
                {
                    var score = FileSearch.Score(Path.GetFileName(path), query);
                    if (score >= 60) hits.Add((score, path));
                    if (hits.Count > 200) break;
                }
            }
            catch { /* inaccessible root: skip */ }
        }
        log.Line("open_file_search", $"hits={hits.Count}");
        if (hits.Count == 0)
            return $"failed: no local file matching \"{query}\" on Desktop/Documents/Downloads; " +
                   "use delegate_task to look on screen instead of searching the web";
        hits.Sort((a, b) => b.Score.CompareTo(a.Score));
        var best = hits[0];
        var tied = hits.Count(h => h.Score == best.Score) > 1;
        if (tied)
            return "several local files match; candidates: " +
                   string.Join("; ", hits.Take(5).Select(h => h.Path)) +
                   ". Pick the exact one the user meant and call open_file " +
                   "with its full filename, or ask the user which.";
        return FastExecutor.OpenTarget(best.Path)
            ? $"done: opened {Path.GetFileName(best.Path)}"
            : $"failed: could not open {Path.GetFileName(best.Path)}";
    }
    /// <summary>«روح لمجلد التنزيلات»: open a known shell folder in
    /// Explorer directly and verify an Explorer window for it came
    /// up (title carries the localized folder name or the path leaf).
    /// No model round — deep navigation burned the 429 quota.</summary>
    public static async Task<string> OpenKnownFolderAsync(
        string key, StageLog log)
    {
        var path = LocationPath(key);
        if (!Directory.Exists(path))
            return $"failed: folder {key} not found at {path}";
        var leaf = Path.GetFileName(path.TrimEnd('\\', '/'));
        string[] titles = key switch
        {
            "downloads" => new[] { "التنزيلات", "Downloads", leaf },
            "documents" => new[] { "المستندات", "Documents", leaf },
            "desktop" => new[] { "سطح المكتب", "Desktop", leaf },
            "pictures" => new[] { "الصور", "Pictures", leaf },
            "music" => new[] { "الموسيقى", "Music", leaf },
            "videos" => new[] { "الفيديو", "Videos", leaf },
            _ => new[] { leaf },
        };
        bool Matches(NativeInput.WindowInfo w) =>
            w.ProcessName.Equals("explorer",
                StringComparison.OrdinalIgnoreCase) &&
            titles.Any(t => t.Length > 0 && w.Title.Contains(t,
                StringComparison.OrdinalIgnoreCase));
        var existing = NativeInput.ListWindowInfos().FirstOrDefault(Matches);
        if (existing is not null)
        {
            NativeInput.ActivateWindow(existing.Handle);
            log.Line("open_known_folder",
                $"key={key} how=existing window={PointerTag.Short(existing.Title)}");
            return $"done: {key} folder is open (\"{existing.Title}\")";
        }
        try
        {
            System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(
                    "explorer.exe", $"\"{path}\"")
                { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            log.Line("open_known_folder", $"key={key} error={ex.Message}");
            return $"failed: could not open {key} folder: {ex.Message}";
        }
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < 6000)
        {
            var win = NativeInput.ListWindowInfos().FirstOrDefault(Matches);
            if (win is not null)
            {
                log.Line("open_known_folder",
                    $"key={key} how=launched ms={clock.ElapsedMilliseconds} " +
                    $"window={PointerTag.Short(win.Title)}");
                return $"done: opened {key} folder (\"{win.Title}\")";
            }
            await Task.Delay(100);
        }
        log.Line("open_known_folder", $"key={key} verified=False");
        return $"failed: opened {key} folder but no Explorer window " +
               "for it appeared";
    }

    // ---- Create file/folder: GUI first (premium, visible), IO fallback ----

    public static string LocationPath(string locationKey) => locationKey switch
    {
        "documents" => Environment.GetFolderPath(
            Environment.SpecialFolder.MyDocuments),
        "downloads" => Path.Combine(Environment.GetFolderPath(
            Environment.SpecialFolder.UserProfile), "Downloads"),
        "home" => Environment.GetFolderPath(
            Environment.SpecialFolder.UserProfile),
        "pictures" => Environment.GetFolderPath(
            Environment.SpecialFolder.MyPictures),
        "music" => Environment.GetFolderPath(
            Environment.SpecialFolder.MyMusic),
        "videos" => Environment.GetFolderPath(
            Environment.SpecialFolder.MyVideos),
        _ => Environment.GetFolderPath(
            Environment.SpecialFolder.DesktopDirectory),
    };

    private static string LocationLabel(string key) => key switch
    {
        "documents" => "المستندات",
        "downloads" => "التنزيلات",
        "home" => "المجلد الرئيسي",
        _ => "سطح المكتب",
    };

    private static async Task GlideAsync(ArrowOverlay? arrow, StageLog log,
        int x, int y, string label)
    {
        if (arrow is null) return;
        log.Line("pointer_glide", $"x={x} y={y} label={PointerTag.Short(label)}");
        arrow.GlideTo(x, y, label);
        await Task.Delay(220); // user sees it arrive before the click
    }

    /// <summary>
    /// Create a file/folder the way a person does, deterministically:
    /// show the desktop (or open the folder), pointer glides to an empty
    /// spot, right-click, glide to New, glide to Folder/Text Document,
    /// type the name in the inline rename, Enter, verify it exists.
    /// Menu items are found by UIA label (multilingual), never by guessed
    /// pixels. Two GUI attempts (different empty spot); only then does
    /// System.IO create it directly. Never overwrites: a taken name gets
    /// " (2)", " (3)", ...
    /// </summary>
    public static async Task<string> CreateAsync(CreateRequest request,
        StageLog log, ArrowOverlay? arrow = null)
    {
        var dir = LocationPath(request.Location);
        Directory.CreateDirectory(dir);
        var wanted = request.IsFolder
            ? FileOps.CleanCreateName(request.Name)
            : FileOps.EnsureFileExtension(FileOps.CleanCreateName(request.Name));
        if (wanted.Length == 0) return "failed: invalid name";
        bool Exists(string n) =>
            File.Exists(Path.Combine(dir, n)) ||
            Directory.Exists(Path.Combine(dir, n));
        var finalName = FileOps.UniqueName(wanted, Exists);
        var finalPath = Path.Combine(dir, finalName);
        var kind = request.IsFolder ? "folder" : "file";
        log.Line("create_start",
            $"kind={kind} location={request.Location} name={finalName}");

        var started = DateTime.UtcNow;
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            if ((DateTime.UtcNow - started).TotalSeconds > 2.5) break;
            var (ok, stray, failReason) = await CreateViaGuiOnceAsync(
                request, dir, finalName, finalPath, attempt, log, arrow);
            if (ok)
            {
                if (!request.IsFolder && request.Content.Length > 0)
                    await File.WriteAllTextAsync(finalPath, request.Content);
                var verified = request.IsFolder
                    ? Directory.Exists(finalPath) : File.Exists(finalPath);
                log.Line("create_result",
                    $"kind={kind} method=gui attempt={attempt} verified={verified}");
                arrow?.HideSoon();
                return verified
                    ? $"done: created {kind} \"{finalName}\" on {request.Location} ({finalPath})"
                    : $"failed: {kind} \"{finalName}\" was created in the GUI but could not be verified";
            }
            // Clean up a half-created default item ("New folder" etc.)
            // that this attempt made, so retries/fallback stay tidy.
            if (stray is not null && stray != finalPath)
            {
                try
                {
                    if (Directory.Exists(stray)) Directory.Delete(stray, true);
                    else if (File.Exists(stray)) File.Delete(stray);
                    log.Line("create_gui_cleanup", $"removed={Path.GetFileName(stray)}");
                }
                catch { /* leave it rather than fail the request */ }
            }
            log.Line("create_gui_failed", $"attempt={attempt} reason={failReason}");
            NativeInput.Press("esc"); // close any menu left open
            // Submenu never appeared for a file: don't burn a second GUI
            // attempt (total create stays <6s), fall back now.
            if (!request.IsFolder && failReason == "submenu_not_found") break;
            await Task.Delay(200);
        }

        // GUI failed twice: filesystem fallback, same final name.
        try
        {
            if (request.IsFolder) Directory.CreateDirectory(finalPath);
            else await File.WriteAllTextAsync(finalPath, request.Content);
        }
        catch (Exception ex)
        {
            log.Line("create_result", $"kind={kind} method=filesystem verified=False");
            return $"failed: could not create {kind} \"{finalName}\": {ex.Message}";
        }
        var done = request.IsFolder
            ? Directory.Exists(finalPath) : File.Exists(finalPath);
        log.Line("create_result", $"kind={kind} method=filesystem_fallback verified={done}");
        arrow?.HideSoon();
        return done
            ? $"done: created {kind} \"{finalName}\" on {request.Location} ({finalPath})"
            : $"failed: could not verify {kind} \"{finalName}\" after creating it";
    }

    /// <summary>One GUI attempt. Returns (created+renamed+verified,
    /// stray default item path if one was left behind).</summary>
    private static async Task<(bool Ok, string? Stray, string Reason)> CreateViaGuiOnceAsync(
        CreateRequest request, string dir, string finalName, string finalPath,
        int attempt, StageLog log, ArrowOverlay? arrow)
    {
        var before = ListNames(dir);

        // 1) Bring the target surface to the front.
        if (request.Location == "desktop")
        {
            if (!NativeInput.IsDesktopForeground())
            {
                NativeInput.Press("win+d"); // show desktop
                await Task.Delay(700);
            }
            if (!NativeInput.IsDesktopForeground())
            {
                log.Line("create_gui_step", "desktop_not_foreground");
                return (false, null, "gui_failed");
            }
        }
        else
        {
            if (!FastExecutor.OpenTarget(dir)) return (false, null, "gui_failed");
            await Task.Delay(900); // Explorer window opens
        }

        // 2) Empty spot: pointer glides there, right-click opens the menu.
        var point = PickEmptyPoint(request.Location, attempt);
        await GlideAsync(arrow, log, point.X, point.Y, LocationLabel(request.Location));
        NativeInput.ClickAt(point.X, point.Y, right: true);
        arrow?.ClickPulse();
        log.Line("create_gui_step", $"right_click x={point.X} y={point.Y}");
        await Task.Delay(350);

        // 3) "New" submenu.
        var newItem = await WaitForMenuItemAsync(CreateMenuLabels.New, log, timeoutMs: 1000);
        if (newItem is null) return (false, null, "new_not_found");
        var (newSnapshot, element) = newItem.Value;
        var nx = element.X + element.Width / 2;
        var ny = element.Y + element.Height / 2;
        await GlideAsync(arrow, log, nx, ny, element.Name);
        NativeInput.HoverAt(nx, ny); // menus track the real cursor
        var expanded = newSnapshot.TryExpand(element);
        log.Line("create_gui_step", $"expand_new={expanded}");
        await Task.Delay(300);        // submenu opens on hover/expand
        var labels = request.IsFolder
            ? CreateMenuLabels.Folder : CreateMenuLabels.TextDocument;
        var target = await WaitForMenuItemAsync(labels, log, timeoutMs: 600);
        if (target is null)
        {
            NativeInput.ClickAt(nx, ny);
            arrow?.ClickPulse();
            await Task.Delay(300);
            target = await WaitForMenuItemAsync(labels, log, timeoutMs: 600);
        }
        if (target is null)
        {
            // Keyboard fallback: focus New, Right opens its submenu.
            NativeInput.HoverAt(nx, ny);
            NativeInput.Press("right");
            await Task.Delay(300);
            target = await WaitForMenuItemAsync(labels, log, timeoutMs: 500);
        }
        if (target is null) return (false, null, "submenu_not_found");

        // 4) Folder / Text Document.
        var (menuSnapshot, menuElement) = target.Value;
        var tx = menuElement.X + menuElement.Width / 2;
        var ty = menuElement.Y + menuElement.Height / 2;
        if (menuElement.Width > 0)
            await GlideAsync(arrow, log, tx, ty, menuElement.Name);
        if (menuSnapshot.TryActivate(menuElement) is null &&
            menuElement.Width > 0)
            NativeInput.ClickAt(tx, ty);
        arrow?.ClickPulse();
        log.Line("create_gui_step", $"clicked={menuElement.Name}");
        await Task.Delay(800); // item appears, inline rename focused

        // 5) Inline rename: type the name, Enter. For files the edit box
        // holds the stem (extension hidden or selected separately), so
        // type the stem; a non-.txt extension is fixed up afterwards.
        var stem = request.IsFolder
            ? finalName : Path.GetFileNameWithoutExtension(finalName);
        await GlideAsync(arrow, log, point.X, point.Y, finalName);
        NativeInput.TypeText(stem);
        await Task.Delay(250);
        NativeInput.Press("enter");
        await Task.Delay(600);

        if (VerifyCreated(request, finalPath)) return (true, null, "");

        // What actually appeared? (default name if rename typing missed)
        var stray = ListNames(dir).Except(before)
            .Select(n => Path.Combine(dir, n)).FirstOrDefault();
        if (stray is null) return (false, null, "gui_failed");

        // One GUI rename retry: F2 on the still-selected new item.
        log.Line("create_gui_step", $"rename_retry stray={Path.GetFileName(stray)}");
        NativeInput.Press("f2");
        await Task.Delay(500);
        NativeInput.Press("ctrl+a");
        NativeInput.TypeText(stem);
        await Task.Delay(250);
        NativeInput.Press("enter");
        await Task.Delay(600);
        if (VerifyCreated(request, finalPath)) return (true, null, "");

        stray = ListNames(dir).Except(before)
            .Select(n => Path.Combine(dir, n)).FirstOrDefault();
        if (stray is null) return (false, null, "gui_failed");

        // The GUI created it; only the name is wrong. Rename that exact
        // item (never anything else) so the user is not left with
        // "New Text Document (3).txt" clutter.
        try
        {
            if (Directory.Exists(stray)) Directory.Move(stray, finalPath);
            else File.Move(stray, finalPath);
            log.Line("create_gui_rename_repair",
                $"from={Path.GetFileName(stray)} to={finalName}");
            return (VerifyCreated(request, finalPath), null, "");
        }
        catch { return (false, stray, "rename_failed"); }
    }

    private static bool VerifyCreated(CreateRequest request, string finalPath)
    {
        // A requested non-.txt extension: GUI made .txt, rename to final.
        if (!request.IsFolder &&
            !Path.GetExtension(finalPath).Equals(".txt",
                StringComparison.OrdinalIgnoreCase) &&
            !File.Exists(finalPath))
        {
            var guiPath = Path.ChangeExtension(finalPath, ".txt");
            try
            {
                if (File.Exists(guiPath)) File.Move(guiPath, finalPath);
            }
            catch { /* verified below will say false */ }
        }
        return request.IsFolder
            ? Directory.Exists(finalPath) : File.Exists(finalPath);
    }

    private static HashSet<string> ListNames(string dir)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(dir)
                .Select(Path.GetFileName).Where(n => n is not null)
                .Select(n => n!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch { return new HashSet<string>(); }
    }

    /// <summary>Poll open context menus for a label. UIA labels, never
    /// guessed coordinates; timeout returns null so the attempt fails
    /// cleanly and the retry/fallback takes over. logSeen=false (the
    /// delete path, on a total-time budget) skips the extra menu scan
    /// that only feeds the not_found seen= log line.</summary>
    private static async Task<(UiaSnapshot Snapshot, UiaElement Element)?>
        WaitForMenuItemAsync(string[] labels, StageLog log,
            int timeoutMs = 1500, bool logSeen = true)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            var snapshot = UiaTree.ReadMenuSnapshot();
            var hit = snapshot.Elements.FirstOrDefault(e =>
                e.Enabled && CreateMenuLabels.Matches(e.Name, labels));
            if (hit is not null)
            {
                log.Line("create_gui_menu", $"found={hit.Name}");
                return (snapshot, hit);
            }
            await Task.Delay(50);
        }
        if (logSeen)
        {
            var seen = UiaTree.ReadMenuSnapshot().Elements
                .Select(e => e.Name).Distinct().Take(30);
            log.Line("create_gui_menu",
                $"not_found={string.Join("/", labels.Take(2))} seen={string.Join("|", seen)}");
        }
        return null;
    }

    /// <summary>An empty spot on the desktop / in the folder window:
    /// candidate points checked against UIA element bounds so the
    /// right-click lands on background, not on an icon/file (which would
    /// open the wrong menu). Attempt 2 uses different candidates.</summary>
    private static (int X, int Y) PickEmptyPoint(string location, int attempt)
    {
        var (sw, sh) = ScreenCapture.PrimarySize;
        (double Fx, double Fy)[] fractions = attempt == 1
            ? new[] { (0.70, 0.45), (0.55, 0.70), (0.85, 0.30), (0.45, 0.45), (0.70, 0.80) }
            : new[] { (0.60, 0.35), (0.80, 0.60), (0.50, 0.55), (0.90, 0.45), (0.40, 0.75) };

        int ox = 0, oy = 0, w = sw, h = sh;
        if (location != "desktop")
        {
            var rect = NativeInput.ForegroundRect();
            if (rect.Width > 200 && rect.Height > 200)
            { ox = rect.X; oy = rect.Y; w = rect.Width; h = rect.Height; }
        }

        var snapshot = UiaTree.ReadSnapshot(200);
        foreach (var (fx, fy) in fractions)
        {
            var x = ox + (int)(w * fx);
            var y = oy + (int)(h * fy);
            // Occupied = inside a smallish element (icon/file/button).
            // Huge containers (the desktop list itself) don't count.
            var occupied = snapshot.Elements.Any(e =>
                e.Width < w * 0.6 && e.Height < h * 0.6 &&
                x >= e.X && x <= e.X + e.Width &&
                y >= e.Y && y <= e.Y + e.Height);
            if (!occupied) return (x, y);
        }
        return (ox + (int)(w * fractions[0].Fx), oy + (int)(h * fractions[0].Fy));
    }


    // ---- Delete file/folder: GUI first (visible), recycle-bin fallback ----

    /// <summary>Outcome of resolving a delete name against the actual
    /// directory entries. Seen = candidate names in the folder where
    /// the item was found (or the requested folder when it was not);
    /// SeenByLocation carries every searched folder's candidates.
    /// Location is where the item actually is — which may differ from
    /// RequestedLocation (FoundElsewhere): approval prompts and result
    /// messages must name Location, not the requested place, so the
    /// user confirms deleting the copy that is really there.</summary>
    public sealed record DeleteResolution(
        string? Path, string ItemName, IReadOnlyList<string> Seen)
    {
        /// <summary>Actual location key of Path; "" when not found.</summary>
        public string Location { get; init; } = "";
        public string RequestedLocation { get; init; } = "";
        public IReadOnlyList<string> SearchedLocations { get; init; } =
            Array.Empty<string>();
        public IReadOnlyDictionary<string, IReadOnlyList<string>>
            SeenByLocation { get; init; } =
            new Dictionary<string, IReadOnlyList<string>>();
        /// <summary>2+ core matches in one searched folder: search
        /// stopped there rather than deleting a copy elsewhere.</summary>
        public bool Ambiguous { get; init; }
        /// <summary>Exact similar names when Ambiguous: the ask
        /// message lists them; nothing is deleted until the user
        /// names one exactly.</summary>
        public IReadOnlyList<string> Candidates { get; init; } =
            Array.Empty<string>();
        public bool FoundElsewhere =>
            Path is not null && Location.Length > 0 &&
            RequestedLocation.Length > 0 && Location != RequestedLocation;
    }

    /// <summary>Not-found message naming every place that was (or
    /// would be) searched: requested first, then Desktop, Documents,
    /// Downloads — never just "on desktop" when the search went wider,
    /// and never a bare failure when the real problem is ambiguity.</summary>
    public static string DeleteNotFound(DeleteRequest request,
        DeleteResolution? resolution = null)
    {
        var kind = request.IsFolder ? "folder" : "file";
        if (resolution is { Ambiguous: true })
        {
            var where = resolution.SearchedLocations.Count > 0
                ? resolution.SearchedLocations[^1] : request.Location;
            var list = resolution.Candidates.Count > 0
                ? ": " + string.Join("; ",
                    resolution.Candidates.Select(c => $"\"{c}\""))
                : "";
            return $"failed: several {kind}s match \"{request.Name}\" " +
                   $"on {where}{list}; not deleting any of them — " +
                   "ask the user which exact one (full name with " +
                   "extension)";
        }
        var searched = resolution is { SearchedLocations.Count: > 0 }
            ? resolution.SearchedLocations
            : FileOps.DeleteSearchOrder(request.Location);
        return $"failed: no {kind} named \"{request.Name}\" on " +
               string.Join(", ", searched);
    }

    /// <summary>Resolve BEFORE approval: callers prompt with the real
    /// on-disk name AND real location (or fail without prompting at
    /// all), and the log shows what was actually there per searched
    /// folder — requested vs matched vs seen=candidate names — so a
    /// miss is diagnosable from the log alone. Search order: requested
    /// location first, then Desktop, Documents, Downloads (the
    /// «delete rocket.txt» log failure: not on the desktop, present
    /// elsewhere, reported as simply not found).</summary>
    public static DeleteResolution ResolveDelete(DeleteRequest request,
        StageLog log)
    {
        var seenByLocation =
            new Dictionary<string, IReadOnlyList<string>>();
        // Kind-aware: delete_file never resolves to a folder of the
        // same name and vice versa (v23 ignored IsFolder here).
        var match = FileOps.ResolveDeleteAcrossLocations(
            request.Name, request.Location, request.IsFolder, location =>
            {
                var dir = LocationPath(location);
                List<string> seen;
                try
                {
                    seen = Directory.EnumerateFileSystemEntries(dir)
                        .Select(Path.GetFileName).Where(n => n is not null)
                        .Select(n => n!)
                        .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                }
                catch { seen = new List<string>(); }
                if (seen.Count == 0)
                {
                    // Unreadable/empty enumeration must not hide an
                    // exact hit (old behaviour): probe the cleaned
                    // name («الملف تبع rocket.txt» -> «rocket.txt»)
                    // and its .txt form directly. An any-extension
                    // «rocket.*» probes the bare stem only — never
                    // invent an extension the user did not name.
                    var cleaned = FileOps.CleanDeleteName(request.Name);
                    var probes = cleaned.EndsWith(".*",
                            StringComparison.Ordinal)
                        ? new[] { cleaned[..^2] }
                        : new[]
                          {
                              cleaned,
                              FileOps.EnsureFileExtension(cleaned),
                          };
                    foreach (var candidate in probes)
                        if (((request.IsFolder
                                ? Directory.Exists(
                                    Path.Combine(dir, candidate))
                                : File.Exists(
                                    Path.Combine(dir, candidate)))) &&
                            !seen.Contains(candidate))
                            seen.Add(candidate);
                }
                seenByLocation[location] = seen;
                return seen.Select(n => (n,
                    Directory.Exists(Path.Combine(dir, n)))).ToList();
            });

        // One delete_resolve line per searched location, in search
        // order, each with that folder's seen= candidates.
        foreach (var location in match.SearchedLocations)
        {
            var seen = seenByLocation.TryGetValue(location, out var list)
                ? list : Array.Empty<string>();
            var shown = string.Join("|", seen.Take(60)) +
                (seen.Count > 60 ? $"|+{seen.Count - 60} more" : "");
            var isHit = match.Found && match.Location == location;
            var ambiguousHere = match.Ambiguous &&
                location == match.SearchedLocations[^1];
            log.Line("delete_resolve",
                $"kind={(request.IsFolder ? "folder" : "file")} " +
                $"location={location} " +
                $"requested_location={match.RequestedLocation} " +
                $"requested={request.Name} found={isHit} " +
                $"matched={(isHit ? match.ItemName : "-")} " +
                $"ambiguous={ambiguousHere} seen={shown}");
        }
        var path = match.Found
            ? Path.Combine(LocationPath(match.Location!), match.ItemName!)
            : null;
        log.Line("delete_resolve_result",
            $"requested={request.Name} " +
            $"cleaned={FileOps.CleanDeleteName(request.Name)} " +
            $"requested_location={match.RequestedLocation} " +
            $"found={match.Found} " +
            $"found_location={match.Location ?? "-"} " +
            $"found_elsewhere={match.FoundElsewhere} " +
            $"ambiguous={match.Ambiguous} " +
            $"candidates={string.Join("|", match.Candidates)} " +
            $"searched={string.Join(",", match.SearchedLocations)} " +
            $"path={path ?? "-"}");
        var headlineSeen = match.Found &&
                seenByLocation.TryGetValue(match.Location!, out var hitSeen)
            ? hitSeen
            : seenByLocation.TryGetValue(match.RequestedLocation,
                out var requestedSeen)
                ? requestedSeen
                : Array.Empty<string>();
        return new DeleteResolution(
            path, match.ItemName ?? request.Name, headlineSeen)
        {
            Location = match.Location ?? "",
            RequestedLocation = match.RequestedLocation,
            SearchedLocations = match.SearchedLocations,
            SeenByLocation = seenByLocation,
            Ambiguous = match.Ambiguous,
            Candidates = match.Candidates,
        };
    }

    /// <summary>
    /// Delete a desktop/folder item the way a person does: pointer glides
    /// to the icon (UIA, exact name), right-click, glide to حذف/Delete
    /// (EXACT menu label), click, confirm dialog if one appears, verify
    /// the item is gone from disk and from the icon list. Resolution + approval are the
    /// caller's job, in that order (settings; auto mode skips approval). Fallbacks, in order:
    /// select + Delete key, then SHFileOperation to the Recycle Bin —
    /// never a permanent silent delete, never deep-agent label wandering.
    /// Every wait is a wall-clock deadline inside DeleteBudget
    /// (total &lt;5s): stage caps shrink as earlier stages overrun,
    /// and the recycle reserve is never spent on GUI waiting. Audit
    /// of the old waits: surface 400/500ms fixed, glides 220ms each,
    /// select/right-click 120+200ms, menu poll 1000ms + an extra
    /// seen= scan, confirm 24 iterations x (50ms + a ~500ms UIA
    /// snapshot) TWICE (menu + delete_key, the 12150ms stage), plus
    /// 1000ms post-Yes and 1000ms recycle polls — none of it bounded
    /// by elapsed time. Now: menu ≤800ms, confirm ≤1000ms,
    /// delete_key ≤2000ms, all polled every 50ms, recycle poll
    /// inside the remaining budget.
    /// </summary>
    public static async Task<string> DeleteAsync(DeleteRequest request,
        StageLog log, ArrowOverlay? arrow = null,
        DeleteResolution? resolved = null)
    {
        var kind = request.IsFolder ? "folder" : "file";
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var total = System.Diagnostics.Stopwatch.StartNew();
        long Mark() { var ms = clock.ElapsedMilliseconds; clock.Restart(); return ms; }
        // This stage's wait cap given time already spent; 0 = skip
        // straight to the next fallback.
        int Cap(int stageCapMs) => DeleteBudget.WaitCapMs(
            total.ElapsedMilliseconds, stageCapMs);
        // Pre-resolved by the caller before approval when available;
        // otherwise resolve (and log seen=) here, never silently.
        var resolution = resolved ?? ResolveDelete(request, log);
        var path = resolution.Path;
        log.Line("delete_gui_step",
            $"stage=resolve found={path is not null} " +
            $"pre_resolved={resolved is not null} ms={Mark()}");
        if (path is null) return DeleteNotFound(request, resolution);
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            log.Line("delete_resolve",
                $"vanished_before_delete matched={resolution.ItemName}");
            return DeleteNotFound(request, resolution);
        }
        var itemName = Path.GetFileName(path);
        // The item may have been found away from the requested place
        // (desktop -> downloads etc.): surface, icon search and the
        // result message all follow the REAL location.
        var location = resolution.Location.Length > 0
            ? resolution.Location : request.Location;
        var dir = LocationPath(location);
        log.Line("delete_start",
            $"kind={kind} location={location} " +
            $"requested_location={request.Location} " +
            $"found_elsewhere={resolution.FoundElsewhere} " +
            $"name={itemName} path={path}");

        bool Gone() => !File.Exists(path) && !Directory.Exists(path);

        // 1) Bring the surface to the front.
        if (location == "desktop")
        {
            if (!NativeInput.IsDesktopForeground())
            {
                NativeInput.Press("win+d");
                await Task.Delay(400);
            }
        }
        else
        {
            FastExecutor.OpenTarget(dir);
            await Task.Delay(500);
        }
        log.Line("delete_gui_step", $"stage=surface ms={Mark()}");

        // 2) Find the icon by exact UIA name (full name or stem).
        // iconSelected gates the Delete-key fallback: pressing Delete
        // with nothing WE selected could delete the user's own
        // Explorer selection. confirmClicked gates it too: after a
        // Yes click the selection may already sit on the NEXT file.
        var iconSelected = false;
        var confirmClicked = false;
        var icon = Cap(DeleteBudget.MenuWaitMs) > 0
            ? FindItemIcon(request, itemName, location, log) : null;
        if (icon is not null)
        {
            var ix = icon.X + icon.Width / 2;
            var iy = icon.Y + icon.Height / 2;
            await GlideAsync(arrow, log, ix, iy, icon.Name);
            NativeInput.ClickAt(ix, iy); // select it first
            iconSelected = true;
            arrow?.ClickPulse();
            await Task.Delay(120);
            NativeInput.ClickAt(ix, iy, right: true);
            arrow?.ClickPulse();
            log.Line("delete_gui_step",
                $"stage=right_click x={ix} y={iy} ms={Mark()}");
            await Task.Delay(200);

            // 3) حذف / Delete — exact menu label only.
            var menuCap = Cap(DeleteBudget.MenuWaitMs);
            var menu = menuCap > 0
                ? await WaitForMenuItemAsync(CreateMenuLabels.Delete,
                    log, timeoutMs: menuCap, logSeen: false)
                : null;
            log.Line("delete_gui_step",
                $"stage=menu found={menu is not null} cap_ms={menuCap} " +
                $"ms={Mark()} total_ms={total.ElapsedMilliseconds}");
            if (menu is not null)
            {
                var (menuSnapshot, element) = menu.Value;
                var mx = element.X + element.Width / 2;
                var my = element.Y + element.Height / 2;
                if (element.Width > 0)
                    await GlideAsync(arrow, log, mx, my, element.Name);
                if (menuSnapshot.TryActivate(element) is null &&
                    element.Width > 0)
                    NativeInput.ClickAt(mx, my);
                arrow?.ClickPulse();
                log.Line("delete_gui_step",
                    $"stage=clicked label={element.Name} ms={Mark()}");
                var confirmCap = Cap(DeleteBudget.ConfirmWaitMs);
                confirmClicked = await ConfirmDeleteDialogAsync(
                    log, arrow, Gone, confirmCap);
                log.Line("delete_gui_step",
                    $"stage=confirm gone={Gone()} cap_ms={confirmCap} " +
                    $"ms={Mark()} total_ms={total.ElapsedMilliseconds}");
            }
            else
            {
                NativeInput.Press("esc");
                log.Line("delete_gui_step", "delete_menu_not_found");
            }
        }
        else log.Line("delete_gui_step",
            $"stage=icon found=False ms={Mark()} " +
            $"total_ms={total.ElapsedMilliseconds}");

        if (!Gone() && iconSelected && !confirmClicked)
        {
            // Fallback 1: icon still selected -> Delete key, wait
            // capped at 2s (less if the budget is nearly spent),
            // polling every 50ms, then recycle fallback.
            var deleteKeyCap = Cap(DeleteBudget.DeleteKeyWaitMs);
            if (deleteKeyCap > 0)
            {
                NativeInput.Press("delete");
                confirmClicked = await ConfirmDeleteDialogAsync(
                    log, arrow, Gone, deleteKeyCap);
                log.Line("delete_gui_step",
                    $"stage=delete_key gone={Gone()} " +
                    $"cap_ms={deleteKeyCap} ms={Mark()} " +
                    $"total_ms={total.ElapsedMilliseconds}");
            }
            else log.Line("delete_gui_step",
                "stage=delete_key skipped=budget");
        }
        if (!Gone())
        {
            // Fallback 2: Recycle Bin via shell (recoverable, not
            // permanent). Gone-poll stays inside the total budget.
            log.Line("delete_fallback", "recycle_bin");
            RecycleBin(path);
            var recycleWaitMs = Math.Min(DeleteBudget.RecyclePollMs,
                DeleteBudget.RemainingMs(total.ElapsedMilliseconds));
            var recycleDeadline =
                DateTime.UtcNow.AddMilliseconds(recycleWaitMs);
            while (!Gone() && DateTime.UtcNow < recycleDeadline)
                await Task.Delay(DeleteBudget.PollMs);
            log.Line("delete_gui_step",
                $"stage=recycle gone={Gone()} ms={Mark()} " +
                $"total_ms={total.ElapsedMilliseconds}");
        }

        // Filesystem existence is the primary verification; the icon
        // is secondary evidence only, checked only when the file
        // remains AND budget is left for the scan.
        var gone = Gone();
        var iconGone = gone ||
            (DeleteBudget.RemainingMs(total.ElapsedMilliseconds) > 800 &&
             FindItemIcon(request, itemName, location, log) is null);
        log.Line("delete_result",
            $"kind={kind} verified={gone} icon_gone={iconGone} " +
            $"total_ms={total.ElapsedMilliseconds}");
        arrow?.HideSoon();
        var elsewhere = resolution.FoundElsewhere
            ? $" (not on {request.Location}; found in {location})" : "";
        return gone
            ? $"done: deleted {kind} \"{itemName}\" from {location}" +
              $"{elsewhere} (Recycle Bin)"
            : $"failed: {kind} \"{itemName}\" is still in {location}";
    }

    private static UiaElement? FindItemIcon(DeleteRequest request,
        string itemName, string location, StageLog log)
    {
        var snapshot = UiaTree.ReadSnapshot(200);
        if (location == "desktop")
            // Foreground UIA alone returns 0 desktop icons (the v15
            // log); append the shell ListView icons so the GUI delete
            // can actually find the icon to right-click.
            UiaTree.AppendDesktopIcons(snapshot, 80, log);
        var cleaned = FileOps.CleanDeleteName(request.Name);
        if (cleaned.EndsWith(".*", StringComparison.Ordinal))
            cleaned = cleaned[..^2];
        var wanted = new[]
        {
            FastCommands.Normalize(itemName),
            FastCommands.Normalize(Path.GetFileNameWithoutExtension(itemName)),
            FastCommands.Normalize(request.Name),
            FastCommands.Normalize(cleaned),
        }.Distinct().ToHashSet();
        return snapshot.Elements
            // Sized only: a zero-size match (filesystem-fallback icon,
            // offscreen item) has no click point — clicking its
            // "centre" would be clicking 0,0.
            .Where(e => e.Enabled && e.Width > 0 && e.Height > 0 &&
                wanted.Contains(FastCommands.Normalize(e.Name)))
            .OrderBy(e => (long)e.Width * e.Height)
            .FirstOrDefault();
    }

    /// <summary>Recycle-bin confirmation («هل تريد نقل هذا العنصر...»):
    /// click نعم/Yes by exact label if a dialog appears. WALL-CLOCK
    /// deadline (timeoutMs from DeleteBudget), polling every 50ms,
    /// returning the moment the item is gone. The old version counted
    /// 24 iterations whose UIA snapshot each cost ~500ms in the log —
    /// a nominal 1.2s wait that actually ran 12150ms in the
    /// delete_key stage. A snapshot is never STARTED past the
    /// deadline, its scan budget is cut to 250ms, and the post-Yes
    /// gone-poll lives inside the same deadline instead of adding
    /// another second. Returns true when Yes was clicked (the caller
    /// then skips the Delete-key fallback: selection may have moved
    /// to the next file).</summary>
    private static async Task<bool> ConfirmDeleteDialogAsync(
        StageLog log, ArrowOverlay? arrow, Func<bool>? gone,
        int timeoutMs)
    {
        if (timeoutMs <= 0) return false;
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        int Remaining() => (int)(deadline - DateTime.UtcNow)
            .TotalMilliseconds;
        while (Remaining() > 0)
        {
            if (gone?.Invoke() == true) return false;
            await Task.Delay(Math.Min(DeleteBudget.PollMs, Remaining()));
            if (gone?.Invoke() == true) return false;
            if (Remaining() <= 0) break;
            var snapshot = UiaTree.ReadSnapshot(120, forceFresh: true,
                budgetMs: 250);
            var yes = snapshot.Elements.FirstOrDefault(e =>
                e.Enabled && CreateMenuLabels.Matches(
                    e.Name, CreateMenuLabels.ConfirmYes));
            if (yes is null) continue;
            var cx = yes.X + yes.Width / 2;
            var cy = yes.Y + yes.Height / 2;
            // Glide only when it fits: near the deadline, click now
            // and let the recycle fallback cover any miss.
            if (Remaining() > 300)
                await GlideAsync(arrow, log, cx, cy, yes.Name);
            if (snapshot.TryActivate(yes) is null)
                NativeInput.ClickAt(cx, cy);
            arrow?.ClickPulse();
            log.Line("delete_gui_step", $"confirmed={yes.Name}");
            while (gone?.Invoke() != true && Remaining() > 0)
                await Task.Delay(
                    Math.Min(DeleteBudget.PollMs, Remaining()));
            return true;
        }
        return false;
    }

    [System.Runtime.InteropServices.StructLayout(
        System.Runtime.InteropServices.LayoutKind.Sequential, CharSet =
        System.Runtime.InteropServices.CharSet.Unicode)]
    private struct ShFileOp
    {
        public IntPtr Hwnd; public uint Func; public string From;
        public string? To; public ushort Flags; public bool AnyAborted;
        public IntPtr NameMappings; public string? ProgressTitle;
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll",
        CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int SHFileOperation(ref ShFileOp op);

    private static void RecycleBin(string path)
    {
        try
        {
            var op = new ShFileOp
            {
                Func = 3, // FO_DELETE
                From = path + "\0\0",
                Flags = 0x40 | 0x10 | 0x400, // ALLOWUNDO|NOCONFIRMATION|NOERRORUI
            };
            SHFileOperation(ref op);
        }
        catch { /* verified by caller */ }
    }

    // ---- Rename / move: direct IO, verified, never overwrite ----

    private static string? FindInLocations(string name, string locationKey)
    {
        var keys = locationKey.Length > 0
            ? new[] { locationKey } : FileOps.Locations;
        var hits = new List<string>();
        foreach (var key in keys)
        {
            var dir = LocationPath(key);
            foreach (var candidate in new[]
                     { name, FileOps.EnsureFileExtension(name) })
            {
                var path = Path.Combine(dir, candidate);
                if ((File.Exists(path) || Directory.Exists(path)) &&
                    !hits.Contains(path))
                    hits.Add(path);
            }
        }
        return hits.Count == 1 ? hits[0] : null;
    }

    public static string RenameFile(string name, string newName,
        string locationKey, StageLog log)
    {
        var source = FindInLocations(name, locationKey);
        if (source is null)
            return $"failed: no unique file/folder named \"{name}\" found";
        var dir = Path.GetDirectoryName(source)!;
        var target = newName;
        // Renaming "اسحاق" -> "محمد" keeps .txt; explicit extension wins.
        if (!Path.HasExtension(target) && Path.HasExtension(source) &&
            File.Exists(source))
            target += Path.GetExtension(source);
        var dest = Path.Combine(dir, target);
        if (File.Exists(dest) || Directory.Exists(dest))
            return $"failed: \"{target}\" already exists there; not overwriting";
        try
        {
            if (Directory.Exists(source)) Directory.Move(source, dest);
            else File.Move(source, dest);
        }
        catch (Exception ex) { return $"failed: rename error: {ex.Message}"; }
        var ok = File.Exists(dest) || Directory.Exists(dest);
        log.Line("rename_file", $"to={target} verified={ok}");
        return ok
            ? $"done: renamed \"{Path.GetFileName(source)}\" to \"{target}\" ({dest})"
            : "failed: rename could not be verified";
    }

    public static string MoveFile(string name, string fromKey,
        string toKey, StageLog log)
    {
        var source = FindInLocations(name, fromKey);
        if (source is null)
            return $"failed: no unique file/folder named \"{name}\" found";
        var destDir = LocationPath(toKey);
        Directory.CreateDirectory(destDir);
        if (string.Equals(Path.GetDirectoryName(source), destDir,
                StringComparison.OrdinalIgnoreCase))
            return $"done: \"{Path.GetFileName(source)}\" is already on {toKey}";
        var finalName = FileOps.UniqueName(Path.GetFileName(source),
            n => File.Exists(Path.Combine(destDir, n)) ||
                 Directory.Exists(Path.Combine(destDir, n)));
        var dest = Path.Combine(destDir, finalName);
        try
        {
            if (Directory.Exists(source)) Directory.Move(source, dest);
            else File.Move(source, dest);
        }
        catch (Exception ex) { return $"failed: move error: {ex.Message}"; }
        var ok = (File.Exists(dest) || Directory.Exists(dest)) &&
                 !File.Exists(source) && !Directory.Exists(source);
        log.Line("move_file", $"to={toKey}/{finalName} verified={ok}");
        return ok
            ? $"done: moved \"{finalName}\" to {toKey} ({dest})"
            : "failed: move could not be verified";
    }

}
