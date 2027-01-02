using System.Globalization;
using System.Text.Json.Nodes;

namespace HeyGenda.Core.Cloud;

/// <summary>
/// Plan limits of hosted data (backend D-034, D-048, FEATURE-MAP PLAN-LIM-01). On Free the server keeps up to 10,000
/// tasks and 50,000,000 bytes per owner in the personal space; a new task over the limit answers 422 LIMIT_REACHED and a
/// write that grows data 507 STORAGE_QUOTA_EXCEEDED, both with <c>error.limit</c> (<see cref="HostedTasks"/> or
/// <see cref="HostedBytes"/>). The same codes without <c>error.limit</c> are technical caps (every plan), not the plan.
/// </summary>
public static class PlanLimits
{
    public const string HostedTasks = "hosted_tasks";
    public const string HostedBytes = "hosted_bytes";
    public const string LimitReached = "LIMIT_REACHED";
    public const string StorageQuotaExceeded = "STORAGE_QUOTA_EXCEEDED";

    /// <summary>The plan limit a REST error names (<c>error.limit</c>), or null for a technical cap or any other error.</summary>
    public static string? PlanLimitOf(CloudApiException e) =>
        e.Code is LimitReached or StorageQuotaExceeded ? LimitName(e.Error?["limit"]) : null;

    /// <summary>
    /// The plan limit a rejected push result stands for. The server's push results carry the code and a plain message;
    /// <c>limit</c> is read when present. Otherwise STORAGE_QUOTA_EXCEEDED on a record is always the plan's bytes (the
    /// per-space picture and file quotas apply to uploads only), and LIMIT_REACHED on a task is the plan's task limit
    /// when the plan has one (<paramref name="hostedTasksLimit"/>; the technical task cap, 50,000, is above it).
    /// </summary>
    public static string? PlanLimitOf(JsonObject result, string entityType, long? hostedTasksLimit)
    {
        var code = result["code"]?.GetValue<string>();
        if (code is not (LimitReached or StorageQuotaExceeded))
            return null;
        if (LimitName(result["limit"]) is { } named)
            return named;
        if (code == StorageQuotaExceeded)
            return HostedBytes;
        return entityType == CloudKinds.Task && hostedTasksLimit is not null ? HostedTasks : null;
    }

    private static string? LimitName(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var name) && name is HostedTasks or HostedBytes ? name : null;

    /// <summary>The sync issue text for a change the plan's limit kept on this PC (the server's message, then what happens next).</summary>
    public static string HeldMessage(string? serverMessage, string limit) =>
        "Not synced: " + (string.IsNullOrWhiteSpace(serverMessage) ? DefaultMessage(limit) : serverMessage.Trim()) +
        " It is still on this PC and syncs by itself once there is room in the cloud or the plan changes.";

    public static string DefaultMessage(string limit) => limit == HostedTasks
        ? "Your plan's cloud task limit is reached; delete tasks to make room."
        : "Your plan's cloud storage is full; delete tasks, notes or pictures to make room.";

    /// <summary>Decimal byte amounts the way plans name them: 50 MB, 12.4 MB, 900 KB, 512 bytes.</summary>
    public static string FormatBytes(long bytes, IFormatProvider? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        static string Trim(double value, IFormatProvider c) => value.ToString(value >= 100 || value % 1 == 0 ? "0" : "0.#", c);
        return bytes switch
        {
            >= 1_000_000_000 => Trim(bytes / 1e9, culture) + " GB",
            >= 1_000_000 => Trim(bytes / 1e6, culture) + " MB",
            >= 1_000 => Trim(bytes / 1e3, culture) + " KB",
            1 => "1 byte",
            _ => bytes.ToString(culture) + " bytes",
        };
    }

    /// <summary>One line of the Cloud page's usage section: text for the label, share for the progress bar (0–1).</summary>
    public sealed record UsageLine(string Label, string Text, double Share, string AccessibleName);

    /// <summary>
    /// Usage against the plan's limits, for the Cloud page. Empty when the plan has no limits (paid plans: limits null),
    /// so nothing is shown there; amounts never appear on plan cards (D-034).
    /// </summary>
    public static IReadOnlyList<UsageLine> Usage(CloudEntitlements rights, IFormatProvider? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        var lines = new List<UsageLine>();
        if (rights.HostedTasksLimit is { } tasks)
        {
            var text = $"{rights.HostedTasks.ToString("N0", culture)} of {tasks.ToString("N0", culture)} tasks";
            lines.Add(new UsageLine("Tasks in the cloud", text, Share(rights.HostedTasks, tasks), "Tasks in the cloud: " + text));
        }
        if (rights.CloudBytesLimit is { } bytes)
        {
            var text = $"{FormatBytes(rights.CloudBytes, culture)} of {FormatBytes(bytes, culture)}";
            lines.Add(new UsageLine("Cloud storage", text, Share(rights.CloudBytes, bytes), "Cloud storage used: " + text));
        }
        return lines;
    }

    private static double Share(long used, long limit) => limit <= 0 ? 0 : Math.Clamp((double)used / limit, 0, 1);

    /// <summary>True when the plan is at or over one of its limits (the Cloud page then says what frees room).</summary>
    public static bool AtLimit(CloudEntitlements rights) =>
        rights.HostedTasksLimit is { } tasks && rights.HostedTasks >= tasks || rights.CloudBytesLimit is { } bytes && rights.CloudBytes >= bytes;
}

/// <summary>
/// Changes the plan's limits keep on this PC (stored in todo.db meta <c>limit_hold</c>): outbox items not sent while held
/// (their outbox rows stay, so nothing is lost), and task files whose upload was refused for the plan's bytes. What the
/// entitlements said when they were held decides when they go again (<see cref="ShouldRelease"/>): never in a loop.
/// </summary>
public sealed class LimitHold
{
    /// <summary>"type:id" → the limit that refused it.</summary>
    public Dictionary<string, string> Items { get; init; } = new(StringComparer.Ordinal);

    /// <summary>SHA-256 of task files refused for the plan's bytes.</summary>
    public HashSet<string> Files { get; init; } = new(StringComparer.Ordinal);

    /// <summary>The plan, limits and usage the last time something was held (null until known).</summary>
    public string? Plan { get; set; }
    public long? TasksLimit { get; set; }
    public long? BytesLimit { get; set; }
    public long? TasksUsed { get; set; }
    public long? BytesUsed { get; set; }

    public bool IsEmpty => Items.Count == 0 && Files.Count == 0;

    public static string Key(string type, string id) => type + ":" + id;

    public bool HoldsBytes => Files.Count > 0 || Items.ContainsValue(PlanLimits.HostedBytes);
    public bool HoldsTasks => Items.ContainsValue(PlanLimits.HostedTasks);

    /// <summary>Remembers what the server says now, so a later change of plan, limit or usage can release the hold.</summary>
    public void Snapshot(CloudEntitlements rights)
    {
        Plan = rights.Plan;
        TasksLimit = rights.HostedTasksLimit;
        BytesLimit = rights.CloudBytesLimit;
        TasksUsed = rights.HostedTasks;
        BytesUsed = rights.CloudBytes;
    }

    /// <summary>
    /// Whether held changes may be sent again: the plan or a limit changed (an upgrade has no limits), there is room
    /// for a task again, or stored bytes went down since the hold (something was deleted). Bytes need a decrease, not
    /// just any free byte, so one large change that does not fit is not resent at every sync.
    /// </summary>
    public bool ShouldRelease(CloudEntitlements rights)
    {
        if (Plan is null)
            return false; // held in a run that could not read the entitlements: learn them first (the caller snapshots)
        if (rights.Plan != Plan || rights.HostedTasksLimit != TasksLimit || rights.CloudBytesLimit != BytesLimit)
            return true;
        if (HoldsTasks && (rights.HostedTasksLimit is not { } tasks || rights.HostedTasks < tasks))
            return true;
        return HoldsBytes && (rights.CloudBytesLimit is null || BytesUsed is { } used && rights.CloudBytes < used);
    }

    public string ToJson()
    {
        var o = new JsonObject
        {
            ["items"] = new JsonObject(Items.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)p.Value))),
            ["files"] = new JsonArray(Files.Select(f => (JsonNode)f).ToArray()),
            ["plan"] = Plan, ["tasks_limit"] = TasksLimit, ["bytes_limit"] = BytesLimit, ["tasks_used"] = TasksUsed, ["bytes_used"] = BytesUsed,
        };
        return o.ToJsonString();
    }

    public static LimitHold Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new LimitHold();
        try
        {
            if (JsonNode.Parse(json) is not JsonObject o)
                return new LimitHold();
            long? N(string key) => o[key] is JsonValue v && v.TryGetValue<long>(out var n) ? n : null;
            var hold = new LimitHold
            {
                Plan = o["plan"]?.GetValue<string>(), TasksLimit = N("tasks_limit"), BytesLimit = N("bytes_limit"), TasksUsed = N("tasks_used"), BytesUsed = N("bytes_used"),
            };
            foreach (var (key, value) in o["items"] as JsonObject ?? [])
                if (value?.GetValue<string>() is { } limit)
                    hold.Items[key] = limit;
            foreach (var sha in (o["files"] as JsonArray ?? []).Select(n => n?.GetValue<string>()).OfType<string>())
                hold.Files.Add(sha);
            return hold;
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            return new LimitHold();
        }
    }
}
