# Todelora cloud on Windows (optional)

Todelora works fully without an account. Signing in to a Todelora account with email adds:

- **Cloud Sync** (free for every registered account, on as soon as you sign in): tasks, lists, list groups, notes, note folders and note pictures, shared with the Android app and other PCs.
- **Mail Archive** (paid plans): cloud copies of messages you choose, with search.

Everything is in **Settings → Cloud**. When Cloud Sync is on, a status button appears in the To-do toolbar. Every behavior with its code and tests: [FEATURE-MAP.md](FEATURE-MAP.md) (sections 8 and 9).

## How it works

| Part | Where |
| --- | --- |
| HTTP client: HTTPS only (plain HTTP only for loopback), bearer auth, one refresh at a time, `X-Request-ID` | `src/HeyGenda.Core/Cloud/CloudApi.cs` |
| Email-code sign-in, spaces, entitlements, plans, devices, log out | `CloudAccount.cs` |
| Cloud Sync on at sign-in: personal space, guest merge, plan and other-account checks | `CloudAutoSync.cs` |
| Sync engine: outbox push, then pull, conflicts, bootstrap merge | `CloudSyncEngine.cs` |
| Mail Archive client | `ArchiveClient.cs` |
| Outbox, versions, cursor and issues (todo.db schema 3; schema 5 adds the conflict copy of a note to its issue) | `src/HeyGenda.Persistence/SqliteTaskStore.cs` |
| Notes, folders and pictures: apply, upload before push, download after pull | `CloudSyncEngine.cs`, `src/HeyGenda.Core/Notes/NoteAssets.cs` |
| Note conflicts: compare and resolve | `src/HeyGenda.Core/Notes/NoteMerge.cs`, `NotesBoard.ResolveConflictAsync`, `src/HeyGenda.App/Notes/NoteConflictDialog.cs` |
| UI: status, background sync timer, archive action | `src/HeyGenda.App/Cloud/CloudController.cs` |
| UI: Settings → Cloud page, archive search window | `src/HeyGenda.App/Cloud/CloudDialogs.cs` |

- **Single writer.** `TaskBoard` stays the only writer of tasks and `NotesBoard` of notes. Remote changes go through their `ApplyRemoteAsync`, which writes the changes, their server versions and the cursor in one transaction, without queueing them again.
- **Outbox.** Once Cloud Sync has been set up, every local change is queued in `sync_outbox`, in the same transaction as the change. A queued item keeps its mutation id until a send is attempted, so retries are idempotent.
- **Order and patches.** A sync run pushes first, then pulls. Patches are JSON merge patches against the last server copy; a removed field is sent as `null`.
- **Pull safety.** A pull never overwrites an item that has unsent local edits.
- **Conflicts keep both versions.** The cloud version keeps the original id, and the local version becomes a new item named "… (conflict copy)". The conflict is listed under **Sync issues**. The copy is pushed in the same sync run.
- **Note conflicts can be resolved.** The issue remembers the note's conflict copy. A banner above the note, or **Compare** in Sync issues, opens both versions side by side; the user keeps one, combines both into the note, or keeps both. The copy goes to Trash and the result syncs under the original id.
- **Pictures.** Note pictures are uploaded before the note that uses them (by SHA-256, so each is uploaded once) and downloaded after a pull when a note needs them. Pushes are sent in batches of about 6 MB.
- **On when signed in** (owner decision 2027-01-01; replaces the consent rule of analytics spec AL1-SPEC-0011 §9.3 MIG-03). Signing in with email turns Cloud Sync on, without a question (`CloudAutoSync`, called by `CloudController.AutoSyncAsync`):
  - The account's personal space is used, or created with `POST /v1/tenants` `{"type":"personal"}` when there is none. Never a family or organization space (MIG-10).
  - The tasks on this PC, including those made before signing in, are merged into the account as described below, and syncing starts. A toast says "Cloud Sync is on · N tasks from this PC are now in your account". The same run claims the Private Spaces (below).
  - Data this PC synced with one account is never synced with another (MIG-09): when a different account signs in, nothing is set up, nothing is asked of its cloud, and the Cloud page says so.
  - Signed out, nothing syncs. Logging out keeps every task on this PC; Cloud Sync is off until the next sign-in.
  - **Turn off** on the Cloud page stops syncing on this PC (changes keep being queued). It stays off at the next app start; **Turn on Cloud Sync**, or signing in again, turns it back on.
  - When the cloud cannot be reached at sign-in, or a server refuses sync for the plan, everything stays local and the app tries again every 15 minutes, at the next start and when the Cloud page opens.
- **Turning sync on.** First, todo.db is copied to `backups\todo-before-cloud-*.db`. Then the cloud copy is downloaded and merged; nothing is replaced or deleted. A local default list that has never synced hands its tasks over to the cloud's default list, so each person has exactly one default list.
- **Plans.** The server's entitlements decide what is allowed. Cloud Sync is free for registered accounts; an older server that refuses it (`features.sync` false, or `403 ENTITLEMENT_REQUIRED`) leaves the tasks on this PC with "Cloud Sync is not available for this account on this server yet", and it is tried again later. When a paid plan ends (`grace`, then `read_only`), nothing on the PC is deleted; new changes stay queued locally.
  - Access errors (`TENANT_NOT_FOUND`) turn Cloud Sync off and keep the data.
  - Network errors show the "Offline" state.
- **Secrets.** The refresh token is stored with DPAPI (`secrets\heygenda-cloud`), never in todo.db, config.json or logs. The access token is kept in memory only.
- **Task attachments.**
  - Files attached to a task are uploaded before the task (by SHA-256, once each).
  - Other devices' files download when opened, after a hash check, and are kept as `task-files\cloud\<sha>`.
  - Files attached before Cloud Sync handled attachments stay on this PC until the user agrees to upload them. This is asked once and can be changed on the Cloud page. Until then, their hash is not sent.
  - Opening a file never runs it. Only passive types whose bytes match their extension open, from a copy carrying the Mark of the Web; anything else is Save as only.
  - Upload failures show the reason with **Retry**. A busy server (`503`/`429`) keeps the file and the task queued. A file refused for the Free plan's storage waits for room (see Free plan limits).
  - On a conflict, attachments merge three-way; see the backend `contract/fixtures/todo-v1/merge-attachments.json`.
- **Not synced:**
  - Mail, contacts and per-device reminder delivery state.
  - Calendar events: the Windows Calendar shows the mail accounts' calendars, so the cloud events written by the Android app are not shown on Windows yet.
  - Data from the mail providers (account tasks, provider notes, contacts).
- **Payments.** Payment is a placeholder: the price list comes from the backend catalog, and upgrades will open from the account page. See todelora/backend `docs/BILLING_SPEC.md`.

## Adaptive sync (BL-098)

Backend ADR 0009 and `docs/runbooks/adaptive-sync.md`. Everything is detected per server, so an older server, or one with the feature switched off, keeps the schedule described above.

| Part | Where |
| --- | --- |
| Heartbeat, policy, preference calls, event stream, backoff | `src/HeyGenda.Core/Cloud/Adaptive/` (`AdaptiveSchedule`, `AdaptiveSyncDriver`, `SyncEventStream`, `AdaptiveSyncContracts`) |
| Edit times per field and item | `TaskEditClocks.cs`; stamped from `TaskBoard.LocalTaskWritten` |
| Automatic task resolution | `CloudSyncEngine.AutoMutationAsync`, `AppliedAutoAsync` |
| Window presence (activate, restore, minimize, close) | `src/HeyGenda.App/Cloud/CloudController.cs` |
| Settings → Cloud → Sync schedule | `src/HeyGenda.App/Cloud/SyncScheduleUi.cs` |

- **Heartbeat.** The app sends `POST /v1/sync/heartbeat` at start, when the window is restored or activated (at most once a minute), and every `heartbeat_interval_seconds` while it is in the foreground. It sends the change cursor, and `changes_pending` starts a pull. Minimizing or closing the window sends `background`. A 404 re-probes after an hour, `capabilities.adaptive: false` after 30 minutes, and a 429 waits for `Retry-After`. `server_time` gives the clock offset that corrects local edit times.
- **Policy.** The policy is used until `expires_at` and is never stored. With one device the app syncs every `sync_interval_seconds` and keeps uploads for that sync (debounce 0/0). With several devices, or Real-time, it uploads 2–4 s after a change (at most 10 s while edits continue). After a push `sync_hint` it syncs every 30 s for 10 minutes. When the policy expires, the existing schedule (`syncMinutes`, 4 s after a change) applies again.
- **Events.** `GET /v1/sync/events` is opened only while the policy says `channel: events` and the window is in the foreground. `changes` starts a pull, `policy` a heartbeat, and `revoked` is handled like TENANT_NOT_FOUND. Keepalives count as activity, and 70 s of silence closes the connection. The app reconnects with exponential backoff and jitter, from the `retry` hint (10 s) up to 5 minutes, and pulls after each reconnect. After 429 it uses the heartbeat for at least 10 minutes, and after 404 for 30 minutes.
- **Automatic task conflicts.** These apply only when the heartbeat reports `capabilities.auto_resolve`.
  - Task mutations carry `conflict_policy: auto`, `edited_at` (the task's latest local edit) and `field_edited_at` per field or item (`title`, `subtasks/<id>`). The times are stamped when the edit is saved, kept in `sync_meta` (`task_edit_clocks`) through retries and restarts, composed per key while edits share one outbox entry, and forgotten once acknowledged.
  - A patch contains only the fields that changed since the server copy, so an unchanged field never overrides a newer edit elsewhere. Collections are sent as whole arrays.
  - The answer is always applied: the merged `record` becomes the local copy (unless the task was edited again meanwhile), and `deleted` deletes it here. No conflict copy and no prompt. Other kinds keep version conflicts.
- **Preference.** Settings → Cloud → Sync schedule shows Adaptive or Real-time and the interval (5/15/30/60 minutes). It is the `sync.preferences` namespace of the account, saved with `If-Match`; a change made on another device is shown, never overwritten.

## Private Spaces (BL-094)

Backend ADR 0011 and `docs/runbooks/private-spaces.md` §2. A Private Space is an owner-only Todelora Space of `kind: private` (`PrivateSpaceConfig` in the OpenAPI): an authorized operator assigns it to an address, and the account that proved that address claims it. The app never creates one.

| Part | Where |
| --- | --- |
| Claim, once per app start, after the push and before the pull | `CloudSyncEngine.ClaimPrivateSpacesAsync` |
| Private templates (`todelora`), `IsPrivate`, `TemplateFor`, `IsSensitive` | `src/HeyGenda.Core/Spaces/SpaceModels.cs` (`SpaceRules`) |
| Restore, export, owner-only privacy | `src/HeyGenda.Core/Spaces/SpaceBoard.cs` |
| Spaces → Private Spaces, the dashboard and its settings | `src/HeyGenda.App/Spaces/SpacesPane.cs` |

- **Claim.** Once per app start, the sync calls `POST /v1/private-spaces/claim` with the synced space's `X-Tenant-ID`. That is always the personal space, because Cloud Sync uses only that space. The claim is idempotent, so it is safe at every start. The claim provisions the Space's tag and configuration, and the same run's pull brings them. `409 PERSONAL_SPACE_REQUIRED`, `403 ENTITLEMENT_REQUIRED` or `FORBIDDEN` (demo), and `404` from an older server are quiet: no issue is shown and the sync goes on. A network or server error tries again at the next sync. Nothing in the request names an address.
- **Shown.** The Space shows its `name`. It is pinned next to My Day by default, and it is listed under Spaces → Private Spaces, never among the Spaces that can be turned on. The owner can unpin, move, rename, archive (and restore), export the tasks (a to-do JSON export that imports again) and delete it. Deleting is final. Edits are merge patches, and `template`, `kind` and `tagId` are never changed. A private record the cloud does not have is never sent as a create (`MutationForAsync`, bootstrap).
- **Unknown templates.** A Private Space of a template this version does not know is shown by its name, with its tasks, read-only. It stays synced and can be deleted.
- **Tasks and privacy.** Its tasks are ordinary tasks in their lists, My Day and Planned, and each is counted once. A task linked to the Space's tag or one of its category tags is sensitive, like Health, even while the Space is archived: no title or date in reminder previews, and no usage statistics. Plan for me sends only what the person types. Shared lists are separate records, and Windows has no share sheet for tasks.

## Free plan limits (D-048, PLAN-LIM-01)

Backend decision D-048 and FEATURE-MAP PLAN-LIM-01 (todelora/backend `docs/API.md`). On Free the server keeps up to **10,000 tasks** (completed included) and **50 MB** (50,000,000 bytes: the owner's records, note pictures and task files, one total) per owner in the personal space. Paid plans have no plan limit (only the technical caps).

| Part | Where |
| --- | --- |
| Entitlements: `limits.hosted_tasks`, `limits.cloud_bytes` (null on paid plans), `usage.hosted_tasks`, `usage.cloud_bytes`, `usage.record_bytes` | `CloudEntitlements` in `src/HeyGenda.Core/Cloud/CloudAccount.cs` |
| Plan limit or technical cap, usage lines, byte amounts, the hold kept in `sync_meta` `limit_hold` | `src/HeyGenda.Core/Cloud/PlanLimits.cs` (`PlanLimits`, `LimitHold`) |
| Holding and releasing changes | `CloudSyncEngine` (`ReviewHoldAsync`, `HoldItemAsync`, `HoldFileAsync`) |
| Settings → Cloud → Cloud usage | `CloudDialogs.AddUsage` |

- **Cloud usage.** On Free, the Cloud page shows "Tasks in the cloud: 1,234 of 10,000 tasks" and "Cloud storage: 12.4 MB of 50 MB", each with a progress bar that screen readers announce with the same text. At a limit it says that what is in the cloud stays, new changes wait on this PC, and deleting tasks, notes or pictures frees room. Paid plans (limits null) show nothing here. Byte amounts are never shown on the plan list (D-034).
- **Plan limit or technical cap.** A REST error with `error.limit` (`hosted_tasks` with `422 LIMIT_REACHED`, `hosted_bytes` with `507 STORAGE_QUOTA_EXCEEDED`) is the plan's limit. The same codes without it are technical caps. Push results carry only the code and the message, so the app reads `limit` when it is there. Otherwise `STORAGE_QUOTA_EXCEEDED` on a record is the plan's bytes, and `LIMIT_REACHED` on a task is the plan's task limit when the entitlements have one (the technical task cap, 50,000, is higher than the Free limit).
- **Held on this PC.** A change refused by the plan stays in the outbox, so nothing is lost and later edits join it. It is not sent again, and its server message is listed once under **Sync issues**, followed by "It is still on this PC and syncs by itself once there is room in the cloud or the plan changes." The status says "N changes stay on this PC until there is room in the cloud". Deletes always go.
- **Pictures and files.** A note picture refused with `507` and `hosted_bytes` holds its note, with the picture, on this PC. A task file refused that way is marked failed with the server's message in the task details and under Sync issues. It is not uploaded again, and the task itself still syncs. A `507` without `error.limit` (a space quota of files) is a refusal like a `4xx`, and a `507` never reads "the cloud is busy".
- **Release, never a loop.** While something is held, each sync reads `GET /v1/me/entitlements` once, and only then. Everything held goes in that sync when one of these is true: the plan or a limit changed (an upgrade has no limits), there is room for a task again, or the stored bytes went down since the hold (something was deleted anywhere). Held files are queued again with their tasks. Without a change like that, nothing is resent. One large change that does not fit is not retried at every sync, and a change refused again is held again with the new usage.

## Configuration

`config.json` → `cloud`: `baseUrl` (default: the API of this build's environment, which means "use signed discovery") and `syncMinutes` (default 5). For development, the environment variable `HEYGENDA_CLOUD_URL` overrides the address, for example `http://127.0.0.1:8080`. A fixed address must belong to the build's environment (or be loopback): a dev build never talks to prod and the reverse.

## Discovery and failover

With the default address the app learns its endpoints from the signed discovery manifest of its environment (todelora/infra `discovery/README.md`; `Core/Cloud/Discovery`):

- **Verification:** Ed25519 over the exact bytes with a key the build trusts for its environment (`BuildEnvironment.TrustedKeys`), then environment, validity, monotonic version (no rollback) and the host allowlist. `DiscoveryTests` runs the 32 shared fixture cases in `contract/fixtures/discovery-v1`.
- **Sources:** primary (`config.<env>`), mirror (`config2.<env>`), the last verified manifest (`discovery-cache.json` in the data folder, verified again on every use), then the bundled list until `BuildEnvironment.BootstrapValidUntil`. No redirects; conditional GET. Nothing is fetched until the cloud is in use.
- **Failover** (`EndpointFailoverHandler`): another endpoint only after a transport error, a timeout or 502/503/504 (pausing that endpoint for `Retry-After`); 401/403/404/429 are never retried elsewhere; the same request body (and mutation ids) is sent again; a token refresh is never replayed on another endpoint after a transport failure.
- The trust lists are empty until the owner creates the signing keys; until then the bundled list is used.

## Dev and prod builds

`dotnet build -p:HeyGendaEnvironment=dev` (or `./installer/publish.ps1 -Environment dev`) builds **Todelora Dev**: data in `%LOCALAPPDATA%\heygenda-dev`, its own DPAPI entropy, dev endpoints and discovery keys, a DEV badge, and a setup with its own AppId that installs next to prod. `scripts/check-environment.ps1` fails a build that contains the other environment's endpoints (run by CI and the release workflow).

## Tests

- `tests/HeyGenda.Tests/AdaptiveSyncTests.cs` covers adaptive sync against the same scripted server: policy and fallback, stamping and composition, automatic resolution, event parsing, backoff and the driver.
- `tests/HeyGenda.Tests/GuestMigrationTests.cs` covers guest data and the account (analytics spec §9.3): sync on at sign-in with the guest tasks uploaded once, nothing while signed out, a server refusing sync for the plan and the retry, turned off stays off, another account (MIG-09), interrupted merges, large datasets. `PrivateSpaceTests` checks that the automatic turn-on claims the Private Spaces.
- `tests/HeyGenda.Tests/CloudSyncTests.cs` runs against a scripted server and is always run. It covers the merge on enable, merge patches, conflicts, pull safety, restart, plan, access and offline errors, deletes, the HTTPS rule, and entitlements.
- `tests/HeyGenda.Tests/CloudLiveTests.cs` is opt-in and drives a PC data folder step by step against a running backend devserver:

```sh
# todelora/backend:  go run ./cmd/devserver -addr 127.0.0.1:8080 -dir .dev -grant-paid
export HEYGENDA_CLOUD_URL=http://127.0.0.1:8080 HEYGENDA_DEVCODES=<backend>/.dev/codes.json HEYGENDA_E2E_HOME=<folder>
HEYGENDA_E2E_ACTIONS="signin:me@example.com;add:Pay rent;enable;sync;expect:Pay rent" dotnet test --filter CloudLiveTests
# then open the same data in the app:  HeyGenda.exe --home=<folder>
```

The steps are: `signin:<email>`, `add:<title>`, `rename:<old>=><new>`, `complete:<title>`, `delete:<title>`, `enable`, `sync`, `expect:<title>`, `expect-not:<title>`, `expect-issues:<n>`, `archive:<subject>` and `logout`.
