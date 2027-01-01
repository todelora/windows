using System.Net;
using System.Text.Json.Nodes;
using HeyGenda.Core.Cloud;
using HeyGenda.Core.Spaces;
using HeyGenda.Core.Tags;
using HeyGenda.Core.Tasks;
using HeyGenda.Persistence;

namespace HeyGenda.Tests;

/// <summary>
/// Private Spaces on Windows (BL-094, backend ADR 0011 and runbook private-spaces.md §2): the claim after sign-in, kind
/// private records from the feed, owner controls, privacy, and that a Private Space is never created here.
/// </summary>
public sealed class PrivateSpaceTests : IAsyncDisposable
{
    private const string Tenant = "01a209c9-4fe9-7666-a5f5-145014a54198";
    private const string SpaceId = "spp_0f3c2a9e5b7d41c8a6e2d9b4c1f08a37";
    private const string TagId = "tg_spp_0f3c2a9e5b7d41c8a6e2d9b4c1f08a37";
    private static readonly DateTimeOffset Start = new(2026, 12, 31, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Today = new(2026, 12, 31);
    private readonly FixedClock _clock = new(Start);
    private readonly ScriptedCloud _cloud = new();
    private readonly MemoryTokens _tokens = new() { Access = "token", Refresh = "refresh" };
    private readonly List<string?> _claims = [];
    private string _dir = null!;
    private SqliteTaskStore _store = null!;
    private TaskBoard _board = null!;
    private TagBoard _tags = null!;
    private SpaceBoard _spaces = null!;
    private CloudSyncEngine _engine = null!;

    /// <summary>The claim's answer: status and body (200 with the caller's Private Spaces by default).</summary>
    private (HttpStatusCode Status, string Body) _claimAnswer = (HttpStatusCode.OK,
        $$"""{"private_spaces":[{"assignment_id":"0f3c2a9e-5b7d-41c8-a6e2-d9b4c1f08a37","template":"todelora","display_name":"Todelora","tenant_id":"{{Tenant}}","space_config_id":"{{SpaceId}}","claimed_at":"2026-12-31T10:00:00Z","new":true}],"conflicts":0}""");

    private async Task OpenAsync()
    {
        _dir ??= Directory.CreateTempSubdirectory("heygenda-private-spaces-").FullName;
        _store = new SqliteTaskStore(Path.Combine(_dir, "todo.db"));
        await _store.InitializeAsync();
        _board = new TaskBoard(_store, _clock, TimeZoneInfo.Utc);
        await _board.LoadAsync();
        _tags = new TagBoard(_store, _clock);
        await _tags.LoadAsync();
        _spaces = new SpaceBoard(_store, _tags, _board, _clock);
        await _spaces.LoadAsync();
        _cloud.Extra = (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath != "/v1/private-spaces/claim")
                return null;
            Assert.Equal(System.Net.Http.HttpMethod.Post, request.Method);
            _claims.Add(request.Headers.TryGetValues("X-Tenant-ID", out var values) ? values.Single() : null);
            return ScriptedCloud.Json(_claimAnswer.Body, _claimAnswer.Status);
        };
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
        ["record"] = new JsonObject { ["id"] = id, ["version"] = version, ["schema_version"] = 1, ["updated_at"] = "2026-12-31T10:00:00Z", [type] = resource.DeepClone() },
    }.ToJsonString();

    private static string ListRecord(string id) => Feed("list", id, 1, new JsonObject
    {
        ["id"] = id, ["name"] = "Tasks", ["isDefault"] = true, ["position"] = 0, ["createdUtc"] = "2026-11-01T00:00:00Z",
    });

    private static string TagRecord(string id, string name) => Feed("tag", id, 1, new JsonObject
    {
        ["id"] = id, ["name"] = name, ["createdUtc"] = "2026-12-31T10:00:00Z", ["modifiedUtc"] = "2026-12-31T10:00:00Z",
    });

    /// <summary>A PrivateSpaceConfig as the claim provisions it (pinned, active, kind private).</summary>
    private static JsonObject PrivateConfig(string template = "todelora", JsonArray? categories = null) => new()
    {
        ["id"] = SpaceId, ["template"] = template, ["kind"] = "private", ["name"] = "Todelora", ["tagId"] = TagId,
        ["categories"] = categories ?? new JsonArray(), ["state"] = "active", ["pinned"] = true, ["position"] = 0,
        ["createdUtc"] = "2026-12-31T10:00:00Z", ["modifiedUtc"] = "2026-12-31T10:00:00Z",
    };

    /// <summary>Signs in and turns Cloud Sync on; the claim provisions the Private Space, and the pull brings it.</summary>
    private async Task SyncOnWithPrivateSpaceAsync(JsonObject? config = null)
    {
        _cloud.BootstrapItems = $"[{ListRecord("d")}]";
        _cloud.Changes = $"[{TagRecord(TagId, "Todelora")},{Feed("space_config", SpaceId, 1, config ?? PrivateConfig())}]";
        await _engine.EnableAsync(Tenant);
    }

    // ------------------------------------------------------------------ rules

    [Fact]
    public async Task A_Private_Space_is_never_offered_or_created_on_this_PC()
    {
        await OpenAsync();
        Assert.DoesNotContain(SpaceRules.Templates, t => t.Id == "todelora"); // not in the catalogue
        await Assert.ThrowsAsync<SpaceException>(() => _spaces.EnableAsync("todelora"));
        Assert.Empty(_spaces.Configs);

        var todelora = Assert.Single(SpaceRules.PrivateTemplates);
        Assert.Equal(["product_development", "production_readiness", "marketing_research", "commercial_readiness", "security_infrastructure"], todelora.Categories);
        Assert.True(todelora.Sensitive);
        // A free record never borrows the private template, and a private one never a free template.
        Assert.Null(SpaceRules.TemplateFor(new SpaceConfig { Id = "sp_todelora", Template = "todelora", Kind = "free" }));
        Assert.Null(SpaceRules.TemplateFor(new SpaceConfig { Id = SpaceId, Template = "health", Kind = "private" }));
        Assert.True(SpaceRules.IsPrivate(new SpaceConfig { Id = SpaceId, Template = "todelora" })); // by its id when the kind is missing
    }

    // ------------------------------------------------------------------ claim

    [Fact]
    public async Task Signing_in_claims_in_the_personal_space_once_per_start_and_the_Space_arrives_pinned_by_its_name()
    {
        await OpenAsync();
        await SyncOnWithPrivateSpaceAsync();

        Assert.Equal([Tenant], _claims);
        var claimed = Assert.Single(_engine.PrivateSpaces);
        Assert.Equal(SpaceId, claimed.SpaceConfigId);
        Assert.True(claimed.New);
        var space = _spaces.Find(SpaceId)!;
        Assert.Equal("private", space.Kind);
        Assert.Equal("Todelora", SpaceRules.DisplayName(space));
        Assert.Equal([SpaceId], _spaces.Pinned.Select(c => c.Id)); // next to My Day
        Assert.Equal([SpaceId], _spaces.PrivateSpaces.Select(c => c.Id));
        Assert.Equal(SyncState.Synced, _engine.Status.State);
        Assert.DoesNotContain(Sent, m => m["resource_type"]!.GetValue<string>() == "space_config"); // nothing sent back

        // Idempotent and cheap: not asked again while the app runs; asked again at the next start.
        await _engine.SyncNowAsync();
        Assert.Single(_claims);
        _engine = new CloudSyncEngine(_board, _store, new CloudApi(new Uri("http://127.0.0.1:9/"), _tokens, _cloud), _clock, tags: _tags, spaces: _spaces);
        await _engine.SyncNowAsync();
        Assert.Equal([Tenant, Tenant], _claims);
    }

    /// <summary>The automatic Cloud Sync at sign-in (CloudAutoSync) claims too: in the personal space, in its first run.</summary>
    [Fact]
    public async Task Turning_sync_on_automatically_at_sign_in_claims_the_Private_Spaces()
    {
        await OpenAsync();
        await _store.SetMetaAsync("user_id", "01a209c9-4fe9-7666-a5f5-0000000000aa", CancellationToken.None);
        var claim = _cloud.Extra!;
        _cloud.Extra = (request, body) => request.RequestUri!.AbsolutePath switch
        {
            "/v1/tenants" => ScriptedCloud.Json($$"""{"tenants":[{"id":"{{Tenant}}","type":"personal","name":"Personal","role":"owner"}]}"""),
            "/v1/me/entitlements" => ScriptedCloud.Json("""{"plan":"free","plan_name":"Free","entitlement_state":"active","features":{"sync":true,"sync_write":true}}"""),
            _ => claim(request, body),
        };
        _cloud.BootstrapItems = $"[{ListRecord("d")}]";
        _cloud.Changes = $"[{TagRecord(TagId, "Todelora")},{Feed("space_config", SpaceId, 1, PrivateConfig())}]";
        var account = new CloudAccount(new CloudApi(new Uri("http://127.0.0.1:9/"), _tokens, _cloud), _store);

        var result = await new CloudAutoSync(account, _engine, _store).RunAsync(chosen: true);

        Assert.Equal(AutoSyncOutcome.Enabled, result.Outcome);
        Assert.Equal([Tenant], _claims);
        Assert.Equal([SpaceId], _spaces.PrivateSpaces.Select(c => c.Id));
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict, "PERSONAL_SPACE_REQUIRED")]
    [InlineData(HttpStatusCode.Forbidden, "ENTITLEMENT_REQUIRED")]
    [InlineData(HttpStatusCode.Forbidden, "FORBIDDEN")]
    [InlineData(HttpStatusCode.NotFound, "NOT_FOUND")]
    public async Task Claim_refusals_are_quiet_and_not_repeated_while_the_app_runs(HttpStatusCode status, string code)
    {
        await OpenAsync();
        _claimAnswer = (status, """{"error":{"code":"CODE","message":"refused"}}""".Replace("CODE", code));
        _cloud.BootstrapItems = $"[{ListRecord("d")}]";
        await _engine.EnableAsync(Tenant);
        await _engine.SyncNowAsync();

        Assert.Single(_claims);
        Assert.Equal(SyncState.Synced, _engine.Status.State);
        Assert.Empty(await _store.IssuesAsync(CancellationToken.None));
        Assert.Empty(_engine.PrivateSpaces);
        Assert.Empty(_spaces.Configs);
    }

    [Fact]
    public async Task A_server_error_on_the_claim_does_not_stop_the_sync_and_is_retried()
    {
        await OpenAsync();
        _claimAnswer = (HttpStatusCode.ServiceUnavailable, """{"error":{"code":"UNAVAILABLE","message":"later"}}""");
        _cloud.BootstrapItems = $"[{ListRecord("d")}]";
        await _engine.EnableAsync(Tenant);
        Assert.Equal(SyncState.Synced, _engine.Status.State);

        Assert.Single(_claims);

        _claimAnswer = (HttpStatusCode.OK, """{"private_spaces":[],"conflicts":0}""");
        await _engine.SyncNowAsync(); // tried again
        await _engine.SyncNowAsync(); // not again once it succeeded
        Assert.Equal([Tenant, Tenant], _claims);
    }

    // ------------------------------------------------------------------ owner controls

    [Fact]
    public async Task Owner_controls_are_patches_that_never_change_template_kind_or_tag()
    {
        await OpenAsync();
        await SyncOnWithPrivateSpaceAsync();
        var home = await _spaces.EnableAsync("home");
        await _engine.SyncNowAsync();
        _cloud.Pushes.Clear();

        await _spaces.RenameAsync(SpaceId, "Company");
        await _spaces.MoveAsync(home.Id, -1); // reorder: home before the Private Space
        await _spaces.SetPinnedAsync(SpaceId, false);
        await _spaces.SetPinnedAsync(SpaceId, true);
        await _spaces.DisableAsync(SpaceId); // archive
        Assert.DoesNotContain(_spaces.Pinned, c => c.Id == SpaceId);
        Assert.Single(_spaces.PrivateSpaces); // still listed, to restore
        await _spaces.RestoreAsync(SpaceId);
        await _engine.SyncNowAsync();

        var space = _spaces.Find(SpaceId)!;
        Assert.Equal("Company", SpaceRules.DisplayName(space));
        Assert.Equal(SpaceRules.Active, space.State);
        Assert.True(space.Pinned);
        Assert.Equal(("todelora", "private", TagId), (space.Template, space.Kind, space.TagId));
        var mutations = Sent.Where(m => m["resource_type"]!.GetValue<string>() == "space_config" && m["resource_id"]!.GetValue<string>() == SpaceId).ToList();
        Assert.NotEmpty(mutations);
        Assert.All(mutations, m =>
        {
            Assert.Equal("patch", m["action"]!.GetValue<string>());
            Assert.Equal("todelora", m["changes"]!["template"]!.GetValue<string>());
            Assert.Equal("private", m["changes"]!["kind"]!.GetValue<string>());
            Assert.Equal(TagId, m["changes"]!["tagId"]!.GetValue<string>());
        });
        Assert.Equal(0, await _store.PendingCountAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_private_configuration_the_cloud_does_not_have_is_never_sent_as_a_create()
    {
        await OpenAsync();
        _cloud.BootstrapItems = $"[{ListRecord("d")}]";
        await _engine.EnableAsync(Tenant);
        // A private record without a cloud version (as after a restore of an old backup): kept here, never created.
        var orphan = new SpaceConfig { Id = SpaceId, Template = "todelora", Kind = "private", TagId = TagId, State = SpaceRules.Active, Pinned = true };
        var changes = new SpaceChangeSet();
        changes.UpsertConfigs.Add(orphan);
        await _spaces.ApplyRemoteAsync(changes, []);
        await _spaces.RenameAsync(SpaceId, "Mine"); // queued like any edit
        _cloud.Pushes.Clear();

        await _engine.SyncNowAsync();

        Assert.DoesNotContain(Sent, m => m["resource_type"]!.GetValue<string>() == "space_config");
        Assert.Equal(0, await _store.PendingCountAsync(CancellationToken.None));
        Assert.Equal("Mine", SpaceRules.DisplayName(_spaces.Find(SpaceId)!));

        // Turning Cloud Sync on again (bootstrap) does not queue it either.
        await _store.SetMetaAsync("cursor", null, CancellationToken.None);
        await _engine.EnableAsync(Tenant);
        Assert.DoesNotContain(Sent, m => m["resource_type"]!.GetValue<string>() == "space_config");
    }

    [Fact]
    public async Task Deleting_a_Private_Space_sends_the_delete_and_keeps_its_tasks_and_tag()
    {
        await OpenAsync();
        await SyncOnWithPrivateSpaceAsync();
        var task = await _spaces.AddNewTaskAsync(SpaceId, "Ship the Windows release");
        await _engine.SyncNowAsync();
        _cloud.Pushes.Clear();

        await _spaces.DeleteAsync(SpaceId);
        await _engine.SyncNowAsync();

        var delete = Assert.Single(Sent);
        Assert.Equal(("space_config", "delete"), (delete["resource_type"]!.GetValue<string>(), delete["action"]!.GetValue<string>()));
        Assert.Null(_spaces.Find(SpaceId));
        Assert.NotNull(_board.FindTask(task.Id));
        Assert.NotNull(_tags.Find(TagId));
        Assert.False(_spaces.IsSensitive(task.Id)); // no longer in a Private Space
    }

    // ------------------------------------------------------------------ tasks and privacy

    [Fact]
    public async Task Its_tasks_are_ordinary_tasks_counted_once_and_kept_private()
    {
        await OpenAsync();
        var categories = new JsonArray(new JsonObject { ["key"] = "product_development", ["tagId"] = "tg_product" });
        _cloud.BootstrapItems = $"[{ListRecord("d")}]";
        _cloud.Changes = $"[{TagRecord(TagId, "Todelora")},{TagRecord("tg_product", "Todelora: Product development")},{Feed("space_config", SpaceId, 1, PrivateConfig(categories: categories))}]";
        await _engine.EnableAsync(Tenant);

        var inSpace = await _spaces.AddNewTaskAsync(SpaceId, "Plan the launch", "product_development", configure: t => { t.DueDate = Today; t.MyDayDate = Today; });
        var categoryOnly = await _board.AddTaskAsync(_board.DefaultList.Id, "Review the roadmap");
        await _tags.SetTagAsync(TagRules.Task, [categoryOnly.Id], "tg_product", true);
        var other = await _board.AddTaskAsync(_board.DefaultList.Id, "Buy milk");

        // One canonical task: in its list, in My Day, and in the Space, once.
        Assert.Equal(3, _board.Tasks.Count);
        Assert.Single(_spaces.TasksOf(SpaceId), t => t.Id == inSpace.Id);
        Assert.Equal(1, SpaceDashboard.Compute(_spaces, _spaces.Find(SpaceId)!, Today).Metrics.Single(m => m.Label == "Open").Value);
        Assert.Equal(_board.DefaultList.Id, inSpace.ListId);
        Assert.Contains(SpaceRules.CategoryName("product_development"), SpaceDashboard.Compute(_spaces, _spaces.Find(SpaceId)!, Today).Categories.Select(c => c.Label));

        // Kept out of notification previews, usage statistics and suggestions (like Health), also when archived.
        Assert.True(_spaces.IsSensitive(inSpace.Id));
        Assert.True(_spaces.IsSensitive(categoryOnly.Id));
        Assert.False(_spaces.IsSensitive(other.Id));
        await _spaces.DisableAsync(SpaceId);
        Assert.True(_spaces.IsSensitive(inSpace.Id));
    }

    [Fact]
    public async Task Export_holds_the_Space_tasks_with_their_lists_and_imports_again()
    {
        await OpenAsync();
        await SyncOnWithPrivateSpaceAsync();
        var inSpace = await _spaces.AddNewTaskAsync(SpaceId, "Write the runbook");
        await _board.AddTaskAsync(_board.DefaultList.Id, "Not in the Space");

        var data = _spaces.ExportData(SpaceId);

        Assert.Equal([inSpace.Id], data.Tasks.Select(t => t.Id));
        Assert.Equal([inSpace.ListId], data.Lists.Select(l => l.Id));
        var plan = TodoTransfer.PrepareImport(TodoTransfer.ExportJson(data, Start), new TodoData());
        Assert.True(plan.Ok, string.Join("; ", plan.Errors));
        Assert.Single(plan.Data!.Tasks);
    }

    [Fact]
    public async Task A_Private_Space_of_an_unknown_template_stays_readable_synced_and_deletable()
    {
        await OpenAsync();
        await SyncOnWithPrivateSpaceAsync(PrivateConfig(template: "founder_v2"));
        var task = await _board.AddTaskAsync(_board.DefaultList.Id, "Later template task");
        await _tags.SetTagAsync(TagRules.Task, [task.Id], TagId, true);

        var space = _spaces.Find(SpaceId)!;
        Assert.False(SpaceRules.IsKnown(space));
        Assert.Equal([SpaceId], _spaces.Pinned.Select(c => c.Id)); // shown by its name
        Assert.Equal("Todelora", SpaceRules.DisplayName(space));
        Assert.Single(_spaces.TasksOf(SpaceId));
        Assert.True(_spaces.IsSensitive(task.Id)); // private whatever the template
        await Assert.ThrowsAsync<SpaceException>(() => _spaces.RenameAsync(SpaceId, "x")); // read-only

        _cloud.Pushes.Clear();
        await _spaces.DeleteAsync(SpaceId);
        await _engine.SyncNowAsync();
        Assert.Contains(Sent, m => m["resource_type"]!.GetValue<string>() == "space_config" && m["action"]!.GetValue<string>() == "delete");
    }
}
