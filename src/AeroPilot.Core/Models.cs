namespace AeroPilot.Core;

public enum RouteKind { FastLocal, LiveConversation, DeepAgent, AskUser }

public sealed record RouteDecision(RouteKind Kind, string Reason, FastCommand? Command = null);

public enum FastAction
{
    OpenApp, CloseWindow, MaximizeWindow, MinimizeWindow,
    VolumeUp, VolumeDown, VolumeMute,
    ScrollUp, ScrollDown, NewTab, NewPage, NewDocument,
    Back, Refresh, Save, Stop, CloseWithoutSave,
    CreateFile, CreateFolder, DeleteFile, DeleteFolder,
    CloseApp, OpenFile, SearchWeb, TypeText, OpenKnownFolder,
    PressKeys // Argument = key chord, e.g. "alt+tab" / "ctrl+c"
}

/// <summary>Argument = app target, or the file/folder name for create
/// actions (Location/Content then carry the rest of the request).</summary>
public sealed record FastCommand(FastAction Action, string Argument = "", int Amount = 0,
    string Location = "", string Content = "");

public sealed record DesktopAction(
    string Kind,                 // click | double | type | press | scroll | open | wait | done | ask
    int X = 0, int Y = 0,        // 0-1000 normalized
    string Text = "",
    string Keys = "",
    string App = "",
    string Effect = "none",      // none | destructive | send | delete
    string Note = "",
    string Label = "",           // UIA element label, preferred over coords
    int ElementId = 0,           // UIA element id from the last snapshot
    int X2 = 0, int Y2 = 0,      // drag end / circle circumference point, 0-1000
    string Shape = "");          // drag shape: "" line | "circle" 

/// <summary>What must be true after a batch for it to count as done.
/// Visible change alone is never verification (video/cursor blink fools it).</summary>
public sealed record Expectation(string Kind = "none", string Value = "")
{
    public static readonly Expectation None = new();
    // Kind: none | window_title | field_contains | toggle_label | element_present
}

public sealed record ActionBatch(IReadOnlyList<DesktopAction> Actions, Expectation Expect);

/// <summary>Pointer tag text: the ELEMENT label, never the whole task,
/// truncated so the tag stays a tag (28 chars + ellipsis).</summary>
public static class PointerTag
{
    public const int MaxChars = 28;
    public static string Short(string? label)
    {
        var clean = string.Join(' ',
            (label ?? "").Split(new[] { ' ', '\n', '\r', '\t' },
                StringSplitOptions.RemoveEmptyEntries));
        return clean.Length <= MaxChars ? clean
            : clean[..(MaxChars - 1)].TrimEnd() + "…";
    }
}

/// <summary>Capture sizing: native resolution by default. A max width of
/// 0 means "do not downscale" up to a 1920 cap (above that the model
/// gains nothing and payload/latency grow); an explicit width is honored
/// as-is. Downscaling a 1366x768 desktop to 1280 was blurring icon text
/// enough that the vision model stopped recognizing desktop items.</summary>
public static class CaptureSizing
{
    public const int NativeCap = 1920;
    public static int EffectiveMaxWidth(int configured) =>
        configured <= 0 ? NativeCap : configured;
    public static (int Width, int Height) TargetSize(int w, int h, int configured)
    {
        var max = EffectiveMaxWidth(configured);
        if (w <= max) return (w, h);
        return (max, Math.Max(1, (int)Math.Round(h * (double)max / w)));
    }
    public static int ClampQuality(int quality) => Math.Clamp(quality, 1, 100);

    /// <summary>One-time upgrade of the old shipped defaults (1280/q75)
    /// in a persisted settings file. Any other value is a user choice
    /// and is left alone. Returns true when something changed.</summary>
    public static bool MigrateLegacyDefaults(AppSettings s)
    {
        var changed = false;
        if (s.CaptureMaxWidth == 1280) { s.CaptureMaxWidth = 0; changed = true; }
        if (s.JpegQuality == 75) { s.JpegQuality = 85; changed = true; }
        return changed;
    }
}

public sealed record GateResult(bool Allowed, string Reason, bool EndTurn = false);

public sealed class AppSettings
{
    public string Language { get; set; } = "auto";
    public string LiveModel { get; set; } = "gemini-4-live";
    public string VisionModel { get; set; } = "gemini-3.1-flash-lite";
    public int DeepMaxRounds { get; set; } = 20;
    public int DeepDeadlineSeconds { get; set; } = 60;
    // 0 = native resolution (no downscale up to 1920 wide).
    public int CaptureMaxWidth { get; set; } = 0;
    public int JpegQuality { get; set; } = 85;
    public bool RequireApprovalForDestructive { get; set; } = true;
    // Design (Claude v3): theme / pointer / capsule preferences.
    public string Theme { get; set; } = "dunes"; // dunes | silk | night | oasis
    // Background photography is independent of the colour palette.
    public string ThemeMode { get; set; } = "dark"; // dark only
    public string ThemeBackground { get; set; } = "anime-cinematic"; // none | bundled id | custom
    public string CustomThemeBackgroundPath { get; set; } = "";
    public int ThemeOpacity { get; set; } = 70; // glass surface intensity percent
    public int ThemeBlur { get; set; } = 20; // backdrop blur px
    public int ThemeBrightness { get; set; } = 88; // wallpaper brightness percent
    public string PointerColor { get; set; } = "#FFB423";
    public int PointerSizePercent { get; set; } = 100;
    public bool PointerTrail { get; set; } = true;
    public bool PointerRipple { get; set; } = true;
    public bool PointerLabel { get; set; } = true;
    public bool BorrowMouse { get; set; } = false;
    public bool ReduceMotion { get; set; } = false;
    public bool HideFromCapture { get; set; } = true;
    public bool CapsuleAlwaysOnTop { get; set; } = true;
    public int SilenceMs { get; set; } = 260;
    public bool StartWithWindows { get; set; } = false;
    public bool KeepInTray { get; set; } = true;
    // Formerly "قريباً" settings, now wired.
    public string UiLanguage { get; set; } = "ar"; // ar | en
    public string MicDeviceName { get; set; } = ""; // empty = system default
    public bool EchoCancellation { get; set; } = true;
    public bool UiaFirst { get; set; } = true;
    // Numbered boxes on the model's screenshot (ids match the UIA list).
    public bool MarkElements { get; set; } = true;
    // Records speech text, typed text, model traffic and screenshots (off by default).
    public bool DetailedLog { get; set; } = false;
    public bool OnboardingCompleted { get; set; } = false;
    public string CaptureMethod { get; set; } = "fullscreen"; // fullscreen | foreground
    public bool FastLaneEnabled { get; set; } = true;
    public bool FuzzyMatching { get; set; } = true;
    public bool RequireApprovalTerminalPayment { get; set; } = true;
    public string StopShortcut { get; set; } = "ctrl+shift+s";
    public bool AutoMode { get; set; } = false;
    public bool DailyTaskEnabled { get; set; } = false;
    public string DailyTaskTime { get; set; } = "09:00";
    public string DailyTaskText { get; set; } = "";
    public bool RunMissedOnOpen { get; set; } = false;
    public string LastDailyTaskRun { get; set; } = ""; // yyyy-MM-dd
    // v7
    public bool SilentMode { get; set; } = false; // model replies as text/status only, no audio
    public string RecordShortcut { get; set; } = "ctrl+space";
    public string Provider { get; set; } = ""; // detected from the saved API key
    // Custom server (proxy/provider); empty = Google directly.
    public string ApiBaseUrl { get; set; } = "";
    public string ApiStyle { get; set; } = "gemini"; // gemini | openai
    public List<ScheduledTask> Tasks { get; set; } = new();

    /// <summary>Old/hand-edited settings.json can carry explicit JSON
    /// nulls for strings added later (deserializer overwrites the
    /// property initializers with null). Restore every default and
    /// clamp numbers so startup never dereferences null.</summary>
    public AppSettings Normalize()
    {
        var d = new AppSettings();
        Language = Or(Language, d.Language);
        LiveModel = Or(LiveModel, d.LiveModel);
        VisionModel = Or(VisionModel, d.VisionModel);
        Theme = Or(Theme, d.Theme);
        ThemeMode = "dark";
        ThemeBackground = Or(ThemeBackground, d.ThemeBackground);
        CustomThemeBackgroundPath ??= d.CustomThemeBackgroundPath;
        PointerColor = Or(PointerColor, d.PointerColor);
        UiLanguage = Or(UiLanguage, d.UiLanguage);
        MicDeviceName ??= d.MicDeviceName;
        CaptureMethod = Or(CaptureMethod, d.CaptureMethod);
        StopShortcut = Or(StopShortcut, d.StopShortcut);
        RecordShortcut = Or(RecordShortcut, d.RecordShortcut);
        DailyTaskTime = Or(DailyTaskTime, d.DailyTaskTime);
        DailyTaskText ??= d.DailyTaskText;
        LastDailyTaskRun ??= d.LastDailyTaskRun;
        Provider ??= d.Provider;
        ApiBaseUrl ??= "";
        ApiStyle = Or(ApiStyle, d.ApiStyle);
        Tasks ??= new();
        Tasks.RemoveAll(t => t is null);
        DeepMaxRounds = Math.Clamp(DeepMaxRounds, 1, 100);
        DeepDeadlineSeconds = Math.Clamp(DeepDeadlineSeconds, 5, 600);
        CaptureMaxWidth = Math.Max(0, CaptureMaxWidth);
        JpegQuality = CaptureSizing.ClampQuality(JpegQuality);
        PointerSizePercent = Math.Clamp(PointerSizePercent, 25, 400);
        ThemeOpacity = Math.Clamp(ThemeOpacity, 30, 96);
        ThemeBlur = Math.Clamp(ThemeBlur, 0, 48);
        ThemeBrightness = Math.Clamp(ThemeBrightness, 25, 100);
        SilenceMs = Math.Clamp(SilenceMs, 50, 5000);
        return this;
        static string Or(string? v, string fallback) =>
            string.IsNullOrWhiteSpace(v) ? fallback : v;
    }

    /// <summary>Env wins; the app layer falls back to Windows Credential
    /// Manager. The key is never stored in settings.json.</summary>
    public static string? ApiKeyFromEnvironment() =>
        Environment.GetEnvironmentVariable("GEMINI_API_KEY") is { Length: > 0 } k ? k : null;
}
