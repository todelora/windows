using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using HeyGenda.Core.Config;
using HeyGenda.Core.Layout;
using HeyGenda.Persistence;

namespace HeyGenda.Tests;

/// <summary>BL-089 quick theme switching: the local theme catalog, the per-launch pick, selection and persistence.</summary>
public class ThemeCatalogTests
{
    [Fact]
    public void Every_category_has_a_theme_and_the_picks_are_dark_light_colorful()
    {
        foreach (var category in Enum.GetValues<ThemeCategory>())
            Assert.Contains(ThemeCatalog.All, theme => theme.Category == category);
        var picks = ThemeCatalog.QuickPicks(ThemeCatalog.All, new Random(7));
        Assert.NotNull(picks);
        Assert.Equal([ThemeCategory.Dark, ThemeCategory.Light, ThemeCategory.Colorful], picks.Select(theme => theme.Category));
        Assert.Equal(ThemeCatalog.All.Count, ThemeCatalog.All.Select(theme => theme.Id).Distinct().Count());
    }

    [Fact]
    public void A_missing_category_turns_the_feature_off_instead_of_substituting()
    {
        var noColorful = ThemeCatalog.All.Where(theme => theme.Category != ThemeCategory.Colorful).ToList();
        Assert.Null(ThemeCatalog.QuickPicks(noColorful, new Random(1)));
    }

    [Fact]
    public void Picks_are_random_across_launches_and_cover_every_theme_of_a_category()
    {
        var seen = Enumerable.Range(0, 200).Select(seed => ThemeCatalog.QuickPicks(ThemeCatalog.All, new Random(seed))![2].Id).ToHashSet();
        Assert.Equal(ThemeCatalog.All.Where(theme => theme.Category == ThemeCategory.Colorful).Select(theme => theme.Id).ToHashSet(), seen);
        // The same generator state gives the same picks (snapshot runs use a fixed seed).
        Assert.Equal(ThemeCatalog.QuickPicks(ThemeCatalog.All, new Random(0))!.Select(t => t.Id), ThemeCatalog.QuickPicks(ThemeCatalog.All, new Random(0))!.Select(t => t.Id));
    }

    [Fact]
    public void Selecting_sets_the_active_theme_and_light_or_dark_clears_a_colorful_one()
    {
        var appearance = new AppearanceSettings();
        var violet = ThemeCatalog.Find("violet")!;
        ThemeCatalog.Select(appearance, violet);
        Assert.Equal(violet.Base, appearance.Theme);
        Assert.Equal("violet", ThemeCatalog.ActiveId(appearance, systemIsLight: false));
        ThemeCatalog.Select(appearance, ThemeCatalog.Find(ThemeCatalog.DarkId)!);
        Assert.Equal(ThemePreference.Dark, appearance.Theme);
        Assert.Null(appearance.CatalogTheme);
        Assert.Equal(ThemeCatalog.DarkId, ThemeCatalog.ActiveId(appearance, systemIsLight: true));
        appearance.Theme = ThemePreference.System;
        Assert.Equal(ThemeCatalog.LightId, ThemeCatalog.ActiveId(appearance, systemIsLight: true));
        // An unknown id (a theme removed in a later version) falls back to the preference.
        appearance.CatalogTheme = "gone";
        Assert.Null(ThemeCatalog.ActiveColorful(appearance));
    }

    [Fact]
    public void The_active_theme_survives_a_restart()
    {
        var directory = Path.Combine(Path.GetTempPath(), "heygenda-theme-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var config = new AppConfig();
            ThemeCatalog.Select(config.Appearance, ThemeCatalog.Find("teal")!);
            new ConfigFileStore(directory).Save(config);
            var loaded = new ConfigFileStore(directory).Load();
            Assert.Equal("teal", loaded.Appearance.CatalogTheme);
            Assert.Equal(ThemePreference.Light, loaded.Appearance.Theme);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static Dictionary<string, string> Palette(string theme)
    {
        var xaml = File.ReadAllText(Path.Combine(UiPaths.App, "Themes", theme + ".xaml"));
        return Regex.Matches(xaml, @"x:Key=""(\w+)"" Color=""(#[0-9A-Fa-f]{6})""").ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
    }

    private static double Luminance(string hex)
    {
        static double Channel(string part)
        {
            var value = int.Parse(part, NumberStyles.HexNumber) / 255.0;
            return value <= 0.03928 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Channel(hex[1..3])) + (0.7152 * Channel(hex[3..5])) + (0.0722 * Channel(hex[5..7]));
    }

    private static double Contrast(string a, string b)
    {
        var (light, dark) = (Math.Max(Luminance(a), Luminance(b)), Math.Min(Luminance(a), Luminance(b)));
        return (light + 0.05) / (dark + 0.05);
    }

    private static string Blend(string fg, string bg, double alpha) => "#" + string.Concat(Enumerable.Range(0, 3).Select(i =>
        ((int)Math.Round((alpha * int.Parse(fg.Substring(1 + (2 * i), 2), NumberStyles.HexNumber))
            + ((1 - alpha) * int.Parse(bg.Substring(1 + (2 * i), 2), NumberStyles.HexNumber)))).ToString("X2", CultureInfo.InvariantCulture)));

    public static TheoryData<string> Colorful() => new(ThemeCatalog.All.Where(t => t.Category == ThemeCategory.Colorful).Select(t => t.Id));

    [Theory]
    [MemberData(nameof(Colorful))]
    public void Colorful_palettes_meet_the_design_system_contrast_pairs(string id)
    {
        var theme = ThemeCatalog.Find(id)!;
        var palette = Palette(theme.Base == ThemePreference.Light ? "Light" : "Dark");
        foreach (var (key, value) in theme.Colors)
        {
            Assert.True(palette.ContainsKey(key), $"{id}: {key} is not a theme brush");
            palette[key] = value;
        }

        // Every opaque brush of the base theme is replaced: nothing of the blue identity is left by accident.
        var opaque = Palette("Light").Keys.Except(["HeaderScrimBrush", "WorkspaceTabBrush"]);
        Assert.Empty(opaque.Except(theme.Colors.Keys));

        var map = JsonDocument.Parse(File.ReadAllText(Path.Combine(UiPaths.App, "..", "..", "design", "token-map.json"))).RootElement;
        foreach (var (group, minimum) in new[] { ("text", 4.5), ("nonText", 3.0) })
            foreach (var pair in map.GetProperty("contrast").GetProperty(group).EnumerateArray())
            {
                var (fg, bg) = (pair[0].GetString()!, pair[1].GetString()!);
                var ratio = Contrast(palette[fg], palette[bg]);
                Assert.True(ratio >= minimum, $"{id}: {fg} on {bg} is {ratio:0.00}:1, needs {minimum}:1");
            }

        // The circle's outline (MutedBrush) and the current-theme ring (TextBrush) on the header: 3:1 non-text.
        Assert.True(Contrast(palette["MutedBrush"], palette["ChromeBrush"]) >= 3);
        Assert.True(Contrast(palette["TextBrush"], palette["ChromeBrush"]) >= 3);

        // Tags keep 3:1 on the surface (the light or dark tag palette follows the base).
        foreach (var tag in map.GetProperty("tags").GetProperty(theme.Base == ThemePreference.Light ? "light" : "dark").EnumerateObject())
            Assert.True(Contrast(tag.Value.GetString()!, palette["SurfaceBrush"]) >= 3, $"{id}: tag {tag.Name}");

        // Over a background picture panels are 89 % opaque: text keeps 4.5:1 over the worst (opposite) extreme.
        var worst = Luminance(palette["SurfaceBrush"]) < 0.5 ? "#FFFFFF" : "#000000";
        var panel = Blend(palette["SurfaceBrush"], worst, 0xE4 / 255.0);
        foreach (var key in new[] { "TextBrush", "MutedBrush" })
            Assert.True(Contrast(palette[key], panel) >= 4.5, $"{id}: {key} over the worst picture");
    }

    [Fact]
    public void Every_swatch_is_a_color_the_circle_outline_separates_from_the_header()
    {
        foreach (var theme in ThemeCatalog.All)
            Assert.Matches("^#[0-9A-F]{6}$", theme.Swatch);
        // The outline is MutedBrush: 3:1 on the header (ChromeBrush) of the Light and Dark themes as well.
        foreach (var name in new[] { "Light", "Dark" })
        {
            var palette = Palette(name);
            Assert.True(Contrast(palette["MutedBrush"], palette["ChromeBrush"]) >= 3, name);
        }
    }
}
