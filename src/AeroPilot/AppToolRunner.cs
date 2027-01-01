using System.Diagnostics;
using System.Text.Json;
using AeroPilot.Core;

namespace AeroPilot;

/// <summary>Direct control of apps, no screen guessing. Each method checks
/// the result before reporting "done".</summary>
public static class AppToolRunner
{
    public static async Task<string> RunAsync(string tool, string json, StageLog log, bool autoMode = false)
    {
        var a = JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new();
        string Get(string key) => a.TryGetValue(key, out var v) ? v.Trim() : "";
        try
        {
            var result = tool switch
            {
                "excel_write" => ExcelWrite(Get("cell"), Get("rows"), autoMode || Get("overwrite") == "yes"),
                "word_table" => WordTable(Get("rows")),
                "photoshop" => Photoshop(Get),
                "video_edit" => await Task.Run(() => Video(Get)),
                "blockbench" => await BlockbenchAsync(a),
                _ => "failed: unknown app tool",
            };
            log.Line("app_tool", $"tool={tool} ok={result.StartsWith("done")}");
            return result;
        }
        catch (Exception ex)
        {
            log.Line("app_tool_error", $"tool={tool} {ex.GetType().Name}: {ex.Message}");
            return $"failed: {ex.Message}";
        }
    }

    private static string ExcelWrite(string cell, string text, bool overwrite)
    {
        var rows = AppTools.ParseRows(text);
        if (rows is null) return "failed: give rows as lines with cells separated by |";
        dynamic? app = SaveAndFormat.Running("Excel.Application");
        if (app is null) return "failed: open Excel with a workbook first";
        dynamic sheet = app.ActiveSheet;
        dynamic start = cell.Length > 0 ? sheet.Range[cell] : app.ActiveCell;
        dynamic block = start.Resize[rows.Count, rows[0].Length];
        if (!overwrite && (double)app.WorksheetFunction.CountA(block) > 0)
            return "failed: those cells already hold data; ask the user before overwriting";
        for (var r = 0; r < rows.Count; r++)
            for (var c = 0; c < rows[r].Length; c++)
                block.Cells[r + 1, c + 1].Formula = rows[r][c];
        var filled = (double)app.WorksheetFunction.CountA(block);
        var wanted = rows.Sum(r => r.Count(v => v.Length > 0));
        return filled >= wanted
            ? $"done: wrote {rows.Count} rows at {(string)block.Address}"
            : "failed: Excel did not keep all the values";
    }

    private static string WordTable(string text)
    {
        var rows = AppTools.ParseRows(text);
        if (rows is null) return "failed: give rows as lines with cells separated by |";
        dynamic? app = SaveAndFormat.Running("Word.Application");
        if (app is null) return "failed: open Word with a document first";
        dynamic doc = app.ActiveDocument;
        int before = doc.Tables.Count;
        // Always at the end, so no existing text is replaced.
        doc.Content.InsertParagraphAfter();
        dynamic end = doc.Content;
        end.Collapse(0);
        dynamic table = doc.Tables.Add(end, rows.Count, rows[0].Length);
        table.Borders.Enable = 1;
        for (var r = 0; r < rows.Count; r++)
            for (var c = 0; c < rows[r].Length; c++)
                table.Cell(r + 1, c + 1).Range.Text = rows[r][c];
        return (int)doc.Tables.Count == before + 1
            ? $"done: added a {rows.Count}x{rows[0].Length} table at the end"
            : "failed: Word did not add the table";
    }

    private static string Photoshop(Func<string, string> get)
    {
        dynamic? app = SaveAndFormat.Running("Photoshop.Application");
        if (app is null) return "failed: open desktop Photoshop first";
        var action = get("action");
        var name = JsonSerializer.Serialize(get("name")); // safe JS string
        _ = int.TryParse(get("width"), out var w);
        _ = int.TryParse(get("height"), out var h);
        var sized = w is > 0 and <= 20000 && h is > 0 and <= 20000;
        if (action is "new_document" or "resize" && !sized)
            return "failed: width and height in pixels are required";
        if (action != "new_document" && (int)app.Documents.Count == 0)
            return "failed: no document is open in Photoshop";

        var script = "app.preferences.rulerUnits=Units.PIXELS;";
        var path = "";
        switch (action)
        {
            case "new_document":
                script += $"app.documents.add({w},{h},72);";
                break;
            case "new_layer":
                script += "var l=app.activeDocument.artLayers.add();" +
                          (get("name").Length > 0 ? $"l.name={name};" : "");
                break;
            case "resize":
                script += $"app.activeDocument.resizeImage(UnitValue({w},'px'),UnitValue({h},'px'));";
                break;
            case "export_png":
                var file = FileOps.SanitizeName(get("name"));
                if (file.Length == 0) return "failed: a file name is required";
                path = Path.Combine(Environment.GetFolderPath(
                    Environment.SpecialFolder.DesktopDirectory), Path.ChangeExtension(file, ".png"));
                if (File.Exists(path)) return "failed: that PNG already exists; ask for another name";
                script += $"app.activeDocument.saveAs(new File({JsonSerializer.Serialize(path.Replace('\\', '/'))})," +
                          "new PNGSaveOptions(),true);";
                break;
            default:
                return "failed: action must be new_document, new_layer, resize or export_png";
        }
        app.DoJavaScript(script);
        if (path.Length > 0 && !File.Exists(path)) return "failed: the PNG was not created";
        return $"done: Photoshop {action}";
    }

    private static string? FindMedia(string name)
    {
        if (Path.IsPathFullyQualified(name)) return File.Exists(name) ? name : null;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var folders = new List<string>
        {
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            Path.Combine(home, "Downloads"),
        };
        folders.AddRange(DriveInfo.GetDrives()
            .Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
            .Select(d => Path.Combine(d.RootDirectory.FullName, "Downloads")));
        var hits = folders.Where(Directory.Exists).Distinct()
            .SelectMany(Directory.EnumerateFiles)
            .Where(f => Path.GetFileName(f).Equals(name, StringComparison.OrdinalIgnoreCase) ||
                Path.GetFileNameWithoutExtension(f).Equals(name, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return hits.Count == 1 ? hits[0] : null;
    }

    private static (int Code, string Out, string Error) Tool(string exe, IEnumerable<string> args)
    {
        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit((int)TimeSpan.FromMinutes(10).TotalMilliseconds))
        {
            process.Kill(true);
            return (-1, "", "took more than 10 minutes");
        }
        return (process.ExitCode, output.Result, error.Result);
    }

    private static string Video(Func<string, string> get)
    {
        var first = FindMedia(get("file"));
        if (first is null) return "failed: video not found, or the name matches several files";
        var action = get("action");
        var name = FileOps.SanitizeName(get("output"));
        if (name.Length == 0) name = Path.GetFileNameWithoutExtension(first) + "_" + action;
        var output = Path.Combine(Path.GetDirectoryName(first)!, Path.ChangeExtension(name, ".mp4"));
        if (File.Exists(output)) return "failed: the output file exists; ask for another name";

        List<string> args;
        var note = "";
        try
        {
            if (action == "cut")
            {
                if (AppTools.Seconds(get("start")) is not { } start ||
                    AppTools.Seconds(get("end")) is not { } end || end <= start)
                    return "failed: give start and end times, end after start";
                args = AppTools.CutArgs(first, start, end, output);
            }
            else if (action == "join")
            {
                var second = FindMedia(get("second"));
                if (second is null) return "failed: second video not found or not unique";
                var size = Tool("ffprobe", new[] { "-v", "error", "-select_streams", "v:0",
                    "-show_entries", "stream=width,height", "-of", "csv=p=0", first }).Out
                    .Trim().Split(',');
                if (size.Length < 2 || !int.TryParse(size[0], out var w) || !int.TryParse(size[1], out var h))
                    return "failed: could not read the first video's size";
                bool HasAudio(string f) => Tool("ffprobe", new[] { "-v", "error", "-select_streams",
                    "a", "-show_entries", "stream=index", "-of", "csv=p=0", f }).Out.Trim().Length > 0;
                var audio = HasAudio(first) && HasAudio(second);
                if (!audio) note = " (without sound: one video has no audio)";
                args = AppTools.JoinArgs(first, second, w, h, audio, output);
            }
            else return "failed: action must be cut or join";

            var run = Tool("ffmpeg", args);
            if (run.Code != 0 || !File.Exists(output))
                return "failed: ffmpeg: " + run.Error.Trim().Split('\n')[^1];
            return $"done: saved \"{output}\"{note}";
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return "failed: FFmpeg is not installed (winget install Gyan.FFmpeg, then restart AeroPilot)";
        }
    }

    private static async Task<string> BlockbenchAsync(Dictionary<string, string> args)
    {
        var folder = Path.Combine(Environment.GetFolderPath(
            Environment.SpecialFolder.ApplicationData), "AeroPilot", "blockbench");
        Directory.CreateDirectory(folder);
        var command = Path.Combine(folder, "command.json");
        var reply = Path.Combine(folder, "result.json");
        var id = Guid.NewGuid().ToString("N");
        var body = new Dictionary<string, object>
        {
            ["id"] = id, ["time"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        foreach (var pair in args) body.TryAdd(pair.Key, pair.Value);
        File.Delete(reply);
        File.WriteAllText(command + ".tmp", JsonSerializer.Serialize(body));
        File.Move(command + ".tmp", command, true);
        for (var i = 0; i < 50; i++)
        {
            await Task.Delay(100);
            if (!File.Exists(reply)) continue;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(reply));
                if (doc.RootElement.GetProperty("id").GetString() == id)
                    return doc.RootElement.GetProperty("result").GetString() ?? "failed: empty reply";
            }
            catch (Exception ex) when (ex is IOException or JsonException) { }
        }
        File.Delete(command); // must not run later by surprise
        return "failed: Blockbench did not answer; open it and load the AeroPilot plugin";
    }
}
