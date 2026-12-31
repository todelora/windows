using System.Net;
using System.Text;

namespace HeyGenda.Core.Cloud.Adaptive;

/// <summary>One Server-Sent Event (only the fields this client uses).</summary>
public sealed record SseEvent(string Type, string Data, TimeSpan? Retry);

/// <summary>
/// Incremental <c>text/event-stream</c> parser (WHATWG HTML §9.2): one line at a time, an event ends at a blank line,
/// comment lines (<c>: keepalive</c>) only count as activity, <c>retry</c> sets the reconnect hint. Events without data
/// are dispatched too (the server's events carry <c>{}</c>, but nothing depends on it).
/// </summary>
public sealed class SseParser
{
    private string _type = "";
    private readonly StringBuilder _data = new();
    private bool _any;
    private TimeSpan? _retry;

    /// <summary>The last <c>retry</c> field seen (reconnect hint).</summary>
    public TimeSpan? Retry { get; private set; }

    /// <summary>Feeds one line (without its line break). Returns an event when the line completes one.</summary>
    public SseEvent? Feed(string line)
    {
        if (line.Length == 0)
        {
            if (!_any)
                return null;
            var ev = new SseEvent(_type.Length == 0 ? "message" : _type, _data.ToString(), _retry);
            _type = "";
            _data.Clear();
            _any = false;
            _retry = null;
            return ev;
        }

        if (line[0] == ':')
            return null; // comment: keepalive
        var colon = line.IndexOf(':');
        var field = colon < 0 ? line : line[..colon];
        var value = colon < 0 ? "" : line[(colon + 1)..];
        if (value.StartsWith(' '))
            value = value[1..];
        switch (field)
        {
            case "event":
                _type = value;
                _any = true;
                break;
            case "data":
                if (_data.Length > 0)
                    _data.Append('\n');
                _data.Append(value);
                _any = true;
                break;
            case "retry" when long.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var ms):
                Retry = _retry = TimeSpan.FromMilliseconds(Math.Min(ms, 600_000));
                break;
        }

        return null;
    }
}

/// <summary>
/// Reconnect delays of the event stream: exponential from the server's retry hint (10 s) up to 5 minutes, with jitter
/// (half to the full delay), so many devices never reconnect together. A stream that worked resets it.
/// </summary>
public sealed class ReconnectBackoff
{
    public static readonly TimeSpan Cap = TimeSpan.FromMinutes(5);

    public TimeSpan Base { get; set; } = TimeSpan.FromSeconds(10);
    public int Failures { get; private set; }

    public TimeSpan Next(Random random)
    {
        var raw = Base.TotalMilliseconds * Math.Pow(2, Math.Min(Failures, 16));
        var capped = Math.Min(raw, Cap.TotalMilliseconds);
        Failures++;
        return TimeSpan.FromMilliseconds(capped * (0.5 + random.NextDouble() * 0.5));
    }

    public void Reset() => Failures = 0;
}

/// <summary>How one connection of the event stream ended.</summary>
public enum StreamEnd
{
    /// <summary>Ended after it worked (lifetime, server shutdown, idle): reconnect after the retry hint.</summary>
    Ended,
    /// <summary>Could not connect or broke before it was ready: reconnect with backoff.</summary>
    Failed,
    /// <summary>429 SYNC_EVENTS_LIMIT: rely on the heartbeat's changes_pending for a while.</summary>
    Limited,
    /// <summary>404 SYNC_EVENTS_UNAVAILABLE (or an older server): heartbeat only.</summary>
    Unavailable,
    /// <summary><c>revoked</c> event or TENANT_NOT_FOUND: access to the space ended.</summary>
    Revoked,
    /// <summary>The session ended (sign in again).</summary>
    SignedOut,
    /// <summary>Closed by this PC.</summary>
    Cancelled,
}

/// <summary>
/// One connection to <c>GET /v1/sync/events</c> (adaptive sync): content-free invalidations. Events are handed to the
/// caller on the caller's context (UI thread in the app). A connection without any byte for <see cref="IdleTimeout"/>
/// (keepalives come every 25 s) is treated as dead.
/// </summary>
public sealed class SyncEventStream(CloudApi api)
{
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromSeconds(70);

    public SseParser Parser { get; private set; } = new();

    /// <summary>Retry-After of the last 429.</summary>
    public TimeSpan? RetryAfter { get; private set; }

    /// <summary>True once the server said <c>ready</c> on the last connection.</summary>
    public bool WasReady { get; private set; }

    public async Task<StreamEnd> RunOnceAsync(string tenant, Func<SseEvent, Task> onEvent, CancellationToken ct)
    {
        Parser = new SseParser();
        WasReady = false;
        RetryAfter = null;
        HttpResponseMessage response;
        try
        {
            response = await api.SendAuthorizedAsync(HttpMethod.Get, "/v1/sync/events", () => null, tenant, ct, accept: "text/event-stream").ConfigureAwait(true);
        }
        catch (CloudApiException e) when (e.Status == 401)
        {
            return StreamEnd.SignedOut;
        }
        catch (CloudApiException)
        {
            return StreamEnd.Failed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return StreamEnd.Cancelled;
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                try
                {
                    await CloudApi.EnsureSuccessAsync(response, ct).ConfigureAwait(true);
                }
                catch (CloudApiException e)
                {
                    RetryAfter = e.RetryAfter;
                    return e switch
                    {
                        { Status: 404, Code: "TENANT_NOT_FOUND" } or { Status: 403, Code: "TENANT_NOT_FOUND" } => StreamEnd.Revoked,
                        { Status: 404 } => StreamEnd.Unavailable,
                        { Status: 429 } => StreamEnd.Limited,
                        { Status: 401 } => StreamEnd.SignedOut,
                        _ => StreamEnd.Failed,
                    };
                }
            }

            if (response.Content.Headers.ContentType?.MediaType is { } type && type != "text/event-stream")
                return StreamEnd.Unavailable;
            try
            {
                await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(true);
                using var reader = new StreamReader(body, Encoding.UTF8);
                while (true)
                {
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    idle.CancelAfter(IdleTimeout);
                    string? line;
                    try
                    {
                        line = await reader.ReadLineAsync(idle.Token).ConfigureAwait(true);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        return WasReady ? StreamEnd.Ended : StreamEnd.Failed; // no keepalive: the connection is dead
                    }

                    if (line is null)
                        return WasReady ? StreamEnd.Ended : StreamEnd.Failed;
                    if (Parser.Feed(line) is not { } ev)
                        continue;
                    if (ev.Type == "ready")
                        WasReady = true;
                    if (ev.Type == "revoked")
                    {
                        await onEvent(ev).ConfigureAwait(true);
                        return StreamEnd.Revoked;
                    }

                    await onEvent(ev).ConfigureAwait(true);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return StreamEnd.Cancelled;
            }
            catch (Exception e) when (e is IOException or HttpRequestException or ObjectDisposedException)
            {
                return WasReady ? StreamEnd.Ended : StreamEnd.Failed;
            }
        }
    }
}

/// <summary>Heartbeat and preference calls of adaptive sync (feature-detected: an older server answers 404).</summary>
public sealed class AdaptiveSyncClient(CloudApi api)
{
    /// <summary>Instance id of this app run (one window): ≤ 64 characters, never personal data.</summary>
    public string Instance { get; } = "win-" + Guid.NewGuid().ToString("N")[..20];

    /// <summary>
    /// <c>POST /v1/sync/heartbeat</c>. Null when the server does not know adaptive sync (404). Other errors are thrown
    /// (<see cref="CloudApiException"/>, e.g. 429 over the limit of 20 per minute).
    /// </summary>
    public async Task<HeartbeatResult?> HeartbeatAsync(string tenant, bool foreground, string? cursor, CancellationToken ct)
    {
        var body = new System.Text.Json.Nodes.JsonObject { ["state"] = foreground ? "foreground" : "background", ["instance"] = Instance };
        if (cursor is not null && foreground)
            body["cursor"] = cursor;
        try
        {
            var answer = await api.CallAsync(HttpMethod.Post, "/v1/sync/heartbeat", body, tenant, ct).ConfigureAwait(true);
            return HeartbeatResult.Parse(answer);
        }
        catch (CloudApiException e) when (e.Status == (int)HttpStatusCode.NotFound && e.Code is not "TENANT_NOT_FOUND")
        {
            return null;
        }
    }

    public const string PreferencePath = "/v1/config/user/sync.preferences";

    /// <summary>The account's preference and its version (0 when never written; defaults then).</summary>
    public async Task<(SyncPreference Preference, long Version)> PreferenceAsync(string tenant, CancellationToken ct)
    {
        var doc = await api.CallAsync(HttpMethod.Get, PreferencePath, null, tenant, ct).ConfigureAwait(true);
        return (SyncPreference.Parse(doc["data"] as System.Text.Json.Nodes.JsonObject), SyncPolicy.Number(doc["version"]) ?? 0);
    }

    /// <summary>
    /// Replaces the preference with If-Match <paramref name="version"/>. A stale version throws 409 VERSION_CONFLICT
    /// (read again and let the user choose); nothing is overwritten silently.
    /// </summary>
    public async Task<long> SavePreferenceAsync(string tenant, SyncPreference preference, long version, CancellationToken ct)
    {
        var doc = await api.CallAsync(HttpMethod.Put, PreferencePath, new System.Text.Json.Nodes.JsonObject { ["data"] = preference.ToJson() }, tenant, ct,
            ifMatch: "\"" + version.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\"").ConfigureAwait(true);
        return SyncPolicy.Number(doc["version"]) ?? version + 1;
    }
}
