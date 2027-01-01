using System.Diagnostics;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using HeyGenda.App.ViewModels;
using HeyGenda.Core.Cloud;
using HeyGenda.Core.Cloud.Adaptive;
using HeyGenda.Core.Mail;

namespace HeyGenda.App.Cloud;

/// <summary>
/// UI side of the optional Todelora cloud: the To-do status indicator, background Cloud Sync and the Mail Archive
/// action. The schedule is <see cref="AdaptiveSyncDriver"/> (adaptive sync, BL-098: the server's policy while it offers
/// one, otherwise every few minutes and shortly after a local change). Signing in with email turns Cloud Sync on
/// (<see cref="CloudAutoSync"/>); signed out, everything here is a no-op. Local work never waits for the network.
/// </summary>
public sealed partial class CloudController : ObservableObject
{
    private readonly AppServices _services;
    private readonly AdaptiveSyncDriver? _adaptive;
    private bool _enabled;
    private readonly CloudAutoSync? _auto;
    private DispatcherTimer? _retry;

    /// <summary>A short, non-blocking message for the user (shown as a toast by the window).</summary>
    public event Action<string>? Notice;

    public CloudController(AppServices services)
    {
        _services = services;
        if (Engine is not null && services.CloudApi is { } api && services.TaskStore is { } syncStore)
            _adaptive = new AdaptiveSyncDriver(Engine, syncStore, api, new HeyGenda.Core.Ports.SystemClock(), async () => await SyncAsync(),
                TimeSpan.FromMinutes(Math.Clamp(services.Config.Cloud.SyncMinutes, 1, 120)));
        if (Engine is not null && services.CloudAccount is { } account && services.TaskStore is { } autoStore)
            _auto = new CloudAutoSync(account, Engine, autoStore);
        if (Engine is not null)
        {
            Engine.StatusChanged += _ => Raise();
            // Asked after the sync run that found such files, never in the middle of it.
            Engine.LegacyTaskFilesWaiting += () => Dispatcher.CurrentDispatcher.BeginInvoke(async () => await AskAboutLegacyTaskFilesAsync(), DispatcherPriority.ApplicationIdle);
            if (services.Tasks is not null)
                services.Tasks.Changed += OnLocalChange;
        }
    }

    public CloudAccount? Account => _services.CloudAccount;

    /// <summary>This device's copies of shared lists (null without a cloud).</summary>
    public ISharedListsCacheStore? SharedListsCache => _services.SharedListsCache;

    /// <summary>Records one usage event when statistics are on (never otherwise).</summary>
    public void Track(HeyGenda.Core.Telemetry.UsageEvent e) => _services.Track(e);

    /// <summary>Signed in from this app (the sign-in dialog): recorded with the explicit conversion event (§3.3).</summary>
    public void SignedIn(bool createdAccount)
    {
        _services.SignIn.SignedIn = true;
        Track(HeyGenda.Core.Telemetry.UsageEvent.RegistrationDone(createdAccount));
    }
    public CloudSyncEngine? Engine => _services.CloudSync;

    /// <summary>The adaptive sync schedule (null without a cloud).</summary>
    public AdaptiveSyncDriver? Adaptive => _adaptive;
    public ICloudSyncStore? Store => _services.TaskStore;
    public bool Available => Engine is not null;
    /// <summary>Cloud Sync is set up and on.</summary>
    public bool IsEnabled => _enabled;
    /// <summary>A Cloud Sync run is in progress (a second request would only wait for it and run again).</summary>
    public bool IsSyncing => Engine?.Status.State is SyncState.Syncing or SyncState.Bootstrapping;
    public Uri? BaseUri => Available ? _services.Config.Cloud.EffectiveUri() : null;

    /// <summary>Shown in the To-do toolbar only once Cloud Sync was set up.</summary>
    public bool ShowIndicator => _enabled || Engine?.Status.State is SyncState.Paused or SyncState.AuthRequired or SyncState.ErrorPermanent or SyncState.PlanRequired;

    public string StatusText => Engine?.Status.State switch
    {
        SyncState.Synced => Engine.Status.Message ?? "Synced",
        SyncState.Syncing or SyncState.Bootstrapping => "Syncing…",
        SyncState.Offline => "Offline",
        SyncState.Paused => "Sync paused",
        SyncState.AuthRequired or SyncState.SignInRequired => "Sign in to sync",
        SyncState.ReadOnlyPlan => "Plan ended · read-only",
        SyncState.PlanRequired => "Sync not available",
        SyncState.ErrorRetryable => "Will retry",
        SyncState.ErrorPermanent => "Sync stopped",
        SyncState.ReadyOff => "Cloud Sync off",
        _ => "Local only",
    };

    public string StatusDetail
    {
        get
        {
            if (Engine is null)
                return "Cloud features are not available.";
            var detail = Engine.Status.Message ?? StatusText;
            return Engine.Status.LastSynced is { } at ? $"{detail}. Last synced {at.ToLocalTime():t}." : detail;
        }
    }

    /// <summary>Green when synced, amber when something waits for the user or the network.</summary>
    public bool IsHealthy => Engine?.Status.State is SyncState.Synced or SyncState.Syncing or SyncState.Bootstrapping;

    private void Raise()
    {
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(StatusDetail));
        OnPropertyChanged(nameof(IsHealthy));
        OnPropertyChanged(nameof(ShowIndicator));
    }

    /// <summary>Resumes Cloud Sync at startup when it was on. Never throws.</summary>
    /// <summary>What the signed-in space's plan allows for task attachments (T18); Local without an account.</summary>
    public HeyGenda.Core.Tasks.AttachmentAccess AttachmentAccess { get; private set; } = HeyGenda.Core.Tasks.AttachmentAccess.Local;
    public event Action<HeyGenda.Core.Tasks.AttachmentAccess>? AttachmentAccessChanged;

    /// <summary>
    /// Asks the server what the space's plan allows for attachments, with or without Cloud Sync (a Free space cannot
    /// sync, and its tasks must not offer files the server would refuse). Called at start, after signing in or out and
    /// after turning sync on. Failures keep files available locally; the server still refuses uploads.
    /// </summary>
    public async Task RefreshAttachmentAccessAsync()
    {
        var access = HeyGenda.Core.Tasks.AttachmentAccess.Local;
        try
        {
            if (Account is { } account && await account.IsSignedInAsync(CancellationToken.None))
            {
                access = HeyGenda.Core.Tasks.AttachmentAccess.Available;
                var space = (Engine is not null && _enabled ? await Engine.TenantAsync() : null) ?? (await account.PersonalSpaceAsync(CancellationToken.None)).Id;
                var limits = await account.Api.CallAsync(System.Net.Http.HttpMethod.Get, "/v1/task-files/limits", null, space, CancellationToken.None);
                access = HeyGenda.Core.Tasks.AttachmentAccessRules.Parse(limits["attachments"]?.GetValue<string>()) ?? access;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Debug.WriteLine("Attachment access check skipped: " + ex.GetType().Name);
        }
        _services.SignIn.SignedIn = access != HeyGenda.Core.Tasks.AttachmentAccess.Local;
        AttachmentAccess = access;
        AttachmentAccessChanged?.Invoke(access);
    }

    public async Task StartAsync()
    {
        await RefreshAttachmentAccessAsync();
        if (Engine is null)
            return;
        try
        {
            _enabled = await Engine.EnabledAsync();
            await Engine.WarmTaskFileStateAsync();
            Raise();
            AttachWindow(System.Windows.Application.Current?.MainWindow);
            if (_enabled && _adaptive is not null)
                _adaptive.Start(); // heartbeat and sync at once
            else if (_enabled)
                await SyncAsync();
            else
                await AutoSyncAsync(chosen: false); // signed in but never set up (or the plan was missing): turn it on
        }
        catch (Exception ex)
        {
            Debug.WriteLine("Cloud start skipped: " + ex.Message);
        }
    }

    private DateTimeOffset _nextDiscovery = DateTimeOffset.MinValue;
    private readonly Random _jitter = new();

    /// <summary>
    /// Refreshes the endpoint list from signed discovery when it is due (15 minutes with jitter) or after a sync that
    /// could not reach the cloud. Only runs once the user uses the cloud; failures keep the current list.
    /// </summary>
    private async Task RefreshEndpointsAsync(bool force)
    {
        if (_services.Discovery is null || _services.Endpoints is null || (!force && DateTimeOffset.UtcNow < _nextDiscovery))
            return;
        _nextDiscovery = DateTimeOffset.UtcNow + HeyGenda.Core.Cloud.Discovery.DiscoveryClient.NextRefresh(_jitter);
        try
        {
            var problems = new List<string>();
            var set = await _services.Discovery.ResolveAsync(problems, CancellationToken.None);
            if (set is not null)
                _services.Endpoints.Update(set.Endpoints);
            if (problems.Count > 0)
                Debug.WriteLine("Cloud discovery: " + string.Join("; ", problems));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Debug.WriteLine("Cloud discovery skipped: " + ex.Message);
        }
    }

    private bool _windowAttached;

    /// <summary>
    /// Foreground presence for adaptive sync: activation and restore register this window (and sync when it comes back
    /// from the background), minimizing and closing send a background heartbeat. Only listens to the window.
    /// </summary>
    private void AttachWindow(System.Windows.Window? window)
    {
        if (window is null || _adaptive is null || _windowAttached)
            return;
        _windowAttached = true;
        var minimized = window.WindowState == System.Windows.WindowState.Minimized;
        window.Activated += (_, _) => _adaptive.Activated();
        window.StateChanged += (_, _) =>
        {
            var now = window.WindowState == System.Windows.WindowState.Minimized;
            if (now && !minimized)
                _adaptive.Backgrounded();
            else if (!now && minimized)
                _adaptive.Activated(restored: true);
            minimized = now;
        };
        window.Closing += (_, _) => _ = _adaptive.ClosingAsync(TimeSpan.FromSeconds(2));
    }

    public async Task<SyncStatus?> SyncAsync()
    {
        if (Engine is null)
            return null;
        var started = DateTimeOffset.UtcNow;
        try
        {
            await RefreshEndpointsAsync(force: false);
            var status = await Engine.SyncNowAsync();
            if (status?.State == SyncState.Offline)
                await RefreshEndpointsAsync(force: true); // sustained gateway failure: maybe the endpoints moved
            return status;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Debug.WriteLine("Cloud sync failed: " + ex.GetType().Name);
            return Engine.Status;
        }
        finally
        {
            _adaptive?.Synced(started);
            Raise();
        }
    }

    /// <summary>
    /// Turns Cloud Sync on for the signed-in account (<see cref="CloudAutoSync"/>): after a sign-in and when the user
    /// turns it on (<paramref name="chosen"/>), at app start and on retries otherwise. Guest tasks on this PC are merged
    /// into the account without a question; a toast says so. When the cloud or the plan does not allow it yet, the
    /// tasks stay local and it is tried again every 15 minutes. Never throws.
    /// </summary>
    public async Task<AutoSyncResult?> AutoSyncAsync(bool chosen)
    {
        if (_auto is null || Engine is null)
            return null;
        AutoSyncResult result;
        try
        {
            await RefreshEndpointsAsync(force: false);
            result = await _auto.RunAsync(chosen);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Debug.WriteLine("Cloud Sync start skipped: " + ex.GetType().Name);
            result = new AutoSyncResult(AutoSyncOutcome.Failed, Engine.Status);
        }

        _enabled = await Engine.EnabledAsync();
        if (result.Outcome == AutoSyncOutcome.Enabled)
        {
            _adaptive?.Start();
            await RefreshAttachmentAccessAsync();
            Notice?.Invoke(result.Uploaded switch
            {
                0 => "Cloud Sync is on",
                1 => "Cloud Sync is on · 1 task from this PC is now in your account",
                var n => $"Cloud Sync is on · {n} tasks from this PC are now in your account",
            });
        }
        ScheduleRetry(result.Retry);
        Raise();
        return result;
    }

    private void ScheduleRetry(bool retry)
    {
        if (!retry)
        {
            _retry?.Stop();
            return;
        }
        if (_retry is null)
        {
            _retry = new DispatcherTimer { Interval = TimeSpan.FromMinutes(15) };
            _retry.Tick += async (_, _) =>
            {
                _retry.Stop();
                if (!_enabled)
                    await AutoSyncAsync(chosen: false);
            };
        }
        _retry.Stop();
        _retry.Start();
    }

    private bool _asking;

    /// <summary>
    /// Files attached on this PC before Cloud Sync handled attachments stay here until the user agrees to upload them
    /// (Dev-only spec WIN-02). Asked once; the answer is kept and can be changed on the Cloud page. Closing the
    /// question keeps them on this PC.
    /// </summary>
    public async Task AskAboutLegacyTaskFilesAsync(bool again = false)
    {
        if (Engine is null || _asking)
            return;
        _asking = true;
        try
        {
            if (!again && await Engine.LegacyTaskFilesChoiceAsync() is not null)
                return;
            var tasks = await Engine.LegacyTaskFileTasksAsync();
            if (tasks.Count == 0 && !again)
                return;
            var files = tasks.Sum(t => t.Attachments.Count);
            var answer = Dialogs.Alert(
                $"Files attached to {tasks.Count} task(s) on this PC before Cloud Sync handled attachments (about {files} file(s)) are on this PC only.\n\n" +
                "Upload them to your cloud space so your other devices can open them?\n\n" +
                "Yes: upload existing attachments.\nNo: keep them on this PC (the tasks still sync, without these files).\n\n" +
                "Files you attach from now on sync with Cloud Sync. You can change this later on the Cloud page.",
                "Existing attachments", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question);
            await ApplyLegacyTaskFilesChoiceAsync(answer == System.Windows.MessageBoxResult.Yes);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("Legacy attachment question skipped: " + ex.Message);
        }
        finally
        {
            _asking = false;
        }
    }

    public async Task ApplyLegacyTaskFilesChoiceAsync(bool upload)
    {
        if (Engine is null)
            return;
        await Engine.SetLegacyTaskFilesChoiceAsync(upload);
        if (!upload || _services.Tasks is not { } board || _services.TaskFiles is not { } files)
            return;
        // Hash what has no hash yet and re-queue the tasks, so the files go up before the tasks on the next sync.
        foreach (var task in await Engine.LegacyTaskFileTasksAsync())
        {
            await board.UpdateTaskAsync(task.Id, t =>
            {
                foreach (var a in t.Attachments.Where(a => a.Sha256 is null))
                {
                    if (files.Resolve(a) is { } path)
                    {
                        var (sha, head) = HeyGenda.Persistence.TaskFileStore.Hash(path);
                        a.Sha256 = sha;
                        a.MediaType ??= HeyGenda.Persistence.TaskFileStore.Sniff(head);
                    }
                }
            }, "Prepare files for sync", undoable: false);
        }
        if (_enabled)
            await SyncAsync();
    }

    /// <summary>Turns Cloud Sync off on this PC (Settings → Cloud); it stays off until turned on again or the next sign-in.</summary>
    public async Task PauseAsync()
    {
        if (_adaptive is not null)
            await _adaptive.ClosingAsync(TimeSpan.FromSeconds(2));
        _adaptive?.Stop();
        await Engine!.PauseAsync();
        _enabled = false;
        Raise();
    }

    public async Task LogoutAsync()
    {
        // Shared lists belong to other people too: this device's copy goes on signing out (queued changes are sent
        // first when possible; shared lists spec V2.1 §3.5).
        if (_services.SharedListsCache is { } shared && await Account!.UserIdAsync(CancellationToken.None) is { Length: > 0 } user)
            await new HeyGenda.Core.Cloud.SharedListsSync(Account.Api, shared, user).DestroyAsync(CancellationToken.None);
        if (_adaptive is not null)
            await _adaptive.ClosingAsync(TimeSpan.FromSeconds(2));
        _adaptive?.Stop();
        _retry?.Stop();
        await Account!.LogoutAsync(CancellationToken.None);
        _services.SignIn.SignedIn = false;
        _enabled = false;
        await SyncAsync(); // reports "Sign in to sync" without any request
        await RefreshAttachmentAccessAsync();
    }

    private async void OnLocalChange()
    {
        if (!_enabled || Store is null)
            return;
        try
        {
            // Remote changes also raise Changed but queue nothing; only real local edits schedule a sync.
            if (await Store.PendingCountAsync(CancellationToken.None) > 0)
                _adaptive?.LocalChange();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Debug.WriteLine("Cloud change check skipped: " + ex.GetType().Name);
        }
    }

    // ------------------------------------------------------------------ Mail Archive

    /// <summary>
    /// Copies one message (raw MIME, read from the mail server) into the paid cloud archive of the personal space.
    /// The mailbox is not changed and no mail credentials leave this PC. Returns a sentence for the user.
    /// </summary>
    public async Task<string> ArchiveMessageAsync(StoredMessage message)
    {
        if (Account is null)
            return "Cloud features are not available.";
        if (!await Account.IsSignedInAsync(CancellationToken.None))
            return "Sign in to your Todelora account first (Settings → Cloud).";
        var mail = _services.Config.Accounts.FirstOrDefault(a => a.Id == message.AccountId);
        if (mail is null || message.Uid <= 0)
            return "This message cannot be archived.";
        var space = await Account.PersonalSpaceAsync(CancellationToken.None);
        var rights = await Account.EntitlementsAsync(space.Id, CancellationToken.None);
        if (!rights.ArchiveIngest)
            return rights.State == "read_only"
                ? "The plan has ended: the archive is read-only, so new messages cannot be added."
                : "Mail Archive is part of the paid plans. See Settings → Cloud.";

        var secrets = await _services.Secrets.LoadAsync(mail.Id, CancellationToken.None);
        using var raw = new MemoryStream();
        await _services.Mail.FetchRawAsync(mail, secrets, message.FolderId, message.Uid, raw, CancellationToken.None);
        if (raw.Length > ArchiveClient.MaxMessageBytes)
            return "This message is larger than 25 MB and cannot be archived.";
        var (archived, duplicate) = await new ArchiveClient(Account.Api).ArchiveAsync(space.Id, raw.ToArray(), mail.Address, CancellationToken.None);
        return duplicate ? $"“{archived.Subject}” was already in the cloud archive." : $"“{archived.Subject}” was copied to the cloud archive.";
    }
}
