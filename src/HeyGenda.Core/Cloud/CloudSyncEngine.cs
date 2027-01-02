using System.Text.Json;
using System.Text.Json.Nodes;
using HeyGenda.Core.Features;
using HeyGenda.Core.Notes;
using HeyGenda.Core.Ports;
using HeyGenda.Core.Tasks;

namespace HeyGenda.Core.Cloud;

public sealed record MergePreview(int LocalTasks, int LocalLists, int LocalGroups, int LocalNotes = 0);

/// <summary>
/// Cloud Sync of local tasks (free with any Todelora account, on whenever one is signed in), lists and list groups (spec W3/W4). todo.db stays the source of the UI; every
/// local change is queued in the same transaction (<see cref="ICloudSyncStore"/>), pushed later, and changes from other
/// devices come back through <see cref="TaskBoard.ApplyRemoteAsync"/>, so TaskBoard remains the only writer.
/// Conflicts keep both versions; server errors never delete local data. Same protocol and rules as the Android app.
/// Call it from the UI thread (TaskBoard is single-threaded).
/// </summary>
public sealed class CloudSyncEngine(TaskBoard board, ICloudSyncStore store, CloudApi api, IClock clock, Func<Task>? backup = null,
    NotesBoard? notes = null, NoteAssets? assets = null, ITaskFiles? taskFiles = null, HeyGenda.Core.Tags.TagBoard? tags = null,
    HeyGenda.Core.Spaces.SpaceBoard? spaces = null)
{
    /// <summary>Attachment limits; the server's once known (GET /v1/task-files/limits).</summary>
    public long MaxTaskFileBytes { get; private set; } = 25L << 20;
    public int MaxTaskFilesPerTask { get; private set; } = 10;

    /// <summary>
    /// False while the Notes module is off on this PC (Todo-first desktop spec): pictures of notes are not downloaded.
    /// Note records still arrive with the tasks (one change feed for both, so nothing is skipped or lost) and their
    /// pictures are queued; they download once Notes is on again.
    /// </summary>
    public Func<bool> NotesActive { get; set; } = () => true;

    /// <summary>Push requests stay below the server's 8 MiB body limit (rich notes can be large).</summary>
    private const int MaxPushBytes = 6 << 20;
    private const int MaxDownloadsPerRun = 200;

    private static readonly JsonSerializerOptions Json = TodoTransfer.CreateOptions();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Adaptive.TaskEditClocks _editClocks = new(store, clock, board);

    /// <summary>
    /// The server merges stale task edits itself (heartbeat <c>capabilities.auto_resolve</c>, BL-098): task mutations
    /// then carry <c>conflict_policy: auto</c> with their original edit times and only the fields that changed, and the
    /// answer is always applied: no conflict copy, no prompt. Off (older servers): version conflicts as before.
    /// </summary>
    public bool AutoResolve { get; set; }

    /// <summary>Server time minus this PC's time (heartbeat), applied to edit times stamped from now on.</summary>
    public TimeSpan ClockOffset { get => _editClocks.Offset; set => _editClocks.Offset = value; }

    public Adaptive.TaskEditClocks EditClocks => _editClocks;

    /// <summary>A push answered <c>sync_hint</c> (an automatic merge met a concurrent change): shorten the interval for a while.</summary>
    public event Action<Adaptive.SyncHint>? SyncHintReceived;

    private Adaptive.SyncHint? _runHint;
    private readonly Dictionary<string, IReadOnlyDictionary<string, DateTimeOffset>> _sentStamps = new(StringComparer.Ordinal);

    /// <summary>
    /// The Todelora Spaces this engine syncs (set by the To-do view before the first run). Without it, Space records
    /// in the feed are left alone like any kind this client does not know.
    /// </summary>
    public HeyGenda.Core.Spaces.SpaceBoard? Spaces
    {
        get => spaces;
        set => spaces = value;
    }

    public SyncStatus Status { get; private set; } = new(SyncState.LocalOnly);
    public event Action<SyncStatus>? StatusChanged;

    /// <summary>
    /// Raised (once per run) when files attached on this PC before Cloud Sync handled attachments are waiting for the
    /// user's decision (Dev-only spec WIN-02). Until <see cref="SetLegacyTaskFilesChoiceAsync"/> says upload, they stay
    /// on this PC: not uploaded, and their hash is not sent, so no other device is told they exist in the cloud.
    /// </summary>
    public event Action? LegacyTaskFilesWaiting;

    private const string LegacyChoiceKey = "task_files_legacy";
    private const string FilesSinceKey = "task_files_since";

    private void Set(SyncState state, string? message = null, bool synced = false)
    {
        Status = new SyncStatus(state, synced ? clock.UtcNow : Status.LastSynced, message);
        StatusChanged?.Invoke(Status);
    }

    public async Task<bool> EnabledAsync(CancellationToken ct = default) => await store.GetMetaAsync("sync_enabled", ct).ConfigureAwait(true) == "1";
    public Task<string?> TenantAsync(CancellationToken ct = default) => store.GetMetaAsync("tenant", ct);

    public MergePreview Preview() => new(board.Tasks.Count, board.Lists.Count, board.Groups.Count, notes?.Notes.Count ?? 0);

    // ------------------------------------------------------------------ enable / pause

    /// <summary>
    /// First sync with <paramref name="tenantId"/> (turned on automatically at sign-in, <see cref="CloudAutoSync"/>): back up todo.db, start
    /// queueing local changes, download the cloud copy, merge it (nothing is replaced or deleted), then sync.
    /// </summary>
    public async Task<SyncStatus> EnableAsync(string tenantId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(true);
        try
        {
            if (await OtherAccountAsync(ct).ConfigureAwait(true))
            {
                Set(SyncState.ErrorPermanent, OtherAccountMessage);
                return Status;
            }

            Set(SyncState.Bootstrapping);
            if (spaces is not null)
                await spaces.EnsureLoadedAsync().ConfigureAwait(true);
            if (backup is not null)
                await backup().ConfigureAwait(true);
            await store.SetMetaAsync("tenant", tenantId, ct).ConfigureAwait(true);
            await store.SetMetaAsync("bound_user", await store.GetMetaAsync("user_id", ct).ConfigureAwait(true), ct).ConfigureAwait(true);
            await store.SetMetaAsync("sync_enabled", "1", ct).ConfigureAwait(true);
            FilesSyncOn = true;
            if (taskFiles is not null)
                await FilesSinceAsync(ct).ConfigureAwait(true); // files attached before now need the user's consent to upload
            await store.SetRecordingAsync(true, ct).ConfigureAwait(true);
            await BootstrapAsync(tenantId, ct).ConfigureAwait(true);
        }
        catch (CloudApiException e)
        {
            return Fail(e);
        }
        finally
        {
            _gate.Release();
        }

        return await SyncNowAsync(ct).ConfigureAwait(true);
    }

    public const string OtherAccountMessage =
        "The tasks on this PC were synced with another account. Sign in with that account to sync them. Nothing was changed.";

    /// <summary>
    /// True when this PC's data was synced with one account and another is signed in now. Syncing would mix the two
    /// accounts' data on this PC and let the next account see it (analytics spec §9.3 MIG-09), so it is refused.
    /// </summary>
    public Task<bool> BoundToAnotherAccountAsync(CancellationToken ct = default) => OtherAccountAsync(ct);

    private async Task<bool> OtherAccountAsync(CancellationToken ct) =>
        await store.GetMetaAsync("bound_user", ct).ConfigureAwait(true) is { Length: > 0 } bound
        && await store.GetMetaAsync("user_id", ct).ConfigureAwait(true) is { Length: > 0 } user
        && !string.Equals(bound, user, StringComparison.OrdinalIgnoreCase);

    /// <summary>Tasks on this PC the cloud has never had: what turning sync on uploads (the guest data of MIG-03).</summary>
    public async Task<int> LocalOnlyTaskCountAsync(CancellationToken ct = default)
    {
        var versions = await store.VersionsAsync(ct).ConfigureAwait(true);
        return board.Tasks.Count(t => !versions.ContainsKey((CloudKinds.Task, t.Id)));
    }

    /// <summary>
    /// The server refused sync for the space's plan (an older server: Cloud Sync is free for registered accounts now).
    /// Nothing was set up and the tasks stay on this PC; the app tries again later.
    /// </summary>
    public SyncStatus PlanRefused()
    {
        Set(SyncState.PlanRequired, PlanRequiredMessage);
        return Status;
    }

    public const string PlanRequiredMessage = "Cloud Sync is not available for this account on this server yet. Your tasks stay on this PC, and Todelora tries again later.";

    /// <summary>Stops syncing; local changes keep being queued so nothing is missed when sync resumes.</summary>
    public async Task PauseAsync(CancellationToken ct = default)
    {
        await store.SetMetaAsync("sync_enabled", null, ct).ConfigureAwait(true);
        FilesSyncOn = false;
        Set(SyncState.Paused);
    }

    // ------------------------------------------------------------------ bootstrap

    private async Task BootstrapAsync(string tenantId, CancellationToken ct)
    {
        string? pageToken = null;
        string cursor;
        var remote = new HashSet<(string, string)>();
        do
        {
            var page = await api.CallAsync(HttpMethod.Get, "/v1/sync/bootstrap?limit=500" + (pageToken is null ? "" : "&page_token=" + Uri.EscapeDataString(pageToken)),
                tenant: tenantId, cancellationToken: ct).ConfigureAwait(true);
            cursor = page["cursor"]!.GetValue<string>();
            var items = (page["items"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            foreach (var item in items)
            {
                if (item["resource_type"]?.GetValue<string>() is { } t && item["resource_id"]?.GetValue<string>() is { } id)
                    remote.Add((t, id));
            }

            await ApplyAsync(items, null, ct).ConfigureAwait(true);
            pageToken = page["next_page_token"]?.GetValue<string>();
        }
        while (pageToken is not null);

        await AdoptCloudDefaultListAsync(ct).ConfigureAwait(true);
        var versions = await store.VersionsAsync(ct).ConfigureAwait(true);
        foreach (var g in board.Groups.Where(g => !versions.ContainsKey((CloudKinds.Group, g.Id)) && !remote.Contains((CloudKinds.Group, g.Id))))
            await store.EnqueueAsync(CloudKinds.Group, g.Id, false, ct).ConfigureAwait(true);
        foreach (var l in board.Lists.Where(l => !versions.ContainsKey((CloudKinds.List, l.Id)) && !remote.Contains((CloudKinds.List, l.Id))))
            await store.EnqueueAsync(CloudKinds.List, l.Id, false, ct).ConfigureAwait(true);
        foreach (var t in board.Tasks.Where(t => !versions.ContainsKey((CloudKinds.Task, t.Id)) && !remote.Contains((CloudKinds.Task, t.Id))))
            await store.EnqueueAsync(CloudKinds.Task, t.Id, false, ct).ConfigureAwait(true);
        if (notes is not null)
        {
            foreach (var f in notes.Folders.Where(f => !versions.ContainsKey((CloudKinds.NoteFolder, f.Id)) && !remote.Contains((CloudKinds.NoteFolder, f.Id))))
                await store.EnqueueAsync(CloudKinds.NoteFolder, f.Id, false, ct).ConfigureAwait(true);
            foreach (var n in notes.Notes.Where(n => !versions.ContainsKey((CloudKinds.Note, n.Id)) && !remote.Contains((CloudKinds.Note, n.Id))))
                await store.EnqueueAsync(CloudKinds.Note, n.Id, false, ct).ConfigureAwait(true);
        }

        if (tags is not null)
        {
            foreach (var t in tags.Tags.Where(t => !versions.ContainsKey((CloudKinds.Tag, t.Id)) && !remote.Contains((CloudKinds.Tag, t.Id))))
                await store.EnqueueAsync(CloudKinds.Tag, t.Id, false, ct).ConfigureAwait(true);
            foreach (var l in tags.AllLinks.Where(l => HeyGenda.Core.Tags.TagRules.IsSynced(l) && !versions.ContainsKey((CloudKinds.TagLink, l.Id)) && !remote.Contains((CloudKinds.TagLink, l.Id))))
                await store.EnqueueAsync(CloudKinds.TagLink, l.Id, false, ct).ConfigureAwait(true);
        }

        if (spaces is not null)
        {
            // A Private Space is never sent as a create (the cloud refuses it): one the cloud does not have stays on this PC.
            foreach (var c in spaces.Configs.Where(c => !HeyGenda.Core.Spaces.SpaceRules.IsPrivate(c) && !versions.ContainsKey((CloudKinds.SpaceConfig, c.Id)) && !remote.Contains((CloudKinds.SpaceConfig, c.Id))))
                await store.EnqueueAsync(CloudKinds.SpaceConfig, c.Id, false, ct).ConfigureAwait(true);
            foreach (var i in spaces.AllItems.Where(i => !versions.ContainsKey((CloudKinds.SpaceItem, i.Id)) && !remote.Contains((CloudKinds.SpaceItem, i.Id))))
                await store.EnqueueAsync(CloudKinds.SpaceItem, i.Id, false, ct).ConfigureAwait(true);
        }
        await store.SetMetaAsync("cursor", cursor, ct).ConfigureAwait(true);
    }

    /// <summary>The cloud keeps one default list per person: a local default that never synced hands its tasks over.</summary>
    private async Task AdoptCloudDefaultListAsync(CancellationToken ct)
    {
        var versions = await store.VersionsAsync(ct).ConfigureAwait(true);
        var cloudDefault = board.Lists.FirstOrDefault(l => l.IsDefault && versions.ContainsKey((CloudKinds.List, l.Id)));
        if (cloudDefault is null)
            return;
        foreach (var local in board.Lists.Where(l => l.IsDefault && l.Id != cloudDefault.Id && !versions.ContainsKey((CloudKinds.List, l.Id))).ToList())
            await board.MergeDefaultListAsync(local.Id, cloudDefault.Id).ConfigureAwait(true);
    }

    // ------------------------------------------------------------------ sync now

    public async Task<SyncStatus> SyncNowAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(true);
        try
        {
            var tenant = await store.GetMetaAsync("tenant", ct).ConfigureAwait(true);
            if (await api.Tokens.LoadRefreshAsync(ct).ConfigureAwait(true) is null)
                Set(SyncState.SignInRequired);
            else if (tenant is null)
                Set(SyncState.ReadyOff);
            else if (await OtherAccountAsync(ct).ConfigureAwait(true))
            {
                FilesSyncOn = false;
                Set(SyncState.ErrorPermanent, OtherAccountMessage);
            }
            else if (!await EnabledAsync(ct).ConfigureAwait(true))
            {
                FilesSyncOn = false;
                Set(SyncState.Paused);
            }
            else
            {
                Set(SyncState.Syncing);
                FilesSyncOn = true;
                _runRights = null;
                _runRightsRead = false;
                _tenant = tenant;
                if (spaces is not null)
                    await spaces.EnsureLoadedAsync().ConfigureAwait(true);
                if (taskFiles is not null)
                    await FilesSinceAsync(ct).ConfigureAwait(true);
                _runHint = null;
                await PushAsync(tenant, ct).ConfigureAwait(true);
                await ClaimPrivateSpacesAsync(tenant, ct).ConfigureAwait(true);
                await PullAsync(tenant, ct).ConfigureAwait(true);
                await MergeDuplicateTagsAsync(ct).ConfigureAwait(true);
                if (spaces is not null)
                    await spaces.FinishMovesAsync().ConfigureAwait(true);
                await DownloadAssetsAsync(tenant, ct).ConfigureAwait(true);
                await RefreshTaskFileLimitsAsync(tenant, ct).ConfigureAwait(true);
                // Conflict copies are created while pushing: send them in this same run, not at the next sync.
                if ((await store.OutboxAsync(ct).ConfigureAwait(true)).Any(i => !i.Attempted))
                {
                    _runHint = null;
                    await PushAsync(tenant, ct).ConfigureAwait(true);
                    // A merge hint from this second push: pull once more now (the run's pull came before it). Never more.
                    if (_runHint is { PullNow: true })
                        await PullAsync(tenant, ct).ConfigureAwait(true);
                }
                await SnapshotHoldAsync(tenant, ct).ConfigureAwait(true);
                var pending = await store.PendingCountAsync(ct).ConfigureAwait(true);
                Set(SyncState.Synced, WaitingMessage(pending, HeldCount), synced: true);
            }
        }
        catch (CloudApiException e)
        {
            Fail(e);
        }
        finally
        {
            _gate.Release();
        }

        return Status;
    }

    private bool _privateSpacesClaimed;

    /// <summary>The Private Spaces the last claim answered (BL-094; empty until a claim succeeded).</summary>
    public IReadOnlyList<ClaimedPrivateSpace> PrivateSpaces { get; private set; } = [];

    /// <summary>
    /// Claims the Private Spaces an operator assigned to the signed-in account's verified address (BL-094, backend ADR
    /// 0011): POST /v1/private-spaces/claim in the synced space, which is always the personal one. Idempotent on the
    /// server, so it runs once per app start, after the push and before the pull that brings a newly provisioned Space
    /// (its tag and configuration) to this PC. Refusals are quiet: PERSONAL_SPACE_REQUIRED, ENTITLEMENT_REQUIRED (no
    /// sync plan), FORBIDDEN (demo) or an older server end the attempt for this run of the app; a network or server
    /// error tries again at the next sync. Never stops the sync and never sends an address.
    /// </summary>
    private async Task ClaimPrivateSpacesAsync(string tenant, CancellationToken ct)
    {
        if (spaces is null || _privateSpacesClaimed)
            return;
        try
        {
            var answer = await api.CallAsync(HttpMethod.Post, "/v1/private-spaces/claim", null, tenant, ct).ConfigureAwait(true);
            PrivateSpaces = (answer["private_spaces"] as JsonArray ?? []).OfType<JsonObject>()
                .Select(o => new ClaimedPrivateSpace(o["space_config_id"]?.GetValue<string>() ?? "", o["display_name"]?.GetValue<string>() ?? "",
                    o["template"]?.GetValue<string>() ?? "", o["new"]?.GetValue<bool>() == true))
                .Where(p => p.SpaceConfigId.Length > 0).ToList();
            _privateSpacesClaimed = true;
        }
        catch (CloudApiException e) when (!e.IsNetwork && e.Status is >= 400 and < 500 and not 401 and not 408 and not 429)
        {
            _privateSpacesClaimed = true;
            System.Diagnostics.Debug.WriteLine("Private Spaces claim skipped: " + e.Code);
        }
        catch (CloudApiException e) when (e.Status != 401)
        {
            System.Diagnostics.Debug.WriteLine("Private Spaces claim deferred: " + e.Code);
        }
    }

    /// <summary>The event stream said <c>revoked</c>: handled exactly like TENANT_NOT_FOUND (sync stops, data stays).</summary>
    public SyncStatus AccessRevoked() =>
        Fail(new CloudApiException(404, "TENANT_NOT_FOUND", "You no longer have access to this space."));

    private SyncStatus Fail(CloudApiException e)
    {
        if (e.IsNetwork)
            Set(SyncState.Offline, "Offline. Changes are saved on this PC and will sync later.");
        else if (e.Code == "ENTITLEMENT_REQUIRED")
        {
            var readOnly = e.Error?["entitlement_state"]?.GetValue<string>() == "read_only";
            Set(readOnly ? SyncState.ReadOnlyPlan : SyncState.PlanRequired,
                readOnly ? "The plan ended: cloud data is read-only. New changes stay on this PC." : PlanRequiredMessage);
        }
        else if (e.Code == "UNAUTHENTICATED" || e.Status == 401)
            Set(SyncState.AuthRequired, "Sign in again to resume Cloud Sync. Nothing was deleted.");
        else if (e.Code == "TENANT_NOT_FOUND")
        {
            _ = store.SetMetaAsync("sync_enabled", null, CancellationToken.None);
            Set(SyncState.ErrorPermanent, "You no longer have access to this space. Sync stopped; your tasks are kept on this PC.");
        }
        else if (e.Code is PlanLimits.StorageQuotaExceeded or PlanLimits.LimitReached)
            Set(SyncState.ErrorPermanent, "Not synced: " + e.Message + " Your changes are kept on this PC.");
        else if (e.Status is >= 500 or 429 or 408)
            Set(SyncState.ErrorRetryable, "The cloud is busy. Todelora will retry.");
        else
            Set(SyncState.ErrorPermanent, e.Message);
        return Status;
    }

    // ------------------------------------------------------------------ plan limits (D-048, PLAN-LIM-01)

    private const string HoldKey = "limit_hold";
    private LimitHold? _hold;
    private CloudEntitlements? _runRights;
    private bool _runRightsRead;
    private bool _holdChanged;
    private string? _tenant;

    /// <summary>Changes the plan's limits keep on this PC (outbox items still waiting; as of the last sync).</summary>
    public int HeldCount => _hold?.Items.Count ?? 0;

    /// <summary>Task files the plan's storage refused (kept on this PC, not retried until there is room).</summary>
    public int HeldFileCount => _hold?.Files.Count ?? 0;

    public static string? WaitingMessage(int pending, int held)
    {
        var waiting = Math.Max(0, pending - held);
        var rest = waiting > 0 ? $"{waiting} changes still waiting" : null;
        if (held == 0)
            return rest;
        var kept = held == 1 ? "1 change stays" : $"{held} changes stay";
        return $"{kept} on this PC until there is room in the cloud (see Sync issues)." + (rest is null ? "" : " " + rest + ".");
    }

    /// <summary>GET /v1/me/entitlements once per run, only when a limit is involved. Null when it cannot be read.</summary>
    private async Task<CloudEntitlements?> RightsAsync(string tenant, CancellationToken ct)
    {
        if (_runRightsRead)
            return _runRights;
        try
        {
            _runRights = CloudEntitlements.From(await api.CallAsync(HttpMethod.Get, "/v1/me/entitlements", null, tenant, ct).ConfigureAwait(true));
        }
        catch (Exception e) when (e is CloudApiException or InvalidOperationException or FormatException)
        {
            _runRights = null;
        }
        _runRightsRead = true;
        return _runRights;
    }

    private async Task<LimitHold> LoadHoldAsync(CancellationToken ct) =>
        _hold ??= LimitHold.Parse(await store.GetMetaAsync(HoldKey, ct).ConfigureAwait(true));

    private Task SaveHoldAsync(CancellationToken ct) =>
        store.SetMetaAsync(HoldKey, _hold is null || _hold.IsEmpty ? null : _hold.ToJson(), ct);

    /// <summary>
    /// Before a push: forgets held changes that are gone (deleted, or the file is no longer attached) and, when the
    /// entitlements show room again or the plan changed, lets everything held go in this push. Files are queued again
    /// with the tasks that list them. Costs one entitlements request per run, and only while something is held.
    /// </summary>
    private async Task ReviewHoldAsync(string tenant, CancellationToken ct)
    {
        var hold = await LoadHoldAsync(ct).ConfigureAwait(true);
        if (hold.IsEmpty)
            return;
        // A deleted change is no longer held: deletes always go.
        var queued = (await store.OutboxAsync(ct).ConfigureAwait(true)).Where(i => !i.Deleted)
            .Select(i => LimitHold.Key(i.EntityType, i.EntityId)).ToHashSet(StringComparer.Ordinal);
        var attached = board.Tasks.SelectMany(t => t.Attachments).Select(a => a.Sha256).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var pruned = hold.Items.Keys.Where(k => !queued.Contains(k)).ToList();
        pruned.ForEach(k => hold.Items.Remove(k));
        var prunedFiles = hold.Files.RemoveWhere(f => !attached.Contains(f));
        if (hold.IsEmpty || pruned.Count + prunedFiles > 0)
            await SaveHoldAsync(ct).ConfigureAwait(true);
        // Something was refused earlier in this run: there is no room now, so the second push of a run never resends it.
        if (hold.IsEmpty || _holdChanged || await RightsAsync(tenant, ct).ConfigureAwait(true) is not { } rights)
            return;
        if (hold.Plan is null)
        {
            hold.Snapshot(rights);
            await SaveHoldAsync(ct).ConfigureAwait(true);
            return;
        }
        if (!hold.ShouldRelease(rights))
            return;

        var files = hold.Files.ToList();
        hold.Items.Clear();
        hold.Files.Clear();
        await SaveHoldAsync(ct).ConfigureAwait(true);
        if (files.Count == 0)
            return;
        var failed = await FailedTaskFilesAsync(ct).ConfigureAwait(true);
        files.ForEach(f => failed.Remove(f));
        await store.SetMetaAsync("task_files_failed", failed.Count == 0 ? null : JsonSerializer.Serialize(failed), ct).ConfigureAwait(true);
        _failedSeen = failed;
        foreach (var task in board.Tasks.Where(t => t.Attachments.Any(a => a.Sha256 is { } sha && files.Contains(sha))).ToList())
            await board.UpdateTaskAsync(task.Id, _ => { }, "Retry files", undoable: false).ConfigureAwait(true);
    }

    /// <summary>The plan limit a rejected push result stands for, or null (a technical cap or another refusal).</summary>
    private async Task<string?> PlanLimitOfAsync(OutboxItem item, JsonObject result, CancellationToken ct)
    {
        if (result["code"]?.GetValue<string>() is not (PlanLimits.LimitReached or PlanLimits.StorageQuotaExceeded))
            return null;
        long? tasksLimit = null;
        if (result["limit"] is null && result["code"]?.GetValue<string>() == PlanLimits.LimitReached && item.EntityType == CloudKinds.Task && _tenant is { } tenant)
            tasksLimit = (await RightsAsync(tenant, ct).ConfigureAwait(true))?.HostedTasksLimit;
        return PlanLimits.PlanLimitOf(result, item.EntityType, tasksLimit);
    }

    /// <summary>
    /// Keeps a change on this PC: its outbox row stays (nothing is lost, later edits join it), it is not sent again
    /// until <see cref="ReviewHoldAsync"/> sees room, and the server's message is shown under sync issues once.
    /// </summary>
    private async Task HoldItemAsync(OutboxItem item, string limit, string? message, CancellationToken ct)
    {
        var hold = await LoadHoldAsync(ct).ConfigureAwait(true);
        hold.Items[LimitHold.Key(item.EntityType, item.EntityId)] = limit;
        _holdChanged = true;
        await SaveHoldAsync(ct).ConfigureAwait(true);
        await AddIssueOnceAsync(item.EntityType, item.EntityId, TitleOf(item.EntityType, item.EntityId), PlanLimits.HeldMessage(message, limit), ct).ConfigureAwait(true);
    }

    private async Task HoldFileAsync(string? taskId, TaskAttachment attachment, string message, CancellationToken ct)
    {
        var hold = await LoadHoldAsync(ct).ConfigureAwait(true);
        hold.Files.Add(attachment.Sha256!);
        _holdChanged = true;
        await SaveHoldAsync(ct).ConfigureAwait(true);
        var text = $"File “{attachment.FileName}” not uploaded: {message.Trim()} It stays on this PC and uploads by itself once there is room in the cloud or the plan changes.";
        await AddIssueOnceAsync(CloudKinds.Task, taskId ?? "", taskId is null ? attachment.FileName : TitleOf(CloudKinds.Task, taskId), text, ct).ConfigureAwait(true);
    }

    private async Task AddIssueOnceAsync(string type, string id, string title, string message, CancellationToken ct)
    {
        if ((await store.IssuesAsync(ct).ConfigureAwait(true)).Any(i => i.EntityType == type && i.EntityId == id && i.Message == message))
            return;
        await store.AddIssueAsync(type, id, title, message, clock.UtcNow, ct).ConfigureAwait(true);
    }

    /// <summary>After the pushes of a run that held something: remember the plan and usage that decide the release.</summary>
    private async Task SnapshotHoldAsync(string tenant, CancellationToken ct)
    {
        if (!_holdChanged || _hold is null)
            return;
        _holdChanged = false;
        _runRightsRead = false; // the usage after this run's writes
        if (await RightsAsync(tenant, ct).ConfigureAwait(true) is { } rights)
        {
            _hold.Snapshot(rights);
            await SaveHoldAsync(ct).ConfigureAwait(true);
        }
    }

    // ------------------------------------------------------------------ push

    private async Task PushAsync(string tenant, CancellationToken ct)
    {
        _sentStamps.Clear();
        await ReviewHoldAsync(tenant, ct).ConfigureAwait(true);
        var hold = _hold!;
        var outbox = (await store.OutboxAsync(ct).ConfigureAwait(true))
            .OrderBy(i => CloudKinds.PushRank(i.EntityType, i.Deleted)).ThenBy(i => i.Seq).ToList();
        var versions = await store.VersionsAsync(ct).ConfigureAwait(true);
        var batch = new List<(OutboxItem Item, JsonObject Mutation)>();
        var batchBytes = 0;
        foreach (var item in outbox)
        {
            // Kept on this PC by the plan's limit: not sent until there is room or the plan changes (deletes always go).
            if (!item.Deleted && hold.Items.ContainsKey(LimitHold.Key(item.EntityType, item.EntityId)))
                continue;
            var mutation = await MutationForAsync(item, versions.GetValueOrDefault((item.EntityType, item.EntityId)), ct).ConfigureAwait(true);
            if (mutation is null)
            {
                // Created and deleted before it ever synced, or (automatic resolution) nothing the cloud keeps changed.
                await store.CompleteAsync(item, null, ct).ConfigureAwait(true);
                if (item.EntityType == CloudKinds.Task)
                    await _editClocks.DropAsync(item.EntityId, ct).ConfigureAwait(true);
                continue;
            }

            if (item.EntityType == CloudKinds.Note)
            {
                try
                {
                    await UploadAssetsAsync(tenant, mutation, ct).ConfigureAwait(true);
                }
                catch (CloudApiException e) when (PlanLimits.PlanLimitOf(e) == PlanLimits.HostedBytes)
                {
                    // A picture does not fit in the plan's storage: the note waits on this PC with its pictures.
                    await HoldItemAsync(item, PlanLimits.HostedBytes, e.Message, ct).ConfigureAwait(true);
                    continue;
                }
            }
            if (item.EntityType == CloudKinds.Task)
                await UploadTaskFilesAsync(tenant, mutation, ct).ConfigureAwait(true);
            var size = System.Text.Encoding.UTF8.GetByteCount(mutation.ToJsonString());
            if (batch.Count > 0 && (batch.Count >= 100 || batchBytes + size > MaxPushBytes))
            {
                await SendAsync(tenant, batch, ct).ConfigureAwait(true);
                batch.Clear();
                batchBytes = 0;
            }

            batch.Add((item, mutation));
            batchBytes += size;
        }

        if (batch.Count > 0)
            await SendAsync(tenant, batch, ct).ConfigureAwait(true);
    }

    private async Task SendAsync(string tenant, List<(OutboxItem Item, JsonObject Mutation)> mutations, CancellationToken ct)
    {
        await store.MarkAttemptedAsync(mutations.Select(m => m.Item.Seq).ToList(), ct).ConfigureAwait(true);
        var body = new JsonObject { ["mutations"] = new JsonArray(mutations.Select(m => (JsonNode)m.Mutation).ToArray()) };
        var response = await api.CallAsync(HttpMethod.Post, "/v1/sync/push", body, tenant, ct).ConfigureAwait(true);
        var results = (response["results"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        for (var i = 0; i < results.Count && i < mutations.Count; i++)
            await HandleResultAsync(mutations[i].Item, results[i], ct).ConfigureAwait(true);
        if (Adaptive.SyncHint.Parse(response["sync_hint"] as JsonObject) is { } hint)
        {
            _runHint = hint;
            SyncHintReceived?.Invoke(hint);
        }
    }

    /// <summary>
    /// Pictures referenced by a note are uploaded before the note, so other devices never see a note whose pictures
    /// are not available yet. Content-addressed: a picture already in the cloud is not sent again.
    /// </summary>
    private async Task UploadAssetsAsync(string tenant, JsonObject mutation, CancellationToken ct)
    {
        if (assets is null)
            return;
        var note = (mutation["resource"] ?? mutation["changes"]) as JsonObject;
        foreach (var sha in (note?["assets"] as JsonArray ?? []).Select(n => n?.GetValue<string>()).OfType<string>())
        {
            var stored = await assets.ReadAsync(sha, ct).ConfigureAwait(true);
            if (stored is null || stored.Value.Asset.Uploaded)
                continue;
            var data = stored.Value.Data;
            var mime = stored.Value.Asset.MimeType;
            using var response = await api.SendAuthorizedAsync(HttpMethod.Put, "/v1/note-assets/" + sha, () =>
            {
                var content = new ByteArrayContent(data);
                content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(mime);
                return content;
            }, tenant, ct).ConfigureAwait(true);
            await CloudApi.EnsureSuccessAsync(response, ct).ConfigureAwait(true);
            await ((INoteStore)store).MarkAssetUploadedAsync(sha, ct).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Files attached to a task go up before the task that lists them, so another device that sees the attachment can
    /// fetch it. Content-addressed (PUT /v1/task-files/{sha256}): a file already uploaded is not resent and an
    /// interrupted upload is sent again whole. A file the server refuses for good (too large, no room) is remembered
    /// as failed and the task still syncs. Bytes never go into task JSON.
    /// </summary>
    private async Task UploadTaskFilesAsync(string tenant, JsonObject mutation, CancellationToken ct)
    {
        if (taskFiles is null)
            return;
        var task = (mutation["resource"] ?? mutation["changes"]) as JsonObject;
        if (task?["attachments"] is not JsonArray list)
            return;
        var uploaded = await ShaSetAsync("task_files_uploaded", ct).ConfigureAwait(true);
        var failed = await FailedTaskFilesAsync(ct).ConfigureAwait(true);
        var since = await FilesSinceAsync(ct).ConfigureAwait(true);
        var choice = await LegacyTaskFilesChoiceAsync(ct).ConfigureAwait(true);
        var changed = false;
        foreach (var node in list.OfType<JsonObject>())
        {
            var attachment = node.Deserialize<TaskAttachment>(Json);
            if (attachment is null)
                continue;
            if (choice != true && IsLegacy(attachment, since, uploaded))
            {
                // Kept on this PC: the task syncs with the file's name and size only (relativePath is meaningless elsewhere).
                node.Remove("sha256");
                node.Remove("mediaType");
                if (choice is null && !_legacyRaised)
                {
                    _legacyRaised = true;
                    LegacyTaskFilesWaiting?.Invoke();
                }
                continue;
            }
            if (!TaskAttachment.IsHash(attachment.Sha256) || uploaded.Contains(attachment.Sha256!))
                continue;
            // Refused for the plan's storage: stays on this PC, not retried until there is room or the plan changes.
            if (_hold?.Files.Contains(attachment.Sha256!) == true)
                continue;
            if (taskFiles.Resolve(attachment) is not { } path)
                continue;
            var sha = attachment.Sha256!;
            try
            {
                var data = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(true);
                using var response = await api.SendAuthorizedAsync(HttpMethod.Put, "/v1/task-files/" + sha, () =>
                {
                    var content = new ByteArrayContent(data);
                    content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
                    return content;
                }, tenant, ct).ConfigureAwait(true);
                await CloudApi.EnsureSuccessAsync(response, ct).ConfigureAwait(true);
                uploaded.Add(sha);
                failed.Remove(sha);
                changed = true;
            }
            catch (CloudApiException e) when (PlanLimits.PlanLimitOf(e) == PlanLimits.HostedBytes)
            {
                failed[sha] = e.Message;
                changed = true;
                await HoldFileAsync(mutation["resource_id"]?.GetValue<string>(), attachment, e.Message, ct).ConfigureAwait(true);
            }
            // 408 UPLOAD_INCOMPLETE (the transfer broke off) is retried like 429/503, never recorded as a failure. A
            // space quota of files (507 without error.limit, a technical cap) is a refusal like a 4xx.
            catch (CloudApiException e) when (!e.IsNetwork && (e.Status is not (401 or 403 or 408 or 429) && e.Status < 500 || e.Code == PlanLimits.StorageQuotaExceeded))
            {
                failed[sha] = e.Message;
                changed = true;
            }
            catch (IOException)
            {
                // The file is in use or gone: try again next time.
            }
        }

        if (changed)
        {
            await store.SetMetaAsync("task_files_uploaded", new JsonArray(uploaded.Select(s => (JsonNode)s).ToArray()).ToJsonString(), ct).ConfigureAwait(true);
            await store.SetMetaAsync("task_files_failed", failed.Count == 0 ? null : JsonSerializer.Serialize(failed), ct).ConfigureAwait(true);
        }
    }

    private bool _legacyRaised;

    /// <summary>
    /// A file attached on this PC (its own copy, not one downloaded from the cloud) before this profile's Cloud Sync
    /// first handled attachments, and not already in cloud storage.
    /// </summary>
    private bool IsLegacy(TaskAttachment attachment, DateTimeOffset? since, HashSet<string> uploaded) =>
        since is { } start && attachment.AddedUtc < start && !string.IsNullOrEmpty(attachment.RelativePath)
        && !(TaskAttachment.IsHash(attachment.Sha256) && uploaded.Contains(attachment.Sha256!))
        && taskFiles?.Resolve(attachment) is not null;

    private async Task<DateTimeOffset?> FilesSinceAsync(CancellationToken ct)
    {
        if (await store.GetMetaAsync(FilesSinceKey, ct).ConfigureAwait(true) is { } text
            && DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var since))
            return _sinceSeen = since;
        var now = clock.UtcNow;
        await store.SetMetaAsync(FilesSinceKey, now.ToString("O", System.Globalization.CultureInfo.InvariantCulture), ct).ConfigureAwait(true);
        return _sinceSeen = now;
    }

    /// <summary>The user's decision about files attached before Cloud Sync handled attachments: true upload, false keep on this PC, null not asked yet (kept).</summary>
    public async Task<bool?> LegacyTaskFilesChoiceAsync(CancellationToken ct = default) =>
        _choiceSeen = await store.GetMetaAsync(LegacyChoiceKey, ct).ConfigureAwait(true) switch { "upload" => true, "keep" => false, _ => null };

    /// <summary>Records the decision. Choosing upload re-queues the tasks that list such files, so they go up on the next sync.</summary>
    public async Task SetLegacyTaskFilesChoiceAsync(bool upload, CancellationToken ct = default)
    {
        await store.SetMetaAsync(LegacyChoiceKey, upload ? "upload" : "keep", ct).ConfigureAwait(true);
        _choiceSeen = upload;
        _legacyRaised = false;
    }

    /// <summary>Tasks with files that the decision is about (for the prompt's wording and for re-queueing).</summary>
    public async Task<IReadOnlyList<TodoTask>> LegacyTaskFileTasksAsync(CancellationToken ct = default)
    {
        if (taskFiles is null)
            return [];
        var since = await FilesSinceAsync(ct).ConfigureAwait(true);
        var uploaded = await ShaSetAsync("task_files_uploaded", ct).ConfigureAwait(true);
        return board.Tasks.Where(t => t.Attachments.Any(a => IsLegacy(a, since, uploaded))).ToList();
    }

    private async Task<HashSet<string>> ShaSetAsync(string key, CancellationToken ct)
    {
        var set = await store.GetMetaAsync(key, ct).ConfigureAwait(true) is { } json && JsonNode.Parse(json) is JsonArray a
            ? a.Select(n => n?.GetValue<string>()).OfType<string>().ToHashSet()
            : [];
        if (key == "task_files_uploaded")
            _uploadedSeen = set;
        return set;
    }

    private async Task<Dictionary<string, string>> FailedTaskFilesAsync(CancellationToken ct)
    {
        var failed = await store.GetMetaAsync("task_files_failed", ct).ConfigureAwait(true) is { } json
            ? JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? []
            : [];
        _failedSeen = failed;
        return failed;
    }

    // Last known upload state, so the task details can show it without waiting (Dev-only spec U9).
    private HashSet<string>? _uploadedSeen;
    private Dictionary<string, string>? _failedSeen;
    private DateTimeOffset? _sinceSeen;
    private bool? _choiceSeen;

    /// <summary>Cloud Sync is on for this profile (as of the last enable, pause or sync).</summary>
    public bool FilesSyncOn { get; private set; }

    /// <summary>The transfer state of a file on this PC, from what this engine last read; null before the first read.</summary>
    public TaskFileTransfer? KnownTaskFileState(TaskAttachment attachment)
    {
        if (_uploadedSeen is null || !TaskAttachment.IsHash(attachment.Sha256))
            return null;
        var sha = attachment.Sha256!;
        if (_uploadedSeen.Contains(sha))
            return new TaskFileTransfer(TaskFileTransferState.Synced, null);
        if (_failedSeen?.GetValueOrDefault(sha) is { } error)
            return new TaskFileTransfer(TaskFileTransferState.Failed, error);
        if (_choiceSeen != true && _sinceSeen is { } since && attachment.AddedUtc < since && !string.IsNullOrEmpty(attachment.RelativePath))
            return new TaskFileTransfer(TaskFileTransferState.KeptOnThisPc, null);
        return new TaskFileTransfer(TaskFileTransferState.Queued, null);
    }

    /// <summary>Reads the upload state once, so <see cref="KnownTaskFileState"/> has something to show at start.</summary>
    public async Task WarmTaskFileStateAsync(CancellationToken ct = default)
    {
        FilesSyncOn = await EnabledAsync(ct).ConfigureAwait(true);
        await ShaSetAsync("task_files_uploaded", ct).ConfigureAwait(true);
        await FailedTaskFilesAsync(ct).ConfigureAwait(true);
        _choiceSeen = await LegacyTaskFilesChoiceAsync(ct).ConfigureAwait(true);
        if (await store.GetMetaAsync(FilesSinceKey, ct).ConfigureAwait(true) is { } text
            && DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var since))
            _sinceSeen = since;
    }

    /// <summary>
    /// Retry for a file whose upload was refused (Dev-only spec U9): forget the error, queue the task that lists it again
    /// (its files go up before it is pushed) and sync now.
    /// </summary>
    public async Task<SyncStatus> RetryTaskFileAsync(string taskId, string sha256, CancellationToken ct = default)
    {
        var failed = await FailedTaskFilesAsync(ct).ConfigureAwait(true);
        if (failed.Remove(sha256))
            await store.SetMetaAsync("task_files_failed", failed.Count == 0 ? null : JsonSerializer.Serialize(failed), ct).ConfigureAwait(true);
        _failedSeen = failed;
        await board.UpdateTaskAsync(taskId, _ => { }, "Retry file", undoable: false).ConfigureAwait(true);
        return await SyncNowAsync(ct).ConfigureAwait(true);
    }

    /// <summary>Whether the file is known to be in cloud storage, and why its upload failed (null when it did not).</summary>
    public async Task<(bool Uploaded, string? Error)> TaskFileStateAsync(string sha256, CancellationToken ct = default)
    {
        var uploaded = (await ShaSetAsync("task_files_uploaded", ct).ConfigureAwait(true)).Contains(sha256);
        return (uploaded, (await FailedTaskFilesAsync(ct).ConfigureAwait(true)).GetValueOrDefault(sha256));
    }

    private async Task RefreshTaskFileLimitsAsync(string tenant, CancellationToken ct)
    {
        if (taskFiles is null)
            return;
        try
        {
            var limits = await api.CallAsync(HttpMethod.Get, "/v1/task-files/limits", null, tenant, ct).ConfigureAwait(true);
            if (limits["max_file_bytes"]?.GetValue<long>() is > 0 and var bytes)
                MaxTaskFileBytes = bytes;
            if (limits["max_per_task"]?.GetValue<int>() is > 0 and var count)
                MaxTaskFilesPerTask = count;
        }
        catch (Exception e) when (e is CloudApiException or InvalidOperationException or FormatException)
        {
            // Keep the defaults.
        }
    }

    /// <summary>
    /// Downloads an attachment added on another device (when it is opened). True when its bytes are now on this PC;
    /// false when the cloud does not have them (not uploaded yet) or Cloud Sync is off.
    /// </summary>
    public async Task<bool> DownloadTaskFileAsync(string sha256, CancellationToken ct = default)
    {
        if (taskFiles is null || !TaskAttachment.IsHash(sha256) || await store.GetMetaAsync("tenant", ct).ConfigureAwait(true) is not { } tenant
            || !await EnabledAsync(ct).ConfigureAwait(true))
            return false;
        using var response = await api.SendAuthorizedAsync(HttpMethod.Get, "/v1/task-files/" + sha256, () => null, tenant, ct).ConfigureAwait(true);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return false;
        await CloudApi.EnsureSuccessAsync(response, ct).ConfigureAwait(true);
        var data = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(true);
        return taskFiles.SaveDownloaded(sha256, data);
    }

    /// <summary>Downloads pictures of notes from other devices (a few per run; the rest next time).</summary>
    private async Task DownloadAssetsAsync(string tenant, CancellationToken ct)
    {
        if (assets is null || !NotesActive())
            return;
        var pending = await PendingDownloadsAsync(ct).ConfigureAwait(true);
        if (pending.Count == 0)
            return;
        var left = new List<string>();
        var done = 0;
        foreach (var sha in pending)
        {
            if (assets.HasFile(sha))
                continue;
            if (done >= MaxDownloadsPerRun)
            {
                left.Add(sha);
                continue;
            }

            done++;
            ModuleActivity.Count(ModuleWork.NotePictureDownload);
            if (!await DownloadAssetAsync(tenant, sha, ct).ConfigureAwait(true))
                left.Add(sha);
        }

        await store.SetMetaAsync("asset_downloads", left.Count == 0 ? null : new JsonArray(left.Select(s => (JsonNode)s).ToArray()).ToJsonString(), ct).ConfigureAwait(true);
    }

    /// <summary>One picture from the cloud (also used when a note is opened before its pictures arrived).</summary>
    public async Task<bool> DownloadAssetAsync(string tenant, string sha, CancellationToken ct = default)
    {
        if (assets is null)
            return false;
        try
        {
            using var response = await api.SendAuthorizedAsync(HttpMethod.Get, "/v1/note-assets/" + sha, () => null, tenant, ct).ConfigureAwait(true);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                return true; // deleted in the cloud: nothing to fetch, do not retry
            await CloudApi.EnsureSuccessAsync(response, ct).ConfigureAwait(true);
            var data = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(true);
            return await assets.AddDownloadedAsync(sha, data, ct).ConfigureAwait(true);
        }
        catch (CloudApiException e) when (!e.IsNetwork)
        {
            return false;
        }
    }

    private async Task<List<string>> PendingDownloadsAsync(CancellationToken ct) =>
        await store.GetMetaAsync("asset_downloads", ct).ConfigureAwait(true) is { } json && JsonNode.Parse(json) is JsonArray a
            ? a.Select(n => n?.GetValue<string>()).OfType<string>().ToList()
            : [];

    private async Task QueueDownloadsAsync(IEnumerable<Note> incoming, CancellationToken ct)
    {
        if (assets is null)
            return;
        var missing = incoming.SelectMany(n => n.Assets).Where(sha => !assets.HasFile(sha)).ToList();
        if (missing.Count == 0)
            return;
        var pending = await PendingDownloadsAsync(ct).ConfigureAwait(true);
        pending.AddRange(missing.Where(m => !pending.Contains(m)));
        await store.SetMetaAsync("asset_downloads", new JsonArray(pending.Select(s => (JsonNode)s).ToArray()).ToJsonString(), ct).ConfigureAwait(true);
    }

    private async Task<JsonObject?> CurrentAsync(string type, string id, CancellationToken ct) => type switch
    {
        CloudKinds.Task => board.FindTask(id) is { } t ? (JsonObject)JsonSerializer.SerializeToNode(t, Json)! : null,
        CloudKinds.List => board.FindList(id) is { } l ? (JsonObject)JsonSerializer.SerializeToNode(l, Json)! : null,
        CloudKinds.Group => board.FindGroup(id) is { } g ? (JsonObject)JsonSerializer.SerializeToNode(g, Json)! : null,
        CloudKinds.NoteFolder => notes?.FindFolder(id) is { } f ? (JsonObject)JsonSerializer.SerializeToNode(f, Json)! : null,
        CloudKinds.Note => notes is not null && await notes.GetAsync(id, ct).ConfigureAwait(true) is { } n ? (JsonObject)JsonSerializer.SerializeToNode(n, Json)! : null,
        CloudKinds.Tag => tags?.Find(id) is { } tag ? (JsonObject)JsonSerializer.SerializeToNode(tag, Json)! : null,
        CloudKinds.TagLink => tags?.FindLink(id) is { } link ? (JsonObject)JsonSerializer.SerializeToNode(link, Json)! : null,
        CloudKinds.SpaceConfig => spaces?.Find(id) is { } config ? (JsonObject)JsonSerializer.SerializeToNode(config, Json)! : null,
        CloudKinds.SpaceItem => spaces?.FindItem(id) is { } spaceItem ? (JsonObject)JsonSerializer.SerializeToNode(spaceItem, Json)! : null,
        _ => null,
    };

    private async Task<JsonObject?> MutationForAsync(OutboxItem item, SyncVersion? version, CancellationToken ct)
    {
        var current = item.Deleted ? null : await CurrentAsync(item.EntityType, item.EntityId, ct).ConfigureAwait(true);
        var m = new JsonObject { ["mutation_id"] = item.MutationId, ["resource_type"] = item.EntityType, ["resource_id"] = item.EntityId };
        if (current is null)
        {
            if (version is null)
                return null;
            m["action"] = "delete";
            m["base_version"] = version.Version;
        }
        else if (version is null && item.EntityType == CloudKinds.SpaceConfig
            && (current["kind"]?.GetValue<string>() == HeyGenda.Core.Spaces.SpaceRules.Private || item.EntityId.StartsWith(HeyGenda.Core.Spaces.SpaceRules.PrivateIdPrefix, StringComparison.Ordinal)))
        {
            return null; // a Private Space is never created through sync (422 SPACE_NOT_AVAILABLE): only a claim provisions one
        }
        else if (version is null)
        {
            m["action"] = "create";
            m["resource"] = current;
        }
        else
        {
            m["action"] = "patch";
            m["base_version"] = version.Version;
            m["changes"] = Diff(version.ServerJson, current);
        }

        if (AutoResolve && item.EntityType == CloudKinds.Task)
            return await AutoMutationAsync(item, m, current, ct).ConfigureAwait(true);
        return m;
    }

    /// <summary>
    /// Automatic resolution (BL-098): the server lets a field changed here win only if this edit is the later one, so a
    /// patch carries only what this PC changed since the server copy (an unchanged field must never overwrite a newer
    /// edit from another device); collections go as whole arrays. <c>edited_at</c> is the task's latest local edit and
    /// <c>field_edited_at</c> the edit of each field or item, both as stamped when the edit was saved. Null: nothing to
    /// send.
    /// </summary>
    private async Task<JsonObject?> AutoMutationAsync(OutboxItem item, JsonObject m, JsonObject? current, CancellationToken ct)
    {
        var modified = current?["modifiedUtc"] is JsonValue mv && mv.TryGetValue<DateTimeOffset>(out var at) ? at : (DateTimeOffset?)null;
        if (m["action"]?.GetValue<string>() == "patch")
        {
            var versions = await store.VersionsAsync(ct).ConfigureAwait(true);
            var changes = AutoDiff(versions.GetValueOrDefault((CloudKinds.Task, item.EntityId))?.ServerJson, current!);
            if (changes is null)
                return null;
            m["changes"] = changes;
        }

        var whole = await _editClocks.WholeAsync(item.EntityId, modified, ct).ConfigureAwait(true);
        var stamps = await _editClocks.ForAsync(item.EntityId, ct).ConfigureAwait(true);
        m["conflict_policy"] = "auto";
        m["edited_at"] = Adaptive.TaskEditClocks.Format(whole);
        if (m["changes"] is JsonObject patch)
        {
            var fields = new JsonObject();
            foreach (var (key, stamp) in stamps.Where(p => p.Key != Adaptive.TaskEditClocks.Whole).OrderByDescending(p => p.Value))
            {
                var field = key.Split('/')[0];
                if (patch.ContainsKey(field) && fields.Count < Adaptive.TaskEditClocks.MaxKeys)
                    fields[key] = Adaptive.TaskEditClocks.Format(stamp);
            }

            if (fields.Count > 0)
                m["field_edited_at"] = fields;
        }

        _sentStamps[item.MutationId] = stamps;
        return m;
    }

    /// <summary>
    /// The fields of <paramref name="current"/> that differ from the server copy (compared through the model, so
    /// formatting is not an edit; reminder delivery state is per device). Removed fields are null, changed collections
    /// whole arrays. Null when nothing the cloud keeps changed.
    /// </summary>
    public static JsonObject? AutoDiff(string? serverJson, JsonObject current)
    {
        if (serverJson is null || JsonSerializer.Deserialize<TodoTask>(serverJson, Json) is not { } baseTask)
            return (JsonObject)current.DeepClone();
        var old = Adaptive.TaskEditClocks.Serialize(baseTask);
        var patch = new JsonObject();
        foreach (var key in old.Select(p => p.Key).Union(current.Select(p => p.Key)).Where(k => k != "modifiedUtc"))
        {
            if (Adaptive.TaskEditClocks.Collections.Contains(key))
            {
                var a = Adaptive.TaskEditClocks.Items(key, old[key]);
                var b = Adaptive.TaskEditClocks.Items(key, current[key]);
                var same = a.Count == b.Count && a.Keys.SequenceEqual(b.Keys) && a.All(p => JsonNode.DeepEquals(p.Value, b[p.Key]));
                if (!same)
                    patch[key] = current[key]?.DeepClone() ?? new JsonArray();
                continue;
            }

            var before = old[key] is JsonArray { Count: 0 } ? null : old[key];
            var after = current[key] is JsonArray { Count: 0 } ? null : current[key];
            if (!JsonNode.DeepEquals(before, after))
                patch[key] = current[key]?.DeepClone();
        }

        if (patch.Count == 0)
            return null;
        if (current["modifiedUtc"] is { } modifiedUtc)
            patch["modifiedUtc"] = modifiedUtc.DeepClone();
        return patch;
    }

    /// <summary>Merge patch from the last server copy: removed fields become null.</summary>
    public static JsonObject Diff(string? serverJson, JsonObject current)
    {
        var patch = (JsonObject)current.DeepClone();
        if (serverJson is not null && JsonNode.Parse(serverJson) is JsonObject old)
        {
            foreach (var (key, _) in old)
            {
                if (!patch.ContainsKey(key))
                    patch[key] = null;
            }
        }

        return patch;
    }

    private async Task HandleResultAsync(OutboxItem item, JsonObject result, CancellationToken ct)
    {
        if (result["status"]?.GetValue<string>() == "rejected" && await PlanLimitOfAsync(item, result, ct).ConfigureAwait(true) is { } limit)
        {
            await HoldItemAsync(item, limit, result["message"]?.GetValue<string>(), ct).ConfigureAwait(true);
            return;
        }

        switch (result["status"]?.GetValue<string>())
        {
            case "applied" when _sentStamps.Remove(result["mutation_id"]?.GetValue<string>() ?? item.MutationId, out var stamps):
                await AppliedAutoAsync(item, result, stamps, ct).ConfigureAwait(true);
                break;
            case "applied":
                var record = result["record"] as JsonObject;
                await store.CompleteAsync(item, record is null ? null : VersionOf(item.EntityType, record), ct).ConfigureAwait(true);
                break;
            // Todelora Spaces: the cloud's configuration is adopted (ALREADY_EXISTS: another device enabled the same
            // Space first); an item edited on both sides keeps this PC's edit on top of the newer version. No copies.
            case "conflict" when CloudKinds.IsSpaceKind(item.EntityType) && spaces is not null:
                await SpaceConflictAsync(item, result, ct).ConfigureAwait(true);
                await store.CompleteAsync(item, null, ct).ConfigureAwait(true);
                break;
            // A Space on another device uses the tag deleted here: the cloud kept it, and so does this PC.
            case "rejected" when item.EntityType == CloudKinds.Tag && item.Deleted && result["code"]?.GetValue<string>() == "TAG_IN_USE":
                await RestoreTagAsync(item, ct).ConfigureAwait(true);
                await store.CompleteAsync(item, null, ct).ConfigureAwait(true);
                break;
            case "conflict":
                await KeepBothAsync(item, result["current"] as JsonObject, result["current_deleted"]?.GetValue<bool>() == true, ct).ConfigureAwait(true);
                await store.CompleteAsync(item, null, ct).ConfigureAwait(true);
                break;
            // Two devices made the same tag name offline: the cloud kept the first, and this PC's tag is merged into it
            // after the pull (MergeDuplicateTagsAsync), together with the links that named it. Nothing to report.
            case "rejected" when CloudKinds.IsTagKind(item.EntityType) && result["code"]?.GetValue<string>() is "TAG_NAME_TAKEN" or "INVALID_REFERENCE":
                await store.CompleteAsync(item, null, ct).ConfigureAwait(true);
                break;
            default:
                await store.AddIssueAsync(item.EntityType, item.EntityId, TitleOf(item.EntityType, item.EntityId),
                    "Not synced: " + (result["message"]?.GetValue<string>() ?? "the cloud did not accept this change.") + " It is still on this PC.", clock.UtcNow, ct).ConfigureAwait(true);
                await store.CompleteAsync(item, null, ct).ConfigureAwait(true);
                break;
        }
    }

    /// <summary>
    /// An automatically resolved task (BL-098): the answer is always applied. The canonical task in <c>record</c> becomes
    /// this PC's copy (unless it was edited again meanwhile: that edit goes next, on the new base); <c>deleted</c> means
    /// the task is gone everywhere. The outbox entry is dropped; no conflict copy, no prompt.
    /// </summary>
    private async Task AppliedAutoAsync(OutboxItem item, JsonObject result, IReadOnlyDictionary<string, DateTimeOffset> stamps, CancellationToken ct)
    {
        var record = result["record"] as JsonObject;
        var resolution = result["resolution"]?.GetValue<string>();
        await store.CompleteAsync(item, record is null ? null : VersionOf(item.EntityType, record), ct).ConfigureAwait(true);
        await _editClocks.ForgetAsync(item.EntityId, stamps, ct).ConfigureAwait(true);
        if (result["current_deleted"]?.GetValue<bool>() == true || resolution == "deleted")
        {
            await ApplyAsync([new JsonObject { ["resource_type"] = item.EntityType, ["action"] = "delete", ["resource_id"] = item.EntityId }], null, ct, force: true).ConfigureAwait(true);
            await _editClocks.DropAsync(item.EntityId, ct).ConfigureAwait(true);
            return;
        }

        if (resolution is null || record is null)
            return; // nothing concurrent: the record is what this PC sent
        if ((await store.OutboxAsync(ct).ConfigureAwait(true)).Any(i => i.EntityType == item.EntityType && i.EntityId == item.EntityId))
            return;
        await ApplyAsync([new JsonObject { ["resource_type"] = item.EntityType, ["action"] = "upsert", ["resource_id"] = item.EntityId, ["record"] = record.DeepClone() }], null, ct, force: true).ConfigureAwait(true);
    }

    private static SyncVersion? VersionOf(string type, JsonObject record) =>
        record["version"]?.GetValue<long>() is { } v ? new SyncVersion(type, record["id"]!.GetValue<string>(), v, record[type]?.ToJsonString()) : null;

    private string TitleOf(string type, string id) => type switch
    {
        CloudKinds.Task => board.FindTask(id)?.Title,
        CloudKinds.List => board.FindList(id)?.Name,
        CloudKinds.Group => board.FindGroup(id)?.Name,
        CloudKinds.NoteFolder => notes?.FindFolder(id)?.Name,
        CloudKinds.Note => notes?.Find(id)?.DisplayTitle,
        CloudKinds.Tag => tags?.Find(id)?.Name is { } name ? "Tag “" + name + "”" : null,
        CloudKinds.TagLink => "Tag on an item",
        CloudKinds.SpaceConfig => spaces?.Find(id) is { } config ? HeyGenda.Core.Spaces.SpaceRules.DisplayName(config) + " Space" : "Space",
        CloudKinds.SpaceItem => spaces?.FindItem(id) is { } spaceItem ? HeyGenda.Core.Spaces.SpaceRules.ItemTypeName(spaceItem.ItemType) + " in a Space" : "Space item",
        _ => null,
    } ?? "Item";

    /// <summary>
    /// Both sides changed. The cloud version takes the original id (so all devices converge); the local version is kept
    /// as a new task marked "(conflict copy)" and queued. The user sees it under Sync issues. Nothing is lost.
    /// Attachments are merged three-way on the original task instead (Dev-only spec BE-03): a file removed here is not
    /// brought back, files added on either side are kept, and the copy carries no attachments, so files are never
    /// duplicated. When only attachments differ, the merge is all there is: no copy and no sync issue.
    /// </summary>
    private async Task KeepBothAsync(OutboxItem item, JsonObject? current, bool currentDeleted, CancellationToken ct)
    {
        var title = TitleOf(item.EntityType, item.EntityId);
        // Tags: the cloud's state is adopted without a copy (a tag added on one device and removed on another resolve in
        // server order; the item itself is never changed by a tag conflict).
        var report = !CloudKinds.IsTagKind(item.EntityType);
        JsonArray? mergedFiles = null;
        if (item.EntityType == CloudKinds.Task && board.FindTask(item.EntityId) is { } mine)
        {
            var serverJson = (await store.VersionsAsync(ct).ConfigureAwait(true)).GetValueOrDefault((CloudKinds.Task, item.EntityId))?.ServerJson;
            var localJson = await CurrentAsync(CloudKinds.Task, item.EntityId, ct).ConfigureAwait(true);
            // Compared through the model, so formatting differences (Z vs +00:00, absent vs empty) are not edits.
            var baseTask = serverJson is null ? null : JsonSerializer.Deserialize<TodoTask>(serverJson, Json);
            var otherChanges = baseTask is null || OtherThanAttachments((JsonObject)JsonSerializer.SerializeToNode(baseTask, Json)!, localJson!);
            var remoteFiles = current?[item.EntityType]?["attachments"] as JsonArray;
            var remoteExists = current is not null && !currentDeleted;
            if (remoteExists)
            {
                var baseFiles = serverJson is null ? null : JsonNode.Parse(serverJson)?["attachments"] as JsonArray;
                mergedFiles = AttachmentMerge.Merge(baseFiles, localJson!["attachments"] as JsonArray, remoteFiles);
                if (AttachmentMerge.SameIds(mergedFiles, remoteFiles))
                    mergedFiles = null;
            }

            report = !remoteExists || otherChanges;
            if (report)
            {
                await board.AddTaskAsync(mine.ListId, mine.Title + " (conflict copy)", t =>
                {
                    t.Notes = mine.Notes; t.Important = mine.Important; t.Completed = mine.Completed; t.DueDate = mine.DueDate; t.DueTime = mine.DueTime;
                    t.MyDayDate = mine.MyDayDate; t.StartDate = mine.StartDate; t.Recurrence = mine.Recurrence;
                    t.Subtasks = mine.Subtasks.Select(s => s.Clone()).ToList();
                    t.Reminders = mine.Reminders.Select(r => new TaskReminder { At = r.At }).ToList();
                    // The original is gone on the server: the copy is where this PC's files stay listed.
                    if (!remoteExists)
                        t.Attachments = mine.Attachments.Select(a => a.Clone()).ToList();
                }).ConfigureAwait(true);
            }
        }

        string? copyId = null;
        if (item.EntityType == CloudKinds.Note && notes is not null && await notes.GetAsync(item.EntityId, ct).ConfigureAwait(true) is { } myNote)
            copyId = (await notes.ConflictCopyAsync(myNote).ConfigureAwait(true)).Id;

        if (current is not null && !currentDeleted)
            await ApplyAsync([new JsonObject { ["resource_type"] = item.EntityType, ["action"] = "upsert", ["resource_id"] = item.EntityId, ["record"] = current.DeepClone() }], null, ct, force: true).ConfigureAwait(true);
        if (currentDeleted)
            await ApplyAsync([new JsonObject { ["resource_type"] = item.EntityType, ["action"] = "delete", ["resource_id"] = item.EntityId }], null, ct, force: true).ConfigureAwait(true);
        if (mergedFiles is not null)
        {
            var files = mergedFiles.Deserialize<List<TaskAttachment>>(Json) ?? [];
            await board.UpdateTaskAsync(item.EntityId, t => t.Attachments = files, "Merge files", undoable: false).ConfigureAwait(true);
        }
        if (report)
            await store.AddIssueAsync(item.EntityType, item.EntityId, title,
                currentDeleted ? "It was deleted on another device while you edited it here. Your version was kept as a conflict copy."
                    : "It was changed on another device too. The other version is shown; yours was kept as a conflict copy.",
                clock.UtcNow, ct, copyId).ConfigureAwait(true);
    }

    /// <summary>True when the two task objects differ in more than attachments (and the modified time, which every edit changes).</summary>
    private static bool OtherThanAttachments(JsonObject a, JsonObject b) =>
        a.Select(p => p.Key).Union(b.Select(p => p.Key)).Where(k => k is not ("attachments" or "modifiedUtc"))
            .Any(k => !JsonNode.DeepEquals(a[k], b[k]));

    // ------------------------------------------------------------------ pull

    private async Task PullAsync(string tenant, CancellationToken ct)
    {
        var cursor = await store.GetMetaAsync("cursor", ct).ConfigureAwait(true);
        if (cursor is null)
        {
            await BootstrapAsync(tenant, ct).ConfigureAwait(true);
            return;
        }

        while (true)
        {
            JsonObject page;
            try
            {
                page = await api.CallAsync(HttpMethod.Get, "/v1/sync/changes?limit=500&cursor=" + Uri.EscapeDataString(cursor), tenant: tenant, cancellationToken: ct).ConfigureAwait(true);
            }
            catch (CloudApiException e) when (e.Code is "CURSOR_EXPIRED" or "INVALID_CURSOR")
            {
                // Too old: download everything again and merge; unsent local changes stay queued.
                await BootstrapAsync(tenant, ct).ConfigureAwait(true);
                return;
            }

            var changes = (page["changes"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            cursor = page["cursor"]!.GetValue<string>();
            await ApplyAsync(changes, cursor, ct).ConfigureAwait(true);
            if (page["has_more"]?.GetValue<bool>() != true)
                break;
        }
    }

    /// <summary>
    /// Applies feed items in one transaction together with the cursor. Items with unsent local edits are skipped:
    /// the local edit is pushed next and the server reports a conflict if both changed.
    /// </summary>
    private async Task ApplyAsync(IReadOnlyList<JsonObject> items, string? cursor, CancellationToken ct, bool force = false)
    {
        var pending = (await store.OutboxAsync(ct).ConfigureAwait(true)).Select(i => (i.EntityType, i.EntityId)).ToHashSet();
        var changes = new TodoChangeSet();
        var versions = new List<SyncVersion>();
        var noteChanges = new NoteChangeSet();
        var noteVersions = new List<SyncVersion>();
        var tagChanges = new HeyGenda.Core.Tags.TagChangeSet();
        var tagVersions = new List<SyncVersion>();
        var spaceChanges = new HeyGenda.Core.Spaces.SpaceChangeSet();
        var spaceVersions = new List<SyncVersion>();
        foreach (var item in items)
        {
            var type = item["resource_type"]?.GetValue<string>();
            var id = item["resource_id"]?.GetValue<string>();
            if (type is null || id is null || !CloudKinds.Order.Contains(type) || (notes is null && CloudKinds.IsNoteKind(type))
                || (tags is null && CloudKinds.IsTagKind(type)) || (spaces is null && CloudKinds.IsSpaceKind(type)))
                continue; // completions, settings, calendar events and kinds of later versions are not synced by this client
            if (!force && pending.Contains((type, id)))
                continue;
            if (CloudKinds.IsNoteKind(type))
            {
                CollectNote(item, type, id, noteChanges, noteVersions);
                continue;
            }

            if (CloudKinds.IsTagKind(type))
            {
                CollectTag(item, type, id, tagChanges, tagVersions);
                continue;
            }

            if (CloudKinds.IsSpaceKind(type))
            {
                CollectSpace(item, type, id, spaceChanges, spaceVersions);
                continue;
            }

            if (item["action"]?.GetValue<string>() == "delete")
            {
                switch (type)
                {
                    case CloudKinds.Task: if (board.FindTask(id) is not null) changes.DeleteTasks.Add(id); break;
                    case CloudKinds.List: if (board.FindList(id) is { IsDefault: false }) { changes.DeleteLists.Add(id); changes.DeleteTasks.AddRange(board.Tasks.Where(t => t.ListId == id).Select(t => t.Id)); } break;
                    case CloudKinds.Group: if (board.FindGroup(id) is not null) { changes.DeleteGroups.Add(id); foreach (var l in board.Lists.Where(l => l.GroupId == id)) { var c = l.Clone(); c.GroupId = null; changes.UpsertLists.Add(c); } } break;
                }

                continue;
            }

            if (item["record"] is not JsonObject record || record[type] is not JsonObject obj)
                continue;
            versions.Add(new SyncVersion(type, id, record["version"]!.GetValue<long>(), obj.ToJsonString()));
            switch (type)
            {
                case CloudKinds.Task:
                    var task = obj.Deserialize<TodoTask>(Json)!;
                    KeepDeviceReminderState(task, board.FindTask(id));
                    changes.UpsertTasks.Add(task);
                    break;
                case CloudKinds.List:
                    changes.UpsertLists.Add(obj.Deserialize<TaskList>(Json)!);
                    break;
                case CloudKinds.Group:
                    var group = obj.Deserialize<ListGroup>(Json)!;
                    group.Collapsed = board.FindGroup(id)?.Collapsed ?? false; // presentation is per device
                    changes.UpsertGroups.Add(group);
                    break;
            }
        }

        // Notes first, then tasks with the cursor: if the app stops in between, the page is applied again (idempotent).
        if (notes is not null && !noteChanges.IsEmpty)
        {
            await notes.ApplyRemoteAsync(noteChanges, noteVersions, null).ConfigureAwait(true);
            await QueueDownloadsAsync(noteChanges.UpsertNotes, ct).ConfigureAwait(true);
        }

        if (tags is not null && (!tagChanges.IsEmpty || tagVersions.Count > 0))
            await tags.ApplyRemoteAsync(tagChanges, tagVersions).ConfigureAwait(true);

        // Spaces after their tags, before the tasks and the cursor (applied again if the app stops in between).
        if (spaces is not null && (!spaceChanges.IsEmpty || spaceVersions.Count > 0))
            await spaces.ApplyRemoteAsync(spaceChanges, spaceVersions).ConfigureAwait(true);

        await board.ApplyRemoteAsync(changes, versions, cursor).ConfigureAwait(true);
        if (!changes.IsEmpty && changes.UpsertLists.Any(l => l.IsDefault))
            await AdoptCloudDefaultListAsync(ct).ConfigureAwait(true);
    }

    private void CollectNote(JsonObject item, string type, string id, NoteChangeSet changes, List<SyncVersion> versions)
    {
        if (item["action"]?.GetValue<string>() == "delete")
        {
            if (type == CloudKinds.Note && notes!.Find(id) is not null)
                changes.DeleteNotes.Add(id);
            else if (type == CloudKinds.NoteFolder && notes!.FindFolder(id) is not null)
                changes.DeleteFolders.Add(id); // its notes stay; they show in All Notes until moved
            return;
        }

        if (item["record"] is not JsonObject record || record[type] is not JsonObject obj)
            return;
        versions.Add(new SyncVersion(type, id, record["version"]!.GetValue<long>(), obj.ToJsonString()));
        if (type == CloudKinds.Note)
            changes.UpsertNotes.Add(obj.Deserialize<Note>(Json)!);
        else
            changes.UpsertFolders.Add(obj.Deserialize<NoteFolder>(Json)!);
    }

    private void CollectTag(JsonObject item, string type, string id, HeyGenda.Core.Tags.TagChangeSet changes, List<SyncVersion> versions)
    {
        if (item["action"]?.GetValue<string>() == "delete")
        {
            if (type == CloudKinds.Tag && tags!.Find(id) is not null)
                changes.DeleteTags.Add(id);
            else if (type == CloudKinds.TagLink && tags!.FindLink(id) is not null)
                changes.DropLinks.Add(id);
            return;
        }

        if (item["record"] is not JsonObject record || record[type] is not JsonObject obj)
            return;
        versions.Add(new SyncVersion(type, id, record["version"]!.GetValue<long>(), obj.ToJsonString()));
        if (type == CloudKinds.Tag)
            changes.UpsertTags.Add(obj.Deserialize<HeyGenda.Core.Tags.Tag>(Json)!);
        else
            changes.UpsertLinks.Add(obj.Deserialize<HeyGenda.Core.Tags.TagLink>(Json)!);
    }

    private void CollectSpace(JsonObject item, string type, string id, HeyGenda.Core.Spaces.SpaceChangeSet changes, List<SyncVersion> versions)
    {
        if (item["action"]?.GetValue<string>() == "delete")
        {
            if (type == CloudKinds.SpaceConfig && spaces!.Find(id) is not null)
                changes.DeleteConfigs.Add(id); // its items go too; tags, links and tasks stay
            else if (type == CloudKinds.SpaceItem && spaces!.FindItem(id) is not null)
                changes.DeleteItems.Add(id);
            return;
        }

        if (item["record"] is not JsonObject record || record[type] is not JsonObject obj)
            return;
        versions.Add(new SyncVersion(type, id, record["version"]!.GetValue<long>(), obj.ToJsonString()));
        if (type == CloudKinds.SpaceConfig)
            changes.UpsertConfigs.Add(obj.Deserialize<HeyGenda.Core.Spaces.SpaceConfig>(Json)!);
        else
            changes.UpsertItems.Add(obj.Deserialize<HeyGenda.Core.Spaces.SpaceItem>(Json)!);
    }

    private async Task SpaceConflictAsync(OutboxItem item, JsonObject result, CancellationToken ct)
    {
        var current = result["current"] as JsonObject;
        if (result["current_deleted"]?.GetValue<bool>() == true || current?[item.EntityType] is not JsonObject obj)
        {
            // Deleted on another device: deleted here too (tags, links and tasks stay).
            var gone = new HeyGenda.Core.Spaces.SpaceChangeSet();
            (item.EntityType == CloudKinds.SpaceConfig ? gone.DeleteConfigs : gone.DeleteItems).Add(item.EntityId);
            await spaces!.ApplyRemoteAsync(gone, []).ConfigureAwait(true);
            return;
        }

        var version = current["version"]!.GetValue<long>();
        if (item.EntityType == CloudKinds.SpaceConfig)
        {
            await spaces!.AdoptAsync(obj.Deserialize<HeyGenda.Core.Spaces.SpaceConfig>(Json)!, version, obj.ToJsonString()).ConfigureAwait(true);
            return;
        }

        await spaces!.ApplyRemoteAsync(new HeyGenda.Core.Spaces.SpaceChangeSet(), [new SyncVersion(item.EntityType, item.EntityId, version, obj.ToJsonString())]).ConfigureAwait(true);
        if (spaces.FindItem(item.EntityId) is not null)
            await store.EnqueueAsync(item.EntityType, item.EntityId, false, ct).ConfigureAwait(true);
    }

    /// <summary>
    /// The cloud refused to delete a tag a Todelora Space uses (TAG_IN_USE): the tag comes back from its last cloud copy,
    /// and the next pull downloads everything again so its links come back too (nothing is lost; unsent changes stay queued).
    /// </summary>
    private async Task RestoreTagAsync(OutboxItem item, CancellationToken ct)
    {
        if (tags is null)
            return;
        var version = (await store.VersionsAsync(ct).ConfigureAwait(true)).GetValueOrDefault((CloudKinds.Tag, item.EntityId));
        if (version?.ServerJson is { } json && JsonSerializer.Deserialize<HeyGenda.Core.Tags.Tag>(json, Json) is { } tag)
        {
            var changes = new HeyGenda.Core.Tags.TagChangeSet();
            changes.UpsertTags.Add(tag);
            await tags.ApplyRemoteAsync(changes, [version]).ConfigureAwait(true);
            await store.AddIssueAsync(CloudKinds.Tag, item.EntityId, "Tag “" + tag.Name + "”",
                "It was not deleted: a Space uses it. Delete or change the Space first; renaming the tag is fine.", clock.UtcNow, ct).ConfigureAwait(true);
        }

        await store.SetMetaAsync("cursor", null, ct).ConfigureAwait(true);
    }

    /// <summary>A tag this PC created offline with a name the cloud already had is merged into the cloud's tag.</summary>
    private async Task MergeDuplicateTagsAsync(CancellationToken ct)
    {
        if (tags is null)
            return;
        var synced = (await store.VersionsAsync(ct).ConfigureAwait(true)).Keys.Where(k => k.Type == CloudKinds.Tag).Select(k => k.Id).ToHashSet();
        await tags.MergeUnsyncedDuplicatesAsync(synced).ConfigureAwait(true);
    }

    /// <summary>Reminder delivery state (delivered, dismissed, snoozed) belongs to this PC and is never taken from the cloud.</summary>
    private static void KeepDeviceReminderState(TodoTask incoming, TodoTask? local)
    {
        if (local is null)
            return;
        foreach (var reminder in incoming.Reminders)
        {
            if (local.Reminders.FirstOrDefault(r => r.Id == reminder.Id && r.At == reminder.At) is { } mine)
            {
                reminder.DeliveredFor = mine.DeliveredFor;
                reminder.Dismissed = mine.Dismissed;
                reminder.SnoozedUntilUtc = mine.SnoozedUntilUtc;
            }
        }
    }
}
