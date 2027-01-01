namespace AeroPilot;

/// <summary>Loads the bundled AeroPilot.ico cleanly for the taskbar,
/// Settings window, and system tray icon, falling back safely.</summary>
internal static class AppIcon
{
    private static Icon? _cached;

    public static Icon Load()
    {
        if (_cached is not null) return _cached;
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "AeroPilot.ico");
            if (File.Exists(path))
            {
                _cached = new Icon(path);
                return _cached;
            }
        }
        catch { /* fall back below */ }
        try
        {
            var extracted = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            if (extracted is not null)
            {
                _cached = extracted;
                return _cached;
            }
        }
        catch { /* fall back below */ }
        _cached = SystemIcons.Application;
        return _cached;
    }
}
