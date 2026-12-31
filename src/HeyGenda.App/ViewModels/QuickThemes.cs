using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HeyGenda.Core.Layout;

namespace HeyGenda.App.ViewModels;

/// <summary>
/// Quick theme switching (BL-089): three circles right of global search, one dark, one light and one colorful theme of
/// the local catalog, picked at random once per launch. Choosing one applies it at once through ThemeService and saves
/// the active theme; the circles themselves are not saved. Settings → Appearance keeps the full theme picker.
/// </summary>
public sealed partial class MainViewModel
{
    private IReadOnlyList<QuickThemeItem>? _quickThemes;
    private IRelayCommand<QuickThemeItem>? _applyQuickThemeCommand;

    /// <summary>This session's circles; empty when a category has no theme (the feature is then off).</summary>
    public IReadOnlyList<QuickThemeItem> QuickThemes => _quickThemes ??= PickQuickThemes();

    public IRelayCommand<QuickThemeItem> ApplyQuickThemeCommand => _applyQuickThemeCommand ??= new RelayCommand<QuickThemeItem>(ApplyQuickTheme);

    /// <summary>
    /// Shown while the search box is (narrow windows collapse search to a button and drop the circles, so search keeps
    /// its room), never under a Windows contrast theme, whose colors replace every theme.
    /// </summary>
    public bool ShowQuickThemes => QuickThemes.Count > 0 && !CompactSearch && !ThemeService.IsHighContrast;

    private IReadOnlyList<QuickThemeItem> PickQuickThemes()
    {
        // Snapshot runs (UI gate, screenshots) use a fixed choice so pictures are the same on every run.
        var snapshot = App.Arguments.Any(argument => argument.StartsWith("--snapshot=", StringComparison.Ordinal));
        var picks = ThemeCatalog.QuickPicks(ThemeCatalog.All, snapshot ? new Random(0) : Random.Shared);
        ThemeService.Applied += RefreshQuickThemes;
        var items = picks?.Select(theme => new QuickThemeItem(theme)).ToList() ?? [];
        Mark(items);
        return items;
    }

    private void ApplyQuickTheme(QuickThemeItem? item)
    {
        if (item is null)
            return;
        var appearance = _services.Config.Appearance;
        ThemeCatalog.Select(appearance, item.Theme);
        ThemeService.Apply(appearance);
        if (!IsDemo)
            SaveConfig();
    }

    private void RefreshQuickThemes()
    {
        if (_quickThemes is not null)
            Mark(_quickThemes);
        OnPropertyChanged(nameof(ShowQuickThemes));
    }

    private void Mark(IEnumerable<QuickThemeItem> items)
    {
        string active;
        try
        {
            active = ThemeCatalog.ActiveId(_services.Config.Appearance, ThemeService.SystemIsLight());
        }
        catch (System.Security.SecurityException)
        {
            active = ThemeCatalog.ActiveId(_services.Config.Appearance, systemIsLight: true);
        }

        foreach (var item in items)
            item.IsActive = item.Theme.Id == active;
    }
}

/// <summary>One quick theme circle: the theme's representative color, its name for tooltips and Narrator, current or not.</summary>
public sealed class QuickThemeItem : ObservableObject
{
    public QuickThemeItem(CatalogTheme theme)
    {
        Theme = theme;
        var swatch = new SolidColorBrush((Color)ColorConverter.ConvertFromString(theme.Swatch));
        swatch.Freeze();
        Swatch = swatch;
    }

    public CatalogTheme Theme { get; }
    public Brush Swatch { get; }
    public string ToolTip => $"{Theme.Name} theme ({Theme.CategoryName})";

    private bool _isActive;

    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (SetProperty(ref _isActive, value))
                OnPropertyChanged(nameof(AccessName));
        }
    }

    /// <summary>What Narrator says: the name, the category and, for the theme in use, "current" (not only a color).</summary>
    public string AccessName => $"{Theme.Name} theme, {Theme.CategoryName}{(IsActive ? ", current" : "")}";
}
