namespace AeroPilot.Core;

/// <summary>An on-screen element that may get a numbered box on the
/// model's screenshot. Coordinates are screen pixels.</summary>
public sealed record MarkItem(int Id, string Name, string Role,
    int X, int Y, int Width, int Height, bool Popup = false);

public readonly record struct MarkRect(int X, int Y, int Width, int Height)
{
    public bool Contains(int x, int y) =>
        x >= X && y >= Y && x < X + Width && y < Y + Height;
}

public static class Marks
{
    public const int MaxMarks = 160;

    private static readonly HashSet<string> Clickable = new()
    {
        "Button", "SplitButton", "MenuItem", "TabItem", "ListItem",
        "TreeItem", "CheckBox", "RadioButton", "Hyperlink",
    };

    /// <summary>Unnamed icon buttons are kept when they look clickable.</summary>
    public static bool KeepUnnamed(string role, double width, double height) =>
        Clickable.Contains(role) && width >= 8 && height >= 8 &&
        width <= 400 && height <= 200;

    /// <summary>Which elements get a number: on screen, big enough, not a
    /// whole panel, not hidden under a popup, one per identical box.</summary>
    public static IReadOnlyList<MarkItem> Select(
        IEnumerable<MarkItem> items, IReadOnlyList<MarkRect> popups,
        int screenW, int screenH)
    {
        var seen = new HashSet<(int, int, int, int)>();
        var result = new List<MarkItem>();
        foreach (var m in items)
        {
            if (result.Count >= MaxMarks) break;
            if (m.Width < 6 || m.Height < 6) continue;
            var cx = m.X + m.Width / 2;
            var cy = m.Y + m.Height / 2;
            if (cx < 0 || cy < 0 || cx >= screenW || cy >= screenH) continue;
            if ((long)m.Width * m.Height > (long)screenW * screenH / 5) continue;
            if (!m.Popup && popups.Any(p => p.Contains(cx, cy))) continue;
            if (!seen.Add((m.X / 4, m.Y / 4, m.Width / 4, m.Height / 4)))
                continue;
            result.Add(m);
        }
        return result;
    }

    /// <summary>The model numbers elements from the frame it saw. After an
    /// action the tree is read again and the numbers shift, so find the
    /// same element in the new read. Null = not there; never guess.</summary>
    public static int? Rebind(MarkItem old, IReadOnlyList<MarkItem> now)
    {
        var same = now.Where(e => e.Role == old.Role && e.Name == old.Name)
            .Select(e => (Item: e, Distance:
                Math.Abs(e.X + e.Width / 2 - old.X - old.Width / 2) +
                Math.Abs(e.Y + e.Height / 2 - old.Y - old.Height / 2)))
            .OrderBy(p => p.Distance).ToList();
        if (same.Count == 0) return null;
        // Unnamed buttons are only recognisable by where they are.
        if (old.Name.Length == 0)
            return same[0].Distance <= 8 ? same[0].Item.Id : null;
        if (same.Count == 1) return same[0].Item.Id;
        return same[0].Distance <= 40 ? same[0].Item.Id : null;
    }
}
