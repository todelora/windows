namespace HeyGenda.Core.Cloud;

public enum AutoSyncOutcome
{
    /// <summary>No account on this PC: local only.</summary>
    SignedOut,
    /// <summary>Cloud Sync was set up and then turned off on this PC; it stays off until the user turns it on or signs in again.</summary>
    TurnedOff,
    AlreadyOn,
    /// <summary>This PC's data was synced with another account (MIG-09): refused, nothing requested of this account's cloud.</summary>
    OtherAccount,
    /// <summary>The server does not offer sync for the space's plan (an older server): nothing set up, tried again later.</summary>
    PlanRequired,
    /// <summary>The cloud could not be asked (offline, busy): tried again later.</summary>
    Failed,
    Enabled,
}

/// <param name="Uploaded">Tasks on this PC the cloud did not have before (guest tasks), merged into the account.</param>
public sealed record AutoSyncResult(AutoSyncOutcome Outcome, SyncStatus? Status = null, int Uploaded = 0)
{
    /// <summary>Worth trying again later without the user: the plan may change, the network may come back.</summary>
    public bool Retry => Outcome is AutoSyncOutcome.PlanRequired or AutoSyncOutcome.Failed;
}

/// <summary>
/// Cloud Sync is on whenever someone is signed in with email (owner decision 2027-01-01, replacing the consent rule of
/// analytics spec §9.3 MIG-03): after sign-in the account's personal space is found or created, this PC's tasks,
/// including those made before signing in, are merged into it without a question (after the usual backup, nothing
/// replaced or deleted) and syncing starts. Signed out, nothing syncs.
/// The other guarantees stay: one personal space only (MIG-10), no duplicates (MIG-07), and data this PC synced with
/// one account never goes to another (MIG-09: refused before anything is asked of the second account's cloud).
/// Sync is free for every registered account; a server that still refuses it for the plan (403 ENTITLEMENT_REQUIRED,
/// or entitlements without <c>sync</c>) leaves everything local, and the caller tries again later.
/// </summary>
public sealed class CloudAutoSync(CloudAccount account, CloudSyncEngine engine, ICloudSyncStore store)
{
    /// <param name="chosen">
    /// True right after a sign-in or when the user turns Cloud Sync on: it is turned on even if it was turned off on this
    /// PC before. False at app start and on retries: a Cloud Sync the user turned off stays off.
    /// </param>
    public async Task<AutoSyncResult> RunAsync(bool chosen, CancellationToken ct = default)
    {
        if (!await account.IsSignedInAsync(ct).ConfigureAwait(true))
            return new(AutoSyncOutcome.SignedOut);
        if (await engine.EnabledAsync(ct).ConfigureAwait(true))
            return new(AutoSyncOutcome.AlreadyOn, engine.Status);
        if (await engine.BoundToAnotherAccountAsync(ct).ConfigureAwait(true))
            return new(AutoSyncOutcome.OtherAccount, await engine.SyncNowAsync(ct).ConfigureAwait(true));
        // Set up before and now off (turned off by the user, or access to that space ended): only a choice turns it on.
        if (!chosen && await store.GetMetaAsync("tenant", ct).ConfigureAwait(true) is not null)
            return new(AutoSyncOutcome.TurnedOff, await engine.SyncNowAsync(ct).ConfigureAwait(true));

        CloudSpace space;
        try
        {
            space = await account.PersonalSpaceAsync(ct).ConfigureAwait(true); // created with type personal on first use
            var rights = await account.EntitlementsAsync(space.Id, ct).ConfigureAwait(true);
            if (!rights.Sync)
                return new(AutoSyncOutcome.PlanRequired, engine.PlanRefused());
        }
        catch (CloudApiException e) when (e.Code == "ENTITLEMENT_REQUIRED")
        {
            return new(AutoSyncOutcome.PlanRequired, engine.PlanRefused());
        }
        catch (CloudApiException)
        {
            // Offline, busy or signed out elsewhere: nothing changed on this PC; the sync status says why at the next try.
            return new(AutoSyncOutcome.Failed, engine.Status);
        }

        var uploaded = await engine.LocalOnlyTaskCountAsync(ct).ConfigureAwait(true);
        var status = await engine.EnableAsync(space.Id, ct).ConfigureAwait(true);
        if (!await engine.EnabledAsync(ct).ConfigureAwait(true))
            return new(status.State == SyncState.PlanRequired ? AutoSyncOutcome.PlanRequired : AutoSyncOutcome.Failed, status);
        return new(AutoSyncOutcome.Enabled, status, uploaded);
    }
}
