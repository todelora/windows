using HeyGenda.Core.Tasks;

namespace HeyGenda.Core.Spaces;

/// <summary>One count on a Space dashboard. Value is what is shown; the label says what it counts.</summary>
public sealed record SpaceMetric(string Label, int Value);

/// <summary>One bar of a dashboard chart (a category or a month): done and total tasks, each task counted once.</summary>
public sealed record SpaceBar(string Key, string Label, int Done, int Total)
{
    public double Share => Total == 0 ? 0 : (double)Done / Total;
}

/// <summary>A goal or milestone with its progress from the linked tasks that exist on this PC.</summary>
public sealed record SpaceGoalRow(SpaceItem Item, int Done, int Total, bool Achieved, IReadOnlyList<SpaceItem> Milestones);

/// <summary>
/// What a Space dashboard shows, computed from the canonical tasks only (each task id once, however many tags or items
/// name it). There are no scores, streaks or advice: counts of the person's own tasks, progress only when the Space
/// shows progress, and no overdue count in a pressure-free Space (My Life).
/// </summary>
public sealed class SpaceDashboard
{
    public required SpaceConfig Config { get; init; }
    public required SpaceTemplate Template { get; init; }
    public required IReadOnlyList<TodoTask> Tasks { get; init; }
    public required IReadOnlyList<SpaceMetric> Metrics { get; init; }
    /// <summary>Done out of all tasks, when the Space shows progress; null otherwise.</summary>
    public double? Progress { get; init; }
    public required IReadOnlyList<SpaceBar> Categories { get; init; }
    /// <summary>My Year: the twelve months of the selected year (tasks by due date, plans by period).</summary>
    public required IReadOnlyList<SpaceBar> Months { get; init; }
    public required IReadOnlyList<TodoTask> Upcoming { get; init; }
    public required IReadOnlyList<SpaceGoalRow> Goals { get; init; }
    public required IReadOnlyList<SpaceItem> Reflections { get; init; }
    public required IReadOnlyList<(SpaceItem Item, TodoTask Task)> Routines { get; init; }
    public int Year { get; init; }

    public bool IsEmpty => Tasks.Count == 0 && Goals.Count == 0 && Reflections.Count == 0 && Routines.Count == 0;

    /// <summary>A goal or milestone with linked tasks counts as done when every linked task that exists here is done.</summary>
    public static bool DoneByTasks(IReadOnlyList<TodoTask> linked, SpaceItem item) => linked.Count > 0 && linked.All(t => t.Completed);

    public static SpaceDashboard Compute(SpaceBoard board, SpaceConfig config, DateOnly today, int? year = null)
    {
        var template = SpaceBoard.TemplateOf(config) ?? throw new SpaceException("This Space comes from a newer version of Todelora.");
        var tasks = board.TasksOf(config.Id).DistinctBy(t => t.Id).ToList();
        var selectedYear = year ?? today.Year;
        var open = tasks.Count(t => !t.Completed);
        var done = tasks.Count - open;
        var soon = today.AddDays(14);
        var upcoming = tasks.Where(t => !t.Completed && t.DueDate is { } d && d >= today && d <= soon).OrderBy(t => t.DueDate).ThenBy(t => t.DueTime).ToList();

        var metrics = new List<SpaceMetric> { new("Open", open), new("Done", done) };
        if (upcoming.Count > 0 || template.Id is "home" or "health" or "family")
            metrics.Add(new SpaceMetric("Next 14 days", upcoming.Count));
        // A pressure-free Space never counts what is late.
        if (!template.PressureFree)
            metrics.Add(new SpaceMetric("Overdue", tasks.Count(t => t.IsOverdue(today))));

        var categories = config.Categories.Select(c =>
        {
            var inCategory = tasks.Where(t => board.Tags.FindLink(Tags.TagRules.LinkId(c.TagId, Tags.TagRules.Task, t.Id))?.Live == true).ToList();
            return new SpaceBar(c.Key, SpaceRules.CategoryName(c.Key), inCategory.Count(t => t.Completed), inCategory.Count);
        }).Where(b => b.Total > 0).ToList();

        var items = board.ItemsOf(config.Id);
        var goals = items.Where(i => i.ItemType == SpaceRules.Goal || (i.ItemType == SpaceRules.Milestone && i.ParentId is null))
            .Where(i => template.Id != "my_year" || i.Period is null || i.Period.Year == selectedYear)
            .Select(i =>
            {
                var milestones = items.Where(m => m.ItemType == SpaceRules.Milestone && m.ParentId == i.Id).ToList();
                // Linked tasks of the goal and its milestones, each once.
                var linked = board.LinkedTasks(i).Concat(milestones.SelectMany(board.LinkedTasks)).DistinctBy(t => t.Id).ToList();
                var achieved = i.AchievedUtc is not null || DoneByTasks(board.LinkedTasks(i), i);
                return new SpaceGoalRow(i, linked.Count(t => t.Completed), linked.Count, achieved, milestones);
            }).ToList();

        var months = new List<SpaceBar>();
        if (template.Id == "my_year")
        {
            for (var m = 1; m <= 12; m++)
            {
                var inMonth = tasks.Where(t => t.DueDate is { } d && d.Year == selectedYear && d.Month == m).ToList();
                var plans = items.Count(i => i.ItemType != SpaceRules.Reflection && i.Period is { } p && p.Year == selectedYear && p.Month == m);
                months.Add(new SpaceBar(m.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    new DateOnly(selectedYear, m, 1).ToString("MMM", System.Globalization.CultureInfo.CurrentCulture),
                    inMonth.Count(t => t.Completed), inMonth.Count + plans));
            }
        }

        var reflections = items.Where(i => i.ItemType == SpaceRules.Reflection && (template.Id != "my_year" || i.Period is null || i.Period.Year == selectedYear))
            .OrderByDescending(i => i.CreatedUtc, StringComparer.Ordinal).ToList();
        var routines = items.Where(i => i.ItemType == SpaceRules.Routine)
            .Select(i => (Item: i, Task: board.LinkedTasks(i).FirstOrDefault()))
            .Where(r => r.Task is not null).Select(r => (r.Item, r.Task!)).ToList();

        return new SpaceDashboard
        {
            Config = config,
            Template = template,
            Tasks = tasks,
            Metrics = metrics,
            Progress = config.ShowProgress && tasks.Count > 0 ? (double)done / tasks.Count : null,
            Categories = categories,
            Months = months,
            Upcoming = upcoming,
            Goals = goals,
            Reflections = reflections,
            Routines = routines,
            Year = selectedYear,
        };
    }
}
