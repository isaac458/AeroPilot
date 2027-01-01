using AeroPilot.Core;

namespace AeroPilot;

/// <summary>
/// Single source of truth for bundled cinematic wallpapers, legacy ID
/// mapping, custom user wallpapers, and safe local URI resolution.
/// Separated from display forms so SettingsForm and CapsuleForm share
/// identical theme behavior with zero runtime network dependencies.
/// </summary>
internal sealed record ThemeAsset(
    string Id,
    string NameAr,
    string NameEn,
    string DescAr,
    string DescEn,
    string AccentHex,
    string RimHex);

internal static class ThemeCatalog
{
    public const string DefaultBackgroundId = "anime-cinematic";
    public const int DefaultOpacity = 70;
    public const int DefaultBlur = 20;
    public const int DefaultBrightness = 88;
    public const string DefaultMode = "dark";

    public static readonly IReadOnlyList<ThemeAsset> All = new[]
    {
        new ThemeAsset(
            "anime-cinematic",
            "أنمي سينمائي",
            "Anime Cinematic",
            "سماء ليلية مرصعة بالقمر والساكورا وأضواء المدينة البعيدة.",
            "Moonlit night sky with drifting sakura petals and distant city lights.",
            "#3B9EFF",
            "#2D4E7A"),
        new ThemeAsset(
            "japanese-night",
            "ليالي اليابان",
            "Japanese Night",
            "أزقة يابانية مبللة بالمطر مع فوانيس دافئة وانعكاسات زرقاء.",
            "Rain-slick Japanese alleyway with warm lanterns and sapphire reflections.",
            "#54A8FF",
            "#2B4666"),
        new ThemeAsset(
            "cosmic-space",
            "الفضاء الكوني",
            "Cosmic Space",
            "أفق كوكبي مضيء باللون الأزرق السماوي وسط سكون المجرات.",
            "Luminous planetary horizon suspended in deep violet and cyan space.",
            "#4AC9FF",
            "#24486E"),
        new ThemeAsset(
            "nature-forest",
            "الطبيعة والغابات",
            "Nature",
            "بحيرة جبلية هادئة تحيط بها غابات الصنوبر وضباب الفجر.",
            "Still glacial mountain lake framed by evergreen pines and twilight mist.",
            "#4CD4B0",
            "#264E4E"),
        new ThemeAsset(
            "cyberpunk",
            "سايبربانك",
            "Cyberpunk",
            "مدينة مستقبلية تحت المطر بإضاءة نيون سماوية وبنفسجية متوازنة.",
            "Futuristic rainy skyline with electric cyan and violet neon reflections.",
            "#38E0FF",
            "#2A3E6E"),
        new ThemeAsset(
            "minimal-photo",
            "تصوير معماري",
            "Minimal Photography",
            "عمارة حديثة من الزجاج والخرسانة تنعكس على ماء ساكن في الساعة الزرقاء.",
            "Minimal concrete and glass pavilion reflecting over a black infinity pool.",
            "#6BB6FF",
            "#2D3E52"),
        new ThemeAsset(
            "dark-fantasy",
            "فانتازيا داكنة",
            "Dark Fantasy",
            "قلعة قوطية وسط الغيوم والعواصف وتوهج قمري فضي.",
            "Gothic obsidian fortress perched in storm-lit mist beneath a crescent moon.",
            "#9A86FF",
            "#363059"),
        new ThemeAsset(
            "sunset-shore",
            "غروب الشاطئ",
            "Sunset",
            "غروب ذهبي بنفسجي ينعكس بهدوء على مياه الشاطئ الساكنة.",
            "Warm dusk twilight mirrored softly across calm coastal water.",
            "#FF88B0",
            "#543154"),
    };

    private static readonly Dictionary<string, string> LegacyMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["sakura"] = "anime-cinematic",
        ["space"] = "cosmic-space",
        ["mountain-lake"] = "nature-forest",
        ["ocean-sunset"] = "sunset-shore",
        ["fantasy-castle"] = "dark-fantasy",
        ["city-horizon"] = "minimal-photo",
        ["snow-cabin"] = "japanese-night",
    };

    private static readonly Dictionary<string, ThemeAsset> ById =
        All.ToDictionary(t => t.Id, StringComparer.OrdinalIgnoreCase);

    public static string ThemesFolder =>
        Path.Combine(AppContext.BaseDirectory, "ui", "assets", "themes");

    public static string CustomFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AeroPilot", "themes");

    public static string ResolveId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return DefaultBackgroundId;
        var trimmed = id.Trim();
        if (trimmed.Equals("none", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("custom", StringComparison.OrdinalIgnoreCase))
            return trimmed.ToLowerInvariant();
        if (ById.ContainsKey(trimmed)) return ById[trimmed].Id;
        if (LegacyMap.TryGetValue(trimmed, out var mapped) && ById.ContainsKey(mapped))
            return mapped;
        return DefaultBackgroundId;
    }

    public static ThemeAsset? Find(string? id)
    {
        var resolved = ResolveId(id);
        return ById.TryGetValue(resolved, out var asset) ? asset : null;
    }

    public static string ResolveBackgroundUri(AppSettings settings)
    {
        var id = ResolveId(settings.ThemeBackground);
        if (id == "none") return "";
        if (id == "custom")
        {
            var customPath = settings.CustomThemeBackgroundPath;
            return !string.IsNullOrWhiteSpace(customPath) && File.Exists(customPath)
                ? new Uri(Path.GetFullPath(customPath)).AbsoluteUri
                : ResolveBundledUri(DefaultBackgroundId);
        }
        return ResolveBundledUri(id);
    }

    public static string ResolveBundledUri(string id)
    {
        var file = Path.Combine(ThemesFolder, id + ".jpg");
        if (File.Exists(file)) return new Uri(file).AbsoluteUri;
        return "";
    }

    public static Color RimColor(AppSettings settings)
    {
        var asset = Find(settings.ThemeBackground);
        var hex = asset?.RimHex ?? settings.Theme switch
        {
            "silk" => "#59334B",
            "night" => "#37284E",
            "oasis" => "#274D42",
            _ => "#2D4E7A",
        };
        return ColorTranslator.FromHtml(hex);
    }

    /// <summary>Copies a user-chosen wallpaper into LocalAppData so the
    /// theme survives moving or deleting the original file, and verifies
    /// it can be decoded safely without holding a file lock.</summary>
    public static (bool Ok, string PathOrError) ImportCustomWallpaper(string sourcePath, bool english)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
                return (false, english ? "File not found." : "الملف غير موجود.");
            var ext = Path.GetExtension(sourcePath).ToLowerInvariant();
            if (ext is not (".jpg" or ".jpeg" or ".png" or ".webp" or ".bmp"))
                return (false, english ? "Unsupported image format." : "صيغة الصورة غير مدعومة.");
            if (ext != ".webp")
            {
                using var stream = File.OpenRead(sourcePath);
                using var img = Image.FromStream(stream, false, false);
                if (img.Width < 640 || img.Height < 360)
                    return (false, english
                        ? "Choose an image at least 640 × 360 pixels."
                        : "اختر صورة بدقة 640 × 360 على الأقل.");
            }
            Directory.CreateDirectory(CustomFolder);
            var dest = Path.Combine(CustomFolder, $"custom-{DateTime.UtcNow:yyyyMMddHHmmssfff}{ext}");
            File.Copy(sourcePath, dest, overwrite: true);
            return (true, dest);
        }
        catch (Exception ex)
        {
            return (false, (english ? "Unable to load this image: " : "تعذر فتح الصورة: ") + ex.Message);
        }
    }

    public static object[] ToClientList() => All.Select(t => (object)new
    {
        id = t.Id,
        nameAr = t.NameAr,
        nameEn = t.NameEn,
        descAr = t.DescAr,
        descEn = t.DescEn,
        accent = t.AccentHex,
        url = $"assets/themes/{t.Id}.jpg",
        thumb = $"assets/themes/{t.Id}-thumb.jpg",
    }).ToArray();

    public static void ResetAppearance(AppSettings settings)
    {
        settings.Theme = "dunes";
        settings.ThemeMode = DefaultMode;
        settings.ThemeBackground = DefaultBackgroundId;
        settings.CustomThemeBackgroundPath = "";
        settings.ThemeOpacity = DefaultOpacity;
        settings.ThemeBlur = DefaultBlur;
        settings.ThemeBrightness = DefaultBrightness;
    }
}
