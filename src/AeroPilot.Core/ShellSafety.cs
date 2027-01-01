namespace AeroPilot.Core;

/// <summary>Guards against actions that hit Windows itself.</summary>
public static class ShellSafety
{
    // Alt+F4 / WM_CLOSE on these opens the shut-down dialog.
    public static bool IsShellSurface(string? windowClass) =>
        windowClass is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
            or "Progman" or "WorkerW";

    private static readonly string[] Risky =
    {
        "uninstall", "reset", "repair", "remove", "clear cache",
        "إلغاء التثبيت", "إزالة التثبيت", "إعادة تعيين",
    };

    /// <summary>A shortcut that destroys or resets something, when the
    /// request itself never asked for that.</summary>
    public static bool IsRiskyShortcut(string shortcut, string request) =>
        Risky.Any(w => shortcut.Contains(w, StringComparison.OrdinalIgnoreCase) &&
                       !request.Contains(w, StringComparison.OrdinalIgnoreCase));
}
