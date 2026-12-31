using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using HeyGenda.Core.Cloud;
using HeyGenda.Core.Cloud.Adaptive;
using HeyGenda.Core.Tasks;
using HeyGenda.Persistence;

namespace HeyGenda.Tests;

/// <summary>
/// Adaptive sync on Windows (BL-098; backend ADR 0009, docs/runbooks/adaptive-sync.md): policy and fallback, edit-time
/// stamping and composition, automatic task resolution, the event stream parser and backoff, and the driver against a
/// scripted server, including an older server that knows none of it.
/// </summary>
public sealed class AdaptiveSyncTests : IAsyncDisposable
{
    private const string Tenant = "01a209c9-4fe9-7666-a5f5-145014a54198";
    private static readonly DateTimeOffset Start = new(2026, 12, 31, 10, 0, 0, TimeSpan.Zero);
    private readonly ScriptedCloud _cloud = new();
    private readonly MemoryTokens _tokens = new() { Access = "token", Refresh = "refresh" };
    private readonly FixedClock _clock = new(Start);
    private SqliteTaskStore _store = null!;
    private TaskBoard _board = null!;
    private CloudSyncEngine _engine = null!;
    private CloudApi _api = null!;

    private async Task Start_()
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("heygenda-adaptive-").FullName, "todo.db");
        _store = new SqliteTaskStore(path);
        await _store.InitializeAsync();
        _board = new TaskBoard(_store, _clock, TimeZoneInfo.Utc);
        await _board.LoadAsync();
        _api = new CloudApi(new Uri("http://127.0.0.1:9/"), _tokens, _cloud);
        _engine = new CloudSyncEngine(_board, _store, _api, _clock);
    }

    public async ValueTask DisposeAsync()
    {
        if (_store is not null)
            await _store.DisposeAsync();
    }

    private static string ListRecord(string id, long version) => Feed("list", id, version, new JsonObject
    {
        ["id"] = id, ["name"] = "Tasks", ["isDefault"] = true, ["position"] = 0, ["createdUtc"] = "2026-11-01T00:00:00Z",
    });

    private static JsonObject TaskJson(string id, string title, string notes = "") => new()
    {
        ["id"] = id, ["listId"] = "d", ["title"] = title, ["notes"] = notes, ["completed"] = false, ["important"] = false, ["position"] = 1,
        ["createdUtc"] = "2026-11-01T00:00:00Z", ["modifiedUtc"] = "2026-11-01T00:00:00Z",
    };

    private static string Feed(string type, string id, long version, JsonObject resource) => new JsonObject
    {
        ["resource_type"] = type, ["action"] = "upsert", ["resource_id"] = id,
        ["record"] = new JsonObject { ["id"] = id, ["version"] = version, ["schema_version"] = 1, ["updated_at"] = "2026-11-20T00:00:00Z", [type] = resource },
    }.ToJsonString();

    private IEnumerable<JsonObject> Sent => _cloud.Pushes.SelectMany(p => p["mutations"]!.AsArray().OfType<JsonObject>());

    private async Task EnabledWithTaskAsync(string title = "Shared")
    {
        await Start_();
        _cloud.BootstrapItems = $"[{ListRecord("d", 1)},{Feed("task", "t1", 3, TaskJson("t1", title))}]";
        await _engine.EnableAsync(Tenant);
        _cloud.Pushes.Clear();
        _cloud.Paths.Clear();
    }

    private static JsonObject Policy(string state = "single_device", int sync = 900, int heartbeat = 300, int min = 0, int max = 0, string channel = "none",
        string expires = "2026-12-31T10:05:00Z") => new()
    {
        ["mode"] = "adaptive", ["state"] = state, ["sync_interval_seconds"] = sync, ["heartbeat_interval_seconds"] = heartbeat,
        ["lease_seconds"] = 720, ["upload_debounce_min_ms"] = min, ["upload_debounce_max_ms"] = max, ["channel"] = channel,
        ["conflict_interval_seconds"] = 30, ["conflict_boost_seconds"] = 600, ["expires_at"] = expires,
    };

    private static HeartbeatResult Heartbeat(JsonObject policy, bool adaptive = true, bool auto = true, bool events = false, string serverTime = "2026-12-31T10:00:00Z",
        bool? pending = null)
    {
        var body = new JsonObject
        {
            ["server_time"] = serverTime,
            ["capabilities"] = new JsonObject { ["adaptive"] = adaptive, ["auto_resolve"] = auto, ["events"] = events },
            ["preference"] = new JsonObject { ["mode"] = "adaptive", ["interval_minutes"] = 15 },
            ["policy"] = policy, ["foreground_devices"] = 1,
        };
        if (pending is not null)
            body["changes_pending"] = pending;
        return HeartbeatResult.Parse(body)!;
    }

    // ------------------------------------------------------------------ policy

    [Fact]
    public void Without_a_heartbeat_or_with_an_older_server_the_existing_schedule_stays()
    {
        var schedule = new AdaptiveSchedule(TimeSpan.FromMinutes(5));
        Assert.Equal(TimeSpan.FromMinutes(5), schedule.SyncInterval(Start));
        Assert.Equal(AdaptiveSchedule.LegacyUploadDelay, schedule.UploadDelay(Start, new Random(1)));
        Assert.False(schedule.WantsEvents(Start));

        schedule.Unsupported(Start);
        Assert.False(schedule.Supported);
        Assert.Equal(TimeSpan.FromMinutes(5), schedule.SyncInterval(Start));
        Assert.Equal(AdaptiveSchedule.UnsupportedProbe, schedule.HeartbeatInterval(Start));

        // Switched off on the server: the plain policy is ignored, the existing schedule stays.
        schedule.Apply(Heartbeat(Policy(sync: 900), adaptive: false, auto: false), Start, Start);
        Assert.Null(schedule.Active(Start));
        Assert.Equal(TimeSpan.FromMinutes(5), schedule.SyncInterval(Start));
        Assert.Equal(AdaptiveSchedule.DisabledProbe, schedule.HeartbeatInterval(Start));
    }

    [Fact]
    public void One_device_batches_at_the_interval_and_several_devices_debounce_uploads()
    {
        var schedule = new AdaptiveSchedule(TimeSpan.FromMinutes(5));
        schedule.Apply(Heartbeat(Policy()), Start, Start);
        Assert.Equal(TimeSpan.FromMinutes(15), schedule.SyncInterval(Start));
        Assert.Null(schedule.UploadDelay(Start, new Random(1))); // 0/0: batch until the interval
        Assert.Equal(TimeSpan.FromMinutes(5), schedule.HeartbeatInterval(Start));
        Assert.False(schedule.WantsEvents(Start));

        schedule.Apply(Heartbeat(Policy("multi_device", min: 2000, max: 4000, channel: "events"), events: true), Start, Start);
        var random = new Random(7);
        for (var i = 0; i < 50; i++)
        {
            var delay = schedule.UploadDelay(Start, random)!.Value;
            Assert.InRange(delay.TotalMilliseconds, 2000, 4000);
        }

        Assert.True(schedule.WantsEvents(Start));
        schedule.BlockEvents(Start.AddMinutes(10)); // 429 or 404 on the stream: heartbeat only
        Assert.False(schedule.WantsEvents(Start));
    }

    [Fact]
    public void The_policy_expires_and_the_conflict_boost_ends_by_itself()
    {
        var schedule = new AdaptiveSchedule(TimeSpan.FromMinutes(5));
        schedule.Apply(Heartbeat(Policy(expires: "2026-12-31T10:05:00Z")), Start, Start);
        Assert.NotNull(schedule.Active(Start.AddMinutes(4)));
        Assert.Null(schedule.Active(Start.AddMinutes(5)));
        Assert.Equal(TimeSpan.FromMinutes(5), schedule.SyncInterval(Start.AddMinutes(6)));

        schedule.Apply(Heartbeat(Policy(expires: "2026-12-31T11:00:00Z")), Start, Start);
        schedule.Boost(SyncHint.Parse(new JsonObject { ["pull_now"] = true, ["interval_seconds"] = 30, ["duration_seconds"] = 600 })!, Start);
        Assert.Equal(TimeSpan.FromSeconds(30), schedule.SyncInterval(Start.AddMinutes(9)));
        Assert.Equal(TimeSpan.FromMinutes(15), schedule.SyncInterval(Start.AddMinutes(10)));
    }

    [Fact]
    public void Server_time_corrects_the_clock_offset_with_half_the_round_trip_and_shifts_the_expiry()
    {
        var schedule = new AdaptiveSchedule(TimeSpan.FromMinutes(5));
        // This PC is 3 minutes behind; the request took 2 s.
        var sent = Start;
        var received = Start.AddSeconds(2);
        schedule.Apply(Heartbeat(Policy(expires: "2026-12-31T10:08:01Z"), serverTime: "2026-12-31T10:03:01Z"), sent, received);
        Assert.Equal(TimeSpan.FromMinutes(3), schedule.ClockOffset);
        Assert.Equal(Start.AddMinutes(3), schedule.Corrected(Start));
        Assert.NotNull(schedule.Active(Start.AddMinutes(4)));
        Assert.Null(schedule.Active(Start.AddMinutes(5).AddSeconds(2)));
    }

    [Fact]
    public void The_preference_defaults_to_adaptive_every_15_minutes()
    {
        Assert.Equal(SyncPreference.Default, SyncPreference.Parse(null));
        Assert.Equal(SyncPreference.Default, SyncPreference.Parse(new JsonObject { ["mode"] = "Weird", ["intervalMinutes"] = 7 }));
        var realtime = SyncPreference.Parse(new JsonObject { ["mode"] = "Realtime", ["intervalMinutes"] = 60 });
        Assert.Equal(new SyncPreference(SyncMode.Realtime, 60), realtime);
        Assert.Equal("""{"mode":"Realtime","intervalMinutes":60}""", realtime.ToJson().ToJsonString());
    }

    // ------------------------------------------------------------------ event stream

    [Fact]
    public void The_event_parser_reads_events_retry_and_skips_keepalives()
    {
        var parser = new SseParser();
        var events = new List<SseEvent>();
        foreach (var line in "retry: 10000\nevent: ready\ndata: {}\n\n: keepalive\n\nevent: changes\ndata: {\ndata: }\n\nevent: policy\n\ndata:x\n\n".Split('\n'))
        {
            if (parser.Feed(line) is { } ev)
                events.Add(ev);
        }

        Assert.Equal(["ready", "changes", "policy", "message"], events.Select(e => e.Type));
        Assert.Equal("{}", events[0].Data);
        Assert.Equal("{\n}", events[1].Data);
        Assert.Equal("x", events[3].Data);
        Assert.Equal(TimeSpan.FromSeconds(10), parser.Retry);
    }

    [Fact]
    public void Reconnects_back_off_exponentially_with_jitter_and_a_cap()
    {
        var backoff = new ReconnectBackoff();
        var random = new Random(3);
        var expected = new[] { 10, 20, 40, 80, 160, 300, 300 };
        foreach (var full in expected)
            Assert.InRange(backoff.Next(random).TotalSeconds, full * 0.5, full);
        backoff.Reset();
        Assert.InRange(backoff.Next(random).TotalSeconds, 5, 10);
    }

    private static HttpResponseMessage Stream(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/event-stream") };

    [Fact]
    public async Task The_stream_hands_over_events_and_reports_how_it_ended()
    {
        await Start_();
        var stream = new SyncEventStream(_api);
        string? accept = null;
        string? tenant = null;
        _cloud.Extra = (request, _) =>
        {
            accept = request.Headers.Accept.ToString();
            tenant = request.Headers.GetValues("X-Tenant-ID").Single();
            return Stream("retry: 10000\nevent: ready\ndata: {}\n\n: keepalive\n\nevent: changes\ndata: {}\n\n");
        };
        var seen = new List<string>();
        Assert.Equal(StreamEnd.Ended, await stream.RunOnceAsync(Tenant, e => { seen.Add(e.Type); return Task.CompletedTask; }, CancellationToken.None));
        Assert.Equal(["ready", "changes"], seen);
        Assert.Equal("text/event-stream", accept);
        Assert.Equal(Tenant, tenant);

        _cloud.Extra = (_, _) => Stream("event: ready\ndata: {}\n\nevent: revoked\ndata: {}\n\n");
        Assert.Equal(StreamEnd.Revoked, await stream.RunOnceAsync(Tenant, _ => Task.CompletedTask, CancellationToken.None));

        _cloud.Extra = (_, _) =>
        {
            var r = ScriptedCloud.Json("""{"error":{"code":"SYNC_EVENTS_LIMIT","message":"Too many"}}""", HttpStatusCode.TooManyRequests);
            r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(60));
            return r;
        };
        Assert.Equal(StreamEnd.Limited, await stream.RunOnceAsync(Tenant, _ => Task.CompletedTask, CancellationToken.None));
        Assert.Equal(TimeSpan.FromSeconds(60), stream.RetryAfter);

        _cloud.Extra = (_, _) => ScriptedCloud.Json("""{"error":{"code":"SYNC_EVENTS_UNAVAILABLE","message":"no"}}""", HttpStatusCode.NotFound);
        Assert.Equal(StreamEnd.Unavailable, await stream.RunOnceAsync(Tenant, _ => Task.CompletedTask, CancellationToken.None));

        // An older server: the route does not exist.
        _cloud.Extra = null;
        Assert.Equal(StreamEnd.Unavailable, await stream.RunOnceAsync(Tenant, _ => Task.CompletedTask, CancellationToken.None));

        _cloud.Extra = (_, _) => Stream(": keepalive\n\n"); // closed before ready
        Assert.Equal(StreamEnd.Failed, await stream.RunOnceAsync(Tenant, _ => Task.CompletedTask, CancellationToken.None));
    }

    // ------------------------------------------------------------------ edit times

    [Fact]
    public void Changed_keys_name_fields_and_collection_items_but_not_reminder_delivery()
    {
        var before = new JsonObject
        {
            ["title"] = "A", ["notes"] = "", ["modifiedUtc"] = "1",
            ["subtasks"] = new JsonArray(new JsonObject { ["id"] = "s1", ["title"] = "one" }, new JsonObject { ["id"] = "s2", ["title"] = "two" }),
            ["reminders"] = new JsonArray(new JsonObject { ["id"] = "r1", ["at"] = "x" }),
        };
        var after = (JsonObject)before.DeepClone();
        after["title"] = "B";
        after["modifiedUtc"] = "2";
        after["subtasks"]![1]!["title"] = "TWO";
        after["subtasks"]!.AsArray().Add(new JsonObject { ["id"] = "s3", ["title"] = "three" });
        after["reminders"]![0]!["deliveredFor"] = "x";
        Assert.Equal(["title", "subtasks/s2", "subtasks/s3", "*"], TaskEditClocks.ChangedKeys(before, after));
        Assert.Equal(["*"], TaskEditClocks.ChangedKeys(null, after));
        Assert.Equal(["*"], TaskEditClocks.ChangedKeys(before, null));
        after = (JsonObject)before.DeepClone();
        after["reminders"]![0]!["dismissed"] = true;
        Assert.Empty(TaskEditClocks.ChangedKeys(before, after));
    }

    [Fact]
    public async Task Old_servers_get_exactly_the_old_mutations()
    {
        await EnabledWithTaskAsync();
        await _board.UpdateTaskAsync("t1", t => t.Title = "Renamed");
        await _engine.SyncNowAsync();
        var patch = Sent.Single();
        Assert.Null(patch["conflict_policy"]);
        Assert.Null(patch["edited_at"]);
        Assert.True(patch["changes"]!.AsObject().ContainsKey("important")); // the whole copy, as before
    }

    [Fact]
    public async Task Edits_keep_their_own_times_through_coalescing_and_retries()
    {
        await EnabledWithTaskAsync();
        _engine.AutoResolve = true;
        _engine.ClockOffset = TimeSpan.FromSeconds(90); // this PC is 90 s behind the server
        var t1 = Start.AddMinutes(1);
        _clock.UtcNow = t1;
        await _board.UpdateTaskAsync("t1", t => t.Title = "Renamed");
        var t2 = Start.AddMinutes(7);
        _clock.UtcNow = t2;
        await _board.UpdateTaskAsync("t1", t => t.Notes = "Bring the receipt");

        _cloud.Offline = true;
        await _engine.SyncNowAsync();
        _cloud.Offline = false;
        _clock.UtcNow = Start.AddMinutes(30); // sent much later: the edit times stay the original ones
        await _engine.SyncNowAsync();

        var patch = Sent.Single();
        Assert.Equal("auto", patch["conflict_policy"]!.GetValue<string>());
        Assert.Equal(TaskEditClocks.Format(t2.AddSeconds(90)), patch["edited_at"]!.GetValue<string>());
        var fields = patch["field_edited_at"]!.AsObject();
        Assert.Equal(TaskEditClocks.Format(t1.AddSeconds(90)), fields["title"]!.GetValue<string>());
        Assert.Equal(TaskEditClocks.Format(t2.AddSeconds(90)), fields["notes"]!.GetValue<string>());
        // Only what changed here: an unchanged field must never overwrite a newer edit from another device.
        var changes = patch["changes"]!.AsObject();
        Assert.Equal(["modifiedUtc", "notes", "title"], changes.Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.False(changes.ContainsKey("important"));
        Assert.Empty(await _engine.EditClocks.ForAsync("t1", CancellationToken.None)); // acknowledged: forgotten
    }

    [Fact]
    public async Task A_retry_after_a_lost_answer_sends_the_same_mutation_and_times()
    {
        await EnabledWithTaskAsync();
        _engine.AutoResolve = true;
        await _board.UpdateTaskAsync("t1", t => t.Title = "Renamed");
        var calls = 0;
        _cloud.PushResponder = request => ++calls == 1 ? throw new HttpRequestException("lost") : ScriptedCloud.AppliedAll(request);
        await _engine.SyncNowAsync();
        _clock.UtcNow = Start.AddMinutes(5);
        await _engine.SyncNowAsync();
        var both = Sent.ToList();
        Assert.Equal(2, both.Count);
        Assert.Equal(both[0]["mutation_id"]!.GetValue<string>(), both[1]["mutation_id"]!.GetValue<string>());
        Assert.Equal(both[0]["edited_at"]!.GetValue<string>(), both[1]["edited_at"]!.GetValue<string>());
        Assert.Equal(both[0]["field_edited_at"]!.ToJsonString(), both[1]["field_edited_at"]!.ToJsonString());
    }

    [Fact]
    public async Task Edit_times_survive_a_restart()
    {
        await EnabledWithTaskAsync();
        var t1 = Start.AddMinutes(2);
        _clock.UtcNow = t1;
        await _board.UpdateTaskAsync("t1", t => t.Title = "Renamed");
        await _engine.EditClocks.PersistAsync();

        var restarted = new CloudSyncEngine(_board, _store, _api, _clock) { AutoResolve = true };
        _clock.UtcNow = Start.AddHours(3);
        await restarted.SyncNowAsync();
        Assert.Equal(TaskEditClocks.Format(t1), Sent.Single()["field_edited_at"]!["title"]!.GetValue<string>());
    }

    // ------------------------------------------------------------------ automatic resolution

    private Func<JsonObject, HttpResponseMessage> Answer(Func<JsonObject, JsonObject> result, JsonObject? hint = null) => request =>
    {
        _cloud.PushResponder = null;
        var m = request["mutations"]!.AsArray()[0]!.AsObject();
        var body = new JsonObject { ["results"] = new JsonArray(result(m)) };
        if (hint is not null)
            body["sync_hint"] = hint;
        return ScriptedCloud.Json(body.ToJsonString());
    };

    [Fact]
    public async Task A_merged_task_is_applied_as_the_server_has_it_without_a_copy_or_an_issue()
    {
        await EnabledWithTaskAsync();
        _engine.AutoResolve = true;
        SyncHint? hint = null;
        _engine.SyncHintReceived += h => hint = h;
        await _board.UpdateTaskAsync("t1", t => t.Title = "Mine");
        _cloud.PushResponder = Answer(m => new JsonObject
        {
            ["mutation_id"] = m["mutation_id"]!.GetValue<string>(), ["status"] = "applied", ["resolution"] = "merged",
            ["superseded_fields"] = new JsonArray("notes"),
            ["record"] = new JsonObject { ["id"] = "t1", ["version"] = 5, ["schema_version"] = 1, ["task"] = TaskJson("t1", "Mine", "From the phone") },
        }, new JsonObject { ["pull_now"] = true, ["interval_seconds"] = 30, ["duration_seconds"] = 600 });

        await _engine.SyncNowAsync();

        var task = _board.FindTask("t1")!;
        Assert.Equal("Mine", task.Title);
        Assert.Equal("From the phone", task.Notes);
        Assert.Single(_board.Tasks);
        Assert.Empty(await _store.IssuesAsync(CancellationToken.None));
        Assert.Equal(0, await _store.PendingCountAsync(CancellationToken.None));
        Assert.Equal(5, (await _store.VersionsAsync(CancellationToken.None))[("task", "t1")].Version);
        Assert.Equal(new SyncHint(true, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(10)), hint);
        Assert.Single(_cloud.Paths, p => p.StartsWith("/v1/sync/changes", StringComparison.Ordinal)); // pulled once, no loop
    }

    [Fact]
    public async Task A_task_deleted_elsewhere_is_deleted_here_too()
    {
        await EnabledWithTaskAsync();
        _engine.AutoResolve = true;
        await _board.UpdateTaskAsync("t1", t => t.Title = "Mine");
        _cloud.PushResponder = Answer(m => new JsonObject
        {
            ["mutation_id"] = m["mutation_id"]!.GetValue<string>(), ["status"] = "applied", ["resolution"] = "deleted", ["current_deleted"] = true,
        });

        await _engine.SyncNowAsync();

        Assert.Null(_board.FindTask("t1"));
        Assert.Empty(_board.Tasks);
        Assert.Empty(await _store.IssuesAsync(CancellationToken.None));
        Assert.Equal(0, await _store.PendingCountAsync(CancellationToken.None));
    }

    [Fact]
    public async Task An_edit_made_while_the_push_was_on_its_way_is_kept_and_sent_next()
    {
        await EnabledWithTaskAsync();
        _engine.AutoResolve = true;
        await _board.UpdateTaskAsync("t1", t => t.Title = "First");
        _cloud.PushResponder = request =>
        {
            _cloud.PushResponder = null;
            // The user edits again before the answer arrives (UI thread in the app; simulated here).
            _board.UpdateTaskAsync("t1", t => t.Notes = "Later").GetAwaiter().GetResult();
            var m = request["mutations"]!.AsArray()[0]!.AsObject();
            return ScriptedCloud.Json(new JsonObject
            {
                ["results"] = new JsonArray(new JsonObject
                {
                    ["mutation_id"] = m["mutation_id"]!.GetValue<string>(), ["status"] = "applied", ["resolution"] = "merged",
                    ["record"] = new JsonObject { ["id"] = "t1", ["version"] = 6, ["task"] = TaskJson("t1", "First") },
                }),
            }.ToJsonString());
        };

        await _engine.SyncNowAsync();

        Assert.Equal("Later", _board.FindTask("t1")!.Notes); // not overwritten by the record
        var second = Sent.Last();
        Assert.Equal(6, second["base_version"]!.GetValue<long>());
        Assert.Equal("Later", second["changes"]!["notes"]!.GetValue<string>());
        Assert.False(second["changes"]!.AsObject().ContainsKey("title"));
        Assert.True(second["field_edited_at"]!.AsObject().ContainsKey("notes"));
    }

    [Fact]
    public async Task Other_types_keep_version_conflicts()
    {
        await EnabledWithTaskAsync();
        _engine.AutoResolve = true;
        var list = _board.Lists.Single();
        await _board.UpdateListAsync(list.Id, l => l.Name = "Home");
        await _engine.SyncNowAsync();
        var listPatch = Sent.Single(m => m["resource_type"]!.GetValue<string>() == "list");
        Assert.Null(listPatch["conflict_policy"]);
    }

    // ------------------------------------------------------------------ driver against a scripted server

    private (AdaptiveSyncDriver Driver, List<JsonObject> Beats, Func<int> Syncs) Driver(Func<JsonObject, HttpResponseMessage>? heartbeat)
    {
        var beats = new List<JsonObject>();
        _cloud.Extra = (request, body) =>
        {
            if (request.RequestUri!.AbsolutePath != "/v1/sync/heartbeat")
                return null;
            Assert.Equal(Tenant, request.Headers.GetValues("X-Tenant-ID").Single());
            var json = JsonNode.Parse(body!)!.AsObject();
            beats.Add(json);
            return heartbeat?.Invoke(json) ?? ScriptedCloud.Json("""{"error":{"code":"NOT_FOUND","message":"no"}}""", HttpStatusCode.NotFound);
        };
        var syncs = 0;
        var driver = new AdaptiveSyncDriver(_engine, _store, _api, _clock, async () => { syncs++; await _engine.SyncNowAsync(); }, TimeSpan.FromMinutes(5), new Random(1));
        return (driver, beats, () => syncs);
    }

    private static HttpResponseMessage Beat(JsonObject policy, bool pending = false, bool events = false) => ScriptedCloud.Json(new JsonObject
    {
        ["server_time"] = "2026-12-31T10:00:00Z",
        ["capabilities"] = new JsonObject { ["adaptive"] = true, ["auto_resolve"] = true, ["events"] = events },
        ["preference"] = new JsonObject { ["mode"] = "adaptive", ["interval_minutes"] = 15 },
        ["policy"] = policy, ["foreground_devices"] = 1, ["changes_pending"] = pending,
    }.ToJsonString());

    [Fact]
    public async Task With_an_older_server_the_driver_keeps_the_existing_schedule()
    {
        await EnabledWithTaskAsync();
        var (driver, beats, syncs) = Driver(null);
        driver.Start(loop: false);
        await driver.TickAsync();
        Assert.Single(beats);
        Assert.Equal(1, syncs());
        Assert.False(driver.Schedule.Supported);
        Assert.False(_engine.AutoResolve);
        Assert.Equal(Start.AddMinutes(5), driver.NextSync);
        driver.LocalChange();
        Assert.Equal(Start.AddSeconds(4), driver.NextUpload);
        _clock.UtcNow = Start.AddMinutes(1);
        await driver.TickAsync();
        Assert.Single(beats); // re-probed only after an hour
        Assert.Equal(2, syncs());
    }

    [Fact]
    public async Task The_driver_sends_heartbeats_obeys_the_policy_and_pulls_when_changes_are_pending()
    {
        await EnabledWithTaskAsync();
        var pending = false;
        var (driver, beats, syncs) = Driver(_ => Beat(Policy(expires: "2026-12-31T11:00:00Z"), pending));
        driver.Start(loop: false);
        await driver.TickAsync();
        Assert.Equal("foreground", beats[0]["state"]!.GetValue<string>());
        Assert.Equal("c2", beats[0]["cursor"]!.GetValue<string>());
        Assert.True(beats[0]["instance"]!.GetValue<string>().Length <= 64);
        Assert.True(_engine.AutoResolve);
        Assert.Equal(1, syncs());
        Assert.Equal(Start.AddMinutes(15), driver.NextSync);

        driver.LocalChange(); // one device: batched until the interval
        Assert.Null(driver.NextUpload);
        _clock.UtcNow = Start.AddMinutes(5);
        pending = true;
        await driver.TickAsync(); // heartbeat due: the feed has something, so sync now
        Assert.Equal(2, beats.Count);
        Assert.Equal(2, syncs());

        pending = false;
        _clock.UtcNow = Start.AddMinutes(6);
        await driver.OnEventAsync(new SseEvent("policy", "{}", null));
        await driver.TickAsync();
        Assert.Equal(3, beats.Count);
        await driver.OnEventAsync(new SseEvent("changes", "{}", null));
        await driver.TickAsync();
        Assert.Equal(3, syncs());

        driver.Backgrounded();
        await Task.Delay(50);
        Assert.Equal("background", beats.Last()["state"]!.GetValue<string>());
        Assert.Null(beats.Last()["cursor"]);
        var before = beats.Count;
        _clock.UtcNow = Start.AddMinutes(20);
        await driver.TickAsync();
        Assert.Equal(before, beats.Count); // no heartbeat in the background
        driver.Activated(restored: true);
        await driver.TickAsync();
        Assert.Equal("foreground", beats.Last()["state"]!.GetValue<string>());
        driver.Stop();
        Assert.False(_engine.AutoResolve);
    }

    [Fact]
    public async Task Several_devices_debounce_uploads_and_a_heartbeat_over_the_limit_waits()
    {
        await EnabledWithTaskAsync();
        var limited = false;
        var (driver, beats, _) = Driver(_ =>
        {
            if (!limited)
                return Beat(Policy("multi_device", min: 2000, max: 4000, expires: "2026-12-31T11:00:00Z"));
            var r = ScriptedCloud.Json("""{"error":{"code":"RATE_LIMITED","message":"slow down"}}""", HttpStatusCode.TooManyRequests);
            r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(40));
            return r;
        });
        driver.Start(loop: false);
        await driver.TickAsync();
        driver.LocalChange();
        Assert.InRange((driver.NextUpload!.Value - Start).TotalMilliseconds, 2000, 4000);

        limited = true;
        driver.RefreshPolicy();
        await driver.TickAsync();
        Assert.Equal(_clock.UtcNow.AddSeconds(40), driver.NextHeartbeat);
        Assert.NotNull(driver.Schedule.Active(_clock.UtcNow)); // the current policy runs out by itself
    }

    [Fact]
    public async Task The_stream_opens_only_when_the_policy_says_events_and_falls_back_when_it_is_refused()
    {
        await EnabledWithTaskAsync();
        var connects = 0;
        var (driver, _, syncs) = Driver(_ => Beat(Policy("multi_device", min: 2000, max: 4000, channel: "events", expires: "2026-12-31T11:00:00Z"), events: true));
        var heartbeatOnly = _cloud.Extra!;
        _cloud.Extra = (request, body) =>
        {
            if (request.RequestUri!.AbsolutePath != "/v1/sync/events")
                return heartbeatOnly(request, body);
            return ++connects == 1
                ? Stream("retry: 10000\nevent: ready\ndata: {}\n\nevent: changes\ndata: {}\n\n")
                : ScriptedCloud.Json("""{"error":{"code":"SYNC_EVENTS_UNAVAILABLE","message":"no"}}""", HttpStatusCode.NotFound);
        };
        driver.Delay = (_, _) => Task.CompletedTask;
        driver.Start(loop: false);
        await driver.TickAsync();
        Assert.Equal(1, syncs());
        for (var i = 0; i < 100 && driver.StreamOpen; i++)
            await Task.Delay(20);
        Assert.False(driver.StreamOpen);
        Assert.Equal(2, connects); // reconnected once, then refused: heartbeat only
        Assert.False(driver.Schedule.WantsEvents(_clock.UtcNow));
        await driver.TickAsync(); // the changes event asks for a pull
        Assert.Equal(2, syncs());
        driver.Stop();
    }

    [Fact]
    public async Task The_preference_is_read_and_saved_with_its_version()
    {
        await Start_();
        string? ifMatch = null;
        JsonObject? saved = null;
        _cloud.Extra = (request, body) =>
        {
            if (request.RequestUri!.AbsolutePath != AdaptiveSyncClient.PreferencePath)
                return null;
            if (request.Method == HttpMethod.Get)
                return ScriptedCloud.Json("""{"namespace":"sync.preferences","version":0,"data":{}}""");
            ifMatch = request.Headers.GetValues("If-Match").Single();
            saved = JsonNode.Parse(body!)!.AsObject();
            return ScriptedCloud.Json("""{"namespace":"sync.preferences","version":1,"data":{"mode":"Realtime","intervalMinutes":30}}""");
        };
        var client = new AdaptiveSyncClient(_api);
        var (preference, version) = await client.PreferenceAsync(Tenant, CancellationToken.None);
        Assert.Equal(SyncPreference.Default, preference);
        Assert.Equal(0, version);
        Assert.Equal(1, await client.SavePreferenceAsync(Tenant, new SyncPreference(SyncMode.Realtime, 30), version, CancellationToken.None));
        Assert.Equal("\"0\"", ifMatch);
        Assert.Equal("""{"data":{"mode":"Realtime","intervalMinutes":30}}""", saved!.ToJsonString());
    }
}
