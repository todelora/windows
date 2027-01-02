using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using HeyGenda.Core.Cloud;
using HeyGenda.Core.Tasks;
using HeyGenda.Persistence;

namespace HeyGenda.Tests;

/// <summary>
/// Free plan limits (backend D-048, FEATURE-MAP PLAN-LIM-01): usage on the Cloud page, and changes the limits refuse
/// stay on this PC without a retry loop until the entitlements show room or the plan changes.
/// </summary>
public sealed class PlanLimitsTests : IAsyncDisposable
{
    private const string Tenant = "01a209c9-4fe9-7666-a5f5-145014a54198";
    private static readonly DateTimeOffset Start = new(2027, 1, 2, 10, 0, 0, TimeSpan.Zero);
    private const string TasksMessage = "The Free plan keeps up to 10,000 tasks in the cloud. Tasks already there are not affected; delete some to add new ones.";
    private const string BytesMessage = "The Free plan includes 50 MB of cloud storage, and it is full. Nothing stored is affected; delete tasks, notes or pictures to make room.";

    private readonly ScriptedCloud _cloud = new();
    private readonly MemoryTokens _tokens = new() { Access = "token", Refresh = "refresh" };
    private SqliteTaskStore _store = null!;
    private TaskBoard _board = null!;
    private CloudSyncEngine _engine = null!;
    private TaskFileStore? _files;
    private string _dir = null!;

    /// <summary>What GET /v1/me/entitlements answers (the test changes it to free room or change the plan).</summary>
    private string _plan = "free";
    private long _tasksUsed = 10_000;
    private long _bytesUsed = 1_000;
    private int _entitlementReads;
    /// <summary>Answer to task-file uploads; null stores the file.</summary>
    private Func<HttpResponseMessage>? _fileAnswer;

    private async Task StartAsync(bool withFiles = false)
    {
        _dir = Directory.CreateTempSubdirectory("heygenda-limits-").FullName;
        _store = new SqliteTaskStore(Path.Combine(_dir, "todo.db"));
        await _store.InitializeAsync();
        _board = new TaskBoard(_store, new FixedClock(Start), TimeZoneInfo.Utc);
        await _board.LoadAsync();
        if (withFiles)
            _files = new TaskFileStore(Path.Combine(_dir, "task-files"));
        _cloud.Extra = (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/v1/me/entitlements")
            {
                _entitlementReads++;
                return ScriptedCloud.Json(Entitlements(_plan, _tasksUsed, _bytesUsed));
            }
            if (path.StartsWith("/v1/task-files/", StringComparison.Ordinal) && !path.EndsWith("limits", StringComparison.Ordinal)
                && request.Method == HttpMethod.Put && _fileAnswer is not null)
                return _fileAnswer();
            return null;
        };
        _engine = new CloudSyncEngine(_board, _store, new CloudApi(new Uri("http://127.0.0.1:9/"), _tokens, _cloud), new FixedClock(Start), taskFiles: _files);
        Assert.Equal(SyncState.Synced, (await _engine.EnableAsync(Tenant)).State);
    }

    public async ValueTask DisposeAsync()
    {
        if (_store is not null)
            await _store.DisposeAsync();
    }

    private static string Entitlements(string plan, long tasks, long bytes) => plan == "free"
        ? $$"""
          {"plan":"free","plan_name":"Free","entitlement_state":"inactive","features":{"sync":true,"sync_write":true},
           "limits":{"cloud_bytes":50000000,"hosted_tasks":10000,"archive_bytes":null,"archive_messages":null,"members":null},
           "usage":{"hosted_tasks":{{tasks}},"cloud_bytes":{{bytes}},"record_bytes":{{bytes}},"archive_messages":0,"archive_bytes":0} }
          """
        : $$"""
          {"plan":"{{plan}}","plan_name":"Personal","entitlement_state":"active","features":{"sync":true,"sync_write":true,"mail_archive":true},
           "limits":{"cloud_bytes":null,"hosted_tasks":null,"archive_bytes":null,"archive_messages":null,"members":null},
           "usage":{"hosted_tasks":{{tasks}},"cloud_bytes":{{bytes}},"record_bytes":{{bytes}},"archive_messages":0,"archive_bytes":0} }
          """;

    /// <summary>Push answer: every mutation for <paramref name="refused"/> is rejected with the code and message; the rest applied.</summary>
    private static Func<JsonObject, HttpResponseMessage> Refuse(string code, string message, params string[] refused) => request =>
    {
        var applied = ScriptedCloud.AppliedAll(request);
        var body = (JsonObject)JsonNode.Parse(applied.Content.ReadAsStringAsync().GetAwaiter().GetResult())!;
        var mutations = request["mutations"]!.AsArray().OfType<JsonObject>().ToList();
        var results = body["results"]!.AsArray();
        for (var i = 0; i < mutations.Count; i++)
            if (refused.Contains(mutations[i]["resource_id"]!.GetValue<string>()))
                results[i] = new JsonObject { ["mutation_id"] = mutations[i]["mutation_id"]!.GetValue<string>(), ["status"] = "rejected", ["code"] = code, ["message"] = message };
        return ScriptedCloud.Json(body.ToJsonString());
    };

    private IEnumerable<string> SentIds => _cloud.Pushes.SelectMany(p => p["mutations"]!.AsArray().OfType<JsonObject>()).Select(m => m["resource_id"]!.GetValue<string>());

    [Fact]
    public void Entitlements_carry_the_free_limits_and_usage_and_paid_plans_have_none()
    {
        var free = CloudEntitlements.From((JsonObject)JsonNode.Parse(Entitlements("free", 1234, 12_400_000))!);
        Assert.Equal(10_000, free.HostedTasksLimit);
        Assert.Equal(50_000_000, free.CloudBytesLimit);
        Assert.Equal(1234, free.HostedTasks);
        Assert.Equal(12_400_000, free.CloudBytes);
        Assert.Equal(12_400_000, free.RecordBytes);
        Assert.True(free.HasPlanLimits);
        var lines = PlanLimits.Usage(free, CultureInfo.GetCultureInfo("en-US"));
        Assert.Equal(["1,234 of 10,000 tasks", "12.4 MB of 50 MB"], lines.Select(l => l.Text));
        Assert.Equal("Cloud storage used: 12.4 MB of 50 MB", lines[1].AccessibleName);
        Assert.Equal(0.1234, lines[0].Share, 4);
        Assert.False(PlanLimits.AtLimit(free));

        var paid = CloudEntitlements.From((JsonObject)JsonNode.Parse(Entitlements("personal", 20_000, 900_000_000))!);
        Assert.Null(paid.HostedTasksLimit);
        Assert.Null(paid.CloudBytesLimit);
        Assert.False(paid.HasPlanLimits);
        Assert.Empty(PlanLimits.Usage(paid)); // hidden on paid plans

        Assert.True(PlanLimits.AtLimit(free with { HostedTasks = 10_000 }));
        var over = PlanLimits.Usage(free with { CloudBytes = 60_000_000 }, CultureInfo.InvariantCulture);
        Assert.Equal(1, over[1].Share); // the bar never runs past full
    }

    [Theory]
    [InlineData(0, "0 bytes")]
    [InlineData(1, "1 byte")]
    [InlineData(999, "999 bytes")]
    [InlineData(1_500, "1.5 KB")]
    [InlineData(50_000_000, "50 MB")]
    [InlineData(123_456_789, "123 MB")]
    [InlineData(1_000_000_000, "1 GB")]
    public void Byte_amounts_are_decimal_and_readable(long bytes, string text) =>
        Assert.Equal(text, PlanLimits.FormatBytes(bytes, CultureInfo.InvariantCulture));

    [Fact]
    public void Error_limit_tells_a_plan_limit_from_a_technical_cap()
    {
        var plan = new CloudApiException(507, "STORAGE_QUOTA_EXCEEDED", BytesMessage,
            (JsonObject)JsonNode.Parse("""{"code":"STORAGE_QUOTA_EXCEEDED","limit":"hosted_bytes","limit_value":50000000,"plan":"free"}""")!);
        var cap = new CloudApiException(507, "STORAGE_QUOTA_EXCEEDED", "This space's picture storage is full.", (JsonObject)JsonNode.Parse("""{"code":"STORAGE_QUOTA_EXCEEDED"}""")!);
        Assert.Equal(PlanLimits.HostedBytes, PlanLimits.PlanLimitOf(plan));
        Assert.Null(PlanLimits.PlanLimitOf(cap));
        Assert.Null(PlanLimits.PlanLimitOf(new CloudApiException(422, "VALIDATION_FAILED", "no")));

        var tasks = (JsonObject)JsonNode.Parse("""{"status":"rejected","code":"LIMIT_REACHED","message":"x"}""")!;
        Assert.Equal(PlanLimits.HostedTasks, PlanLimits.PlanLimitOf(tasks, CloudKinds.Task, 10_000));
        Assert.Null(PlanLimits.PlanLimitOf(tasks, CloudKinds.Task, null)); // paid: the technical cap
        Assert.Null(PlanLimits.PlanLimitOf(tasks, CloudKinds.List, 10_000)); // lists have technical caps only
        Assert.Equal(PlanLimits.HostedTasks, PlanLimits.PlanLimitOf((JsonObject)JsonNode.Parse("""{"code":"LIMIT_REACHED","limit":"hosted_tasks"}""")!, CloudKinds.List, null));
        Assert.Equal(PlanLimits.HostedBytes, PlanLimits.PlanLimitOf((JsonObject)JsonNode.Parse("""{"code":"STORAGE_QUOTA_EXCEEDED"}""")!, CloudKinds.Note, null));
    }

    [Fact]
    public async Task A_task_over_the_task_limit_stays_on_this_pc_and_goes_once_there_is_room()
    {
        await StartAsync();
        var task = await _board.AddTaskAsync(_board.DefaultList.Id, "Task 10,001");
        _cloud.PushResponder = Refuse("LIMIT_REACHED", TasksMessage, task.Id);

        var status = await _engine.SyncNowAsync();

        Assert.Equal(SyncState.Synced, status.State);
        Assert.Contains("1 change stays on this PC", status.Message);
        Assert.Equal(1, await _store.PendingCountAsync(CancellationToken.None)); // kept in the outbox, not dropped
        var issue = Assert.Single(await _store.IssuesAsync(CancellationToken.None));
        Assert.Equal("Task 10,001", issue.Title);
        Assert.Contains(TasksMessage, issue.Message);
        Assert.Contains("still on this PC", issue.Message);

        // No retry loop: still full, so later syncs (and an edit) do not send it, and no second issue appears.
        _cloud.Pushes.Clear();
        await _engine.SyncNowAsync();
        await _board.UpdateTaskAsync(task.Id, t => t.Title = "Task 10,001 renamed");
        await _engine.SyncNowAsync();
        Assert.DoesNotContain(task.Id, SentIds);
        Assert.Single(await _store.IssuesAsync(CancellationToken.None));

        // A task was deleted on another device: room for one, so it goes (and is accepted).
        _tasksUsed = 9_999;
        _cloud.PushResponder = null;
        status = await _engine.SyncNowAsync();
        var sent = Assert.Single(_cloud.Pushes.SelectMany(p => p["mutations"]!.AsArray().OfType<JsonObject>()), m => m["resource_id"]!.GetValue<string>() == task.Id);
        Assert.Equal("Task 10,001 renamed", sent["resource"]!["title"]!.GetValue<string>());
        Assert.Equal(0, await _store.PendingCountAsync(CancellationToken.None));
        Assert.Null(status.Message);
        Assert.Equal(0, _engine.HeldCount);
    }

    [Fact]
    public async Task Storage_over_the_limit_waits_for_freed_bytes_or_another_plan_and_deletes_always_go()
    {
        await StartAsync();
        var big = await _board.AddTaskAsync(_board.DefaultList.Id, "Long notes");
        var other = await _board.AddTaskAsync(_board.DefaultList.Id, "Another");
        _cloud.PushResponder = Refuse("STORAGE_QUOTA_EXCEEDED", BytesMessage, big.Id, other.Id);
        _bytesUsed = 49_999_000;
        await _engine.SyncNowAsync();
        Assert.Equal(2, _engine.HeldCount);
        Assert.Equal(2, (await _store.IssuesAsync(CancellationToken.None)).Count);

        // Some room but nothing was freed since: not resent (one large change would fail again at every sync).
        _cloud.Pushes.Clear();
        await _engine.SyncNowAsync();
        Assert.Empty(SentIds);

        // A delete always goes: the held task is gone locally, and it never reached the cloud.
        await _board.DeleteTasksAsync([other.Id]);
        await _engine.SyncNowAsync();
        Assert.Equal(1, _engine.HeldCount);

        // Upgrading removes the plan limit: everything held goes.
        _plan = "personal";
        _cloud.PushResponder = null;
        await _engine.SyncNowAsync();
        Assert.Contains(big.Id, SentIds);
        Assert.Equal(0, await _store.PendingCountAsync(CancellationToken.None));
        Assert.Null(await _store.GetMetaAsync("limit_hold", CancellationToken.None));
    }

    [Fact]
    public async Task Held_changes_survive_a_restart_and_are_not_resent_without_room()
    {
        await StartAsync();
        var task = await _board.AddTaskAsync(_board.DefaultList.Id, "Over the limit");
        _cloud.PushResponder = Refuse("LIMIT_REACHED", TasksMessage, task.Id);
        await _engine.SyncNowAsync();

        var restarted = new CloudSyncEngine(_board, _store, new CloudApi(new Uri("http://127.0.0.1:9/"), _tokens, _cloud), new FixedClock(Start));
        _cloud.Pushes.Clear();
        await restarted.SyncNowAsync();
        Assert.DoesNotContain(task.Id, SentIds);
        Assert.Equal(1, restarted.HeldCount);
    }

    [Fact]
    public async Task A_technical_cap_is_reported_but_not_held()
    {
        await StartAsync();
        _plan = "personal"; // no plan limit: LIMIT_REACHED is the 50,000-task cap
        var task = await _board.AddTaskAsync(_board.DefaultList.Id, "Task 50,001");
        _cloud.PushResponder = Refuse("LIMIT_REACHED", "At most 50,000 tasks per space.", task.Id);

        await _engine.SyncNowAsync();

        Assert.Equal(0, _engine.HeldCount);
        Assert.Contains("At most 50,000 tasks", Assert.Single(await _store.IssuesAsync(CancellationToken.None)).Message);
        Assert.Equal(0, await _store.PendingCountAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_file_refused_for_the_plan_storage_stays_local_is_not_retried_and_uploads_once_room_is_freed()
    {
        await StartAsync(withFiles: true);
        var source = Path.Combine(_dir, "scan.pdf");
        await File.WriteAllBytesAsync(source, Encoding.ASCII.GetBytes("%PDF-1.7 big scan"));
        var task = await _board.AddTaskAsync(_board.DefaultList.Id, "Insurance");
        var attachment = _files!.Import(task.Id, source, Start.AddMinutes(1));
        var puts = 0;
        _fileAnswer = () =>
        {
            puts++;
            return ScriptedCloud.Json($$"""{"error":{"code":"STORAGE_QUOTA_EXCEEDED","message":"{{BytesMessage}}","limit":"hosted_bytes","limit_value":50000000,"plan":"free"} }""",
                HttpStatusCode.InsufficientStorage);
        };
        _bytesUsed = 49_990_000;
        await _board.UpdateTaskAsync(task.Id, t => t.Attachments.Add(attachment));

        var status = await _engine.SyncNowAsync();

        Assert.Equal(SyncState.Synced, status.State); // not "the cloud is busy, retrying"
        Assert.Equal(1, puts);
        Assert.Equal((false, BytesMessage), await _engine.TaskFileStateAsync(attachment.Sha256!));
        Assert.Equal(TaskFileTransferState.Failed, _engine.KnownTaskFileState(attachment)!.State);
        var issue = Assert.Single(await _store.IssuesAsync(CancellationToken.None));
        Assert.Contains("scan.pdf", issue.Message);
        Assert.Contains(BytesMessage, issue.Message);
        Assert.Contains(task.Id, SentIds); // the task itself still syncs
        Assert.True(File.Exists(_files.Resolve(attachment)!));

        // Edited again while still full: the file is not sent again.
        await _board.UpdateTaskAsync(task.Id, t => t.Title = "Insurance 2027");
        await _engine.SyncNowAsync();
        Assert.Equal(1, puts);

        // Something was deleted: the file goes up with its task.
        _bytesUsed = 30_000_000;
        _fileAnswer = null;
        _cloud.Pushes.Clear();
        await _engine.SyncNowAsync();
        Assert.True(_cloud.Files.ContainsKey(attachment.Sha256!));
        Assert.Equal((true, (string?)null), await _engine.TaskFileStateAsync(attachment.Sha256!));
        Assert.Contains(task.Id, SentIds);
        Assert.Equal(0, _engine.HeldFileCount);
    }

    [Fact]
    public async Task Entitlements_are_read_only_while_something_is_held()
    {
        await StartAsync();
        await _board.AddTaskAsync(_board.DefaultList.Id, "Normal");
        await _engine.SyncNowAsync();
        Assert.Equal(0, _entitlementReads);
    }

    [Fact]
    public void The_status_line_counts_held_changes_apart_from_waiting_ones()
    {
        Assert.Null(CloudSyncEngine.WaitingMessage(0, 0));
        Assert.Equal("3 changes still waiting", CloudSyncEngine.WaitingMessage(3, 0));
        Assert.Equal("2 changes stay on this PC until there is room in the cloud (see Sync issues). 1 changes still waiting.", CloudSyncEngine.WaitingMessage(3, 2));
    }
}
