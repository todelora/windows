namespace HeyGenda.Core.Cloud.Adaptive;

/// <summary>
/// When to sync, upload, send a heartbeat and keep the event stream open (BL-098, backend ADR 0009). Pure decisions
/// over the last heartbeat: the server's policy is honoured until it expires, then (or when the server does not know
/// adaptive sync: 404 or <c>capabilities.adaptive</c> false) the existing schedule applies again: a sync every
/// <see cref="LegacyInterval"/> and a few seconds after a local change. Nothing here is persisted.
/// </summary>
public sealed class AdaptiveSchedule(TimeSpan legacyInterval)
{
    /// <summary>Upload delay after a local change on the existing schedule.</summary>
    public static readonly TimeSpan LegacyUploadDelay = TimeSpan.FromSeconds(4);

    /// <summary>Re-probe an older server (404) this often, so an upgraded server is found without a restart.</summary>
    public static readonly TimeSpan UnsupportedProbe = TimeSpan.FromMinutes(60);

    /// <summary>Heartbeat while adaptive sync is switched off on the server (<c>capabilities.adaptive</c> false).</summary>
    public static readonly TimeSpan DisabledProbe = TimeSpan.FromMinutes(30);

    /// <summary>Heartbeat interval before the first answer and when a policy states none.</summary>
    public static readonly TimeSpan DefaultHeartbeat = TimeSpan.FromMinutes(5);

    /// <summary>Activation heartbeats closer together than this are skipped (the server allows 20 per minute).</summary>
    public static readonly TimeSpan MinHeartbeatSpacing = TimeSpan.FromSeconds(30);

    public TimeSpan LegacyInterval { get; set; } = legacyInterval;

    /// <summary>null: not asked yet; false: the server has no adaptive sync (404 or switched off).</summary>
    public bool? Supported { get; private set; }

    public SyncCapabilities Capabilities { get; private set; } = SyncCapabilities.None;
    public SyncPolicy? Policy { get; private set; }
    public SyncPreference? ServerPreference { get; private set; }

    /// <summary>Server time minus this PC's time, measured at the last heartbeat (half the round trip allowed for).</summary>
    public TimeSpan ClockOffset { get; private set; }

    public DateTimeOffset? LastHeartbeat { get; private set; }
    public DateTimeOffset? BoostUntil { get; private set; }
    public TimeSpan BoostInterval { get; private set; }
    public DateTimeOffset EventsBlockedUntil { get; private set; } = DateTimeOffset.MinValue;

    private bool _notFound;

    public void Apply(HeartbeatResult result, DateTimeOffset sentAt, DateTimeOffset receivedAt)
    {
        LastHeartbeat = receivedAt;
        _notFound = false;
        var rtt = receivedAt - sentAt;
        if (rtt < TimeSpan.Zero)
            rtt = TimeSpan.Zero;
        ClockOffset = result.ServerTime - (sentAt + rtt / 2);
        Capabilities = result.Capabilities;
        ServerPreference = result.Preference;
        Supported = result.Capabilities.Adaptive;
        // Expiry is the server's clock: kept in this PC's time so a skewed clock neither shortens nor extends it.
        Policy = result.Capabilities.Adaptive && result.Policy is { } p ? p with { ExpiresAt = p.ExpiresAt - ClockOffset } : null;
    }

    /// <summary>The heartbeat endpoint does not exist (404): an older server. The existing schedule stays.</summary>
    public void Unsupported(DateTimeOffset now)
    {
        LastHeartbeat = now;
        _notFound = true;
        Supported = false;
        Policy = null;
        Capabilities = SyncCapabilities.None;
    }

    /// <summary>The policy in force now, or null when it expired or there is none.</summary>
    public SyncPolicy? Active(DateTimeOffset now) => Policy is { } p && now < p.ExpiresAt ? p : null;

    public bool Boosted(DateTimeOffset now) => BoostUntil is { } until && now < until;

    public void Boost(SyncHint hint, DateTimeOffset now)
    {
        var interval = Active(now)?.ConflictInterval ?? hint.Interval;
        BoostInterval = hint.Interval < interval ? hint.Interval : interval;
        BoostUntil = now + hint.Duration;
    }

    public TimeSpan SyncInterval(DateTimeOffset now)
    {
        var regular = Active(now)?.SyncInterval ?? LegacyInterval;
        return Boosted(now) && BoostInterval < regular ? BoostInterval : regular;
    }

    /// <summary>How long a local change waits before it is uploaded; null: until the next regular sync (batching).</summary>
    public TimeSpan? UploadDelay(DateTimeOffset now, Random random)
    {
        if (Active(now) is not { } p)
            return LegacyUploadDelay;
        if (p.Batches)
            return null;
        var span = (p.UploadDebounceMax - p.UploadDebounceMin).TotalMilliseconds;
        return p.UploadDebounceMin + TimeSpan.FromMilliseconds(span <= 0 ? 0 : random.NextDouble() * span);
    }

    /// <summary>Time between foreground heartbeats.</summary>
    public TimeSpan HeartbeatInterval(DateTimeOffset now) => Supported switch
    {
        false => _notFound ? UnsupportedProbe : DisabledProbe,
        _ => Active(now)?.HeartbeatInterval is { Ticks: > 0 } h ? h : DefaultHeartbeat,
    };

    /// <summary>The event stream is wanted: the policy says <c>channel: events</c> and the server offers it.</summary>
    public bool WantsEvents(DateTimeOffset now) =>
        Active(now) is { EventsChannel: true } && Capabilities.Events && now >= EventsBlockedUntil;

    /// <summary>The stream was refused (429 limit, 404 unavailable): rely on the heartbeat until then.</summary>
    public void BlockEvents(DateTimeOffset until)
    {
        if (until > EventsBlockedUntil)
            EventsBlockedUntil = until;
    }

    /// <summary>This PC's time corrected by the observed server offset (used to stamp local edits).</summary>
    public DateTimeOffset Corrected(DateTimeOffset localNow) => localNow + ClockOffset;

    /// <summary>Forget everything learnt from the server (sign-out, pause).</summary>
    public void Reset()
    {
        Supported = null;
        _notFound = false;
        Policy = null;
        ServerPreference = null;
        Capabilities = SyncCapabilities.None;
        BoostUntil = null;
        LastHeartbeat = null;
        EventsBlockedUntil = DateTimeOffset.MinValue;
    }
}
