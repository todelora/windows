using System.Globalization;
using HeyGenda.Core.Cloud;
using HeyGenda.Core.Ports;
using HeyGenda.Core.Tags;
using HeyGenda.Core.Tasks;

namespace HeyGenda.Core.Spaces;

/// <summary>
/// The Todelora Spaces on this PC (BL-091, backend ADR 0010): the only writer of Space configurations and items, like
/// TaskBoard for tasks and TagBoard for tags. Membership is a tag link from a canonical task to the Space's tag, so a
/// task is never copied: it stays in its list, My Day and Planned, and is counted once in any number of Spaces. Works
/// offline and without an account; nothing here creates, completes or reschedules a task on its own. Use from the UI thread.
/// </summary>
public sealed class SpaceBoard
{
    private readonly ISpaceStore _store;
    private readonly TagBoard _tags;
    private readonly TaskBoard _tasks;
    private readonly IClock _clock;
    private readonly Dictionary<string, SpaceConfig> _configs = [];
    private readonly Dictionary<string, SpaceItem> _items = [];

    public SpaceBoard(ISpaceStore store, TagBoard tags, TaskBoard tasks, IClock clock)
    {
        _store = store;
        _tags = tags;
        _tasks = tasks;
        _clock = clock;
        // A tag a live Space uses cannot be deleted (the cloud answers TAG_IN_USE): say so before deleting anything.
        tags.InUse = TagUse;
    }

    public event Action? Changed;

    public TagBoard Tags => _tags;
    public TaskBoard Tasks => _tasks;

    private Task? _loading;

    /// <summary>Loads once (the To-do view and Cloud Sync both ask; whichever comes first loads).</summary>
    public Task EnsureLoadedAsync() => _loading ??= LoadAsync();

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = await _store.LoadSpacesAsync(cancellationToken).ConfigureAwait(true);
        _configs.Clear();
        _items.Clear();
        foreach (var c in snapshot.Configs)
            _configs[c.Id] = c;
        foreach (var i in snapshot.Items)
            _items[i.Id] = i;
        Changed?.Invoke();
    }

    // ------------------------------------------------------------------ reading

    /// <summary>Every configuration on this PC (archived ones and those of templates this version does not know included).</summary>
    public IReadOnlyCollection<SpaceConfig> Configs => _configs.Values;

    public IReadOnlyCollection<SpaceItem> AllItems => _items.Values;

    public SpaceConfig? Find(string id) => _configs.GetValueOrDefault(id);

    public SpaceItem? FindItem(string id) => _items.GetValueOrDefault(id);

    public SpaceConfig? ForTemplate(string template) => _configs.GetValueOrDefault(SpaceRules.ConfigId(template));

    /// <summary>
    /// The Spaces in the main navigation, next to My Day: active and pinned, by position. A Private Space of a template
    /// this version does not know is listed too (shown read-only by its name, BL-094).
    /// </summary>
    public IReadOnlyList<SpaceConfig> Pinned => _configs.Values.Where(c => c.IsActive && c.Pinned && Readable(c))
        .OrderBy(c => c.Position).ThenBy(c => c.Id, StringComparer.Ordinal).ToList();

    /// <summary>Enabled Spaces (active), pinned first, by position.</summary>
    public IReadOnlyList<SpaceConfig> Active => _configs.Values.Where(c => c.IsActive && Readable(c))
        .OrderByDescending(c => c.Pinned).ThenBy(c => c.Position).ThenBy(c => c.Id, StringComparer.Ordinal).ToList();

    /// <summary>The person's Private Spaces (BL-094), archived ones included, by position. Never created on this PC.</summary>
    public IReadOnlyList<SpaceConfig> PrivateSpaces => _configs.Values.Where(SpaceRules.IsPrivate)
        .OrderByDescending(c => c.IsActive).ThenBy(c => c.Position).ThenBy(c => c.CreatedUtc, StringComparer.Ordinal).ThenBy(c => c.Id, StringComparer.Ordinal).ToList();

    private static bool Readable(SpaceConfig config) => SpaceRules.IsKnown(config) || SpaceRules.IsPrivate(config);

    public static SpaceTemplate? TemplateOf(SpaceConfig config) => SpaceRules.TemplateFor(config);

    /// <summary>
    /// The canonical tasks in a Space: those with a live link to its tag that exist on this PC, each once. A task removed
    /// from the Space, deleted, or not here (yet) is not listed.
    /// </summary>
    public IReadOnlyList<TodoTask> TasksOf(string spaceId)
    {
        if (Find(spaceId) is not { } config)
            return [];
        return _tags.ItemsWith(TagRules.Task, [config.TagId]).Select(_tasks.FindTask).OfType<TodoTask>()
            .OrderBy(t => t.Completed).ThenBy(t => t.DueDate ?? DateOnly.MaxValue).ThenBy(t => t.Position).ToList();
    }

    public bool Contains(string spaceId, string taskId) =>
        Find(spaceId) is { } config && _tags.FindLink(TagRules.LinkId(config.TagId, TagRules.Task, taskId))?.Live == true;

    /// <summary>The active Spaces a task is in.</summary>
    public IReadOnlyList<SpaceConfig> SpacesOf(string taskId) =>
        Active.Where(c => _tags.FindLink(TagRules.LinkId(c.TagId, TagRules.Task, taskId))?.Live == true).ToList();

    /// <summary>
    /// Whether the task is in a sensitive Space (Health or a Private Space, as its own tag or a category's): it stays out
    /// of analytics, notification previews and suggestions. Archived Spaces count too (archiving hides a Space, it does
    /// not make its content less private).
    /// </summary>
    public bool IsSensitive(string taskId) =>
        _configs.Values.Any(c => SpaceRules.IsSensitive(c) && SpaceTags(c).Any(tag => _tags.FindLink(TagRules.LinkId(tag, TagRules.Task, taskId))?.Live == true));

    private static IEnumerable<string> SpaceTags(SpaceConfig config) => config.Categories.Select(c => c.TagId).Prepend(config.TagId);

    /// <summary>The items of a Space, of one type or all.</summary>
    public IReadOnlyList<SpaceItem> ItemsOf(string spaceId, string? itemType = null) =>
        _items.Values.Where(i => i.SpaceId == spaceId && (itemType is null || i.ItemType == itemType))
            .OrderBy(i => i.Period?.Year ?? 0).ThenBy(i => i.Period?.Month ?? i.Period?.Quarter * 3 ?? 0).ThenBy(i => i.CreatedUtc, StringComparer.Ordinal).ToList();

    /// <summary>The linked tasks of an item that exist on this PC (ids of tasks deleted since are skipped).</summary>
    public IReadOnlyList<TodoTask> LinkedTasks(SpaceItem item) => item.TaskIds.Distinct().Select(_tasks.FindTask).OfType<TodoTask>().ToList();

    /// <summary>The Space that maps the tag (as its own tag or a category), if a live one does.</summary>
    public string? TagUse(string tagId)
    {
        var config = _configs.Values.FirstOrDefault(c => c.TagId == tagId || c.Categories.Any(k => k.TagId == tagId));
        return config is null ? null
            : $"The tag is used by the {SpaceRules.DisplayName(config)} Space. Delete or change the Space first; renaming the tag is fine.";
    }

    // ------------------------------------------------------------------ enable, disable, delete

    /// <summary>
    /// Enables a predefined Space: picks the tag (the one given, else an existing tag of the Space's name that no other
    /// Space uses, else a new one) and creates the configuration sp_&lt;template&gt;. The tag and the configuration are
    /// queued together, so they reach the cloud in one push. A Space that was archived or deleted is enabled again.
    /// Enabling creates no task.
    /// </summary>
    public async Task<SpaceConfig> EnableAsync(string template, string? tagId = null)
    {
        // Only the free catalogue can be turned on; a Private Space exists only through a claimed assignment (BL-094).
        if (SpaceRules.Template(template) is null)
            throw new SpaceException("This Space is not available.");
        var id = SpaceRules.ConfigId(template);
        if (_configs.GetValueOrDefault(id) is { } existing)
        {
            if (existing.IsActive && existing.Pinned)
                return existing;
            return await SaveConfigAsync(existing, c => { c.State = SpaceRules.Active; c.Pinned = true; c.Position = NextPosition(); }).ConfigureAwait(true);
        }

        if (_configs.Count >= SpaceRules.MaxConfigs)
            throw new SpaceException($"You can have at most {SpaceRules.MaxConfigs} Spaces.");
        var tag = tagId is not null ? _tags.Find(tagId) ?? throw new SpaceException("That tag was deleted.") : await TagForAsync(SpaceRules.TemplateName(template)).ConfigureAwait(true);
        if (MapsSpace(tag.Id) is { } other)
            throw new SpaceException($"The tag “{tag.Name}” already belongs to the {SpaceRules.DisplayName(other)} Space.");
        var now = Stamp();
        var config = new SpaceConfig
        {
            Id = id, Template = template, Kind = "free", TagId = tag.Id, State = SpaceRules.Active, Pinned = true, Position = NextPosition(),
            CreatedUtc = now, ModifiedUtc = now,
        };
        var changes = new SpaceChangeSet();
        changes.UpsertConfigs.Add(config);
        await _store.ApplySpacesAsync(changes, CancellationToken.None).ConfigureAwait(true);
        _configs[id] = config;
        Changed?.Invoke();
        return config;
    }

    private async Task<Tag> TagForAsync(string name)
    {
        // An existing tag of that name is picked (its tasks are in the Space at once), unless it already maps a Space.
        if (_tags.FindByName(name) is not { } named)
            return await _tags.CreateAsync(name).ConfigureAwait(true);
        if (MapsSpace(named.Id) is null)
            return named;
        for (var n = 2; ; n++)
        {
            if (_tags.FindByName($"{name} {n}") is null)
                return await _tags.CreateAsync($"{name} {n}").ConfigureAwait(true);
        }
    }

    private SpaceConfig? MapsSpace(string tagId) => _configs.Values.FirstOrDefault(c => c.TagId == tagId);

    /// <summary>Disables a Space: archived and out of the navigation. Nothing is deleted; enabling it again shows everything.</summary>
    public Task<SpaceConfig> DisableAsync(string id) =>
        SaveConfigAsync(Require(id), c => { c.State = SpaceRules.Archived; c.Pinned = false; });

    /// <summary>
    /// Deletes a Space and its items. Its tag, tag links and tasks stay: the tasks remain in their lists, My Day and
    /// Planned. Only the configuration's deletion is sent; the cloud deletes its items with it.
    /// </summary>
    public async Task DeleteAsync(string id)
    {
        if (!_configs.ContainsKey(id))
            return;
        var changes = new SpaceChangeSet();
        changes.DeleteConfigs.Add(id);
        changes.DropItems.AddRange(_items.Values.Where(i => i.SpaceId == id).Select(i => i.Id));
        await _store.ApplySpacesAsync(changes, CancellationToken.None).ConfigureAwait(true);
        _configs.Remove(id);
        foreach (var item in changes.DropItems)
            _items.Remove(item);
        Changed?.Invoke();
    }

    /// <summary>
    /// Restores an archived Space: active again and back in the navigation. The way back for a Private Space, which is
    /// never "enabled" (that would be a create).
    /// </summary>
    public Task<SpaceConfig> RestoreAsync(string id) =>
        SaveConfigAsync(Require(id), c => { c.State = SpaceRules.Active; c.Pinned = true; c.Position = NextPosition(); });

    /// <summary>
    /// The Space's tasks as a to-do export (the format of TodoTransfer, so it can be imported again): its tasks, each once,
    /// with their lists, the lists' groups and their completion history. Space items are not part of it.
    /// </summary>
    public TodoData ExportData(string spaceId)
    {
        var all = _tasks.Snapshot();
        var ids = TasksOf(spaceId).Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        var tasks = all.Tasks.Where(t => ids.Contains(t.Id)).ToList();
        var listIds = tasks.Select(t => t.ListId).ToHashSet(StringComparer.Ordinal);
        var lists = all.Lists.Where(l => listIds.Contains(l.Id)).ToList();
        var groupIds = lists.Select(l => l.GroupId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        return new TodoData
        {
            Groups = all.Groups.Where(g => groupIds.Contains(g.Id)).ToList(),
            Lists = lists,
            Tasks = tasks,
            History = all.History.Where(h => ids.Contains(h.TaskId)).ToList(),
        };
    }

    public Task<SpaceConfig> SetPinnedAsync(string id, bool pinned) =>
        SaveConfigAsync(Require(id), c => { c.Pinned = pinned; if (pinned) c.Position = NextPosition(); });

    public Task<SpaceConfig> SetShowProgressAsync(string id, bool show) => SaveConfigAsync(Require(id), c => c.ShowProgress = show);

    public Task<SpaceConfig> RenameAsync(string id, string? name)
    {
        var clean = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        if (clean is { Length: > 64 })
            throw new SpaceException("Space names can be at most 64 characters.");
        return SaveConfigAsync(Require(id), c => c.Name = clean);
    }

    /// <summary>Moves a pinned Space up (-1) or down (+1) in the navigation.</summary>
    public async Task MoveAsync(string id, int delta)
    {
        var pinned = Pinned.ToList();
        var index = pinned.FindIndex(c => c.Id == id);
        var target = index + delta;
        if (index < 0 || target < 0 || target >= pinned.Count)
            return;
        (pinned[index], pinned[target]) = (pinned[target], pinned[index]);
        var changes = new SpaceChangeSet();
        for (var i = 0; i < pinned.Count; i++)
        {
            if (pinned[i].Position.Equals(i))
                continue;
            var next = pinned[i].Clone();
            next.Position = i;
            next.ModifiedUtc = Stamp();
            changes.UpsertConfigs.Add(next);
        }

        await ApplyAsync(changes).ConfigureAwait(true);
    }

    /// <summary>The first-open poster was dismissed: it is not shown again, on this PC or the others.</summary>
    public async Task CompleteOnboardingAsync(string id)
    {
        var config = Require(id);
        if (config.OnboardingCompletedUtc is not null)
            return;
        await SaveConfigAsync(config, c => c.OnboardingCompletedUtc = Stamp()).ConfigureAwait(true);
    }

    /// <summary>Adds a category of the template to the Space, creating or picking its tag.</summary>
    public async Task<SpaceCategory> EnsureCategoryAsync(string id, string key)
    {
        var config = Require(id);
        if (config.Categories.FirstOrDefault(c => c.Key == key) is { } existing && _tags.Find(existing.TagId) is not null)
            return existing;
        var tag = await TagForAsync(SpaceRules.TemplateName(config.Template) + ": " + SpaceRules.CategoryName(key)).ConfigureAwait(true);
        var category = new SpaceCategory { Key = key, TagId = tag.Id };
        await SaveConfigAsync(config, c => { c.Categories.RemoveAll(k => k.Key == key); c.Categories.Add(category); }).ConfigureAwait(true);
        return category;
    }

    // ------------------------------------------------------------------ membership

    /// <summary>
    /// A new task in a Space: one task in the default list (or <paramref name="listId"/>) plus a tag link to the Space's
    /// tag (and a category tag), queued together. The task shows in its list, My Day and Planned like any other.
    /// </summary>
    public async Task<TodoTask> AddNewTaskAsync(string spaceId, string title, string? categoryKey = null, string? listId = null, Action<TodoTask>? configure = null)
    {
        var config = Require(spaceId);
        if (string.IsNullOrWhiteSpace(title))
            throw new SpaceException("Enter a title for the task.");
        var category = categoryKey is null ? null : await EnsureCategoryAsync(spaceId, categoryKey).ConfigureAwait(true);
        var task = await _tasks.AddTaskAsync(listId ?? _tasks.DefaultList.Id, title.Trim(), configure).ConfigureAwait(true);
        await _tags.SetTagAsync(TagRules.Task, [task.Id], config.TagId, true).ConfigureAwait(true);
        if (category is not null)
            await _tags.SetTagAsync(TagRules.Task, [task.Id], category.TagId, true).ConfigureAwait(true);
        return task;
    }

    /// <summary>Adds existing tasks to a Space (a link each; tasks already in it are left alone, nothing is duplicated).</summary>
    public async Task AddTasksAsync(string spaceId, IReadOnlyCollection<string> taskIds)
    {
        var config = Require(spaceId);
        var present = taskIds.Where(id => _tasks.FindTask(id) is not null && !Contains(spaceId, id)).Distinct().ToList();
        if (present.Count > 0)
            await _tags.SetTagAsync(TagRules.Task, present, config.TagId, true).ConfigureAwait(true);
    }

    /// <summary>
    /// Removes tasks from a Space: their links get removed = true (and the Space's category tags go too). The tasks
    /// themselves are never changed or deleted.
    /// </summary>
    public async Task RemoveTasksAsync(string spaceId, IReadOnlyCollection<string> taskIds)
    {
        var config = Require(spaceId);
        var inSpace = taskIds.Where(id => Contains(spaceId, id)).Distinct().ToList();
        if (inSpace.Count == 0)
            return;
        await _tags.SetTagAsync(TagRules.Task, inSpace, config.TagId, false).ConfigureAwait(true);
        foreach (var category in config.Categories.Where(c => _tags.Find(c.TagId) is not null))
        {
            var tagged = inSpace.Where(t => _tags.FindLink(TagRules.LinkId(category.TagId, TagRules.Task, t))?.Live == true).ToList();
            if (tagged.Count > 0)
                await _tags.SetTagAsync(TagRules.Task, tagged, category.TagId, false).ConfigureAwait(true);
        }
    }

    /// <summary>The category key of a task in a Space (the first category tag it carries), or null.</summary>
    public string? CategoryOf(SpaceConfig config, string taskId) =>
        config.Categories.FirstOrDefault(c => _tags.FindLink(TagRules.LinkId(c.TagId, TagRules.Task, taskId))?.Live == true)?.Key;

    // ------------------------------------------------------------------ items

    /// <summary>Adds a typed item (goal, milestone, routine, reflection...) the template allows. Never creates a task.</summary>
    public async Task<SpaceItem> AddItemAsync(string spaceId, string itemType, Action<SpaceItem> configure)
    {
        var config = Require(spaceId);
        if (TemplateOf(config) is not { } template || !template.Allows(itemType))
            throw new SpaceException($"{SpaceRules.DisplayName(config)} has no {SpaceRules.ItemTypeName(itemType).ToLowerInvariant()}s.");
        if (_items.Count >= SpaceRules.MaxItems)
            throw new SpaceException("This Space is full.");
        var now = Stamp();
        var item = new SpaceItem { Id = NewId(), SpaceId = spaceId, ItemType = itemType, Source = new SpaceSource(), CreatedUtc = now, ModifiedUtc = now };
        configure(item);
        Validate(config, item);
        var changes = new SpaceChangeSet();
        changes.UpsertItems.Add(item);
        await ApplyAsync(changes).ConfigureAwait(true);
        return item;
    }

    public async Task<SpaceItem> UpdateItemAsync(string id, Action<SpaceItem> change)
    {
        var item = _items.GetValueOrDefault(id) ?? throw new SpaceException("That item was deleted.");
        var next = item.Clone();
        change(next);
        next.Id = item.Id;
        next.SpaceId = item.SpaceId; // immutable
        next.ItemType = item.ItemType;
        next.ModifiedUtc = Stamp();
        Validate(Require(item.SpaceId), next);
        var changes = new SpaceChangeSet();
        changes.UpsertItems.Add(next);
        await ApplyAsync(changes).ConfigureAwait(true);
        return next;
    }

    /// <summary>Deletes an item; a goal's milestones and a metric's measurements go with it (the cloud does the same).</summary>
    public async Task DeleteItemAsync(string id)
    {
        if (!_items.ContainsKey(id))
            return;
        var changes = new SpaceChangeSet();
        changes.DeleteItems.Add(id);
        changes.DropItems.AddRange(_items.Values.Where(i => i.ParentId == id).Select(i => i.Id));
        await ApplyAsync(changes).ConfigureAwait(true);
    }

    /// <summary>Marks a goal or milestone achieved (or not). Linked tasks are not touched.</summary>
    public Task<SpaceItem> SetAchievedAsync(string id, bool achieved) => UpdateItemAsync(id, i => i.AchievedUtc = achieved ? Stamp() : null);

    private void Validate(SpaceConfig config, SpaceItem item)
    {
        item.Title = (item.Title ?? "").Trim();
        if (item.Title.Length > SpaceRules.MaxTitleLength)
            throw new SpaceException($"Titles can be at most {SpaceRules.MaxTitleLength} characters.");
        if (item.ItemType is not (SpaceRules.Reflection or SpaceRules.Measurement) && item.Title.Length == 0)
            throw new SpaceException("Enter a title.");
        if (item.Body is { Length: > SpaceRules.MaxBodyLength })
            throw new SpaceException($"Notes can be at most {SpaceRules.MaxBodyLength} characters.");
        item.TaskIds = item.TaskIds.Distinct().ToList();
        if (item.TaskIds.Count > SpaceRules.MaxTaskIds)
            throw new SpaceException($"An item can link at most {SpaceRules.MaxTaskIds} tasks.");
        if (item.ItemType == SpaceRules.Routine && item.TaskIds.Count != 1)
            throw new SpaceException("A routine marks exactly one repeating task.");
        if (item.CategoryKey is { } key && config.Categories.All(c => c.Key != key))
            throw new SpaceException("Choose one of the Space's categories.");
        if (item.ParentId is { } parent)
        {
            var wanted = item.ItemType == SpaceRules.Measurement ? SpaceRules.Metric : SpaceRules.Goal;
            if (_items.GetValueOrDefault(parent) is not { } p || p.SpaceId != item.SpaceId || p.ItemType != wanted)
                throw new SpaceException("The item it belongs to was deleted.");
        }

        if (item.Period is { Quarter: not null, Month: not null })
            throw new SpaceException("Choose a quarter or a month, not both.");
    }

    // ------------------------------------------------------------------ My Year carry-over

    /// <summary>
    /// What could be carried from <paramref name="fromYear"/> into the next year: My Year goals and milestones of that
    /// year that are not achieved, not done by their linked tasks, and not carried already. Only a preview: nothing is
    /// created until the person approves (<see cref="CarryOverAsync"/>).
    /// </summary>
    public IReadOnlyList<SpaceItem> CarryOverCandidates(string spaceId, int fromYear)
    {
        var carried = _items.Values.Where(i => i.CarriedFromId is not null).Select(i => i.CarriedFromId!).ToHashSet();
        return ItemsOf(spaceId).Where(i => i.ItemType is SpaceRules.Goal or SpaceRules.Milestone && i.Period?.Year == fromYear
            && i.AchievedUtc is null && !carried.Contains(i.Id) && !SpaceDashboard.DoneByTasks(LinkedTasks(i), i)).ToList();
    }

    /// <summary>
    /// Carries the approved items into the next year: a new item each, with carriedFromId and the same month or quarter
    /// of the next year. The earlier items stay unchanged as history. Linked tasks are linked again, not copied or moved.
    /// </summary>
    public async Task<IReadOnlyList<SpaceItem>> CarryOverAsync(string spaceId, IReadOnlyCollection<string> approvedIds)
    {
        var config = Require(spaceId);
        var changes = new SpaceChangeSet();
        var carried = _items.Values.Where(i => i.CarriedFromId is not null).Select(i => i.CarriedFromId!).ToHashSet();
        var created = new Dictionary<string, SpaceItem>();
        var now = Stamp();
        foreach (var id in approvedIds.Distinct())
        {
            if (_items.GetValueOrDefault(id) is not { Period: { } period } source || source.SpaceId != spaceId || carried.Contains(id))
                continue;
            var next = source.Clone();
            next.Id = NewId();
            next.Extra = null;
            next.CarriedFromId = source.Id;
            next.AchievedUtc = null;
            next.Period = new SpacePeriod { Year = period.Year + 1, Quarter = period.Quarter, Month = period.Month };
            next.TaskIds = next.TaskIds.Where(t => _tasks.FindTask(t) is { Completed: false }).ToList();
            next.Source = new SpaceSource();
            next.CreatedUtc = next.ModifiedUtc = now;
            created[source.Id] = next;
        }

        // A carried milestone stays with its goal when the goal is carried too.
        foreach (var item in created.Values.Where(i => i.ParentId is not null))
            item.ParentId = created.TryGetValue(item.ParentId!, out var parent) ? parent.Id : item.ParentId;
        foreach (var item in created.Values.OrderBy(i => i.ParentId is null ? 0 : 1))
        {
            Validate(config, item);
            changes.UpsertItems.Add(item);
        }

        await ApplyAsync(changes).ConfigureAwait(true);
        return changes.UpsertItems;
    }

    // ------------------------------------------------------------------ sync

    /// <summary>Changes from the cloud (applied without queueing). A deleted Space takes its items on this PC with it.</summary>
    public async Task ApplyRemoteAsync(SpaceChangeSet changes, IReadOnlyCollection<SyncVersion> versions)
    {
        foreach (var id in changes.DeleteConfigs)
            changes.DropItems.AddRange(_items.Values.Where(i => i.SpaceId == id && !changes.DeleteItems.Contains(i.Id)).Select(i => i.Id));
        await _store.ApplyRemoteSpacesAsync(changes, versions, CancellationToken.None).ConfigureAwait(true);
        Remember(changes);
        if (!changes.IsEmpty)
            Changed?.Invoke();
    }

    /// <summary>
    /// Two devices enabled the same Space offline and the cloud kept the other one's configuration (ALREADY_EXISTS):
    /// this PC adopts it and moves the tasks it had put in the Space to the cloud's tag, so they stay in the Space.
    /// The links' derived ids make the same move on several devices converge. No task is changed.
    /// </summary>
    public async Task AdoptAsync(SpaceConfig server, long version, string serverJson)
    {
        var local = _configs.GetValueOrDefault(server.Id);
        var changes = new SpaceChangeSet();
        changes.UpsertConfigs.Add(server);
        await ApplyRemoteAsync(changes, [new SyncVersion(CloudKinds.SpaceConfig, server.Id, version, serverJson)]).ConfigureAwait(true);
        if (local is null)
            return;
        await MoveLinksAsync(local.TagId, server.TagId).ConfigureAwait(true);
        foreach (var category in local.Categories)
        {
            if (server.Categories.FirstOrDefault(c => c.Key == category.Key) is { } winner)
                await MoveLinksAsync(category.TagId, winner.TagId).ConfigureAwait(true);
        }
    }

    private readonly List<(string From, string To)> _pendingMoves = [];

    private async Task MoveLinksAsync(string fromTagId, string toTagId)
    {
        if (fromTagId == toTagId)
            return;
        if (_tags.Find(toTagId) is null)
        {
            // The cloud's tag arrives with the next pull: move the links then (FinishMovesAsync).
            if (!_pendingMoves.Contains((fromTagId, toTagId)))
                _pendingMoves.Add((fromTagId, toTagId));
            return;
        }

        var tasks = _tags.ItemsWith(TagRules.Task, [fromTagId]).ToList();
        if (tasks.Count == 0)
            return;
        await _tags.SetTagAsync(TagRules.Task, tasks, toTagId, true).ConfigureAwait(true);
        if (_tags.Find(fromTagId) is not null)
            await _tags.SetTagAsync(TagRules.Task, tasks, fromTagId, false).ConfigureAwait(true);
    }

    /// <summary>Moves the links waiting for the cloud's tag of an adopted Space (after a pull brought it).</summary>
    public async Task FinishMovesAsync()
    {
        foreach (var (from, to) in _pendingMoves.ToList())
        {
            if (_tags.Find(to) is null)
                continue;
            _pendingMoves.Remove((from, to));
            await MoveLinksAsync(from, to).ConfigureAwait(true);
        }
    }

    // ------------------------------------------------------------------ helpers

    private SpaceConfig Require(string id) => _configs.GetValueOrDefault(id) ?? throw new SpaceException("That Space was deleted.");

    private double NextPosition() => _configs.Values.Where(c => c.Pinned && c.IsActive).Select(c => c.Position + 1).DefaultIfEmpty(0).Max();

    private async Task<SpaceConfig> SaveConfigAsync(SpaceConfig config, Action<SpaceConfig> change)
    {
        if (!SpaceRules.IsKnown(config))
            throw new SpaceException("This Space comes from a newer version of Todelora. You can still delete it here.");
        var next = config.Clone();
        change(next);
        // Never changed here: the cloud refuses a change of a Private Space's template, kind or tag (and a Space's id is its identity).
        next.Id = config.Id;
        next.Template = config.Template;
        next.Kind = config.Kind;
        next.TagId = config.TagId;
        next.ModifiedUtc = Stamp();
        var changes = new SpaceChangeSet();
        changes.UpsertConfigs.Add(next);
        await ApplyAsync(changes).ConfigureAwait(true);
        return next;
    }

    private async Task ApplyAsync(SpaceChangeSet changes)
    {
        if (changes.IsEmpty)
            return;
        await _store.ApplySpacesAsync(changes, CancellationToken.None).ConfigureAwait(true);
        Remember(changes);
        Changed?.Invoke();
    }

    private void Remember(SpaceChangeSet changes)
    {
        foreach (var c in changes.UpsertConfigs)
            _configs[c.Id] = c;
        foreach (var id in changes.DeleteConfigs)
            _configs.Remove(id);
        foreach (var i in changes.UpsertItems)
            _items[i.Id] = i;
        foreach (var id in changes.DeleteItems.Concat(changes.DropItems))
            _items.Remove(id);
    }

    public static string NewId() => Guid.NewGuid().ToString("N");

    private string Stamp() => _clock.UtcNow.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);
}
