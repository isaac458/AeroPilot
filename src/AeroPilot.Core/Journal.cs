namespace AeroPilot.Core;

/// <summary>Detailed session journal: one time-ordered text file plus the
/// screenshots it refers to. Off until Init is called.</summary>
public static class Journal
{
    private static readonly object Gate = new();
    private static string? _dir;
    private static int _shots;

    /// <summary>Set while typing into a password field.</summary>
    public static bool Hide { get; set; }

    /// <summary>Screenshot with the point circled (set by the app).</summary>
    public static Func<int, int, byte[]?>? Capture { get; set; }

    public static string? Folder => _dir;

    public static void Init(string root, int keepSessions = 10)
    {
        try
        {
            Directory.CreateDirectory(root);
            foreach (var old in Directory.GetDirectories(root)
                         .OrderByDescending(d => d).Skip(keepSessions - 1))
                try { Directory.Delete(old, true); } catch { }
            _dir = Path.Combine(root, DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            Directory.CreateDirectory(_dir);
        }
        catch { _dir = null; }
    }

    public static void Raw(string line)
    {
        if (_dir is null) return;
        lock (Gate)
        {
            try
            {
                File.AppendAllText(Path.Combine(_dir, "trace.log"),
                    line + Environment.NewLine);
            }
            catch { /* logging must never break the agent */ }
        }
    }

    public static void Event(string kind, string detail = "")
    {
        if (_dir is null) return;
        Raw($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {kind} " +
            detail.Replace("\r", "").Replace("\n", "\n    "));
    }

    public static void Image(string tag, byte[]? jpeg)
    {
        if (_dir is null || jpeg is null) return;
        var name = $"{DateTime.Now:HHmmss.fff}-" +
                   $"{Interlocked.Increment(ref _shots):D4}-{tag}.jpg";
        try { File.WriteAllBytes(Path.Combine(_dir, name), jpeg); }
        catch { return; }
        Event("IMAGE", name);
    }

    public static void Shot(string tag, int x, int y)
    {
        if (_dir is null) return;
        try { Image($"{tag}-x{x}-y{y}", Capture?.Invoke(x, y)); }
        catch (Exception ex) { Event("SHOT_FAILED", ex.GetType().Name); }
    }
}
