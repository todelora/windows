using System.Diagnostics;

namespace HeyGenda.Core.Cloud.Adaptive;

/// <summary>
/// Background Cloud Sync schedule with adaptive sync (BL-098, backend ADR 0009): heartbeats while the window is in
/// the foreground, the server's policy (interval, upload debounce, event stream, conflict boost) until it expires, the
/// event stream when the policy says so, and the existing schedule whenever the server does not offer any of it. Start
/// it on the UI thread: every sync run and event is handled there (TaskBoard is single-threaded).
/// </summary>
public sealed class AdaptiveSyncDriver
{
    private readonly CloudSyncEngine _engine;
    private readonly ICloudSyncStore _store;
    private readonly AdaptiveSyncClient _client;
    private readonly SyncEventStream _events;
    private readonly Ports.IClock _clock;
    private readonly Func<Task> _sync;
    private readonly Random _random;
    private readonly ReconnectBackoff _backoff = new();

    private CancellationTokenSource? _loop;
    private CancellationTokenSource? _stream;
    private TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _heartbeatNow;
    private bool _syncNow;
    private DateTimeOffset _lastSync;
    private DateTimeOffset _dueHeartbeat = DateTimeOffset.MinValue;
    private DateTimeOffset? _dueUpload;
    private DateTimeOffset? _firstUpload;
    private DateTimeOffset? _uploadAsked;

    /// <summary>Longest an upload waits while edits keep coming (multi-device debounce).</summary>
    public static readonly TimeSpan MaxUploadWait = TimeSpan.FromSeconds(10);

    public AdaptiveSyncDriver(CloudSyncEngine engine, ICloudSyncStore store, CloudApi api, Ports.IClock clock, Func<Task> sync, TimeSpan legacyInterval, Random? random = null)
    {
        _engine = engine;
        _store = store;
        _client = new AdaptiveSyncClient(api);
        _events = new SyncEventStream(api);
        _clock = clock;
        _sync = sync;
        _random = random ?? new Random();
        Schedule = new AdaptiveSchedule(legacyInterval);
        _lastSync = clock.UtcNow;
        engine.SyncHintReceived += hint => Schedule.Boost(hint, _clock.UtcNow);
    }

    public AdaptiveSchedule Schedule { get; }
    public AdaptiveSyncClient Client => _client;
    public SyncEventStream Events => _events;
    public bool Foreground { get; private set; } = true;
    public bool Running => _active;
    private bool _active;
    public bool StreamOpen => _stream is not null;

    /// <summary>Waits between loop passes (tests replace it).</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;

    /// <summary>
    /// Starts the schedule: a heartbeat and a sync at once. <paramref name="loop"/> false only arms it (tests drive
    /// <see cref="TickAsync"/> themselves).
    /// </summary>
    public void Start(bool loop = true)
    {
        if (_active)
            return;
        _active = true;
        _heartbeatNow = true;
        _syncNow = true;
        if (!loop)
            return;
        _loop = new CancellationTokenSource();
        _ = LoopAsync(_loop.Token);
    }

    /// <summary>Stops everything (pause, sign-out); forgets the server's policy.</summary>
    public void Stop()
    {
        _active = false;
        _loop?.Cancel();
        _loop = null;
        CloseStream();
        Schedule.Reset();
        _engine.AutoResolve = false;
        _dueUpload = _firstUpload = _uploadAsked = null;
    }

    /// <summary>The window was activated or restored: register as foreground; coming back from the background also syncs.</summary>
    public void Activated(bool restored = false)
    {
        var now = _clock.UtcNow;
        var wasBackground = !Foreground;
        Foreground = true;
        if (wasBackground || restored)
        {
            _heartbeatNow = true;
            _syncNow = true; // resume: sync at once
        }
        else if (Schedule.LastHeartbeat is not { } last || now - last >= TimeSpan.FromMinutes(1))
            _heartbeatNow = true;
        Wake();
    }

    /// <summary>The preference changed (or the server said so): ask for the effective policy now.</summary>
    public void RefreshPolicy()
    {
        _heartbeatNow = true;
        Wake();
    }

    /// <summary>The window was minimized: best-effort flush and a background heartbeat; the stream closes.</summary>
    public void Backgrounded()
    {
        if (!Foreground)
            return;
        Foreground = false;
        CloseStream();
        if (!_active)
            return;
        _ = BackgroundHeartbeatAsync(CancellationToken.None);
        if (_dueUpload is not null)
            _syncNow = true;
        Wake();
    }

    /// <summary>The app is closing: background heartbeat within <paramref name="timeout"/>, best effort.</summary>
    public async Task ClosingAsync(TimeSpan timeout)
    {
        var running = _active;
        Foreground = false;
        CloseStream();
        if (!running)
            return;
        using var cts = new CancellationTokenSource(timeout);
        await BackgroundHeartbeatAsync(cts.Token).ConfigureAwait(true);
    }

    /// <summary>A local change was queued: upload after the policy's debounce, or with the next regular sync (batching).</summary>
    public void LocalChange()
    {
        var now = _clock.UtcNow;
        _uploadAsked = now;
        if (Schedule.UploadDelay(now, _random) is not { } delay)
            return;
        _firstUpload ??= now;
        var due = now + delay;
        var latest = _firstUpload.Value + MaxUploadWait;
        _dueUpload = due > latest && latest > now ? latest : due;
        Wake();
    }

    /// <summary>A sync run that started at <paramref name="startedAt"/> finished (from the schedule or the user).</summary>
    public void Synced(DateTimeOffset startedAt)
    {
        _lastSync = _clock.UtcNow;
        if (_uploadAsked is not { } asked || asked <= startedAt)
            _dueUpload = _firstUpload = _uploadAsked = null;
    }

    /// <summary>When the next regular sync is due.</summary>
    public DateTimeOffset NextSync => _lastSync + Schedule.SyncInterval(_clock.UtcNow);
    public DateTimeOffset? NextUpload => _dueUpload;
    public DateTimeOffset NextHeartbeat => _dueHeartbeat;

    private void Wake() => _wake.TrySetResult();

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            _wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                await TickAsync(ct).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Debug.WriteLine("Adaptive sync pass skipped: " + ex.GetType().Name);
            }

            if (ct.IsCancellationRequested)
                return;
            var wait = NextWake() - _clock.UtcNow;
            if (wait < TimeSpan.FromMilliseconds(200))
                wait = TimeSpan.FromMilliseconds(200);
            if (wait > TimeSpan.FromHours(1))
                wait = TimeSpan.FromHours(1);
            using var pause = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var delay = Delay(wait, pause.Token);
            await Task.WhenAny(delay, _wake.Task).ConfigureAwait(true);
            pause.Cancel();
            try
            {
                await delay.ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                // woken early or stopped
            }
        }
    }

    private DateTimeOffset NextWake()
    {
        if (_heartbeatNow || _syncNow)
            return _clock.UtcNow;
        var next = NextSync;
        if (Foreground && _dueHeartbeat < next)
            next = _dueHeartbeat;
        if (_dueUpload is { } upload && upload < next)
            next = upload;
        return next;
    }

    /// <summary>One pass: heartbeat if due, sync if due, open or close the event stream. Public for tests.</summary>
    public async Task TickAsync(CancellationToken ct = default)
    {
        var now = _clock.UtcNow;
        if (_active && Foreground && (_heartbeatNow || now >= _dueHeartbeat))
        {
            _heartbeatNow = false;
            await HeartbeatAsync(ct).ConfigureAwait(true);
        }

        now = _clock.UtcNow;
        if (_active && (_syncNow || now >= NextSync || _dueUpload <= now))
        {
            _syncNow = false;
            var started = _clock.UtcNow;
            await _sync().ConfigureAwait(true);
            Synced(started);
        }

        UpdateStream();
    }

    private async Task HeartbeatAsync(CancellationToken ct)
    {
        var now = _clock.UtcNow;
        _dueHeartbeat = now + Schedule.HeartbeatInterval(now);
        if (await _engine.TenantAsync(ct).ConfigureAwait(true) is not { } tenant || !await _engine.EnabledAsync(ct).ConfigureAwait(true))
            return;
        var cursor = await _store.GetMetaAsync("cursor", ct).ConfigureAwait(true);
        var sent = _clock.UtcNow;
        HeartbeatResult? result;
        try
        {
            result = await _client.HeartbeatAsync(tenant, true, cursor, ct).ConfigureAwait(true);
        }
        catch (CloudApiException e) when (e.Code == "TENANT_NOT_FOUND")
        {
            _engine.AccessRevoked();
            Stop();
            return;
        }
        catch (CloudApiException e)
        {
            // Over the limit, offline or a server error: the current policy runs out by itself; try again later.
            _dueHeartbeat = _clock.UtcNow + (e.Status == 429 ? e.RetryAfter ?? TimeSpan.FromMinutes(1) : Schedule.HeartbeatInterval(_clock.UtcNow));
            return;
        }

        var received = _clock.UtcNow;
        if (result is null)
            Schedule.Unsupported(received);
        else
            Schedule.Apply(result, sent, received);
        _engine.AutoResolve = Schedule.Capabilities.AutoResolve;
        _engine.ClockOffset = Schedule.ClockOffset;
        _dueHeartbeat = received + Schedule.HeartbeatInterval(received);
        if (result?.ChangesPending == true)
            _syncNow = true;
    }

    private async Task BackgroundHeartbeatAsync(CancellationToken ct)
    {
        if (Schedule.Supported != true)
            return;
        try
        {
            if (await _engine.TenantAsync(ct).ConfigureAwait(true) is { } tenant)
                await _client.HeartbeatAsync(tenant, false, null, ct).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is CloudApiException or OperationCanceledException)
        {
            // Best effort: the lease ends by itself after 12 minutes.
        }
    }

    // ------------------------------------------------------------------ event stream

    private void UpdateStream()
    {
        var wanted = _active && Foreground && Schedule.WantsEvents(_clock.UtcNow);
        if (wanted && _stream is null)
        {
            _stream = new CancellationTokenSource();
            _ = StreamLoopAsync(_stream);
        }
        else if (!wanted && _stream is not null)
            CloseStream();
    }

    private void CloseStream()
    {
        _stream?.Cancel();
        _stream = null;
    }

    private bool _firstReady = true;

    private async Task StreamLoopAsync(CancellationTokenSource owner)
    {
        var ct = owner.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (await _engine.TenantAsync(ct).ConfigureAwait(true) is not { } tenant)
                    return;
                var opened = _clock.UtcNow;
                var end = await _events.RunOnceAsync(tenant, OnEventAsync, ct).ConfigureAwait(true);
                var now = _clock.UtcNow;
                if (_events.Parser.Retry is { } hint)
                    _backoff.Base = hint < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : hint > TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : hint;
                switch (end)
                {
                    case StreamEnd.Cancelled:
                    case StreamEnd.SignedOut:
                        return;
                    case StreamEnd.Revoked:
                        _engine.AccessRevoked();
                        Stop();
                        return;
                    case StreamEnd.Unavailable:
                        Schedule.BlockEvents(now + TimeSpan.FromMinutes(30)); // heartbeat only
                        return;
                    case StreamEnd.Limited:
                        var wait = _events.RetryAfter is { } after && after > TimeSpan.FromMinutes(10) ? after : TimeSpan.FromMinutes(10);
                        Schedule.BlockEvents(now + wait); // changes_pending at the heartbeat instead
                        return;
                    case StreamEnd.Ended when now - opened >= TimeSpan.FromMinutes(1):
                        _backoff.Reset();
                        break;
                }

                await Delay(_backoff.Next(_random), ct).ConfigureAwait(true);
                if (!Schedule.WantsEvents(_clock.UtcNow) || !Foreground)
                    return;
            }
        }
        catch (OperationCanceledException)
        {
            // closed
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Debug.WriteLine("Sync event stream stopped: " + ex.GetType().Name);
        }
        finally
        {
            if (ReferenceEquals(_stream, owner))
                _stream = null;
            owner.Dispose();
        }
    }

    /// <summary>Handles one event (public for tests): pull on changes and after each reconnect, heartbeat on policy.</summary>
    public Task OnEventAsync(SseEvent ev)
    {
        switch (ev.Type)
        {
            case "ready":
                // Notifications sent while disconnected are not replayed: pull once after every reconnect.
                if (!_firstReady || _clock.UtcNow - _lastSync > TimeSpan.FromSeconds(30))
                    _syncNow = true;
                _firstReady = false;
                break;
            case "changes":
                _syncNow = true;
                break;
            case "policy":
                _heartbeatNow = true;
                break;
        }

        Wake();
        return Task.CompletedTask;
    }
}
