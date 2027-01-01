using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using HeyGenda.App.Controls;
using HeyGenda.App.Tasks;
using HeyGenda.Core.Spaces;
using HeyGenda.Core.Tasks;

namespace HeyGenda.App.Spaces;

/// <summary>
/// The Todelora Spaces area of To-do (BL-091): the catalogue where Spaces are turned on or off, a first-open poster per
/// Space, and one dashboard per Space with its own composition. Everything is computed from the canonical tasks
/// (<see cref="SpaceDashboard"/>); nothing here creates or reschedules a task without the person asking for it. Colors
/// come from the theme brushes, so the light and dark themes (and Windows contrast themes) apply as everywhere else.
/// </summary>
public sealed class SpacesPane : UserControl
{
    private readonly ScrollViewer _scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false };
    private TodoViewModel? _model;
    private int? _year;
    private string? _shownKey;

    public SpacesPane()
    {
        Content = _scroll;
        Margin = new Thickness(0, 8, 0, 0);
        DataContextChanged += (_, _) => Attach(DataContext as TodoViewModel);
        IsVisibleChanged += (_, _) => { if (IsVisible) Render(); };
    }

    private void Attach(TodoViewModel? model)
    {
        if (_model is not null)
            _model.SpaceAreaChanged -= Render;
        _model = model;
        if (_model is not null)
            _model.SpaceAreaChanged += Render;
        Render();
    }

    private void Render()
    {
        // Drawn when shown (IsVisibleChanged) and on every change while shown.
        if (_model?.Spaces is not { } spaces || !_model.IsSpaceArea || !IsVisible)
            return;
        if (_shownKey != _model.CurrentKey)
            _year = null;
        var offset = _shownKey == _model.CurrentKey ? _scroll.VerticalOffset : 0;
        _shownKey = _model.CurrentKey;
        var page = new StackPanel { Margin = new Thickness(0, 0, 4, 12) };
        if (_model.IsSpacesView)
            Catalogue(page, spaces);
        else if (_model.CurrentSpaceId is { } id && spaces.Find(id) is { } config)
            Space(page, spaces, config);
        _scroll.Content = page;
        _scroll.ScrollToVerticalOffset(offset);
    }

    // ------------------------------------------------------------------ catalogue

    private void Catalogue(StackPanel page, SpaceBoard spaces)
    {
        page.Children.Add(Muted("Spaces gather tasks around a part of your life. A task can be in several Spaces and is still one task: "
            + "completing or deleting it works as everywhere else. Turning a Space off hides it and deletes nothing.", 0, 12));
        var cards = new WrapPanel();
        AutomationProperties.SetName(cards, "Available Spaces");
        foreach (var template in SpaceRules.Templates)
            cards.Children.Add(Card(spaces, template));
        page.Children.Add(cards);
        PrivateSpaces(page, spaces);

        // A Space from a newer version of Todelora (or one no longer offered) stays readable and deletable.
        var unknown = spaces.Configs.Where(c => !SpaceRules.IsKnown(c) && !SpaceRules.IsPrivate(c)).ToList();
        if (unknown.Count > 0)
        {
            page.Children.Add(Section("From a newer version"));
            foreach (var config in unknown)
            {
                var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
                var delete = Dialogs.Danger("Delete", () => ConfirmDelete(spaces, config));
                AutomationProperties.SetName(delete, $"Delete the {SpaceRules.DisplayName(config)} Space");
                DockPanel.SetDock(delete, Dock.Right);
                row.Children.Add(delete);
                row.Children.Add(new TextBlock { Text = SpaceRules.DisplayName(config) + " — open it in the app version that made it.", VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
                page.Children.Add(row);
            }
        }
    }

    /// <summary>
    /// The person's Private Spaces (BL-094): set up for their account by Todelora, never created here, so there is no
    /// "Turn on" for them. Each can be opened (or restored when archived), archived and deleted.
    /// </summary>
    private void PrivateSpaces(StackPanel page, SpaceBoard spaces)
    {
        var list = spaces.PrivateSpaces;
        if (list.Count == 0)
            return;
        page.Children.Add(Section("Private Spaces"));
        page.Children.Add(Muted("Only you can see these. They were set up for your account; you can rename, archive, export or delete them.", 0, 8));
        foreach (var config in list)
        {
            var name = SpaceRules.DisplayName(config);
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var actions = new StackPanel { Orientation = Orientation.Horizontal };
            if (config.IsActive)
            {
                actions.Children.Add(Named(Dialogs.Primary("Open", () => _model!.Select(TodoViewModel.SpaceKeyPrefix + config.Id)), $"Open {name}"));
                if (SpaceRules.IsKnown(config))
                    actions.Children.Add(Spaced(Named(Dialogs.Button("Archive", () => Run(() => spaces.DisableAsync(config.Id))), $"Archive {name}")));
            }
            else if (SpaceRules.IsKnown(config))
            {
                actions.Children.Add(Named(Dialogs.Primary("Restore", () => Run(async () =>
                {
                    var restored = await spaces.RestoreAsync(config.Id);
                    _model!.Select(TodoViewModel.SpaceKeyPrefix + restored.Id);
                })), $"Restore {name}"));
            }

            actions.Children.Add(Spaced(Named(Dialogs.Button("Delete…", () => ConfirmDelete(spaces, config)), $"Delete the {name} Space")));
            DockPanel.SetDock(actions, Dock.Right);
            row.Children.Add(actions);
            var icon = new HeyGendaIcon { Kind = TodoViewModel.SpaceIcon(config.Template), IconSize = 18, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            icon.SetResourceReference(ForegroundProperty, AccentKey(config.Template));
            row.Children.Add(icon);
            var state = config.IsActive ? "" : " · archived";
            row.Children.Add(new TextBlock { Text = name + state, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
            AutomationProperties.SetName(row, $"{name}, private{(config.IsActive ? "" : ", archived")}");
            page.Children.Add(row);
        }
    }

    private Border Card(SpaceBoard spaces, SpaceTemplate template)
    {
        var config = spaces.ForTemplate(template.Id);
        var on = config is { IsActive: true };
        var name = config is null ? SpaceRules.TemplateName(template.Id) : SpaceRules.DisplayName(config);
        var body = new StackPanel();
        var heading = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var icon = new HeyGendaIcon { Kind = TodoViewModel.SpaceIcon(template.Id), IconSize = 22, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        icon.SetResourceReference(ForegroundProperty, AccentKey(template.Id));
        heading.Children.Add(icon);
        if (on)
        {
            var state = Muted("On", 0, 0);
            DockPanel.SetDock(state, Dock.Right);
            heading.Children.Add(state);
        }

        heading.Children.Add(new TextBlock { Text = name, FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        body.Children.Add(heading);
        body.Children.Add(Muted(SpaceRules.Description(template.Id), 0, 10));
        var actions = new WrapPanel();
        if (on)
        {
            actions.Children.Add(Named(Dialogs.Primary("Open", () => _model!.Select(TodoViewModel.SpaceKeyPrefix + config!.Id)), $"Open {name}"));
            actions.Children.Add(Spaced(Named(Dialogs.Button("Turn off", async () => await spaces.DisableAsync(config!.Id)), $"Turn off {name}")));
        }
        else
        {
            actions.Children.Add(Named(Dialogs.Primary(config is null ? "Turn on" : "Turn on again", async () =>
            {
                var enabled = await spaces.EnableAsync(template.Id);
                _model!.Select(TodoViewModel.SpaceKeyPrefix + enabled.Id);
            }), $"Turn on {name}"));
        }

        if (config is not null)
            actions.Children.Add(Spaced(Named(Dialogs.Button("Delete…", () => ConfirmDelete(spaces, config)), $"Delete the {name} Space")));
        body.Children.Add(actions);
        var card = new Border
        {
            Width = 300, MinHeight = 150, Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(0, 0, 10, 10),
            CornerRadius = (CornerRadius)FindResource("RadiusLg"), BorderThickness = new Thickness(1), Child = body,
        };
        card.SetResourceReference(Border.BackgroundProperty, "ChromeBrush");
        card.SetResourceReference(Border.BorderBrushProperty, on ? AccentKey(template.Id) : "LineBrush");
        AutomationProperties.SetName(card, name + (on ? ", on" : ", off"));
        return card;
    }

    private void ConfirmDelete(SpaceBoard spaces, SpaceConfig config)
    {
        var name = SpaceRules.DisplayName(config);
        if (SpaceRules.IsPrivate(config))
        {
            // Final: a deleted Private Space is never issued again (backend ADR 0011).
            if (TodoDialogs.Confirm(Window.GetWindow(this)!, $"Delete {name}",
                    $"Delete the private {name} Space for good? It cannot be restored or set up again; its goals and reflections are deleted. Your tasks and tags stay in their lists, My Day and Planned. Export it first to keep a copy, or archive it instead.",
                    "Delete Space"))
                _ = Run(() => spaces.DeleteAsync(config.Id));
            return;
        }

        if (!TodoDialogs.Confirm(Window.GetWindow(this)!, $"Delete {name}",
                $"Delete the {name} Space? Its goals, milestones, routines and reflections are deleted. Your tasks and tags stay in their lists, My Day and Planned. To keep everything, turn it off instead.",
                "Delete Space"))
            return;
        _ = Run(() => spaces.DeleteAsync(config.Id));
    }

    // ------------------------------------------------------------------ one Space

    private void Space(StackPanel page, SpaceBoard spaces, SpaceConfig config)
    {
        if (SpaceBoard.TemplateOf(config) is not { } template)
        {
            if (SpaceRules.IsPrivate(config))
                ReadOnlySpace(page, spaces, config);
            return;
        }

        if (config.OnboardingCompletedUtc is null)
        {
            page.Children.Add(Poster(spaces, config, template));
            return;
        }

        var today = _model!.Today;
        var dash = SpaceDashboard.Compute(spaces, config, today, _year);
        page.Children.Add(AddBar(spaces, config, template));
        if (template.Id == "my_year")
            page.Children.Add(YearPicker(dash.Year));
        page.Children.Add(Tiles(dash));
        if (dash.Progress is { } progress)
            page.Children.Add(Progress(progress, dash.Tasks.Count(t => t.Completed), dash.Tasks.Count));

        if (dash.IsEmpty)
            page.Children.Add(Empty(template));

        switch (template.Id)
        {
            case "my_life":
                TaskSection(page, spaces, config, "Wishes and plans", dash.Tasks.Where(t => !t.Completed), dash.Template.PressureFree);
                CategoryChart(page, dash, "By category");
                TaskSection(page, spaces, config, "Fulfilled wishes", dash.Tasks.Where(t => t.Completed).OrderByDescending(t => t.CompletedUtc).Take(10), true);
                Reflections(page, spaces, config, dash);
                break;
            case "goals":
                Goals(page, spaces, config, dash, "Goals");
                TaskSection(page, spaces, config, "Next actions", dash.Tasks.Where(t => !t.Completed), false);
                CategoryChart(page, dash, "Completion by category");
                Reflections(page, spaces, config, dash);
                break;
            case "home":
                TaskSection(page, spaces, config, "Coming up in the next 14 days", dash.Upcoming, false);
                Routines(page, spaces, config, dash);
                CategoryChart(page, dash, "Category completeness");
                TaskSection(page, spaces, config, "All open tasks", dash.Tasks.Where(t => !t.Completed && !dash.Upcoming.Contains(t)), false);
                break;
            case "health":
                page.Children.Add(Muted(PrivateNote, 0, 8));
                TaskSection(page, spaces, config, "Appointments and checks coming up", dash.Upcoming, false);
                Routines(page, spaces, config, dash);
                TaskSection(page, spaces, config, "Other open tasks", dash.Tasks.Where(t => !t.Completed && !dash.Upcoming.Contains(t)), false);
                break;
            case "family":
                TaskSection(page, spaces, config, "Coming up in the next 14 days", dash.Upcoming, false);
                Goals(page, spaces, config, dash, "Milestones");
                Routines(page, spaces, config, dash);
                CategoryChart(page, dash, "Shared task progress");
                TaskSection(page, spaces, config, "All open tasks", dash.Tasks.Where(t => !t.Completed && !dash.Upcoming.Contains(t)), false);
                break;
            case "my_year":
                MonthChart(page, dash);
                Goals(page, spaces, config, dash, $"Plans and wishes for {dash.Year}");
                CategoryChart(page, dash, "Completeness by life category");
                TaskSection(page, spaces, config, "Important dates coming up", dash.Upcoming, false);
                Reflections(page, spaces, config, dash);
                page.Children.Add(Dialogs.ButtonRow(Named(Dialogs.Button($"Carry unfinished plans into {dash.Year + 1}…", () => CarryOver(spaces, config, dash.Year)),
                    $"Review unfinished plans of {dash.Year} to carry into {dash.Year + 1}")));
                break;
            case "todelora":
                page.Children.Add(Muted("Only you can see this Space. " + PrivateNote, 0, 8));
                TaskSection(page, spaces, config, "Coming up in the next 14 days", dash.Upcoming, false);
                CategoryChart(page, dash, "By workstream");
                Goals(page, spaces, config, dash, "Goals and milestones");
                TaskSection(page, spaces, config, "All open tasks", dash.Tasks.Where(t => !t.Completed && !dash.Upcoming.Contains(t)), false);
                Reflections(page, spaces, config, dash);
                break;
        }

        page.Children.Add(Settings(spaces, config));
    }

    private const string PrivateNote = "Private: tasks here are not shown in notification previews, not counted in usage statistics and not used for suggestions.";

    /// <summary>
    /// A Private Space of a template this version does not know (BL-094): shown by its name with its tasks, read-only
    /// (no Space changes), and it can still be deleted. Its tasks are ordinary tasks and open as usual.
    /// </summary>
    private void ReadOnlySpace(StackPanel page, SpaceBoard spaces, SpaceConfig config)
    {
        page.Children.Add(Muted("Only you can see this Space. It comes from a newer version of Todelora, so it is read-only here; update the app to change it. " + PrivateNote, 0, 8));
        var tasks = spaces.TasksOf(config.Id);
        TaskSection(page, spaces, config, "Open tasks", tasks.Where(t => !t.Completed), false, readOnly: true);
        TaskSection(page, spaces, config, "Done", tasks.Where(t => t.Completed).OrderByDescending(t => t.CompletedUtc).Take(10), false, readOnly: true);
        if (tasks.Count == 0)
            page.Children.Add(Muted("No tasks on this PC yet.", 0, 8));
        var name = SpaceRules.DisplayName(config);
        page.Children.Add(Dialogs.ButtonRow(Named(Dialogs.Danger("Delete…", () => ConfirmDelete(spaces, config)), $"Delete the {name} Space")));
    }

    /// <summary>The first-open poster: one or two short lines, shown once per person (onboardingCompletedUtc).</summary>
    private UIElement Poster(SpaceBoard spaces, SpaceConfig config, SpaceTemplate template)
    {
        var body = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 520 };
        var icon = new HeyGendaIcon { Kind = TodoViewModel.SpaceIcon(template.Id), IconSize = 48, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 16) };
        icon.SetResourceReference(ForegroundProperty, AccentKey(template.Id));
        body.Children.Add(icon);
        var slogan = new TextBlock { Text = SpaceRules.Poster(template.Id), FontSize = 24, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };
        AutomationProperties.SetHeadingLevel(slogan, AutomationHeadingLevel.Level2);
        body.Children.Add(slogan);
        body.Children.Add(new TextBlock { Text = SpaceRules.Description(template.Id), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 12, 0, 20) }.Also(t => t.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush")));
        var start = Named(Dialogs.Primary("Get started", () => Run(() => spaces.CompleteOnboardingAsync(config.Id))), $"Get started with {SpaceRules.DisplayName(config)}");
        start.HorizontalAlignment = HorizontalAlignment.Center;
        body.Children.Add(start);
        var poster = new Border { Padding = new Thickness(24, 40, 24, 40), CornerRadius = (CornerRadius)FindResource("RadiusLg"), Child = body };
        poster.SetResourceReference(Border.BackgroundProperty, "ChromeBrush");
        AutomationProperties.SetName(poster, SpaceRules.DisplayName(config) + ": " + SpaceRules.Poster(template.Id));
        return poster;
    }

    private UIElement AddBar(SpaceBoard spaces, SpaceConfig config, SpaceTemplate template)
    {
        var name = SpaceRules.DisplayName(config);
        var field = new TextBox { MinWidth = 220, VerticalContentAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(field, $"New task in {name}");
        var categories = new ComboBox { MinWidth = 150, Margin = new Thickness(8, 0, 0, 0) };
        categories.Items.Add("No category");
        foreach (var key in template.Categories)
            categories.Items.Add(SpaceRules.CategoryName(key));
        categories.SelectedIndex = 0;
        AutomationProperties.SetName(categories, "Category");
        async Task AddAsync()
        {
            var title = field.Text.Trim();
            if (title.Length == 0)
                return;
            var key = categories.SelectedIndex > 0 ? template.Categories[categories.SelectedIndex - 1] : null;
            field.Text = "";
            await Run(() => spaces.AddNewTaskAsync(config.Id, title, key));
        }

        field.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) { e.Handled = true; _ = AddAsync(); } };
        var add = Named(Dialogs.Primary("Add", AddAsync), $"Add the task to {name}");
        add.Margin = new Thickness(8, 0, 0, 0);
        var existing = Named(Dialogs.Button("Add existing tasks…", () => PickExisting(spaces, config)), $"Add existing tasks to {name}");
        existing.Margin = new Thickness(8, 0, 0, 0);
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        foreach (var _ in Enumerable.Range(0, 3))
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var hint = new TextBlock { Text = $"Add a task to {name}", IsHitTestVisible = false, Margin = new Thickness(9, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        field.TextChanged += (_, _) => hint.Visibility = field.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        grid.Children.Add(field);
        grid.Children.Add(hint);
        Grid.SetColumn(categories, 1);
        Grid.SetColumn(add, 2);
        Grid.SetColumn(existing, 3);
        grid.Children.Add(categories);
        grid.Children.Add(add);
        grid.Children.Add(existing);
        return grid;
    }

    private UIElement YearPicker(int year)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        var back = new Button { Style = (Style)FindResource("IconButton"), Content = new HeyGendaIcon { Kind = "Back", IconSize = 16 } };
        AutomationProperties.SetName(back, $"Show {year - 1}");
        back.Click += (_, _) => { _year = year - 1; Render(); };
        var next = new Button { Style = (Style)FindResource("IconButton"), Content = new HeyGendaIcon { Kind = "Next", IconSize = 16 } };
        AutomationProperties.SetName(next, $"Show {year + 1}");
        next.Click += (_, _) => { _year = year + 1; Render(); };
        row.Children.Add(back);
        var label = new TextBlock { Text = year.ToString(CultureInfo.CurrentCulture), FontSize = 18, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0) };
        AutomationProperties.SetLiveSetting(label, AutomationLiveSetting.Polite);
        row.Children.Add(label);
        row.Children.Add(next);
        return row;
    }

    private static UIElement Tiles(SpaceDashboard dash)
    {
        var tiles = new WrapPanel { Margin = new Thickness(0, 0, 0, 4) };
        AutomationProperties.SetName(tiles, "Space counts");
        foreach (var metric in dash.Metrics)
        {
            var tile = new StackPanel();
            tile.Children.Add(new TextBlock { Text = metric.Value.ToString(CultureInfo.CurrentCulture), FontSize = 22, FontWeight = FontWeights.SemiBold });
            tile.Children.Add(Muted(metric.Label, 0, 0));
            var border = new Border { Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 0, 8, 8), Width = 130, Child = tile, Focusable = true };
            border.CornerRadius = (CornerRadius)Application.Current.FindResource("RadiusLg");
            border.SetResourceReference(Border.BackgroundProperty, "ChromeBrush");
            border.FocusVisualStyle = (Style)Application.Current.FindResource("FocusRing");
            AutomationProperties.SetName(border, $"{metric.Label}: {metric.Value}");
            tiles.Children.Add(border);
        }

        return tiles;
    }

    private static UIElement Progress(double share, int done, int total)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        panel.Children.Add(Muted($"{done} of {total} tasks done", 0, 4));
        var bar = new ProgressBar { Minimum = 0, Maximum = 1, Value = share, Height = 8, MaxWidth = 420, HorizontalAlignment = HorizontalAlignment.Left, Width = 420 };
        AutomationProperties.SetName(bar, $"Progress: {done} of {total} tasks done");
        panel.Children.Add(bar);
        return panel;
    }

    private static UIElement Empty(SpaceTemplate template)
    {
        var hint = template.Id switch
        {
            "my_life" => "Add a wish, an experience or some time just for you.",
            "goals" => "Add a goal, then the tasks that take you there.",
            "home" => "Add a chore, a repair or a bill. Repeating tasks can become routines.",
            "health" => "Add an appointment or a check-up you want to remember.",
            "family" => "Add something to do together, a birthday or the shopping.",
            "my_year" => "Add a plan or a wish for this year, or a memory of a month.",
            _ => "Add a task to begin.",
        };
        var panel = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 24, 0, 24), MaxWidth = 380 };
        panel.Children.Add(new TextBlock { Text = "Nothing here yet", FontSize = 16, FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Center });
        panel.Children.Add(Muted(hint, 6, 0).Also(t => t.TextAlignment = TextAlignment.Center));
        return panel;
    }

    // ------------------------------------------------------------------ sections

    private void TaskSection(StackPanel page, SpaceBoard spaces, SpaceConfig config, string title, IEnumerable<TodoTask> tasks, bool pressureFree, bool readOnly = false)
    {
        var list = tasks.DistinctBy(t => t.Id).ToList();
        if (list.Count == 0)
            return;
        page.Children.Add(Section(title));
        var rows = new StackPanel();
        AutomationProperties.SetName(rows, title);
        foreach (var task in list.Take(50))
            rows.Children.Add(TaskRow(spaces, config, task, pressureFree, readOnly));
        page.Children.Add(rows);
    }

    private UIElement TaskRow(SpaceBoard spaces, SpaceConfig config, TodoTask task, bool pressureFree, bool readOnly)
    {
        var today = _model!.Today;
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 2), MinHeight = 32 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var check = new CheckBox { IsChecked = task.Completed, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 6, 0), MinWidth = 24, MinHeight = 24 };
        AutomationProperties.SetName(check, (task.Completed ? "Reopen " : "Complete ") + task.Title);
        check.Click += (_, _) =>
        {
            _model.TrackTask(task.Id, task.Completed ? HeyGenda.Core.Telemetry.UsageEvent.TaskReopened : HeyGenda.Core.Telemetry.UsageEvent.TaskCompleted);
            _ = Run(() => spaces.Tasks.SetCompletedAsync([task.Id], !task.Completed));
        };
        grid.Children.Add(check);
        var open = new Button { Style = (Style)FindResource("QuietButton"), HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(4, 2, 4, 2) };
        var title = new TextBlock { Text = task.Title, TextTrimming = TextTrimming.CharacterEllipsis };
        if (task.Completed)
        {
            title.TextDecorations = TextDecorations.Strikethrough;
            title.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        }

        open.Content = title;
        AutomationProperties.SetName(open, "Open " + task.Title);
        open.Click += (_, _) => _model.ShowDetail(task.Id);
        Grid.SetColumn(open, 1);
        grid.Children.Add(open);
        if (task.DueDate is { } due)
        {
            // A pressure-free Space shows the date, never that it is late.
            var late = !pressureFree && task.IsOverdue(today);
            var when = Muted(TodoFormat.Date(due, today), 0, 0);
            when.Margin = new Thickness(8, 0, 8, 0);
            if (late)
                when.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
            Grid.SetColumn(when, 2);
            grid.Children.Add(when);
        }

        if (readOnly)
            return grid;
        var remove = new Button { Style = (Style)FindResource("IconButton"), Content = new HeyGendaIcon { Kind = "Close", IconSize = 14 }, ToolTip = "Remove from this Space (the task stays)" };
        AutomationProperties.SetName(remove, $"Remove {task.Title} from {SpaceRules.DisplayName(config)}");
        remove.Click += (_, _) => _ = Run(() => spaces.RemoveTasksAsync(config.Id, [task.Id]));
        Grid.SetColumn(remove, 3);
        grid.Children.Add(remove);
        return grid;
    }

    /// <summary>A horizontal bar chart of categories with the numbers written next to each bar (readable without color).</summary>
    private static void CategoryChart(StackPanel page, SpaceDashboard dash, string title)
    {
        if (dash.Categories.Count == 0)
            return;
        page.Children.Add(Section(title));
        var chart = new StackPanel { MaxWidth = 560, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(chart, title);
        foreach (var bar in dash.Categories)
            chart.Children.Add(BarRow(bar.Label, bar.Done, bar.Total, AccentKey(dash.Template.Id)));
        page.Children.Add(chart);
    }

    private static UIElement BarRow(string label, int done, int total, string accent)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 6), Focusable = true, FocusVisualStyle = (Style)Application.Current.FindResource("FocusRing") };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
        grid.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        var track = new Grid { Height = 10, VerticalAlignment = VerticalAlignment.Center };
        var share = total == 0 ? 0 : (double)done / total;
        track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(share, GridUnitType.Star) });
        track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - share, GridUnitType.Star) });
        var back = new Border { CornerRadius = new CornerRadius(5) };
        back.SetResourceReference(Border.BackgroundProperty, "HoverBrush");
        Grid.SetColumnSpan(back, 2);
        track.Children.Add(back);
        var fill = new Border { CornerRadius = new CornerRadius(5) };
        fill.SetResourceReference(Border.BackgroundProperty, accent);
        track.Children.Add(fill);
        Grid.SetColumn(track, 1);
        grid.Children.Add(track);
        var numbers = Muted($"{done} of {total}", 0, 0);
        numbers.Margin = new Thickness(10, 0, 0, 0);
        Grid.SetColumn(numbers, 2);
        grid.Children.Add(numbers);
        AutomationProperties.SetName(grid, $"{label}: {done} of {total} tasks done");
        return grid;
    }

    /// <summary>My Year: twelve columns, one per month, with the count above each column.</summary>
    private static void MonthChart(StackPanel page, SpaceDashboard dash)
    {
        page.Children.Add(Section($"{dash.Year} month by month"));
        var max = Math.Max(1, dash.Months.Max(m => m.Total));
        var row = new UniformGrid { Rows = 1, Columns = 12, Height = 120, MaxWidth = 640, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(row, "Plans and dated tasks per month");
        foreach (var month in dash.Months)
        {
            var column = new DockPanel { Margin = new Thickness(2, 0, 2, 0), Focusable = true, FocusVisualStyle = (Style)Application.Current.FindResource("FocusRing"), LastChildFill = false };
            var name = Muted(month.Label, 3, 0);
            name.HorizontalAlignment = HorizontalAlignment.Center;
            DockPanel.SetDock(name, Dock.Bottom);
            column.Children.Add(name);
            var bar = new Border { Height = 4 + 76.0 * month.Total / max, Width = 22, CornerRadius = new CornerRadius(3, 3, 0, 0), HorizontalAlignment = HorizontalAlignment.Center };
            bar.SetResourceReference(Border.BackgroundProperty, month.Total == 0 ? "HoverBrush" : AccentKey(dash.Template.Id));
            DockPanel.SetDock(bar, Dock.Bottom);
            column.Children.Add(bar);
            var count = Muted(month.Total.ToString(CultureInfo.CurrentCulture), 0, 2);
            count.HorizontalAlignment = HorizontalAlignment.Center;
            DockPanel.SetDock(count, Dock.Bottom);
            column.Children.Add(count);
            AutomationProperties.SetName(column, $"{month.Label}: {month.Total} planned, {month.Done} done");
            row.Children.Add(column);
        }

        page.Children.Add(row);
    }

    private void Goals(StackPanel page, SpaceBoard spaces, SpaceConfig config, SpaceDashboard dash, string title)
    {
        var template = dash.Template;
        var type = template.Allows(SpaceRules.Goal) ? SpaceRules.Goal : SpaceRules.Milestone;
        page.Children.Add(Section(title));
        foreach (var row in dash.Goals)
        {
            var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
            var line = new DockPanel();
            var achieved = new CheckBox { IsChecked = row.Achieved, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 6, 0), MinWidth = 24, MinHeight = 24 };
            AutomationProperties.SetName(achieved, (row.Achieved ? "Achieved: " : "Mark achieved: ") + row.Item.Title);
            achieved.Click += (_, _) => _ = Run(() => spaces.SetAchievedAsync(row.Item.Id, row.Item.AchievedUtc is null));
            line.Children.Add(achieved);
            var delete = new Button { Style = (Style)FindResource("IconButton"), Content = new HeyGendaIcon { Kind = "Delete", IconSize = 14 }, ToolTip = "Delete (linked tasks stay)" };
            AutomationProperties.SetName(delete, "Delete " + row.Item.Title);
            delete.Click += (_, _) => _ = Run(() => spaces.DeleteItemAsync(row.Item.Id));
            DockPanel.SetDock(delete, Dock.Right);
            line.Children.Add(delete);
            if (row.Total > 0)
            {
                var numbers = Muted($"{row.Done} of {row.Total} tasks", 0, 0);
                numbers.Margin = new Thickness(8, 0, 8, 0);
                DockPanel.SetDock(numbers, Dock.Right);
                line.Children.Add(numbers);
            }

            var period = row.Item.Period is { Month: { } m } p ? " · " + new DateOnly(p.Year, m, 1).ToString("MMMM", CultureInfo.CurrentCulture)
                : row.Item.Period is { Quarter: { } q } ? $" · Q{q}" : "";
            line.Children.Add(new TextBlock { Text = row.Item.Title + period, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
            panel.Children.Add(line);
            foreach (var milestone in row.Milestones)
                panel.Children.Add(Muted((milestone.AchievedUtc is null && !SpaceDashboard.DoneByTasks(spaces.LinkedTasks(milestone), milestone) ? "○ " : "● ") + milestone.Title, 0, 0)
                    .Also(t => t.Margin = new Thickness(34, 2, 0, 0)));
            page.Children.Add(panel);
        }

        var label = SpaceRules.ItemTypeName(type).ToLowerInvariant();
        page.Children.Add(Dialogs.ButtonRow(Named(Dialogs.Button($"Add a {label}…", () => AddGoal(spaces, config, type, dash.Year)), $"Add a {label} to {SpaceRules.DisplayName(config)}")));
    }

    private void Routines(StackPanel page, SpaceBoard spaces, SpaceConfig config, SpaceDashboard dash)
    {
        if (!dash.Template.Allows(SpaceRules.Routine))
            return;
        var repeating = dash.Tasks.Where(t => t.Recurrence is not null && dash.Routines.All(r => r.Task.Id != t.Id)).ToList();
        if (dash.Routines.Count == 0 && repeating.Count == 0)
            return;
        page.Children.Add(Section("Routines"));
        foreach (var (item, task) in dash.Routines)
        {
            var line = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            var remove = new Button { Style = (Style)FindResource("IconButton"), Content = new HeyGendaIcon { Kind = "Close", IconSize = 14 }, ToolTip = "Stop treating it as a routine (the task stays)" };
            AutomationProperties.SetName(remove, $"Stop the routine {item.Title}");
            remove.Click += (_, _) => _ = Run(() => spaces.DeleteItemAsync(item.Id));
            DockPanel.SetDock(remove, Dock.Right);
            line.Children.Add(remove);
            var next = task.DueDate is { } due ? "next " + TodoFormat.Date(due, _model!.Today) : "no date";
            var icon = new HeyGendaIcon { Kind = "Recurrence", IconSize = 14, Margin = new Thickness(4, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            icon.SetResourceReference(ForegroundProperty, "MutedBrush");
            line.Children.Add(icon);
            line.Children.Add(new TextBlock { Text = $"{item.Title} · {next}", VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
            page.Children.Add(line);
        }

        if (repeating.Count > 0)
        {
            var choose = new ComboBox { MinWidth = 220, ItemsSource = repeating.Select(t => t.Title).ToList(), SelectedIndex = 0 };
            AutomationProperties.SetName(choose, "Repeating task to mark as a routine");
            var mark = Named(Dialogs.Button("Mark as routine", () => Run(() =>
            {
                var task = repeating[Math.Max(0, choose.SelectedIndex)];
                return spaces.AddItemAsync(config.Id, SpaceRules.Routine, i => { i.Title = task.Title; i.TaskIds = [task.Id]; });
            })), "Mark the chosen repeating task as a routine");
            mark.Margin = new Thickness(8, 0, 0, 0);
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 4) };
            row.Children.Add(choose);
            row.Children.Add(mark);
            page.Children.Add(row);
        }
    }

    private void Reflections(StackPanel page, SpaceBoard spaces, SpaceConfig config, SpaceDashboard dash)
    {
        if (!dash.Template.Allows(SpaceRules.Reflection))
            return;
        page.Children.Add(Section(dash.Template.Id == "my_year" ? "Memories and reflections" : "Reflections"));
        foreach (var item in dash.Reflections.Take(12))
        {
            var line = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var delete = new Button { Style = (Style)FindResource("IconButton"), Content = new HeyGendaIcon { Kind = "Delete", IconSize = 14 } };
            AutomationProperties.SetName(delete, "Delete this reflection");
            delete.Click += (_, _) => _ = Run(() => spaces.DeleteItemAsync(item.Id));
            DockPanel.SetDock(delete, Dock.Right);
            line.Children.Add(delete);
            var when = item.Period is { Month: { } m } p ? new DateOnly(p.Year, m, 1).ToString("MMMM yyyy", CultureInfo.CurrentCulture) + ": " : "";
            line.Children.Add(new TextBlock { Text = when + (string.IsNullOrWhiteSpace(item.Title) ? item.Body : item.Title + " — " + item.Body), TextWrapping = TextWrapping.Wrap });
            page.Children.Add(line);
        }

        page.Children.Add(Dialogs.ButtonRow(Named(Dialogs.Button("Write a reflection…", () => AddReflection(spaces, config, dash.Year)), "Write a reflection")));
    }

    private UIElement Settings(SpaceBoard spaces, SpaceConfig config)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        panel.Children.Add(Section("This Space"));
        var progress = Dialogs.Check("Show progress (done out of all tasks)", config.ShowProgress);
        progress.Click += (_, _) => _ = Run(() => spaces.SetShowProgressAsync(config.Id, progress.IsChecked == true));
        panel.Children.Add(progress);
        var pinned = Dialogs.Check("Show in the navigation", config.Pinned);
        pinned.Click += (_, _) => _ = Run(() => spaces.SetPinnedAsync(config.Id, pinned.IsChecked == true));
        panel.Children.Add(pinned);
        var name = SpaceRules.DisplayName(config);
        var rename = Named(Dialogs.Button("Rename…", () =>
        {
            if (TodoDialogs.Prompt(Window.GetWindow(this)!, "Rename Space", "Name", name) is { } text)
                _ = Run(() => spaces.RenameAsync(config.Id, text == SpaceRules.TemplateName(config.Template) && !SpaceRules.IsPrivate(config) ? null : text));
        }), $"Rename {name}");
        var pinnedSpaces = spaces.Pinned;
        var index = pinnedSpaces.ToList().FindIndex(c => c.Id == config.Id);
        var order = new List<Button>();
        if (index > 0)
            order.Add(Named(Dialogs.Button("Move up", () => Run(() => spaces.MoveAsync(config.Id, -1))), $"Move {name} up in the navigation"));
        if (index >= 0 && index < pinnedSpaces.Count - 1)
            order.Add(Named(Dialogs.Button("Move down", () => Run(() => spaces.MoveAsync(config.Id, 1))), $"Move {name} down in the navigation"));
        if (SpaceRules.IsPrivate(config))
        {
            // A Private Space is the owner's to rename, archive, export and delete; it is never turned on again from the catalogue.
            panel.Children.Add(Dialogs.ButtonRow([rename, .. order,
                Named(Dialogs.Button("Archive", () => Run(() => spaces.DisableAsync(config.Id))), $"Archive {name}"),
                Named(Dialogs.Button("Export…", () => TodoDataActions.ExportSpace(Window.GetWindow(this)!, _model!, config)), $"Export the tasks of {name}"),
                Named(Dialogs.Danger("Delete…", () => ConfirmDelete(spaces, config)), $"Delete the {name} Space")]));
            panel.Children.Add(Muted("Archiving hides it and keeps everything; restore it from Spaces. Deleting is final. Its tasks always stay in their lists.", 4, 0));
            return panel;
        }

        panel.Children.Add(Dialogs.ButtonRow([rename, .. order,
            Named(Dialogs.Button("Turn off", () => Run(() => spaces.DisableAsync(config.Id))), $"Turn off {name}")]));
        panel.Children.Add(Muted("Turning a Space off hides it and keeps everything. Its tasks always stay in their lists.", 4, 0));
        return panel;
    }

    // ------------------------------------------------------------------ dialogs

    private void PickExisting(SpaceBoard spaces, SpaceConfig config)
    {
        var owner = Window.GetWindow(this)!;
        var name = SpaceRules.DisplayName(config);
        var window = Dialogs.Create($"Add tasks to {name}", owner, 460, 560);
        var panel = Dialogs.Panel(window);
        panel.Children.Add(Dialogs.Title($"Add tasks to {name}"));
        panel.Children.Add(Dialogs.Note("The tasks stay where they are and are not copied."));
        var boxes = new List<(CheckBox Box, string Id)>();
        foreach (var task in spaces.Tasks.Tasks.Where(t => !t.Completed && !spaces.Contains(config.Id, t.Id)).OrderBy(t => t.Title, StringComparer.CurrentCultureIgnoreCase).Take(300))
        {
            var box = Dialogs.Check(task.Title, false);
            boxes.Add((box, task.Id));
            panel.Children.Add(box);
        }

        if (boxes.Count == 0)
            panel.Children.Add(Dialogs.Note("Every open task is in this Space already."));
        var actions = Dialogs.Footer(window);
        actions.Children.Add(Dialogs.Cancel(window));
        actions.Children.Add(Dialogs.Primary("Add", () => { window.DialogResult = true; }));
        if (window.ShowDialog() == true)
            _ = Run(() => spaces.AddTasksAsync(config.Id, boxes.Where(b => b.Box.IsChecked == true).Select(b => b.Id).ToList()));
    }

    private void AddGoal(SpaceBoard spaces, SpaceConfig config, string itemType, int year)
    {
        var owner = Window.GetWindow(this)!;
        var label = SpaceRules.ItemTypeName(itemType);
        var window = Dialogs.Create($"New {label.ToLowerInvariant()}", owner, 460, 520, sizeToContent: true);
        var panel = Dialogs.Panel(window);
        panel.Children.Add(Dialogs.Title($"New {label.ToLowerInvariant()}"));
        var title = Dialogs.Field("");
        panel.Children.Add(Dialogs.Labeled("Title", title));
        ComboBox? month = null;
        if (config.Template == "my_year")
        {
            month = new ComboBox { ItemsSource = new[] { "Whole year" }.Concat(Enumerable.Range(1, 12).Select(m => new DateOnly(year, m, 1).ToString("MMMM", CultureInfo.CurrentCulture))).ToList(), SelectedIndex = 0 };
            panel.Children.Add(Dialogs.Labeled($"When in {year}", month));
        }

        var tasks = spaces.TasksOf(config.Id).Where(t => !t.Completed).ToList();
        var boxes = new List<(CheckBox Box, string Id)>();
        if (tasks.Count > 0)
        {
            panel.Children.Add(Dialogs.Subtitle("Tasks that take you there (optional)"));
            foreach (var task in tasks.Take(50))
            {
                var box = Dialogs.Check(task.Title, false);
                boxes.Add((box, task.Id));
                panel.Children.Add(box);
            }
        }

        var actions = Dialogs.Footer(window);
        actions.Children.Add(Dialogs.Cancel(window));
        actions.Children.Add(Dialogs.Primary("Add", () => { if (title.Text.Trim().Length > 0) window.DialogResult = true; }));
        window.Loaded += (_, _) => title.Focus();
        if (window.ShowDialog() != true)
            return;
        var chosen = boxes.Where(b => b.Box.IsChecked == true).Select(b => b.Id).ToList();
        var monthIndex = month?.SelectedIndex ?? 0;
        _ = Run(() => spaces.AddItemAsync(config.Id, itemType, i =>
        {
            i.Title = title.Text;
            i.TaskIds = chosen;
            if (config.Template == "my_year")
                i.Period = new SpacePeriod { Year = year, Month = monthIndex > 0 ? monthIndex : null };
        }));
    }

    private void AddReflection(SpaceBoard spaces, SpaceConfig config, int year)
    {
        var owner = Window.GetWindow(this)!;
        var window = Dialogs.Create("New reflection", owner, 480, 460, sizeToContent: true);
        var panel = Dialogs.Panel(window);
        panel.Children.Add(Dialogs.Title("New reflection"));
        panel.Children.Add(Dialogs.Note("Kept for you. Todelora never scores or analyzes what you write."));
        var body = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 120, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        panel.Children.Add(Dialogs.Labeled("Reflection", body));
        var actions = Dialogs.Footer(window);
        actions.Children.Add(Dialogs.Cancel(window));
        actions.Children.Add(Dialogs.Primary("Save", () => { if (body.Text.Trim().Length > 0) window.DialogResult = true; }));
        window.Loaded += (_, _) => body.Focus();
        if (window.ShowDialog() != true)
            return;
        var today = _model!.Today;
        _ = Run(() => spaces.AddItemAsync(config.Id, SpaceRules.Reflection, i =>
        {
            i.Body = body.Text.Trim();
            i.Period = new SpacePeriod { Year = config.Template == "my_year" ? year : today.Year, Month = config.Template == "my_year" && year != today.Year ? null : today.Month };
        }));
    }

    /// <summary>My Year carry-over: a preview of unfinished plans; only the ones the person ticks are carried.</summary>
    private void CarryOver(SpaceBoard spaces, SpaceConfig config, int year)
    {
        var owner = Window.GetWindow(this)!;
        var candidates = spaces.CarryOverCandidates(config.Id, year);
        if (candidates.Count == 0)
        {
            Dialogs.Alert(owner, $"Nothing to carry over: every plan of {year} is done or carried already.", "My Year");
            return;
        }

        var window = Dialogs.Create($"Carry into {year + 1}", owner, 480, 520);
        var panel = Dialogs.Panel(window);
        panel.Children.Add(Dialogs.Title($"Carry unfinished plans into {year + 1}"));
        panel.Children.Add(Dialogs.Note($"Each plan you choose is added to {year + 1} with its open tasks. The {year} plans stay as they are, as history. No task is created or moved."));
        var boxes = candidates.Select(c => (Box: Dialogs.Check(c.Title, false), c.Id)).ToList();
        foreach (var (box, _) in boxes)
            panel.Children.Add(box);
        var actions = Dialogs.Footer(window);
        actions.Children.Add(Dialogs.Cancel(window));
        actions.Children.Add(Dialogs.Primary("Carry over", () => window.DialogResult = true));
        if (window.ShowDialog() != true)
            return;
        var approved = boxes.Where(b => b.Box.IsChecked == true).Select(b => b.Id).ToList();
        if (approved.Count > 0)
            _ = Run(() => spaces.CarryOverAsync(config.Id, approved));
    }

    // ------------------------------------------------------------------ helpers

    private async Task Run(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex) when (ex is SpaceException or HeyGenda.Core.Tags.TagException or TodoStorageException or Microsoft.Data.Sqlite.SqliteException)
        {
            Dialogs.Alert(Window.GetWindow(this), ex.Message, "Spaces");
        }
    }

    /// <summary>The theme brush that marks a Space (an icon, a card's border, chart bars). Never the only carrier of meaning.</summary>
    private static string AccentKey(string template) => template switch
    {
        "my_life" => "AccentWarmBrush",
        "health" => "SuccessBrush",
        "family" => "StarBrush",
        "home" => "BrandBrush",
        _ => "BlueBrush",
    };

    private static TextBlock Section(string text)
    {
        var block = new TextBlock { Text = text, FontSize = 13, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 16, 0, 6) };
        AutomationProperties.SetHeadingLevel(block, AutomationHeadingLevel.Level3);
        return block;
    }

    private static TextBlock Muted(string text, double top, double bottom)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, top, 0, bottom), VerticalAlignment = VerticalAlignment.Center };
        block.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        return block;
    }

    private static Button Named(Button button, string name)
    {
        AutomationProperties.SetName(button, name);
        return button;
    }

    private static Button Spaced(Button button)
    {
        button.Margin = new Thickness(8, 0, 0, 0);
        return button;
    }
}

internal static class SpacesUiExtensions
{
    public static T Also<T>(this T value, Action<T> action)
    {
        action(value);
        return value;
    }
}
