namespace AeroPilot.Core;

/// <summary>Where the decorative pointer should travel while a shortcut does
/// the real work. Null = use the focused control.</summary>
public static class PointerHints
{
    public static (int X, int Y)? For(string keys, int left, int top, int right, int bottom,
        int screenWidth, int screenHeight)
    {
        var middle = (left + right) / 2;
        (int X, int Y)? point = keys.Replace(" ", "").ToLowerInvariant() switch
        {
            "alt+f4" or "ctrl+shift+w" => (right - 23, top + 16),      // close button
            "win+up" => (right - 69, top + 16),                        // maximize button
            "win+down" => (right - 115, top + 16),                     // minimize button
            "ctrl+w" or "ctrl+t" or "ctrl+tab" or "ctrl+shift+tab" => (left + 220, top + 18),
            "ctrl+l" or "alt+d" or "f4" => (middle, top + 52),         // address bar
            "f5" or "ctrl+r" => (left + 90, top + 52),
            "alt+left" => (left + 22, top + 52),
            "alt+right" => (left + 56, top + 52),
            "win" or "ctrl+esc" => (24, screenHeight - 20),
            "win+s" => (160, screenHeight - 20),
            "win+d" or "win+m" => (screenWidth - 3, screenHeight - 20),
            "win+a" => (screenWidth - 30, screenHeight - 20),
            _ => null,
        };
        return point is { } p
            ? (Math.Clamp(p.X, 2, screenWidth - 2), Math.Clamp(p.Y, 2, screenHeight - 2))
            : null;
    }
}
