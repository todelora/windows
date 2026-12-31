using System.Text.Json.Nodes;
using HeyGenda.Core.Cloud;
using HeyGenda.Core.Spaces;
using HeyGenda.Core.Tags;
using HeyGenda.Core.Tasks;
using HeyGenda.Persistence;

namespace HeyGenda.Tests;

/// <summary>Todelora Spaces on Windows (BL-091, backend ADR 0010): templates, board, store, dashboards and Cloud Sync.</summary>
public sealed class SpaceTests : IAsyncDisposable
{
    private const string Tenant = "01a209c9-4fe9-7666-a5f5-145014a54198";
    private static readonly DateTimeOffset Start = new(2026, 12, 31, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Today = new(2026, 12, 31);
    private readonly FixedClock _clock = new(Start);
    private readonly ScriptedCloud _cloud = new();
    private readonly MemoryTokens _tokens = new() { Access = "token", Refresh = "refresh" };
    private string _dir = null!;
    private SqliteTaskStore _store = null!;
    private TaskBoard _board = null!;
    private TagBoard _tags = null!;
    private SpaceBoard _spaces = null!;
    private CloudSyncEngine _engine = null!;

    private async Task OpenAsync()
    {
        _dir ??= Directory.CreateTempSubdirectory("heygenda-spaces-").FullName;
        _store = new SqliteTaskStore(Path.Combine(_dir, "todo.db"));
        await _store.InitializeAsync();
        _board = new TaskBoard(_store, _clock, TimeZoneInfo.Utc);
        await _board.LoadAsync();
        _tags = new TagBoard(_store, _clock);
        await _tags.LoadAsync();
        _spaces = new SpaceBoard(_store, _tags, _board, _clock);
        await _spaces.LoadAsync();
        _engine = new CloudSyncEngine(_board, _store, new CloudApi(new Uri("http://127.0.0.1:9/"), _tokens, _cloud), _clock, tags: _tags, spaces: _spaces);
    }

    public async ValueTask DisposeAsync()
    {
        if (_store is not null)
            await _store.DisposeAsync();
    }

    private IEnumerable<JsonObject> Sent => _cloud.Pushes.SelectMany(p => p["mutations"]!.AsArray().OfType<JsonObject>());

    private static string Feed(string type, string id, long version, JsonObject resource) => new JsonObject
    {
        ["resource_type"] = type, ["action"] = "upsert", ["resource_id"] = id,
        ["record"] = new JsonObject { ["id"] = id, ["version"] = version, ["schema_version"] = 1, ["updated_at"] = "2026-12-30T00:00:00Z", [type] = resource.DeepClone() },
    }.ToJsonString();

    private static string ListRecord(string id) => Feed("list", id, 1, new JsonObject
    {
        ["id"] = id, ["name"] = "Tasks", ["isDefault"] = true, ["position"] = 0, ["createdUtc"] = "2026-11-01T00:00:00Z",
    });

    // ------------------------------------------------------------------ templates

    [Fact]
    public void The_six_free_templates_are_bundled_unchanged_from_the_contract()
    {
        var root = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(root, "contract")))
            root = Path.GetDirectoryName(root)!;
        var fixture = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "contract", "fixtures", "space-templates-v1.json")))!;
        var expected = fixture["templates"]!.AsArray().Where(t => t!["kind"]!.GetValue<string>() == "free").Select(t => t!["id"]!.GetValue<string>()).ToList();
        Assert.Equal(["my_life", "goals", "home", "health", "family", "my_year"], SpaceRules.Templates.Select(t => t.Id));
        Assert.Equal(expected, SpaceRules.Templates.Select(t => t.Id));
        Assert.True(SpaceRules.Template("my_life")!.PressureFree);
        Assert.True(SpaceRules.Template("health")!.Sensitive);
        Assert.Equal(["routine"], SpaceRules.Template("health")!.ItemTypes);
        Assert.All(SpaceRules.Templates, t => Assert.NotEmpty(SpaceRules.Poster(t.Id)));
        Assert.Null(SpaceRules.Template("travel")); // premium candidates are not offered
    }

    // ------------------------------------------------------------------ board and store

    [Fact]
    public async Task Enabling_creates_the_tag_and_the_derived_configuration_and_survives_a_restart()
    {
        await OpenAsync();
        var goals = await _spaces.EnableAsync("goals");
        Assert.Equal("sp_goals", goals.Id);
        Assert.Equal("Goals", _tags.Find(goals.TagId)!.Name);
        Assert.True(goals.Pinned);
        Assert.Equal(SpaceRules.Active, goals.State);
        Assert.Empty(_board.Tasks); // enabling never creates a task

        // An existing tag of the Space's name is picked; a tag already mapping a Space is not.
        var home = await _tags.CreateAsync("Home");
        Assert.Equal(home.Id, (await _spaces.EnableAsync("home")).TagId);
        await Assert.ThrowsAsync<SpaceException>(() => _spaces.EnableAsync("family", home.Id));
        await Assert.ThrowsAsync<SpaceException>(() => _spaces.EnableAsync("travel"));

        await _store.DisposeAsync();
        await OpenAsync();
        Assert.Equal(["sp_goals", "sp_home"], _spaces.Pinned.Select(c => c.Id));
    }

    [Fact]
    public async Task A_task_in_a_Space_is_one_canonical_task_and_removing_it_only_removes_the_link()
    {
        await OpenAsync();
        var life = await _spaces.EnableAsync("my_life");
        var task = await _spaces.AddNewTaskAsync(life.Id, "See the Northern Lights", "experiences", configure: t => t.MyDayDate = Today);
        Assert.Single(_board.Tasks);
        Assert.Equal(_board.DefaultList.Id, task.ListId);
        Assert.Contains(SmartViews.Filter(_board.Tasks, SmartView.MyDay, Today), t => t.Id == task.Id); // still in My Day
        Assert.Single(_spaces.TasksOf(life.Id));

        // Adding it again (or to a second Space) never duplicates the task.
        await _spaces.AddTasksAsync(life.Id, [task.Id, task.Id]);
        var year = await _spaces.EnableAsync("my_year");
        await _spaces.AddTasksAsync(year.Id, [task.Id]);
        Assert.Single(_board.Tasks);
        Assert.Equal(2, _spaces.SpacesOf(task.Id).Count);

        await _spaces.RemoveTasksAsync(life.Id, [task.Id]);
        Assert.Empty(_spaces.TasksOf(life.Id));
        Assert.NotNull(_board.FindTask(task.Id));
        var link = _tags.FindLink(TagRules.LinkId(life.TagId, TagRules.Task, task.Id))!;
        Assert.True(link.Removed);
    }

    [Fact]
    public async Task Disabling_archives_and_unpins_and_deleting_keeps_tags_links_and_tasks()
    {
        await OpenAsync();
        var home = await _spaces.EnableAsync("home");
        var task = await _spaces.AddNewTaskAsync(home.Id, "Service the boiler");
        var routine = await _spaces.AddItemAsync(home.Id, SpaceRules.Routine, i => { i.Title = "Weekly clean"; i.TaskIds = [task.Id]; });

        var off = await _spaces.DisableAsync(home.Id);
        Assert.Equal(SpaceRules.Archived, off.State);
        Assert.False(off.Pinned);
        Assert.Empty(_spaces.Pinned);
        Assert.NotNull(_spaces.FindItem(routine.Id));

        // The Space's tag cannot be deleted while the Space exists (TAG_IN_USE).
        await Assert.ThrowsAsync<TagException>(() => _tags.DeleteAsync(home.TagId));

        await _spaces.DeleteAsync(home.Id);
        Assert.Null(_spaces.Find(home.Id));
        Assert.Null(_spaces.FindItem(routine.Id));
        Assert.NotNull(_tags.Find(home.TagId));
        Assert.NotNull(_board.FindTask(task.Id));
        Assert.True(_tags.FindLink(TagRules.LinkId(home.TagId, TagRules.Task, task.Id))!.Live);
        await _tags.DeleteAsync(home.TagId); // free now
    }

    [Fact]
    public async Task Navigation_follows_pinned_and_position()
    {
        await OpenAsync();
        await _spaces.EnableAsync("goals");
        await _spaces.EnableAsync("home");
        await _spaces.EnableAsync("family");
        await _spaces.MoveAsync("sp_family", -1);
        Assert.Equal(["sp_goals", "sp_family", "sp_home"], _spaces.Pinned.Select(c => c.Id));
        await _spaces.SetPinnedAsync("sp_goals", false);
        Assert.Equal(["sp_family", "sp_home"], _spaces.Pinned.Select(c => c.Id));
        Assert.Equal(3, _spaces.Active.Count);
    }

    [Fact]
    public async Task Dismissing_the_poster_records_onboarding_once()
    {
        await OpenAsync();
        var health = await _spaces.EnableAsync("health");
        Assert.Null(health.OnboardingCompletedUtc);
        await _spaces.CompleteOnboardingAsync(health.Id);
        var stamp = _spaces.Find(health.Id)!.OnboardingCompletedUtc;
        Assert.NotNull(stamp);
        _clock.Advance(TimeSpan.FromHours(1));
        await _spaces.CompleteOnboardingAsync(health.Id);
        Assert.Equal(stamp, _spaces.Find(health.Id)!.OnboardingCompletedUtc);
    }

    [Fact]
    public async Task Health_tasks_are_sensitive_and_Health_allows_routines_only()
    {
        await OpenAsync();
        var health = await _spaces.EnableAsync("health");
        var task = await _spaces.AddNewTaskAsync(health.Id, "Book a dental check-up");
        var other = await _board.AddTaskAsync(_board.DefaultList.Id, "Buy milk");
        Assert.True(_spaces.IsSensitive(task.Id));
        Assert.False(_spaces.IsSensitive(other.Id));
        await Assert.ThrowsAsync<SpaceException>(() => _spaces.AddItemAsync(health.Id, SpaceRules.Reflection, i => i.Body = "How I feel"));
        await _spaces.DisableAsync(health.Id);
        Assert.True(_spaces.IsSensitive(task.Id)); // archiving does not make it less private
    }

    // ------------------------------------------------------------------ dashboards

    [Fact]
    public async Task Dashboards_count_each_task_once_and_show_progress_only_when_asked()
    {
        await OpenAsync();
        var goals = await _spaces.EnableAsync("goals");
        var run = await _spaces.AddNewTaskAsync(goals.Id, "Run 10 km", "fitness", configure: t => t.DueDate = Today.AddDays(-2));
        await _spaces.EnsureCategoryAsync(goals.Id, "personal");
        await _tags.SetTagAsync(TagRules.Task, [run.Id], _spaces.Find(goals.Id)!.Categories.Single(c => c.Key == "personal").TagId, true);
        var save = await _spaces.AddNewTaskAsync(goals.Id, "Save EUR 2000", "financial");
        await _board.SetCompletedAsync([save.Id], true);
        var goal = await _spaces.AddItemAsync(goals.Id, SpaceRules.Goal, i => { i.Title = "Get fit"; i.TaskIds = [run.Id, save.Id, "deleted-since"]; });
        await _spaces.AddItemAsync(goals.Id, SpaceRules.Milestone, i => { i.Title = "First 5 km"; i.ParentId = goal.Id; i.TaskIds = [run.Id]; });

        var dash = SpaceDashboard.Compute(_spaces, _spaces.Find(goals.Id)!, Today);
        Assert.Equal(2, dash.Tasks.Count);
        Assert.Equal(1, dash.Metrics.Single(m => m.Label == "Open").Value);
        Assert.Equal(1, dash.Metrics.Single(m => m.Label == "Overdue").Value);
        Assert.Null(dash.Progress); // showProgress is off by default
        // The run is in two categories; each category counts it once, the totals count it once.
        Assert.Equal(1, dash.Categories.Single(c => c.Key == "fitness").Total);
        Assert.Equal(1, dash.Categories.Single(c => c.Key == "personal").Total);
        var row = Assert.Single(dash.Goals);
        Assert.Equal((1, 2), (row.Done, row.Total)); // the missing task id is skipped; the milestone's task is not counted twice
        Assert.Single(row.Milestones);

        await _spaces.SetShowProgressAsync(goals.Id, true);
        Assert.Equal(0.5, SpaceDashboard.Compute(_spaces, _spaces.Find(goals.Id)!, Today).Progress);
    }

    [Fact]
    public async Task My_Life_is_pressure_free()
    {
        await OpenAsync();
        var life = await _spaces.EnableAsync("my_life");
        await _spaces.AddNewTaskAsync(life.Id, "Try pottery", configure: t => t.DueDate = Today.AddDays(-10));
        var dash = SpaceDashboard.Compute(_spaces, _spaces.Find(life.Id)!, Today);
        Assert.DoesNotContain(dash.Metrics, m => m.Label == "Overdue");
    }

    [Fact]
    public async Task My_Year_carries_over_only_what_the_person_approves()
    {
        await OpenAsync();
        var year = await _spaces.EnableAsync("my_year");
        var trip = await _spaces.AddNewTaskAsync(year.Id, "Plan summer holidays");
        var open = await _spaces.AddItemAsync(year.Id, SpaceRules.Goal, i => { i.Title = "Visit Lisbon"; i.Period = new SpacePeriod { Year = 2026, Month = 6 }; i.TaskIds = [trip.Id]; });
        var done = await _spaces.AddItemAsync(year.Id, SpaceRules.Goal, i => { i.Title = "Learn to swim"; i.Period = new SpacePeriod { Year = 2026 }; i.AchievedUtc = "2026-08-01T00:00:00Z"; });
        var tasksBefore = _board.Tasks.Count;

        var candidates = _spaces.CarryOverCandidates(year.Id, 2026);
        Assert.Equal([open.Id], candidates.Select(c => c.Id));
        Assert.Equal(2, _spaces.ItemsOf(year.Id).Count); // a preview creates nothing

        var carried = Assert.Single(await _spaces.CarryOverAsync(year.Id, [open.Id]));
        Assert.Equal(open.Id, carried.CarriedFromId);
        Assert.Equal(2027, carried.Period!.Year);
        Assert.Equal(6, carried.Period.Month);
        Assert.Equal([trip.Id], carried.TaskIds);
        Assert.Equal(2026, _spaces.FindItem(open.Id)!.Period!.Year); // history kept
        Assert.Equal(tasksBefore, _board.Tasks.Count); // no task created or moved
        Assert.Empty(_spaces.CarryOverCandidates(year.Id, 2026)); // not offered twice
        Assert.NotNull(_spaces.FindItem(done.Id));

        var dash = SpaceDashboard.Compute(_spaces, _spaces.Find(year.Id)!, Today, 2027);
        Assert.Equal(12, dash.Months.Count);
        Assert.Single(dash.Goals);
    }

    // ------------------------------------------------------------------ Cloud Sync

    private async Task SyncOnAsync(string bootstrap = "[]")
    {
        _cloud.BootstrapItems = bootstrap;
        await _engine.EnableAsync(Tenant);
    }

    [Fact]
    public async Task Enabling_a_Space_pushes_the_tag_and_the_configuration_in_one_batch()
    {
        await OpenAsync();
        await SyncOnAsync($"[{ListRecord("d")}]");
        _cloud.Pushes.Clear();
        var family = await _spaces.EnableAsync("family");
        var task = await _spaces.AddNewTaskAsync(family.Id, "Organize the birthday");
        await _engine.SyncNowAsync();

        var push = Assert.Single(_cloud.Pushes);
        var kinds = push["mutations"]!.AsArray().Select(m => m!["resource_type"]!.GetValue<string>()).ToList();
        Assert.Equal(["task", "tag", "tag_link", "space_config"], kinds);
        var config = Sent.Single(m => m["resource_type"]!.GetValue<string>() == "space_config");
        Assert.Equal("create", config["action"]!.GetValue<string>());
        Assert.Equal("sp_family", config["resource_id"]!.GetValue<string>());
        Assert.Equal(family.TagId, config["resource"]!["tagId"]!.GetValue<string>());
        Assert.Equal(0, await _store.PendingCountAsync(CancellationToken.None));

        // Removing the task from the Space patches its link with removed = true; the task is not sent.
        _cloud.Pushes.Clear();
        await _spaces.RemoveTasksAsync(family.Id, [task.Id]);
        await _engine.SyncNowAsync();
        var patch = Assert.Single(Sent);
        Assert.Equal("tag_link", patch["resource_type"]!.GetValue<string>());
        Assert.Equal("patch", patch["action"]!.GetValue<string>());
        Assert.True(patch["changes"]!["removed"]!.GetValue<bool>());
    }

    [Fact]
    public async Task ALREADY_EXISTS_adopts_the_cloud_configuration_and_moves_the_links_to_its_tag()
    {
        await OpenAsync();
        await SyncOnAsync($"[{ListRecord("d")}]");
        var goals = await _spaces.EnableAsync("goals"); // offline on this PC: its own tag
        var localTag = goals.TagId;
        var task = await _spaces.AddNewTaskAsync(goals.Id, "Learn Spanish");

        var serverTag = new JsonObject { ["id"] = "tag-phone", ["name"] = "My goals", ["createdUtc"] = "2026-12-30T00:00:00Z", ["modifiedUtc"] = "2026-12-30T00:00:00Z" };
        var serverConfig = new JsonObject
        {
            ["id"] = "sp_goals", ["template"] = "goals", ["kind"] = "free", ["tagId"] = "tag-phone", ["categories"] = new JsonArray(),
            ["state"] = "active", ["pinned"] = true, ["position"] = 0, ["showProgress"] = true,
            ["createdUtc"] = "2026-12-30T00:00:00Z", ["modifiedUtc"] = "2026-12-30T00:00:00Z",
        };
        _cloud.PushResponder = request =>
        {
            _cloud.PushResponder = null;
            var results = new JsonArray();
            foreach (var m in request["mutations"]!.AsArray().OfType<JsonObject>())
            {
                if (m["resource_type"]!.GetValue<string>() == "space_config")
                {
                    results.Add(new JsonObject
                    {
                        ["mutation_id"] = m["mutation_id"]!.GetValue<string>(), ["status"] = "conflict", ["code"] = "ALREADY_EXISTS",
                        ["current"] = JsonNode.Parse(Feed("space_config", "sp_goals", 3, serverConfig))!["record"]!.DeepClone(),
                    });
                    continue;
                }

                var applied = (JsonObject)JsonNode.Parse(ScriptedCloud.AppliedAll(new JsonObject { ["mutations"] = new JsonArray(m.DeepClone()) }).Content.ReadAsStringAsync().Result)!["results"]![0]!;
                results.Add(applied.DeepClone());
            }

            return ScriptedCloud.Json(new JsonObject { ["results"] = results }.ToJsonString());
        };
        _cloud.Changes = $"[{Feed("tag", "tag-phone", 1, serverTag)}]";

        await _engine.SyncNowAsync();

        var adopted = _spaces.Find("sp_goals")!;
        Assert.Equal("tag-phone", adopted.TagId);
        Assert.True(adopted.ShowProgress);
        Assert.Single(_spaces.TasksOf("sp_goals"), t => t.Id == task.Id);
        Assert.False(_tags.FindLink(TagRules.LinkId(localTag, TagRules.Task, task.Id))!.Live);
        Assert.Single(_board.Tasks);
        Assert.Empty(await _store.IssuesAsync(CancellationToken.None));
        // The moved link is sent in the same run.
        Assert.Contains(Sent, m => m["resource_type"]!.GetValue<string>() == "tag_link" && m["resource"]?["tagId"]?.GetValue<string>() == "tag-phone");
    }

    [Fact]
    public async Task Space_records_from_the_feed_are_applied_and_unknown_resource_types_are_ignored_while_the_cursor_moves_on()
    {
        await OpenAsync();
        await SyncOnAsync($"[{ListRecord("d")}]");
        var tag = new JsonObject { ["id"] = "t-home", ["name"] = "Home", ["createdUtc"] = "2026-12-30T00:00:00Z", ["modifiedUtc"] = "2026-12-30T00:00:00Z" };
        var config = new JsonObject
        {
            ["id"] = "sp_home", ["template"] = "home", ["kind"] = "free", ["tagId"] = "t-home", ["state"] = "active", ["pinned"] = true, ["position"] = 0,
            ["createdUtc"] = "2026-12-30T00:00:00Z", ["modifiedUtc"] = "2026-12-30T00:00:00Z", ["laterField"] = "kept",
        };
        var item = new JsonObject { ["id"] = "i1", ["spaceId"] = "sp_home", ["itemType"] = "routine", ["title"] = "Clean windows", ["taskIds"] = new JsonArray("not-here") };
        var unknown = new JsonObject { ["resource_type"] = "space_widget", ["action"] = "upsert", ["resource_id"] = "w1", ["record"] = new JsonObject { ["id"] = "w1", ["version"] = 1 } };
        _cloud.Changes = $"[{Feed("tag", "t-home", 1, tag)},{unknown.ToJsonString()},{Feed("space_config", "sp_home", 2, config)},{Feed("space_item", "i1", 1, item)}]";

        await _engine.SyncNowAsync();

        Assert.Equal("c2", await _store.GetMetaAsync("cursor", CancellationToken.None));
        Assert.Equal(SyncState.Synced, _engine.Status.State);
        Assert.Equal("t-home", _spaces.Find("sp_home")!.TagId);
        Assert.Empty(_spaces.LinkedTasks(_spaces.FindItem("i1")!)); // a task id this PC does not have is skipped
        Assert.Empty(SpaceDashboard.Compute(_spaces, _spaces.Find("sp_home")!, Today).Routines);

        // A field of a later contract version survives a local edit (never sent as null).
        _cloud.Pushes.Clear();
        await _spaces.SetShowProgressAsync("sp_home", true);
        await _engine.SyncNowAsync();
        var patch = Sent.Single(m => m["resource_type"]!.GetValue<string>() == "space_config");
        Assert.Equal("patch", patch["action"]!.GetValue<string>());
        Assert.Equal(2, patch["base_version"]!.GetValue<long>());
        Assert.Equal("kept", patch["changes"]!["laterField"]!.GetValue<string>());

        // A Space deleted on another device takes its items with it; tags and tasks stay.
        _cloud.Changes = """[{"resource_type":"space_config","action":"delete","resource_id":"sp_home"}]""";
        await _engine.SyncNowAsync();
        Assert.Null(_spaces.Find("sp_home"));
        Assert.Null(_spaces.FindItem("i1"));
        Assert.NotNull(_tags.Find("t-home"));
    }

    [Fact]
    public async Task Deleting_a_Space_and_its_tag_sends_the_Space_first_and_enabling_it_again_is_a_create()
    {
        await OpenAsync();
        await SyncOnAsync($"[{ListRecord("d")}]");
        var home = await _spaces.EnableAsync("home");
        await _engine.SyncNowAsync();
        _cloud.Pushes.Clear();

        await _spaces.DeleteAsync(home.Id);
        await _tags.DeleteAsync(home.TagId);
        await _engine.SyncNowAsync();
        Assert.Equal(["space_config", "tag"], Sent.Select(m => m["resource_type"]!.GetValue<string>()));
        Assert.All(Sent, m => Assert.Equal("delete", m["action"]!.GetValue<string>()));

        _cloud.Pushes.Clear();
        await _spaces.EnableAsync("home");
        await _engine.SyncNowAsync();
        var revived = Sent.Single(m => m["resource_type"]!.GetValue<string>() == "space_config");
        Assert.Equal("create", revived["action"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_tag_delete_refused_with_TAG_IN_USE_brings_the_tag_back()
    {
        await OpenAsync();
        var tag = new JsonObject { ["id"] = "t-fam", ["name"] = "Family", ["createdUtc"] = "2026-12-30T00:00:00Z", ["modifiedUtc"] = "2026-12-30T00:00:00Z" };
        await SyncOnAsync($"[{ListRecord("d")},{Feed("tag", "t-fam", 4, tag)}]");
        Assert.NotNull(_tags.Find("t-fam"));
        await _tags.DeleteAsync("t-fam"); // no Space on this PC uses it yet; one on the phone does
        _cloud.PushResponder = request =>
        {
            _cloud.PushResponder = null;
            var m = request["mutations"]!.AsArray()[0]!;
            return ScriptedCloud.Json($$"""{"results":[{"mutation_id":"{{m["mutation_id"]}}","status":"rejected","code":"TAG_IN_USE","message":"in use"}]}""");
        };
        _cloud.BootstrapItems = $"[{ListRecord("d")},{Feed("tag", "t-fam", 4, tag)}]";

        await _engine.SyncNowAsync();

        Assert.Equal("Family", _tags.Find("t-fam")!.Name);
        Assert.Single(await _store.IssuesAsync(CancellationToken.None));
        Assert.Equal(0, await _store.PendingCountAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Spaces_enabled_before_Cloud_Sync_are_sent_when_it_is_turned_on()
    {
        await OpenAsync();
        var year = await _spaces.EnableAsync("my_year");
        await _spaces.AddItemAsync(year.Id, SpaceRules.Reflection, i => { i.Body = "A good December."; i.Period = new SpacePeriod { Year = 2026, Month = 12 }; });
        await SyncOnAsync($"[{ListRecord("d")}]");
        Assert.Contains(Sent, m => m["resource_type"]!.GetValue<string>() == "space_config" && m["action"]!.GetValue<string>() == "create");
        Assert.Contains(Sent, m => m["resource_type"]!.GetValue<string>() == "space_item" && m["action"]!.GetValue<string>() == "create");
        var order = Sent.Select(m => m["resource_type"]!.GetValue<string>()).ToList();
        Assert.True(order.IndexOf("tag") < order.IndexOf("space_config"));
        Assert.True(order.IndexOf("space_config") < order.IndexOf("space_item"));
    }
}
