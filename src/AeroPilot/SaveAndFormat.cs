using System.Windows.Automation;
using AeroPilot.Core;

namespace AeroPilot;

/// <summary>Save As and text formatting as single verified steps, instead
/// of the model chaining Ctrl+S / type / Enter or hunting ribbon buttons.</summary>
public static class SaveAndFormat
{
    private static bool IsOffice(string p) =>
        p is "winword" or "excel" or "powerpnt";

    private static async Task<bool> WaitAsync(Func<bool> done, int ms)
    {
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        while (DateTime.UtcNow < end)
        {
            if (done()) return true;
            await Task.Delay(100);
        }
        return done();
    }

    public static async Task<string> SaveAsync(string name, string location, StageLog log, bool makeUnique = false)
    {
        var app = NativeInput.ForegroundInfo();
        if (app is null || app.IsSelf || ShellSafety.IsShellSurface(app.ClassName))
            return "failed: no app window in front to save";
        var process = app.ProcessName.ToLowerInvariant();
        name = FileOps.SanitizeName(name);
        if (name.Length == 0) return "failed: file name is empty";
        if (Path.GetExtension(name).Length == 0)
            name += process switch
            {
                "notepad" => ".txt", "winword" => ".docx",
                "excel" => ".xlsx", "powerpnt" => ".pptx", _ => "",
            };
        if (Path.GetExtension(name).Length == 0)
            return "failed: give the file name with its extension";
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var folder = location switch
        {
            "documents" => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "downloads" => Path.Combine(home, "Downloads"),
            "home" => home,
            _ => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        };
        var full = Path.Combine(folder, name);
        if (File.Exists(full))
        {
            if (!makeUnique)
                return $"failed: \"{name}\" already exists there; ask for another name";
            name = FileOps.UniqueName(name, f => File.Exists(Path.Combine(folder, f)));
            full = Path.Combine(folder, name);
        }

        // PDF is an export, not a Save As: typing "x.pdf" in the dialog
        // only produced "x.pdf.docx".
        if (Path.GetExtension(name).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            return ExportPdf(process, full, log);

        if (app.ClassName != "#32770" &&
            !NativeInput.Press(IsOffice(process) ? "f12"
                : process == "notepad" ? "ctrl+shift+s" : "ctrl+s"))
            return "failed: could not open the Save As dialog";
        if (!await WaitAsync(() => NativeInput.ForegroundClass() == "#32770", 5000))
            return "failed: the Save As dialog did not open";
        await Task.Delay(300);
        var dialog = NativeInput.ForegroundInfo();
        if (dialog is null || dialog.ProcessId != app.ProcessId)
            return "failed: the Save As dialog lost focus";

        // The file-name box has focus; a full path picks the folder too.
        NativeInput.Press("ctrl+a");
        NativeInput.TypeText(full);
        await Task.Delay(250);

        // Click the Save button itself (common dialog id 1).
        var clicked = false;
        try
        {
            var button = AutomationElement.FromHandle(dialog.Handle).FindFirst(
                TreeScope.Children, new PropertyCondition(
                    AutomationElement.AutomationIdProperty, "1"));
            if (button is not null &&
                button.TryGetCurrentPattern(InvokePattern.Pattern, out var invoke))
            {
                ((InvokePattern)invoke).Invoke();
                clicked = true;
            }
        }
        catch (Exception ex) { log.Line("save_button_error", ex.Message); }
        if (!clicked) NativeInput.Press("enter");

        var saved = await WaitAsync(() => File.Exists(full), 6000);
        log.Line("save_file_verify", $"saved={saved} button={clicked} process={process}");
        return saved
            ? $"done: saved \"{full}\""
            : "failed: pressed Save but the file did not appear; check the dialog";
    }

    private static string ExportPdf(string process, string full, StageLog log)
    {
        dynamic? office = process switch
        {
            "winword" => Running("Word.Application"),
            "excel" => Running("Excel.Application"),
            _ => null,
        };
        if (office is null) return "failed: PDF export works in Word and Excel only";
        if (process == "winword") office.ActiveDocument.ExportAsFixedFormat(full, 17);
        else office.ActiveWorkbook.ExportAsFixedFormat(0, full);
        var saved = File.Exists(full);
        log.Line("export_pdf_verify", $"saved={saved} process={process}");
        return saved ? $"done: exported \"{full}\"" : "failed: the PDF was not created";
    }

    [DllImport("oleaut32.dll")]
    private static extern int GetActiveObject(ref Guid clsid, IntPtr reserved,
        [MarshalAs(UnmanagedType.IUnknown)] out object obj);

    internal static object? Running(string progId)
    {
        var type = Type.GetTypeFromProgID(progId);
        if (type is null) return null;
        var clsid = type.GUID;
        return GetActiveObject(ref clsid, IntPtr.Zero, out var obj) == 0 ? obj : null;
    }

    private static bool Runs(string extension) =>
        extension.ToLowerInvariant() is ".exe" or ".msi" or ".bat" or ".cmd" or
            ".ps1" or ".vbs" or ".js" or ".scr" or ".lnk" or ".reg" or ".jar";

    /// <summary>Open a file, or only show it when it is a program.</summary>
    public static async Task<string> OpenOrShow(
        string path, StageLog log, Func<string, Task<bool>> mayRun)
    {
        if (!File.Exists(path)) return $"failed: there is no file at \"{path}\"";
        var runs = Runs(Path.GetExtension(path)) && !await mayRun(path);
        System.Diagnostics.Process.Start(runs
            ? new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
            : new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        log.Line("open_path", $"run_blocked={runs}");
        return runs
            ? $"done: showed \"{path}\" without running it (it is a program); " +
              "tell the user to open it themselves"
            : $"done: opened \"{path}\"";
    }

    /// <summary>Newest finished download across the user's Downloads folder
    /// and a Downloads folder on any drive (browsers often save to D:).</summary>
    public static async Task<string> OpenLatestDownload(
        string drive, StageLog log, Func<string, Task<bool>> mayRun)
    {
        var folders = new List<string>
        {
            Path.Combine(Environment.GetFolderPath(
                Environment.SpecialFolder.UserProfile), "Downloads"),
        };
        folders.AddRange(DriveInfo.GetDrives()
            .Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
            .Select(d => Path.Combine(d.RootDirectory.FullName, "Downloads")));
        if (drive.Length > 0)
            folders = folders.Where(f => f.StartsWith(drive + ":",
                StringComparison.OrdinalIgnoreCase)).ToList();
        var file = folders.Where(Directory.Exists)
            .SelectMany(f => new DirectoryInfo(f).EnumerateFiles())
            .Where(f => (f.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0 &&
                f.Extension.ToLowerInvariant() is not (".crdownload" or ".part" or ".tmp"))
            .OrderByDescending(f => f.CreationTimeUtc)
            .FirstOrDefault();
        return file is null
            ? "failed: no Downloads folder with files there"
            : await OpenOrShow(file.FullName, log, mayRun);
    }

    // Word colours are BGR.
    private static int? Colour(string name) => name switch
    {
        "black" => 0x000000, "white" => 0xFFFFFF, "red" => 0x0000FF,
        "green" => 0x008000, "blue" => 0xFF0000, "yellow" => 0x00FFFF,
        _ => null,
    };

    /// <summary>Font size, colour and reading direction in Word (title,
    /// current paragraph/selection, or all) and Excel (selected cells).</summary>
    public static string Format(int size, string direction, string colour,
        string target, string words, StageLog log)
    {
        var process = NativeInput.ForegroundInfo()?.ProcessName.ToLowerInvariant();
        if (process is not ("winword" or "excel"))
            return "failed: bring Word or Excel to the front first";
        dynamic? app = Running(process == "winword" ? "Word.Application" : "Excel.Application");
        if (app is null) return "failed: could not connect to Office";
        var rgb = Colour(colour);
        if (words.Length > 0)
        {
            if (process != "winword")
                return "failed: formatting chosen words works in Word only";
            dynamic found = app.ActiveDocument.Content;
            var hits = 0;
            // Each Execute moves the range onto the next match; 0 = stop
            // at the end of the document.
            while (hits < 500 && (bool)found.Find.Execute(
                FindText: words, Forward: true, Wrap: 0))
            {
                if (size > 0) { found.Font.Size = size; found.Font.SizeBi = size; }
                if (rgb is int w) found.Font.Color = w;
                hits++;
                found.Collapse(0);
            }
            log.Line("format_words", $"hits={hits} size={size} colour={colour}");
            return hits == 0
                ? $"failed: \"{words}\" is not in the document; nothing changed"
                : $"done: formatted only \"{words}\" ({hits} places)";
        }
        if (process == "winword")
        {
            dynamic selection = app.Selection;
            int start = selection.Start, end = selection.End;
            dynamic range = target == "title" ? app.ActiveDocument.Paragraphs.First.Range
                : target == "all" ? app.ActiveDocument.Content
                : start == end ? selection.Paragraphs.First.Range : selection.Range;
            if (size > 0)
            {
                range.Font.Size = size;
                range.Font.SizeBi = size; // Arabic text uses this one
            }
            if (rgb is int c) range.Font.Color = c;
            if (direction.Length > 0)
            {
                // RtlPara/LtrPara is what the ribbon button does; setting
                // ReadingOrder alone left the paragraph left-to-right.
                range.Select();
                if (direction == "rtl") app.Selection.RtlPara();
                else app.Selection.LtrPara();
                int order = app.Selection.ParagraphFormat.ReadingOrder;
                app.Selection.SetRange(start, end);
                if (order != (direction == "rtl" ? 0 : 1))
                    return "failed: Word did not change the paragraph direction; " +
                           "Arabic may need to be added in Office language settings";
            }
        }
        else
        {
            dynamic cells = app.Selection;
            if (size > 0) cells.Font.Size = size;
            if (rgb is int c) cells.Font.Color = c;
            if (direction.Length > 0)
                app.ActiveSheet.DisplayRightToLeft = direction == "rtl";
        }
        log.Line("format_text", $"app={process} size={size} direction={direction} " +
            $"colour={colour} target={target}");
        return $"done: formatted in {process}";
    }
}
