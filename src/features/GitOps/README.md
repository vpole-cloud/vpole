# Repository GitOps

GitOps keeps tenant resources in step with the configuration files in tenant-owned GitHub repositories.
It synchronizes repository sources through eighteen providers:
ResourceGroup, IsolationScope, Secret, SecretBinding, WebService, PostgresCluster, RedisService,
SeaweedFSService, FunctionApp, ResourceConnection, DomainZone, HostnameBinding, SourceRepository, SourceBuildConfiguration,
BackupDestination, BackupPolicy, TelemetryDestination and TelemetryBinding. The durable worker, polling, signed push webhooks and dependency recovery use
phase-aware managed configuration planning. Every poll and Sync checks drift, including unchanged
commits, repairs mutable configuration and records verified no-op without business revisions,
resource events or releases.

The [canonical repository contract](docs/repository-contracts.md) contains the coverage matrix, supported YAML schemas and examples, identity rules, catalog policy and phase
semantics. The [authoring examples](examples/README.md) provide minimal, complete thirteen core kind,
SeaweedFS, backup, telemetry and isolated lifecycle snapshots within the same #88/#98 PR.

## Compilation boundary

`GitOps.Compiler` owns YAML parsing, strict envelope validation, provider-driven normalization,
canonical hashes, and dependency ordering. Its models, schema limits and provider registry are
independent of Application and Domain. `GitOps.Compiler.Tests` runs compiler checks without loading
Application. HTTP limits, receipt bounds, provider DI registration and durable execution remain in
Application. Concrete resource providers still contribute through GitOps-owned Contracts.

## Execution

`POST /api/v1/gitops/sources/` atomically stores source configuration, the first requested
generation and an outbox signal. A consumer dispatches a Hangfire job containing only tenant/source
IDs. The Mongo recovery scanner also discovers pending requests, delayed runs and expired claims.
An unavailable enqueue cannot lose the request.

Waiting cleanup and retry transitions atomically store an outbox wake-up with the run's persisted
next-attempt time. The consumer schedules that attempt in Hangfire instead of waiting for the
recovery scan. Duplicate and stale jobs still pass the Mongo due-time, lease and generation fences;
the scanner remains the fallback for lost dispatches.

`RepositorySourceJob` claims a run before network access. It checks current tenant/connection
access, resolves the branch to a full SHA, persists it, reads that exact commit and compiles the
whole snapshot before resource writes. Fetch/compile failures remain inspectable runs and never
become an empty desired state. A valid existing directory without YAML is an empty snapshot;
Retain marks removed declarations pending removal. Prune may delete unprotected resources only through
an exact server-owned plan; protected data, an empty desired set and ambiguous create/removal require
explicit preview confirmation.

Accepted input stores normalized declarations, allocated resource IDs and ordered operations.
Internal references use allocated IDs; successful external resolution is pinned durably before
provider mutation. Recreated names never silently change the accepted target. Execution uses the
existing Prepare/Bind/Configure ordering. Workload providers contribute Prepare and Configure;
SecretBinding contributes Bind for its consumer. Prepared workloads remain inert until complete
configuration can activate them. Runtime readiness and configuration applied are separate facts.

Every provider transaction performs real fencing writes against source revision/fence, current
run and worker/attempt/expiry. Resource mutation, ownership, receipt, release and outbox commit
atomically. Successful receipts prevent replayed side effects after a crash. Finalization checks
successful matching receipts for every accepted operation. Lease predicates and expiry use Mongo
time; local scheduling uses `TimeProvider`.

### Commands of a Git actor

The worker opens one dependency-injection scope for each applied operation and for each removal, and establishes its
actor there: `GitOperationActor` or `GitRemovalActor`. It resolves the provider from that scope, so a provider can
change its resource with the same code as the API. The Telemetry providers do so: they call the feature's write
services, which use `CommandTransactions` and `IActorTransaction`. The Redis, PostgreSQL, SeaweedFS, Functions, WebServices,
Secrets, Backups and ResourceConnections providers send the Mediator commands of their features. The other providers still write
through `IGitOpsMutations.ExecuteAsync` or the session they receive. A provider that sends a command follows these rules:

- The command implements `ITenantResourceCommand`. Authorization compares its tenant, kind, name and effect with the
  operation or removal that the actor holds. An operation can only apply and a removal can only remove.
- The handler runs its writes in `IActorCommandTransaction`, which calls `IActorTransaction` around them. For an operation, `EnterAsync` runs the checks of `BeginAsync`, and
  `CompleteAsync` writes the audit records, checks the result and stores the receipt. For a removal, `EnterAsync`
  verifies the approved removal and `CompleteAsync` writes only the audit records, because the lifecycle executor
  stores the receipt.
- `ActorMutation` lists the audit entries. A change without an entry, such as an activation, sets `ChangedWithoutEntry`,
  so that the receipt still records a change.
- `IGitOwnership.AllowsApplyAsync` tells the command whether its actor may change a resource that a repository may own:
  only the operation of the owning repository may change an owned one.
- `GitActorDeclined` carries the operation's result. It is an applied result when an earlier attempt already committed.
- `ApplyAsync` sends the command inside `IGitOperationCommands.RunAsync`, which stores the diagnostic of a failure in a
  new transaction.
- A removal command joins the executor's transaction through `CommandTransactions`. It never commits, and the executor
  cannot commit after the command aborted.

A Git actor needs no tenant permission of its own: an Admin or Owner granted the authority when they managed the source.
It has no tenant context, so code that asks for a role gets none.

Source creators and Sync/Retry users remain audit metadata. The worker has server authority;
removing an author's membership does not remove tenant-owned automation authority. WebService
releases record source/run/commit provenance without fabricated user IDs or email addresses.

## Named catalogs and YAML

DeploymentTarget, ComputeProfile and StorageProfile creation require an immutable `technicalName`
separate from mutable `displayName`. Names are lowercase DNS labels beginning with a letter,
up to 63 characters, globally unique within their platform catalog. Use the existing admin create
endpoints: `/api/v1/platform/deployment-targets/`, `/api/v1/platform/compute-profiles/` and
`/api/v1/platform/storage/profiles`. Updates cannot rename an entry or change a profile's other fixed
values: CPU, memory, architecture, extended resources, media type, performance tier and existing
target mappings. Concurrent duplicates return an explicit conflict. No naming backfill or
compatibility assignment exists.

Every workload selects one ComputeProfile by technical name; no manifest names the cluster. Redis, SeaweedFS and
PostgreSQL also name a StorageProfile and set `storage.sizeGb`. The catalog controls enablement,
tenant and type access, target availability and size when a placement selects a profile. A placement
that already uses the profile keeps its stored values, even after the profile is disabled or closed
to the tenant. Storage-class discovery errors remain typed failures.
See [catalog and identity rules](docs/repository-contracts.md#catalog-and-placement-rules).

Additional IsolationScopes have tenant-wide technical names. `placement.isolationScope` selects
one for a workload; Secret uses `spec.isolationScope`. Omission selects the group's system default
scope. The name `default` is reserved and cannot be declared. Accepted resource/reference IDs stay
pinned; reusing a name never silently rebinds an existing declaration.

The [complete repository example](examples/README.md) includes all thirteen kinds and documents
its catalog, GitHub, image and Secret-value prerequisites. WebService supports Private/Public exposure and either fixed replicas or autoscaling.
SecretBinding uses `consumer: { kind, name }`: Runtime grants support WebService/FunctionApp;
Bootstrap grants authorize PostgreSQL initialization without a runtime projection. YAML never
contains Secret values, credentials, tenant authority or internal Pole IDs.

Git-owned resources reject manual configuration changes and deletion in the existing API/UI.
Supported operational actions and PostgreSQL credential rotation retain their ordinary workflows.
Group and scope changes, immutable storage changes and disappeared created resources produce
blockers; they do not cause implicit adoption, relocation or recreation.

## Connectivity, domains and source delivery

ResourceConnection pins both endpoint resource IDs and the published endpoint selector. Its Bind
phase follows source preparation and destination configuration; full preflight rejects phase cycles.
WebService connection environment references select Host, Port or a published Configuration key,
without credentials. Runtime network-policy observations stay outside managed projections.

DomainZone and HostnameBinding have tenant-unique technical names distinct from DNS labels and
relative names. Generated identities stay explicit system identities. A binding may attach to a
Public WebService owned manually or by another source without transferring workload ownership.
Attachment repairs use the complete binding set, preserve aliases across WebService updates and
record the binding source's GitOps provenance. Custom bindings prevent a Private exposure transition.
Awaiting-artifact attachments retain reservations and desired ingress without activating routes.

SourceRepository stores connection, external repository and branch identity without a selected
analyzer candidate. Analyzer results are optional authoring aids. SourceBuildConfiguration stores an
explicit inline Dockerfile; updating it creates a configuration revision and never queues a build.
WebService image authority is either a concrete image or a pinned build configuration. The latter
accepts full configuration as `AwaitingFirstArtifact`, with an inert prepared placement.

Manual Build resolves the current application branch once and fixes its SHA, recipe, configuration
revision and generation in the job. Crash recovery retains that input and uses a leased monotonic
attempt. Current tenant/connection access, repository/configuration versions, generation and lease
are checked before transactional artifact promotion. The verified digest, placement activation,
release, receipt and outbox commit together; exact replay creates no second release. A GitOps poll
compares image authority, not the delivered digest, so it preserves the last artifact. The application
commit and manifest commit are separate provenance facts. A configuration still bound to a live
WebService cannot be deleted before a supported lifecycle transition.

## Source API

All source routes use bearer authentication and `X-Pole-Tenant-ID`. Reads require
`pole/gitops.read` (Viewer and above). Every mutation, including creating, changing, syncing,
retrying, pausing, resuming and deleting a source and creating or confirming a lifecycle preview,
requires `pole/gitops.manage` (Admin and Owner): workers apply declarations with server authority,
so managing a source grants tenant-wide write power. Platform administrators have no tenant
access. Foreign sources and runs return not-found. Tenant/user authority comes from the server,
never the body.

Under `/api/v1/gitops/sources`:

| Method/path                                            | Input and behavior                                                                                                                                                                               |
| ------------------------------------------------------ | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `POST /`                                               | `idempotencyKey`, `provider`, `connectionId`, `externalRepositoryId`, `branch`, `manifestDirectory`, optional `pollIntervalSeconds` and `prune` (Retain by default); returns the created source. |
| `GET /`, `GET /{id}`                                   | Configuration, generations, commit markers, current/latest run identity, sanitized latest-run diagnostics and inventory counts. Lists use bounded `page`/`pageSize`.                             |
| `PUT /{id}`                                            | `expectedRevision`, `pollIntervalSeconds`, `prune`; repository location changes through preview only.                                                                                            |
| `POST /{id}/sync`                                      | `expectedRevision`, `idempotencyKey`; returns 202 for a durable request to resolve the current branch.                                                                                           |
| `POST /{id}/retry`                                     | `expectedRevision`, `idempotencyKey`, `runId`; returns 202 for a new run using the pinned input.                                                                                                 |
| `POST /{id}/pause`, `POST /{id}/resume`                | `expectedRevision`; pause fences current execution and retains ownership; resume schedules a fresh Sync.                                                                                         |
| `POST /{id}/previews`                                  | `intent`, `expectedRevision` and selectors; returns the server-owned action graph.                                                                                                               |
| `GET /{id}/previews`, `GET /{id}/previews/{previewId}` | Bounded sanitized preview reads; detail paginates actions.                                                                                                                                       |
| `POST /{id}/previews/{previewId}/confirm`              | Only `expectedRevision` of the preview; returns 202 and the same run on replay.                                                                                                                  |
| `DELETE /{id}?expectedRevision=…`                      | Requires empty ownership and no pending work; preserves an audit/idempotency tombstone.                                                                                                          |
| `GET /{id}/resources`                                  | Bounded source inventory metadata with an inventory revision; no managed projections or values.                                                                                                  |
| `GET /{id}/adoption-candidates`                        | Tenant-scoped kind/name lookup; unnamed binding discovery uses Secret and consumer metadata through its owner.                                                                                   |
| `GET /{id}/runs`, `GET /{id}/runs/{runId}`             | Paginated history and run details.                                                                                                                                                               |
| `GET /{id}/runs/{runId}/operations`                    | Bounded pending/succeeded/blocked descriptors and sanitized diagnostic codes.                                                                                                                    |

Repeated idempotency keys with identical input do not create another source/generation; changed
input conflicts. Retry requires the latest failed/blocked run at the same configuration revision,
a pinned SHA, and no active or pending work. If the run accepted a snapshot, Retry retains it.
Without a SHA, request Sync. New signals during a run coalesce into a later generation and never
change its commit. A retry reserves its run before later Sync requests can be claimed.

Observed commit advances after resolution, attempted commit after acceptance, fully applied commit
only after all phases succeed. Completed generation includes failures/blockers; it is not a success
flag. For an unchanged commit/revision, the worker may reuse the latest successful accepted snapshot
without downloading it again. It still rechecks current access and replans every operation. A later
failed or partially applied run prevents this reuse optimization.

The former manual snapshot/resume routes are removed. There is no public YAML apply API.
Responses do not expose raw manifests, accepted specs, credentials or Secret values.

A plan that vPole refuses answers `409 gitops.preview-blocked`; an automatic removal stores the same information in the
diagnostics of its run. Both have a stable `reason` (`code` in a run), the `resource` of the source that it is about, and
for a resource that is still in use the `blockers`: what uses it, who manages that (by hand, another source, this source),
whether it is active, suspended or already being deleted, and the page that manages it. A suspended connection blocks a
removal like an active one. It waits for the restore of a deleted resource, so it can block for several days: delete the
connection to let the removal go on. One answer names at most 20 blockers and counts the rest
in `omittedBlockerCount`. A reference that cannot be used has its kind and name in `missingReference`. A run describes the
state when it ended.

Blockers can be in any resource group. So their names, the `resource`, the `missingReference` and the other source are only
for a caller who can read every group; anyone else gets `hiddenBlockerCount`. `GitBlockViews` decides this at every read,
because a run stores the names without a person. Realtime events and audit records do not contain them.

Accepted source requests are recorded in the tenant audit log with the requesting user as actor;
replays, unchanged policies and repeated pause or delete requests record nothing, and creating a
preview is exempt. See [the audit README](../Audit/README.md#recording-a-mutation).

## Console workflow

The **GitOps** pages of the console follow [pages and addresses](../../api/frontend/README.md#pages-and-addresses):

| Address below `/gitops`             | Page                                                                   |
| ----------------------------------- | ---------------------------------------------------------------------- |
| (none), `/new`                      | The sources, and the creation of one                                   |
| `/<source ID>`                      | Which commit the branch has, which one vPole applied, and the last run |
| `/<source ID>/resources`            | The managed resources; a row starts its removal or replacement         |
| `/<source ID>/runs`, `/runs/<ID>`   | The runs, and one run with its resources                               |
| `/<source ID>/plans`, `/plans/<ID>` | The plans, and one plan with its approval                              |
| `/<source ID>/plans/new?task=…`     | The form of a task that ends in a plan                                 |
| `/<source ID>/activity`             | The audit records of the source                                        |
| `/<source ID>/settings`             | The prune policy and the check interval, moving and detaching          |

The console says **plan** for what the API calls a preview, and names each intent as a task: apply the branch, adopt,
remove, rename or replace, move, and detach. `pages.ts` holds the tasks and `texts.ts` the words for every state.
"Synced" appears only when the commit seen last on the branch is fully applied and the source was read successfully;
after a failed read the page and the list say "State unknown". GitHub connections remain in Integrations.
Settings change the policy and the interval with the expected revision; a move needs an approved plan.

Visible active execution polls every five seconds; idle sources poll every twenty seconds. Hidden
pages and inactive forms do not poll, and slow reads coalesce. The query scope includes authenticated
session, API, tenant and complete route/page parameters. Drafts and confirmations stay in memory, and a draft
survives a look at another section of its source. Current credentials are acquired for every request.

The form of a task, the overview and the page of a run show why a plan was refused with one component, `BlockedPlanMessage`:
the reason, a link to each blocker's page and the next step. Its sentences are in `blockedPlan.ts`; a new code needs one there.

Resources exposes reserved/previously-created identities, pending removal, last run and sanitized
blockers. Adoption lookup returns concrete identities and ownership metadata; compatibility remains
an owner preview decision. For an unnamed manual SecretBinding, choose Secret and consumer, inspect
usage/target metadata and provide the desired declaration name from Git.

Preview input identifies inventory-only detach or the immutable repository input, including a saved
relocation destination. Its summary includes counts and warnings for the whole plan. Preview counts
are actions; run summaries count phase operations. The console loads every preview action page and
checks consistent preview identity, revision and total before it offers the approval. Plans with possible
data loss require an acknowledgment tied to that exact preview revision. A known source/inventory
revision change or stale confirmation requires a new reviewed preview.

Confirmation sends only preview identity/revision and follows the server-owned durable run. An
accepted write whose refresh fails retries the read. Unknown write results can repeat only their
captured input and idempotency key or preview identity. Tenant/account/permission changes fence old
callbacks and clear confirmations. Viewers remain read-only. Git ownership notices navigate to the
managing source; source UI never exposes Secret values, credentials, accepted specs, YAML or Dockerfile.
Offline detach remains available when repository access fails.

## Scheduling and GitHub webhook

Source polling defaults to five minutes and has a one-minute minimum. `GitOpsWorker` server
options default to a one-minute scan, batch 100, two-minute lease, 20-second heartbeat and five
consecutive failed attempts. Temporary failures persist delays of 1/2/4/5 minutes; exhaustion
finishes the run with an explicit failure. Polling or Sync can start a new run later.

`GitOpsWorker:CleanupCheckSeconds` defaults to 5 seconds and accepts 1–300. Waiting-cleanup
resumption uses this separate cadence; `HeartbeatSeconds` continues to renew the lease.
Each wait atomically persists its due time and outbox wake-up, and scheduled execution retains
the server-clock due, claim and generation fences. The minutely recovery scanner remains the
fallback for lost dispatches. The genuine-failure retry delays above are unchanged.

`Hangfire:SchedulePollingIntervalSeconds` defaults to 5 and accepts 1–60. This controls discovery
of due scheduled jobs; it does not change the recurring recovery scanner or source poll interval.

Configure a separate `GitHubWebhook:Secret` (required at startup when GitHub is enabled), and point
the GitHub App push webhook at `POST /api/v1/integrations/github/webhook`. Use a randomly generated
secret. The endpoint verifies HMAC-SHA256 over the raw bytes with constant-time comparison before
parsing, and rejects bodies above 25 MiB, including streamed bodies without Content-Length.

A delivery receipt stores only its GUID, payload hash, event type and receive time. Receipt and
GitProviders-owned outbox event are atomic. Redelivery is idempotent; a reused ID with different
content conflicts. Signed ping/irrelevant events are acknowledged without GitOps work. Installation
identity resolves the stored connection/tenant; payload tenant fields are ignored. The consumer
calls the GitOps scheduling contract using provider/connection/repository/branch. The SHA is only
a hint: the worker resolves the current branch. Deleted branches fail with ref-not-found and
preserve inventory. Polling independently recovers missed deliveries.

## Secret values and recovery

YAML declares Secret metadata and keys, never values. Supply values through the existing protected
Secret API/UI. The Secrets-owned `SecretChangedEvent` adapter forwards value rotations through the
generic GitOps dependency wake contract. Eligible blocked runs reserve an accepted-input retry;
replayed signals are idempotent and do not displace newer pending Sync work. GitOps does not import
Secrets Events. PostgreSQL consumes its bootstrap grant once through the Secrets-owned encrypted
credential workflow; later source-value rotations do not reset the database password. FunctionApp
and WebService use logical Secret/key references. Secrets resolves native names/keys at provisioning,
and old references remain pinned until the owning workload confirms the previous rollout has completed.
`ConfigurationApplied` alone does not release those pins.

## Persistence and lifecycle

`RepositorySource`, `GitSynchronizationState` and `GitReconciliationRun` replace the manual source
and execution collections. `ManagedDeclaration` remains ownership inventory, `GitOperationReceipt`
remains operation truth and `GitAcceptedReference` retains resolved identities. All stored models
belong to Domain with BSON attributes; Application owns filters, transactions and boundary mappings.
There are no compatibility readers, backfills or dual writes: Pole has not been deployed.

GitOps stores revisioned operation plans and desired/applied projections in the existing inventory.
Allocated IDs may be created; a missing previously created resource or changed identity blocks.
Accepted references remain pinned. Preconditions use owner-provided transactional reads and real
fences. Three immediate conflicts fall back to persisted recovery; API summaries count operations
and expose actions and field paths without projection values. WebService Prepare does not mark the
full configuration applied; Configure verifies managed fields while preserving connection references
and server credentials.

The lifecycle API implements pause/resume, guarded deletion, adoption, prune, explicit replacement/rename,
repository relocation and terminal detach for all eighteen providers. Detach uses an inventory-only
preview and works before any successful Git fetch. Confirmation is the sole durable entrypoint for
reviewed intents; there is no separate detach command. Pause retains manual-write guards, while
detach returns control after the complete inventory is released.

Deletion retains ownership through asynchronous cleanup. Receipt-proven own transitions can advance
the approved version vector; unrelated changes stop the unexecuted remainder. Replacement uses the
owner's delete/create workflows and can lose data or cause downtime. It does not copy Secret values,
reset adopted PostgreSQL credentials or promise distributed rollback.

A resource never changes its resource group or isolation scope. When the plan itself creates the declared one, the builder
does not ask the provider: the resource is replaced, and an adoption is refused (`GitLifecycleAdoptionPlacementNotCreated`).
A plan for chosen resources is refused while a declared resource that no source manages already exists, because the plan could
not create it (`DeclarationAdoptionRequired`). An inventory entry of a refused creation does not make an existing resource
the source's own, but one of another source reserves the name and refuses every plan (`OwnershipConflict`). `GitDeclaredNames`
makes this decision. A resource without a source is never replaced either: the changes of its removal are not recorded for the
run, which would stop after the deletion. If its manifest differs in a field that cannot change, write the current value first,
adopt the resource, and change the field with a second commit.
A provider marks its scope with `DeclaredReference.ToIsolationScope`; the group always counts.

The names are looked up again at the approval and before each removal starts. A name that somebody took meanwhile ends the run
as out of date, and nothing more is removed. Between the start of a removal and its end a name can still be taken; the run then
ends as `Blocked` with the reason. A replacement can take a new name that this source has only reserved, but not the name of
another resource of the source (`GitLifecycleReplacementNameInUse`).

A plan refuses to remove or replace a resource while another one that stays uses it (`GitLifecycleDependencyRetained`). A
resource stays also when the same plan keeps or adopts it. `GitLifecycleDependencyCycle` is only for a real circle.

A run finishes every removal before it creates or changes anything. A kind that keeps deleted data reports this in
`GitLifecycleResourceSnapshot.Erasure`. The plan then warns on that resource, `ReplacementWaitsForErasure` for its own
replacement and `PlanWaitsForErasure` when anything else waits, and shows the time and "Erase now".

An approved removal can wait for days, for example until the retention of a deleted Redis or SeaweedFS ends. When the branch gets
a new commit and every removal of the plan has started, the waiting run ends as `Superseded` and the next run applies the
new commit without a new approval of the old plan. A plan with a removal that has not started, or with a replacement or an
adoption, ends as `Blocked` and needs a new approval. A started removal is proven by its `BeginRemoval` receipt, which
names the source and the exact resource ID. Each later run releases the inventory entry when the provider answers that this
resource no longer exists, and records `RemovalCompleted` for the original run. It never asks a provider to delete again.
Without a new approval, the next run also applies ordinary changes that the interrupted plan did not reach. Like every run,
it replaces manual changes of declared resources.

A declaration that returns while its resource is being deleted does not stop the deletion and does not bring the data back.
The run is `Blocked` with the reason of the kind, and the other changes of that commit wait too. When the resource is gone,
the next synchronization creates a new, empty resource with a new ID. The finished removal needs no new approval for this. As
for every new resource, the Retain policy asks for one while another removed resource of the same kind is still kept. A retry
of the blocked run keeps the old resource ID and stays `Blocked`, so start a new synchronization instead. To save the data of
a SeaweedFS instance before its deadline, pause the source, because its run still waits, detach it and then restore the
instance. Its connections come back too, except those that the same commit removed.

An automatic removal under the Prune policy keeps its run until the cleanup ends, and a new commit waits for it. It never
covers resources with protected data, so the wait is normally short. If such a cleanup hangs, new commits wait until it ends
or the source is paused and resumed.

The GitOps console uses the same source/run/preview APIs and scoped visible polling. Complete
authoring examples are maintained beside this feature. Live Kubernetes drift and runtime readiness
remain the runtime reconcilers' responsibility.

Feature verification requires solution build; affected GitOps, Secrets, PostgreSQL, Redis,
Functions, GitProviders, SourceBuilds and architecture suites; full shared Integration; frontend
test/build/lint when frontend transports change; GitHub setup, repository/source-build/lifecycle
Aspire E2E; and live workload, PVC/credential, ingress and network cleanup checks. The
[E2E guide](../../../docs/aspire-e2e-testing.md#gitops-repository-scenarios) separates the mixed
configuration scenario from the real SDK Function activation/Secret rollout test. These describe
verification boundaries, not a record that pending runs passed. The complete unfiltered publication
gate runs after all stages before the single PR; stage evidence does not replace it.
