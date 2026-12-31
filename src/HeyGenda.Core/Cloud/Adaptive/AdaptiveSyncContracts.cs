using System.Globalization;
using System.Text.Json.Nodes;

namespace HeyGenda.Core.Cloud.Adaptive;

/// <summary>
/// The account's sync preference (settings namespace <c>sync.preferences</c>, BL-098): Adaptive (the default) or
/// Realtime, and the regular interval of Adaptive mode (5, 15, 30 or 60 minutes; default 15). Only the user changes it;
/// the server's effective policy never overwrites it.
/// </summary>
public sealed record SyncPreference(SyncMode Mode, int IntervalMinutes)
{
    public static readonly int[] Intervals = [5, 15, 30, 60];
    public static readonly SyncPreference Default = new(SyncMode.Adaptive, 15);

    /// <summary>Reads a settings document's data; missing or unknown values give the defaults (as the server does).</summary>
    public static SyncPreference Parse(JsonObject? data)
    {
        var mode = data?["mode"] is JsonValue m && m.TryGetValue<string>(out var text) && text == "Realtime" ? SyncMode.Realtime : SyncMode.Adaptive;
        var interval = SyncPolicy.Number(data?["intervalMinutes"]) is { } minutes && Intervals.Contains((int)minutes) ? (int)minutes : Default.IntervalMinutes;
        return new SyncPreference(mode, interval);
    }

    public JsonObject ToJson() => new() { ["mode"] = Mode == SyncMode.Realtime ? "Realtime" : "Adaptive", ["intervalMinutes"] = IntervalMinutes };
}

public enum SyncMode { Adaptive, Realtime }

/// <summary>What the server offers this device now (heartbeat <c>capabilities</c>). All false on an older server.</summary>
public sealed record SyncCapabilities(bool Adaptive, bool AutoResolve, bool Events)
{
    public static readonly SyncCapabilities None = new(false, false, false);
}

/// <summary>
/// The server's effective policy (heartbeat <c>policy</c>). Bounded and expiring: honoured until <see cref="ExpiresAt"/>,
/// kept in memory only, never stored as the user's preference.
/// </summary>
public sealed record SyncPolicy(
    string State,
    TimeSpan SyncInterval,
    TimeSpan HeartbeatInterval,
    TimeSpan UploadDebounceMin,
    TimeSpan UploadDebounceMax,
    bool EventsChannel,
    TimeSpan ConflictInterval,
    TimeSpan ConflictBoost,
    DateTimeOffset ExpiresAt)
{
    /// <summary>0/0 debounce: uploads wait for the next regular sync (batching).</summary>
    public bool Batches => UploadDebounceMax <= TimeSpan.Zero;

    public static SyncPolicy? Parse(JsonObject? p)
    {
        if (p is null || !Date(p["expires_at"], out var expires))
            return null;
        var sync = Seconds(p["sync_interval_seconds"]);
        if (sync <= TimeSpan.Zero)
            return null;
        var min = Millis(p["upload_debounce_min_ms"]);
        var max = Millis(p["upload_debounce_max_ms"]);
        if (max < min)
            max = min;
        return new SyncPolicy(
            Text(p["state"]) ?? "single_device", sync, Seconds(p["heartbeat_interval_seconds"]), min, max,
            Text(p["channel"]) == "events",
            Seconds(p["conflict_interval_seconds"]) is { Ticks: > 0 } ci ? ci : TimeSpan.FromSeconds(30),
            Seconds(p["conflict_boost_seconds"]) is { Ticks: > 0 } cb ? cb : TimeSpan.FromMinutes(10),
            expires);
    }

    internal static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>A whole number however the node holds it (parsed JSON or a value built in code).</summary>
    internal static long? Number(JsonNode? n)
    {
        if (n is not JsonValue v)
            return null;
        if (v.TryGetValue<long>(out var l))
            return l;
        if (v.TryGetValue<int>(out var i))
            return i;
        return v.TryGetValue<double>(out var d) && double.IsFinite(d) ? (long)d : null;
    }

    internal static TimeSpan Seconds(JsonNode? n) => Number(n) is > 0 and var s ? TimeSpan.FromSeconds(Math.Min(s, 86_400)) : TimeSpan.Zero;

    internal static TimeSpan Millis(JsonNode? n) => Number(n) is > 0 and var s ? TimeSpan.FromMilliseconds(Math.Min(s, 600_000)) : TimeSpan.Zero;

    internal static bool Date(JsonNode? n, out DateTimeOffset at)
    {
        at = default;
        return Text(n) is { } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out at);
    }
}

/// <summary>One heartbeat answer.</summary>
public sealed record HeartbeatResult(DateTimeOffset ServerTime, SyncCapabilities Capabilities, SyncPreference? Preference, SyncPolicy? Policy,
    int ForegroundDevices, bool? ChangesPending)
{
    public static HeartbeatResult? Parse(JsonObject body)
    {
        if (!SyncPolicy.Date(body["server_time"], out var serverTime))
            return null;
        var caps = body["capabilities"] as JsonObject;
        bool Flag(string name) => caps?[name] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        SyncPreference? pref = null;
        if (body["preference"] is JsonObject p)
        {
            var mode = SyncPolicy.Text(p["mode"]) == "realtime" ? SyncMode.Realtime : SyncMode.Adaptive;
            var minutes = SyncPolicy.Number(p["interval_minutes"]) is { } i && SyncPreference.Intervals.Contains((int)i) ? (int)i : 15;
            pref = new SyncPreference(mode, minutes);
        }

        return new HeartbeatResult(serverTime, new SyncCapabilities(Flag("adaptive"), Flag("auto_resolve"), Flag("events")), pref,
            SyncPolicy.Parse(body["policy"] as JsonObject),
            SyncPolicy.Number(body["foreground_devices"]) is { } n ? (int)n : 1,
            body["changes_pending"] is JsonValue c && c.TryGetValue<bool>(out var pending) ? pending : null);
    }
}

/// <summary>
/// Push response <c>sync_hint</c>: an automatic merge met a concurrent change. Pull now, then sync every
/// <see cref="Interval"/> for <see cref="Duration"/>, then the preference again. Bounded; never retried in a loop.
/// </summary>
public sealed record SyncHint(bool PullNow, TimeSpan Interval, TimeSpan Duration)
{
    public static SyncHint? Parse(JsonObject? h)
    {
        if (h is null)
            return null;
        var interval = SyncPolicy.Seconds(h["interval_seconds"]);
        var duration = SyncPolicy.Seconds(h["duration_seconds"]);
        return new SyncHint(h["pull_now"] is JsonValue v && v.TryGetValue<bool>(out var b) && b,
            interval > TimeSpan.Zero ? TimeSpan.FromSeconds(Math.Max(interval.TotalSeconds, 10)) : TimeSpan.FromSeconds(30),
            duration > TimeSpan.Zero ? TimeSpan.FromSeconds(Math.Min(duration.TotalSeconds, 3600)) : TimeSpan.FromMinutes(10));
    }
}
