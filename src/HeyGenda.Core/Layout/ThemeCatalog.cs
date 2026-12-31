using HeyGenda.Core.Config;

namespace HeyGenda.Core.Layout;

public enum ThemeCategory { Dark, Light, Colorful }

/// <summary>
/// One theme of the local catalog. Light and Dark are the design-system palettes (Themes/Light.xaml, Themes/Dark.xaml);
/// a colorful theme is a complete palette over the Light or Dark controls (<see cref="Base"/>). <see cref="Swatch"/> is
/// the representative color its quick-switch circle shows.
/// </summary>
public sealed record CatalogTheme(string Id, string Name, ThemeCategory Category, ThemePreference Base, string Swatch,
    IReadOnlyDictionary<string, string> Colors)
{
    public string CategoryName => Category switch
    {
        ThemeCategory.Dark => "dark",
        ThemeCategory.Light => "light",
        _ => "colorful",
    };
}

/// <summary>
/// The themes on this PC (BL-089, design system "Windows quick theme switching"). Local only: no network, no backend.
/// Every palette here passes the same contrast pairs as Light.xaml and Dark.xaml (design/token-map.json "contrast",
/// checked by ThemeCatalogTests).
/// </summary>
public static class ThemeCatalog
{
    public const string LightId = "light";
    public const string DarkId = "dark";

    /// <summary>Curated colorful palettes: tinted surfaces and a saturated accent, AA text on every surface.</summary>
    private static Dictionary<string, string> Palette(string chrome, string surface, string subtle, string text, string muted,
        string line, string hover, string selected, string accent, string accentHover) => new()
    {
        ["ChromeBrush"] = chrome,
        ["SurfaceBrush"] = surface,
        // PanelBrush and HeaderScrimBrush are derived from these by ThemeService; WorkspaceTabBrush keeps the base's
        // translucent white.
        ["PanelBrush"] = surface,
        ["SubtleBrush"] = subtle,
        ["TextBrush"] = text,
        ["MutedBrush"] = muted,
        ["LineBrush"] = line,
        ["HoverBrush"] = hover,
        ["SelectedBrush"] = selected,
        ["BlueBrush"] = accent,
        ["WordmarkAccentBrush"] = accent,
        ["BrandBrush"] = accent,
        ["BrandDarkBrush"] = accentHover,
        ["PrimaryHoverRingBrush"] = accentHover,
        // Status colors keep the light design-system values (white text on the Dev badge 5.0:1, 3:1 non-text).
        ["DevBadgeBrush"] = "#C42B1C",
        ["OnBrandBrush"] = "#FFFFFF",
        ["OnDangerBrush"] = "#FFFFFF",
        ["AccentWarmBrush"] = "#F1C2AA",
        ["DangerBrush"] = "#C42B1C",
        ["DangerSoftBrush"] = "#FDE7E9",
        ["StarBrush"] = "#B26A00",
        ["SuccessBrush"] = "#1E7B34",
    };

    public static IReadOnlyList<CatalogTheme> All { get; } =
    [
        new(LightId, "Light", ThemeCategory.Light, ThemePreference.Light, "#F5F8FB", new Dictionary<string, string>()),
        new(DarkId, "Dark", ThemeCategory.Dark, ThemePreference.Dark, "#141D28", new Dictionary<string, string>()),
        new("violet", "Violet", ThemeCategory.Colorful, ThemePreference.Light, "#6537B3",
            Palette("#E4D8F6", "#FDFBFF", "#F1EAFA", "#2D2147", "#584875", "#D3C5EA", "#EBE2F8", "#DFD0F4", "#6537B3", "#522B94")),
        new("teal", "Teal", ThemeCategory.Colorful, ThemePreference.Light, "#0D6A6B",
            Palette("#D3EDE9", "#FBFEFD", "#E5F4F1", "#12393A", "#3C5F60", "#B3D8D2", "#DCF0EC", "#C8E7E1", "#0D6A6B", "#0A5455")),
    ];

    public static CatalogTheme? Find(string? id) =>
        id is null ? null : All.FirstOrDefault(theme => string.Equals(theme.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>The colorful theme in effect, or null when the Light/Dark/System preference decides.</summary>
    public static CatalogTheme? ActiveColorful(AppearanceSettings appearance) =>
        Find(appearance.CatalogTheme) is { Category: ThemeCategory.Colorful } theme ? theme : null;

    /// <summary>The catalog id of what is showing: the colorful theme, else light or dark (System resolved by the caller).</summary>
    public static string ActiveId(AppearanceSettings appearance, bool systemIsLight) =>
        ActiveColorful(appearance)?.Id ?? (appearance.Theme switch
        {
            ThemePreference.Light => LightId,
            ThemePreference.Dark => DarkId,
            _ => systemIsLight ? LightId : DarkId,
        });

    /// <summary>
    /// One theme of each category, in the order dark, light, colorful, chosen at random (once per launch by the caller).
    /// Null when a category has no theme: the feature stays off rather than showing another category in its place.
    /// </summary>
    public static IReadOnlyList<CatalogTheme>? QuickPicks(IReadOnlyList<CatalogTheme> catalog, Random random)
    {
        var picks = new List<CatalogTheme>();
        foreach (var category in new[] { ThemeCategory.Dark, ThemeCategory.Light, ThemeCategory.Colorful })
        {
            var candidates = catalog.Where(theme => theme.Category == category).ToList();
            if (candidates.Count == 0)
                return null;
            picks.Add(candidates[random.Next(candidates.Count)]);
        }

        return picks;
    }

    /// <summary>Selects a catalog theme: Light/Dark set the preference; a colorful theme keeps its base as the preference.</summary>
    public static void Select(AppearanceSettings appearance, CatalogTheme theme)
    {
        appearance.Theme = theme.Base;
        appearance.CatalogTheme = theme.Category == ThemeCategory.Colorful ? theme.Id : null;
    }
}
