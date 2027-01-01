namespace AeroPilot.Core;

/// <summary>One parameterized direct tool call from the Live model. These
/// fill the gap between exact local phrases and the deep agent: any phrasing
/// works, but execution is immediate code — no screenshot, no model rounds.</summary>
public sealed record DirectToolCall(
    string Name,
    string Text = "",      // app name | query | text to type | label | window title
    string Site = "",      // search only
    string Keys = "",      // press_keys only
    string Direction = "", // scroll: up|down ; volume: up|down|mute
    int Amount = 1,
    string Mode = "",      // close_window: "without_save"
    string Location = "",  // create/rename/move: desktop|documents|downloads|home
    string Content = "",   // create_file only
    string Target = "");   // rename_file: new name ; move_file: destination location key

public static class DirectTools
{
    public static readonly string[] Names =
    {
        "open_app", "search", "type_text", "press_keys", "switch_window",
        "click_label", "scroll", "volume", "delegate_task",
        "list_windows", "open_file", "close_window",
        "create_file", "create_folder", "rename_file", "move_file",
        "delete_file", "delete_folder", "save_file", "format_text", "edit_text", "open_latest_download", "shortcut_help",
        "excel_write", "word_table", "photoshop", "video_edit", "blockbench",
        "explain_element", "start_coach",
    };

    private static readonly HashSet<string> DestructiveKeys = new(StringComparer.OrdinalIgnoreCase)
        { "backspace", "delete", "ctrl+x", "shift+delete" };

    /// <summary>Validate raw model arguments. Returns null + reason when the
    /// call must not run; the reason goes back to the model as feedback.</summary>
    /// <summary>Web search is allowed ONLY when the user explicitly asked
    /// to search the web / a site. Desktop requests (apps, windows, files)
    /// must never fall back to a Chrome/Google search.</summary>
    public static bool SearchExplicitlyRequested(string? userText)
    {
        var n = FastCommands.Normalize(userText ?? "");
        if (n.Length == 0) return false;
        string[] hints =
        {
            "ابحث", "بحث", "دور على", "فتش", "search", "google", "جوجل",
            "youtube", "يوتيوب", "في الويب", "على الانترنت", "on the web",
            "online", "cherche", "busca", "github", "bing",
        };
        return hints.Any(h => n.Contains(FastCommands.Normalize(h)));
    }

    public static DirectToolCall? Parse(string name,
        IReadOnlyDictionary<string, string> args, out string error,
        string? userText = null, bool approvals = false, bool autoMode = false)
    {
        error = "";
        string Get(string k) => args.TryGetValue(k, out var v) ? v.Trim() : "";
        int Amount()
        {
            var raw = Get("amount");
            return int.TryParse(raw, out var n) ? Math.Clamp(n, 1, 10) : 1;
        }

        switch (name)
        {
            case "open_app":
                if (Get("name").Length == 0) { error = "open_app needs name"; return null; }
                return new(name, Text: Get("name"));
            case "search":
                if (Get("query").Length == 0) { error = "search needs query"; return null; }
                if (userText is not null && !SearchExplicitlyRequested(userText))
                {
                    error = "web search not requested: the user asked for a desktop " +
                            "action. Use open_app, list_windows, switch_window, " +
                            "open_file, click_label or delegate_task instead of search.";
                    return null;
                }
                return new(name, Text: Get("query"), Site: Get("site"));
            case "list_windows":
                return new(name);
            case "open_file":
            {
                // Creating is not opening: the 21:07 log shows open_file
                // grabbing a create request and opening something random.
                if (FileOps.HasCreateIntent(userText))
                {
                    error = "the user asked to CREATE a file/folder: use " +
                            "create_file or create_folder, not open_file/search/delegate_task";
                    return null;
                }
                var q = Get("name").Length > 0 ? Get("name") : Get("query");
                if (q.Length == 0) { error = "open_file needs name"; return null; }
                return new(name, Text: q);
            }
            case "create_file":
            case "create_folder":
            {
                var rawName = FileOps.CleanCreateName(Get("name"));
                if (rawName.Length == 0)
                { error = name + " needs a valid name"; return null; }
                var location = FileOps.NormalizeLocation(Get("location"));
                if (location.Length == 0)
                {
                    error = "location must be desktop|documents|downloads|home";
                    return null;
                }
                var content = name == "create_file" ? Get("content") : "";
                if (content.Length > 50000) { error = "content too long"; return null; }
                return new(name,
                    Text: name == "create_file"
                        ? FileOps.EnsureFileExtension(rawName) : rawName,
                    Location: location, Content: content);
            }
            case "delete_file":
            case "delete_folder":
            {
                // Deletion only on explicit user intent; approval is
                // enforced by the executor per settings (auto skips it).
                if (userText is not null && !FileOps.HasDeleteFileIntent(userText) &&
                    !ActionGates.HasDeleteIntent(userText))
                {
                    error = "delete needs an explicit user delete request";
                    return null;
                }
                // «الملف تبع rocket.txt» -> «rocket.txt»; an explicit
                // any-extension marker survives as «rocket.*».
                var delName = FileOps.CleanDeleteName(Get("name"));
                if (delName.Length == 0)
                { error = name + " needs a valid name"; return null; }
                var delLocation = FileOps.NormalizeLocation(Get("location"));
                if (delLocation.Length == 0)
                {
                    error = "location must be desktop|documents|downloads|home";
                    return null;
                }
                return new(name, Text: delName, Location: delLocation);
            }
            case "rename_file":
            {
                var oldName = FileOps.SanitizeName(Get("name"));
                var newName = FileOps.CleanCreateName(
                    Get("new_name").Length > 0 ? Get("new_name") : Get("target"));
                if (oldName.Length == 0 || newName.Length == 0)
                { error = "rename_file needs name and new_name"; return null; }
                var location = Get("location").Length == 0
                    ? "" : FileOps.NormalizeLocation(Get("location"));
                if (Get("location").Length > 0 && location.Length == 0)
                { error = "location must be desktop|documents|downloads|home"; return null; }
                return new(name, Text: oldName, Location: location, Target: newName);
            }
            case "move_file":
            {
                var fileName = FileOps.SanitizeName(Get("name"));
                var rawDestination = Get("to_location").Length > 0 ? Get("to_location")
                    : Get("destination").Length > 0 ? Get("destination")
                    : Get("target");
                var destination = rawDestination.Length == 0
                    ? "" : FileOps.NormalizeLocation(rawDestination);
                if (fileName.Length == 0)
                { error = "move_file needs name"; return null; }
                if (destination.Length == 0)
                {
                    error = "move_file destination must be desktop|documents|downloads|home";
                    return null;
                }
                var from = Get("location").Length == 0
                    ? "" : FileOps.NormalizeLocation(Get("location"));
                if (Get("location").Length > 0 && from.Length == 0)
                { error = "location must be desktop|documents|downloads|home"; return null; }
                return new(name, Text: fileName, Location: from, Target: destination);
            }
            case "close_window":
            {
                var withoutSave = Get("without_save").ToLowerInvariant() is "true" or "1" or "yes"
                    || CloseWorkflow.HasCloseWithoutSaveIntent(userText);
                return new(name, Text: Get("title"),
                    Mode: withoutSave ? "without_save" : "");
            }
            case "type_text":
                if (Get("text").Length == 0) { error = "type_text needs text"; return null; }
                if (Get("text").Length > 5000) { error = "type_text too long"; return null; }
                return new(name, Text: Get("text"));
            case "press_keys":
            {
                var keys = Get("keys").Replace(" ", "").ToLowerInvariant();
                if (keys.Length == 0) { error = "press_keys needs keys"; return null; }
                // Auto mode: the user's own choice, nothing is held back.
                if (autoMode) return new(name, Keys: keys);
                if (DestructiveKeys.Contains(keys))
                {
                    if (approvals) return new(name, Keys: keys, Mode: "confirm");
                    error = "destructive keys are not allowed here; use delegate_task"; return null;
                }
                // Select-all followed by typing wiped whole documents when
                // the user asked to change one word.
                if (keys == "ctrl+a" && userText is not null &&
                    !new[] { "الكل", "كله", "كلها", "كل ", "جميع", "all" }.Any(w =>
                        userText.Contains(w, StringComparison.OrdinalIgnoreCase)))
                { if (approvals) return new(name, Keys: keys, Mode: "confirm"); error = "ctrl+a needs an explicit 'select all'; to change part of the text use edit_text"; return null; }
                if (keys == "win+l" && userText is not null &&
                    !new[] { "قفل", "اقفل", "lock" }.Any(w =>
                        userText.Contains(w, StringComparison.OrdinalIgnoreCase)))
                { if (approvals) return new(name, Keys: keys, Mode: "confirm"); error = "win+l locks the computer; only when the user asks to lock"; return null; }
                // alt+f4 closes a window: allowed only when the user
                // explicitly asked to close (close-without-save flow).
                if (keys == "alt+f4" && userText is not null &&
                    !CloseWorkflow.HasCloseIntent(userText))
                { if (approvals) return new(name, Keys: keys, Mode: "confirm"); error = "alt+f4 needs an explicit close request; use close_window"; return null; }
                return new(name, Keys: keys);
            }
            case "switch_window":
                if (Get("title").Length == 0) { error = "switch_window needs title"; return null; }
                return new(name, Text: Get("title"));
            case "click_label":
                if (Get("label").Length == 0) { error = "click_label needs label"; return null; }
                return new(name, Text: Get("label"));
            case "scroll":
            {
                var dir = Get("direction").ToLowerInvariant();
                if (dir is not ("up" or "down")) { error = "scroll direction must be up|down"; return null; }
                return new(name, Direction: dir, Amount: Amount());
            }
            case "volume":
            {
                var dir = Get("direction").ToLowerInvariant();
                if (dir is not ("up" or "down" or "mute")) { error = "volume direction must be up|down|mute"; return null; }
                return new(name, Direction: dir, Amount: Amount());
            }
            case "save_file":
            {
                var file = Get("name");
                var place = Get("location").Length == 0
                    ? "desktop" : FileOps.NormalizeLocation(Get("location"));
                if (file.Length == 0 || place.Length == 0)
                { error = "save_file needs name and location desktop|documents|downloads|home"; return null; }
                return new(name, Text: file, Location: place);
            }
            case "format_text":
            {
                var size = int.TryParse(Get("size"), out var s) && s is >= 1 and <= 400 ? s : 0;
                var dir = Get("direction").ToLowerInvariant();
                var colour = Get("color").ToLowerInvariant();
                if (colour is not ("" or "black" or "white" or "red" or "green" or "blue" or "yellow"))
                { error = "color must be black|white|red|green|blue|yellow"; return null; }
                var words = Get("text");
                if (words.Length > 0 && (dir.Length > 0 || words.Length > 250))
                { error = "text selects words for size/color only"; return null; }
                if (dir is not ("" or "rtl" or "ltr") ||
                    (size == 0 && dir.Length == 0 && colour.Length == 0))
                { error = "format_text needs size, color or direction rtl|ltr"; return null; }
                return new(name, Text: colour, Amount: size, Direction: dir,
                    Target: Get("target").ToLowerInvariant(),
                    Content: words);
            }
            case "edit_text":
            {
                var find = Get("find");
                if (find.Length == 0) { error = "edit_text needs find"; return null; }
                return new(name, Text: find, Content: Get("replace"));
            }
            case "open_latest_download":
            {
                var drive = Get("drive").Trim(':', '\\', ' ').ToUpperInvariant();
                return new(name, Text: drive.Length == 1 ? drive : "");
            }
            case "excel_write":
            case "word_table":
            case "photoshop":
            case "video_edit":
            case "blockbench":
            {
                var values = new Dictionary<string, string>();
                foreach (var key in new[] { "action", "cell", "rows", "overwrite", "name", "width",
                    "height", "file", "second", "start", "end", "output", "position", "size" })
                    if (Get(key).Length > 0) values[key] = Get(key);
                var payload = System.Text.Json.JsonSerializer.Serialize(values);
                if (payload.Length > 20000) { error = name + " input too long"; return null; }
                return new(name, Content: payload);
            }
            case "shortcut_help":
                return new(name, Text: Get("topic"));
            case "explain_element":
            case "start_coach":
            {
                var q = Get("query").Length > 0 ? Get("query") : (userText ?? "");
                if (q.Length == 0) { error = name + " needs query"; return null; }
                return new(name, Text: q);
            }
            case "delegate_task":
                if (Get("request").Length == 0) { error = "delegate_task needs request"; return null; }
                // The screen agent said "Done" without renaming anything.
                if (new[] { "تسمية", "rename", "غير اسم", "تغيير اسم" }.Any(w =>
                        Get("request").Contains(w, StringComparison.OrdinalIgnoreCase)))
                { error = "use rename_file; if the file or the new name is unclear, ask the user"; return null; }
                // The screen agent double-clicked an installer nobody
                // asked to run.
                if (new[] { ".exe", ".msi" }.Any(x =>
                        Get("request").Contains(x, StringComparison.OrdinalIgnoreCase)) &&
                    userText is not null && !autoMode &&
                    !new[] { "شغل", "ثبت", "نصب", "install", "run" }.Any(w =>
                        userText.Contains(w, StringComparison.OrdinalIgnoreCase)))
                { error = "do not run a program the user did not ask to run or install"; return null; }
                return new(name, Text: Get("request"));
            default:
                error = "unknown tool: " + name;
                return null;
        }
    }

    /// <summary>Search URL for a site hint. Known sites get their own search
    /// page; a bare domain gets a site: query; empty means web search.
    /// Navigating straight to the results URL beats typing into a search box.</summary>
    public static string SearchUrl(string query, string site)
    {
        var q = Uri.EscapeDataString(query);
        var s = FastCommands.Normalize(site ?? "");
        return s switch
        {
            "" or "web" or "google" or "الويب" or "جوجل" =>
                $"https://www.google.com/search?q={q}",
            "youtube" or "يوتيوب" or "اليوتيوب" =>
                $"https://www.youtube.com/results?search_query={q}",
            "bing" => $"https://www.bing.com/search?q={q}",
            "duckduckgo" => $"https://duckduckgo.com/?q={q}",
            "github" => $"https://github.com/search?q={q}",
            _ when s.Contains('.') && !s.Contains(' ') =>
                $"https://www.google.com/search?q=site%3A{Uri.EscapeDataString(s)}+{q}",
            _ => $"https://www.google.com/search?q={Uri.EscapeDataString(site + " " + query)}",
        };
    }
}
