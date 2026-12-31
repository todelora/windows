using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HeyGenda.Core.Ports;
using HeyGenda.Core.Tasks;

namespace HeyGenda.Core.Cloud.Adaptive;

/// <summary>
/// When each field and collection item of a task was edited on this PC (automatic conflict resolution, BL-098). The
/// server keeps the later edit of a field changed on two devices, so the time must be the original local edit, not the
/// upload: it is stamped when the edit is saved (corrected by the server's clock offset), kept in todo.db (sync_meta)
/// through retries and composed per field while several edits wait in one outbox entry, and forgotten once the
/// server acknowledged it. Keys follow the push contract: <c>title</c>, <c>subtasks/&lt;id&gt;</c>, …; <c>*</c> is the
/// latest edit of the task (its <c>edited_at</c>).
/// </summary>
public sealed class TaskEditClocks
{
    public const string MetaKey = "task_edit_clocks";
    public const string Whole = "*";
    public const int MaxKeys = 1000;

    /// <summary>Arrays merged per item id by the server; the rest are fields.</summary>
    public static readonly string[] Collections = ["subtasks", "reminders", "attachments"];

    /// <summary>Reminder delivery state is per device and never synced: not an edit.</summary>
    private static readonly string[] DeviceReminderFields = ["deliveredFor", "dismissed", "snoozedUntilUtc"];

    private static readonly JsonSerializerOptions Json = TodoTransfer.CreateOptions();

    private readonly ICloudSyncStore _store;
    private readonly IClock _clock;
    private readonly Dictionary<string, Dictionary<string, DateTimeOffset>> _memory = new(StringComparer.Ordinal);
    private readonly HashSet<string> _forgotten = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _loaded;

    public TaskEditClocks(ICloudSyncStore store, IClock clock, TaskBoard? board = null)
    {
        _store = store;
        _clock = clock;
        if (board is not null)
            board.LocalTaskWritten += OnWritten;
    }

    /// <summary>Server time minus this PC's time (from the last heartbeat).</summary>
    public TimeSpan Offset { get; set; }

    public DateTimeOffset Now => _clock.UtcNow + Offset;

    private void OnWritten(TodoTask? before, TodoTask? after)
    {
        if (!_store.Recording)
            return; // nothing is queued for the cloud
        var id = (after ?? before)?.Id;
        if (id is null)
            return;
        var keys = ChangedKeys(before is null ? null : Serialize(before), after is null ? null : Serialize(after));
        if (keys.Count == 0)
            return;
        Record(id, keys, Now);
        _ = PersistAsync();
    }

    public static JsonObject Serialize(TodoTask task) => (JsonObject)JsonSerializer.SerializeToNode(task, Json)!;

    /// <summary>
    /// The clock keys an edit from <paramref name="before"/> to <paramref name="after"/> touches: changed top-level
    /// fields (not <c>modifiedUtc</c>, which every edit changes), and each added, changed or removed collection item by
    /// id. A create or delete touches only <see cref="Whole"/>.
    /// </summary>
    public static List<string> ChangedKeys(JsonObject? before, JsonObject? after)
    {
        if (before is null || after is null)
            return before is null && after is null ? [] : [Whole];
        var keys = new List<string>();
        foreach (var key in before.Select(p => p.Key).Union(after.Select(p => p.Key)).Where(k => k != "modifiedUtc"))
        {
            if (Collections.Contains(key))
            {
                var a = Items(key, before[key]);
                var b = Items(key, after[key]);
                foreach (var itemId in a.Keys.Union(b.Keys))
                {
                    if (!a.TryGetValue(itemId, out var x) || !b.TryGetValue(itemId, out var y) || !JsonNode.DeepEquals(x, y))
                        keys.Add(key + "/" + itemId);
                }
            }
            else if (!JsonNode.DeepEquals(Normal(before[key]), Normal(after[key])))
                keys.Add(key);
        }

        if (keys.Count > 0)
            keys.Add(Whole);
        return keys;
    }

    /// <summary>Absent, null and empty arrays mean the same.</summary>
    private static JsonNode? Normal(JsonNode? n) => n is JsonArray { Count: 0 } ? null : n;

    /// <summary>A collection's items by id, without per-device reminder state.</summary>
    public static Dictionary<string, JsonObject> Items(string field, JsonNode? array)
    {
        var map = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var item in (array as JsonArray ?? []).OfType<JsonObject>())
        {
            if (item["id"] is not JsonValue v || !v.TryGetValue<string>(out var id))
                continue;
            var copy = (JsonObject)item.DeepClone();
            if (field == "reminders")
            {
                foreach (var f in DeviceReminderFields)
                    copy.Remove(f);
            }

            map[id] = copy;
        }

        return map;
    }

    /// <summary>Stamps the keys in memory (written to todo.db by <see cref="PersistAsync"/>).</summary>
    public void Record(string taskId, IEnumerable<string> keys, DateTimeOffset at)
    {
        if (!_memory.TryGetValue(taskId, out var clocks))
            _memory[taskId] = clocks = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            // Never backwards: a later save of the same key is a later edit even if the clock offset moved.
            clocks[key] = clocks.TryGetValue(key, out var old) && old >= at ? old.AddTicks(1) : at;
        }

        _forgotten.Remove(taskId);
        while (clocks.Count > MaxKeys)
            clocks.Remove(clocks.Where(p => p.Key != Whole).MinBy(p => p.Value).Key);
    }

    /// <summary>The stamps of a task (empty when none are known).</summary>
    public async Task<IReadOnlyDictionary<string, DateTimeOffset>> ForAsync(string taskId, CancellationToken ct)
    {
        await LoadAsync(ct).ConfigureAwait(true);
        return _memory.TryGetValue(taskId, out var c) ? new Dictionary<string, DateTimeOffset>(c, StringComparer.Ordinal) : new Dictionary<string, DateTimeOffset>();
    }

    /// <summary>
    /// The task's edit time, stamped once when unknown (an entry queued before this version, or lost in a crash): the
    /// task's own modified time, corrected by the current offset, and kept from then on so retries send the same time.
    /// </summary>
    public async Task<DateTimeOffset> WholeAsync(string taskId, DateTimeOffset? modifiedLocal, CancellationToken ct)
    {
        await LoadAsync(ct).ConfigureAwait(true);
        if (_memory.TryGetValue(taskId, out var c) && c.TryGetValue(Whole, out var at))
            return at;
        var stamp = modifiedLocal is { } m && m > DateTimeOffset.MinValue.AddDays(1) ? m + Offset : Now;
        if (stamp > Now)
            stamp = Now;
        Record(taskId, [Whole], stamp);
        await PersistAsync(ct).ConfigureAwait(true);
        return stamp;
    }

    /// <summary>The server acknowledged these stamps: forget them, unless the key was edited again since.</summary>
    public async Task ForgetAsync(string taskId, IReadOnlyDictionary<string, DateTimeOffset> sent, CancellationToken ct)
    {
        await LoadAsync(ct).ConfigureAwait(true);
        if (!_memory.TryGetValue(taskId, out var c))
            return;
        foreach (var (key, at) in sent)
        {
            if (c.TryGetValue(key, out var now) && now <= at)
                c.Remove(key);
        }

        if (c.Count == 0)
        {
            _memory.Remove(taskId);
            _forgotten.Add(taskId);
        }

        await PersistAsync(ct).ConfigureAwait(true);
    }

    /// <summary>Drops a task's stamps (deleted, or its outbox entry is gone).</summary>
    public async Task DropAsync(string taskId, CancellationToken ct)
    {
        await LoadAsync(ct).ConfigureAwait(true);
        if (_memory.Remove(taskId))
        {
            _forgotten.Add(taskId);
            await PersistAsync(ct).ConfigureAwait(true);
        }
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        if (_loaded)
            return;
        await _gate.WaitAsync(ct).ConfigureAwait(true);
        try
        {
            await LoadLockedAsync(ct).ConfigureAwait(true);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task LoadLockedAsync(CancellationToken ct)
    {
        if (_loaded)
            return;
        var text = await _store.GetMetaAsync(MetaKey, ct).ConfigureAwait(true);
        _loaded = true;
        if (text is null)
            return;
        try
        {
            if (JsonNode.Parse(text) is not JsonObject stored)
                return;
            foreach (var (taskId, node) in stored)
            {
                if (node is not JsonObject keys || _forgotten.Contains(taskId))
                    continue;
                if (!_memory.TryGetValue(taskId, out var clocks))
                    _memory[taskId] = clocks = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
                foreach (var (key, value) in keys)
                {
                    // Edits stamped in memory before the load are newer than what was stored.
                    if (!clocks.ContainsKey(key) && value is JsonValue v && v.TryGetValue<string>(out var s)
                        && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at))
                        clocks[key] = at;
                }
            }
        }
        catch (JsonException)
        {
            // Unreadable: start again; edits without a stamp fall back to the task's modified time.
        }
    }

    /// <summary>Writes every stamp to todo.db (one small document; only tasks waiting to be sent have stamps).</summary>
    public async Task PersistAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(true);
        try
        {
            await LoadLockedAsync(ct).ConfigureAwait(true);
            var doc = new JsonObject();
            foreach (var (taskId, clocks) in _memory)
                doc[taskId] = new JsonObject(clocks.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)Format(p.Value))));
            await _store.SetMetaAsync(MetaKey, doc.Count == 0 ? null : doc.ToJsonString(), ct).ConfigureAwait(true);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>UTC instant with offset (RFC 3339, 100 ns precision so a stored stamp reads back unchanged).</summary>
    public static string Format(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
}
