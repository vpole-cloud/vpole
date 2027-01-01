# Repository GitOps contracts

This is the canonical contract for the single #88/#98 delivery. Repository acquisition, the source
API, durable execution, polling, push webhooks and managed drift reconciliation are implemented.
All eighteen resource providers are registered, including connectivity, domains and source
delivery. Lifecycle commands use server-owned previews and explicit confirmation. Manual snapshot entrypoints are removed.
The verification section describes required evidence separately from implementation scope.

## Ownership and module boundaries

The shared phase identity lives once in dependency-leaf GitOps.Primitives, used by Domain and Contracts.
GitOps.Domain owns stored source configuration, synchronization state, run/lease, operation,
inventory and preview records. BSON attributes stay on those models; Application owns collections,
transactions, codecs and boundary mappings. Repository source/synchronization/run collections are active.
Manual source/execution models and storage are removed; there are no compatibility readers, backfills or dual writes.

GitOps owns source and resource extension contracts. GitProviders.Application implements the
source extension; each resource provider implements its own resource extension. Generic GitOps
must not reference concrete provider projects or branch on known resource kinds. HTTP DTOs remain
beside endpoints. Contracts operations accept at most three parameters, counting session and cancellation.

Source configuration contains tenant, connection ID, external repository ID, branch, directory,
configuration revision, polling policy, activity and prune policy. Internal bootstrap APIs may use
Pole IDs. YAML cannot supply tenant, actor authority, credentials or internal resource IDs.
A source belongs to its tenant; its creator is audit metadata. Background execution uses server
identity and current tenant/connection authorization, including after the creator loses membership.

Source synchronization state holds requested/completed generations, current run, fencing version
and distinct observed, attempted and fully applied commits. A run pins configuration revision,
requested generation, immutable commit, accepted snapshot and execution authority. Lease attempt
and source fence protect writes; checking a lease before a transaction alone is not sufficient.
A push during a run schedules a later pass. Runtime readiness is separate from configuration applied.

Pause retains ownership and manual-write guards. Detach fences in-flight work, retains resources
and returns manual control. Delete source requires zero owned resources, including pending removal;
otherwise it returns DetachRequired. Neither pause nor delete implicitly deletes workloads.
Prune defaults to Retain in the source factory. The reviewed lifecycle below defines explicit deletion authority.

## Snapshot and planning boundaries

Resolve the configured branch to an immutable commit, then read only that exact commit and directory.
The snapshot result must prove a complete successful read, including a valid empty directory.
Access denial, repository/ref/directory absence and rejected archive/content are distinct outcomes;
none may be converted to an empty desired set. The GitHub adapter implements the repository input described below; the durable worker orchestrates these contracts.

Resource providers normalize desired declarations, describe dependencies, resolve names, read current
managed configuration, project desired configuration and apply operations. The generic planner compares
normalized projections and returns create, update, no-op, blocked, adoption, replacement or removal.
Providers perform create/update mutations and guard no-op preconditions; the engine records the
operation result. Adoption, replacement and removal use the reviewed lifecycle flow below;
ordinary reconciliation cannot silently perform those actions. Read projections contain only managed fields. Runtime observations,
revision timestamps, credentials and Secret values must never enter a projection or diff.

Projection references use resolved internal IDs inside the server boundary, so a renamed/recreated
reference cannot appear identical just because a name matches. Current reads return a version vector
covering all documents that contributed managed state. A plan is advisory until its source, ownership,
resource versions and references are revalidated in the mutation transaction. The durable worker uses
this phase-aware planning on every poll and Sync, including the same commit.

## YAML identity and coverage

Envelope: `apiVersion: gitops.vpole.cloud/v1alpha1`, `kind`, `metadata.name`, `spec`. Unknown properties are rejected.
Another `apiVersion` is refused with the code `UnsupportedApiVersion`, and nothing of the snapshot is applied.
A name that is longer than its kind allows is refused on `metadata.name` with a code that has the limit, such as
`NameLongerThan30`. A Secret, a SecretBinding, a WebService, a FunctionApp, a RedisService, a SeaweedFSService, a
PostgresCluster, a ResourceConnection, a BackupDestination and a BackupPolicy allow 30 characters, a ResourceGroup 20,
and every other kind 63.

Names are immutable technical names, unique by `(tenant, kind, name)`; group and isolation are admission
constraints, not address qualifiers. References are tenant-local, may cross source ownership, and never
transfer it. Accepted IDs remain pinned; name reuse cannot silently rebind an accepted declaration.

ComputeProfile and StorageProfile are referenced by technical name. A profile name is
accepted only after the placement may select that profile, so a blocked selection leaves the name free
for a profile created later. GitHub connections have immutable tenant-unique technical names; account display names and Mongo IDs are not YAML connection identities.
Generated runtime objects are never declarations.

All rows describe implemented provider schemas. Creation-only identity changes require the explicit
lifecycle decisions of stage 7; they never imply silent adoption or replacement.

| Kind / owner                             | Status and managed fields                                                                                                                                          | References / immutable boundaries                                                                                                                                                             | Excluded fields and phases                                                                                                |
| ---------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------ | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------- |
| ResourceGroup / ResourceGroups           | Implemented: description, tags                                                                                                                                     | Name is identity                                                                                                                                                                              | Default scope, registrations, lifecycle; Prepare                                                                          |
| IsolationScope / ResourceGroups          | Implemented: name, parent group                                                                                                                                    | Tenant-wide name; parent group immutable; `default` reserved                                                                                                                                  | Runtime cells, lifecycle; Prepare after group; create/no-op                                                               |
| Secret / Secrets                         | Implemented: resourceGroup, isolationScope, purpose, keys                                                                                                          | Group/scope immutable; declared key metadata only                                                                                                                                             | Values, ciphertext, value versions, binding state; Prepare                                                                |
| SecretBinding / Secrets                  | Implemented: secret, consumer kind/name, usage, keyMappings                                                                                                        | Secret/consumer/usage immutable; scope admission; Runtime for WebService/FunctionApp, Bootstrap for PostgreSQL, BackupStorage for BackupDestination, TelemetryExport for TelemetryDestination | Native projections and retained rollout pins; Bind                                                                        |
| WebService / WebServices                 | Implemented: image, environment, logical secrets, ports, probes, metrics, tags, exposure, internet access, fixed replicas or autoscaling, compute profile          | Group/scope/target immutable; Secret grants required                                                                                                                                          | Connection environment references, registry credentials, generated hostnames, releases, observations; Prepare → Configure |
| RedisService / RedisServices             | Implemented: tags, compute profile; storage size/profile and placement on creation                                                                                 | Group/scope/target and storage profile/size immutable                                                                                                                                         | Runtime, timestamps; Prepare → Configure                                                                                  |
| SeaweedFSService / SeaweedFS             | Implemented: tags; mode, compute profile, storage size/profile, metadata and placement on creation                                                                 | Group/scope/target, mode, compute, storage and optional existing `PostgresCluster` metadata immutable; removal starts retained deletion                                                       | Buckets, credentials, rotation, runtime; Prepare → Configure after the metadata cluster's Configure                       |
| PostgresCluster / Postgres               | Implemented: version, instances, storage size, bootstrap reference, compute/storage profiles, placement                                                            | Version, bootstrap identity, group/scope/target and storage profile immutable; CNPG capacity supports growth                                                                                  | Credentials, runtime, timestamps; Prepare → Configure with separate Bootstrap binding                                     |
| BackupDestination / Backups              | Existing S3 endpoint, bucket/prefix and logical credential keys in a tenant group/scope                                                                            | Storage identity and placement immutable; explicit BackupStorage binding; retained archive access                                                                                             | Secret values, catalog, generated native objects; Prepare → Configure                                                     |
| BackupPolicy / Backups                   | Service reference, destination, five-field UTC cron, suspension and retention days                                                                                 | One policy per service; service identity fixed; independent cross-source references resolve to tenant IDs                                                                                     | Catalog, manual operations, native observations and restore results; Configure                                            |
| TelemetryDestination / Telemetry         | External OTLP endpoint, protocol, header names with Secret keys, TLS mode                                                                                          | Group and scope immutable; explicit TelemetryExport binding                                                                                                                                   | Secret values, group default; Prepare → Configure                                                                         |
| TelemetryBinding / Telemetry             | Destination with signals, or opt-out                                                                                                                               | One binding per service; the service is immutable; the destination may be in another group                                                                                                    | Group default, bindings made through the API; Bind after service Prepare and destination Configure                        |
| FunctionApp / Functions                  | Implemented: functionRoute, image, environment, logical secrets, resources, scaling, handlers/triggers, tags, internet access, compute profile, explicit placement | Route/group/scope/target immutable; runtime Secret grants required                                                                                                                            | Protocol/runtime data, invocations, generated trigger IDs and schedule versions; Prepare → Configure                      |
| ResourceConnection / ResourceConnections | Implemented: named source, destination, endpoint                                                                                                                   | Accepted endpoint IDs and target compatibility; identities immutable                                                                                                                          | Runtime network observations, credentials; Bind after source Prepare and destination Configure                            |
| DomainZone / Domains                     | Implemented: technical name, target, DNS label                                                                                                                     | Target and label immutable; current managed target reservation policy                                                                                                                         | Computed DNS name and generated zones; Prepare                                                                            |
| HostnameBinding / Domains                | Implemented: technical name, zone, workload, target, relative name; attachment repair                                                                              | Accepted zone and Public WebService IDs; address/attachment immutable; cross-source references preserve ownership                                                                             | Generated identities and runtime ingress observations; Bind after zone Prepare/workload Configure                         |
| SourceRepository / GitProviders          | Implemented: technical name, connection, repository ID, branch                                                                                                     | Accepted connection ID; location immutable; no mandatory analyzer                                                                                                                             | Display URL/privacy metadata, candidates and credentials; Prepare                                                         |
| SourceBuildConfiguration / SourceBuilds  | Implemented: technical name, repository, WebService, inline Dockerfile                                                                                             | Accepted repository/target IDs immutable; recipe revisions; explicit image authority                                                                                                          | Jobs, application commits, artifacts, logs and credentials; Configure after repository/WebService Prepare                 |

Schemas and phase evidence live with their owners: `DeclarativeResourceGroupProvider`,
`DeclarativeIsolationScopeProvider`, `DeclarativeSecretProvider`, `DeclarativeSecretBindingProvider`,
`DeclarativeWebServiceProvider`, `DeclarativeRedisProvider`, `DeclarativeSeaweedFSProvider`, `PostgresDeclaration.fs` and
`FunctionDeclaration.cs`. Provider API evidence is in the Domains, ResourceConnections,
GitProviders and SourceBuilds endpoints. Build output cannot mutate Git-owned desired image configuration.

## Source API

All routes are under the existing authenticated tenant-context `/api/v1/gitops/sources` root.
Reads require `pole/gitops.read`; every mutation requires `pole/gitops.manage` (Admin and Owner).
Input cannot elevate authority. Repository permissions
are checked through the provider. Optimistic conflicts use typed outcomes mapped to HTTP 409.

| Operation         | Target route / inputs                                                                       | Result                                                          |
| ----------------- | ------------------------------------------------------------------------------------------- | --------------------------------------------------------------- |
| Create            | POST root; idempotency key, connection/repository IDs, branch, directory, sync/prune policy | Source identity and revision; no YAML files                     |
| List / detail     | GET root / `{id}`                                                                           | Configuration, sync progress, blockers, inventory summary       |
| Edit              | PUT `{id}`; expected revision, polling/prune policy; location changes require a preview     | Updated revision or stale/conflicting preview                   |
| Sync / retry      | POST `{id}/sync` / `{id}/retry`; expected revision                                          | Durable requested generation, not synchronous apply success     |
| Pause / resume    | POST `{id}/pause` / `{id}/resume`; expected revision                                        | Revised activity state; pause fences in-flight work             |
| Preview           | POST `{id}/previews`; intended adoption/removal/replacement/relocation/detach               | Server-owned reviewed operation set and preconditions           |
| Confirm           | POST `{id}/previews/{previewId}/confirm`; expected preview revision                         | Confirmation of that exact preview, not client-selected actions |
| Detach / relocate | POST `{id}/previews`, then the same preview confirmation route                              | Inventory-only detach or immutable repository relocation plan   |
| Delete            | DELETE `{id}`; expected revision                                                            | Deleted only after ownership is empty                           |
| Runs / operations | GET `{id}/runs`, `{id}/runs/{runId}`, `{id}/runs/{runId}/operations`                        | Tenant-scoped progress and sanitized results                    |

Preview list/detail use GET `{id}/previews` and `{id}/previews/{previewId}` with bounded
`page`/`pageSize`; detail paginates actions. All confirmed intents share the confirm route. There is
no separate detach execution endpoint. Manual snapshot entrypoints are removed; no public YAML
apply API or compatibility API is exposed.

### Console metadata reads

`GET /{id}/resources` returns bounded source inventory metadata with its completeness revision:
kind/name, concrete ID, reserved or previously-created state, pending removal, stored blocker and
last run. Source inventory summaries include that revision. These reads do not expose stored desired
or applied projections and do not infer current runtime existence/readiness from inventory history.

`GET /{id}/adoption-candidates` performs tenant-scoped kind/name lookup and reports concrete identity,
ownership and sanitized unavailability. Unnamed SecretBinding lookup uses its owner capability with
Secret and consumer filters; declaration name is selected separately. Generated/default identities,
other Git ownership and deleting resources are not selectable. Lookup alone grants no adoption
permission or declaration compatibility; the preview remains authoritative. The engine reads no
foreign collections and branches on capabilities rather than concrete resource kinds.

Preview reads include typed inventory-only/repository input and the saved repository location,
including relocation destination. Summary counts and warnings cover the entire server plan even
when action rows are paginated. Console confirmation waits for every page with matching ID/revision/
total and requires explicit data-loss acknowledgment for the selected revision. A failed refresh or
known source/inventory revision change disables the old confirmation. The server revalidates all
resource/reference/dependency preconditions; the UI cannot certify freshness from cached metadata.

## Preview and confirmation

A stored preview binds tenant/source, source configuration revision, commit, desired hash,
concrete actions/phases, resource identities, ownership, resource version vectors and configuration hashes.
Creation preconditions include absence; appearance of a resource invalidates a create preview.
For source detach/relocation, observations must cover the complete current inventory, including resources
added after preview creation. A new owned resource invalidates the reviewed set.
Confirmation carries only a preview reference/revision. The server rereads the preview and current
state under authorized tenant context. Any changed precondition invalidates it; source/commit changes
cannot reuse an old confirmation. Approval does not waive admission, data protection or ownership.
Protected deletion, empty-set deletion, adoption, immutable replacement and relocation require the
concrete reviewed action. Failed read/preflight never authorizes deletion. The lifecycle API implements these commands.

## Verification and delivery

Required evidence covers current-schema BSON, factories, phases, normalized projections, explicit
constructor inputs and pinned identities. Mongo checks cover all eighteen providers, current catalog
policy, mutation/quota/ownership/receipt/revision/outbox atomicity, fencing, retry, bootstrap recovery,
rollout retention and absence of no-op side effects. Architecture checks enforce Domain ownership,
provider boundaries, records and the three-parameter contract limit. No legacy documents exist.

Verification requires solution build; the affected feature and architecture suites; full
`Pole.Tests.Integration`; frontend `npm test`, `npm run build`, `npm run lint`; GitHub setup and mixed
repository Aspire E2E; and the dedicated PostgreSQL/Function live checks. See the
[E2E boundaries](../../../../docs/aspire-e2e-testing.md#gitops-repository-scenarios). Test definitions
and fixture image publication are not evidence that runtime activation or a full suite passed.
Record actual results at delivery; unavailable infrastructure is a verification blocker. A fresh,
unfiltered publication quality gate and independent review cover the complete accumulated PR diff.

## GitHub repository input

GitOps accesses public and private repositories through the current tenant's GitHub App connection
and external repository ID. It neither links a build SourceRepository nor runs build analysis.
Resolve the branch once and read the resulting full commit SHA. Build analysis also pins every
contents read to its resolved SHA. Connection access is rechecked on each operation; source-author
membership is not execution authority.

Connections require an explicit immutable TechnicalName at installation setup, using the shared
ResourceTechnicalName rule. Names are unique within a tenant. Setup state retains the name across
installation and OAuth callbacks. Reconnecting the same installation/name retains its ID; a different
name is a conflict. Installation ownership and connection/outbox transaction boundaries remain intact.

The adapter reads .yaml and .yml recursively, case-insensitively by extension, from the configured
case-sensitive directory. Empty directory configuration means repository root. Results contain ordinally
sorted repository-relative paths. A complete existing directory without YAML is a successful empty
snapshot; a missing directory or failed read never implies empty desired state.

A complete Git tree at the same commit establishes directory existence and expected manifest paths.
Truncated trees, selected submodules, missing archive files and partial archives are rejected. Selected
symlinks/hardlinks and special entries are rejected; links outside the directory are never followed.
All archive entry paths must be safe, unique and share one root. Sparse metadata is rejected before
logical expansion, including outside the selected directory. Unsupported TAR metadata returns a typed
snapshot rejection. UTF-8 is strict, with BOM allowed.
The bounded temporary archive is read without extracting files and removed on every exit path.

Server archive defaults are 100 MiB compressed, 500 MiB decompressed and 50,000 entries. Manifest
input retains the shared limit of 256 files and 1 MiB of UTF-8 content. Limits reject rather than truncate.
Archive redirects are bounded and allowlisted; credentials never cross origins. The HTTP client's
configured timeout bounds the complete download, including redirects and streamed response bodies;
caller cancellation still propagates. Expected access,
missing repository/ref/path, snapshot rejection and temporary service failures have distinct outcomes.

The adapter is connected to durable execution, webhook and polling.
No public YAML apply API is exposed. Verification includes
GitProviders/GitOps/SourceBuilds unit suites, architecture, full shared integration, frontend gates and
GitHub setup E2E. The publication gate runs after all stages of the single PR.

## Durable repository execution

Repository sources, synchronization generations and durable runs are the active persisted execution
model. Ownership inventory and receipts remain the single transactional authority. Runs exist before Git resolution and retain typed acquisition failures.
An accepted input never changes SHA; Retry targets the last failed/blocked pinned run, while Sync
resolves the current branch. Requested work arriving during a run remains pending for the next pass.

Mongo owns claims, expiry, fencing and recovery. Lease expiry predicates use database time. Provider
mutations write the current fence and atomically retain ownership, receipts, releases and outbox.
Source authors are audit metadata; execution uses server authority and current tenant/connection access.
The source API exposes configuration, synchronization, run/operation reads and reviewed lifecycle.
The console uses those same endpoints; it adds no parallel apply or execution path.
Signed GitHub pushes and polling request generations through a generic GitOps-owned boundary.
Prune defaults to Retain. Managed drift planning and reviewed lifecycle execution share this durable scheduling model.

The active API, defaults, operational flow and webhook configuration are documented in
[Repository GitOps](../README.md#source-api). Source updates accept polling and prune policy; repository location changes through reviewed relocation.
Source/run IDs are canonicalized at the HTTP boundary; views include sanitized latest-run blockers.
Run completion verifies receipts for the complete accepted operation list before advancing the
fully applied marker. Retry and dependency wakeup reserve their immutable input transactionally.
GitOps-owned scheduling contracts keep GitProviders/Secrets event adapters in their owning features.

## Managed configuration reconciliation

Every poll and Sync evaluates provider-owned managed projections, including unchanged commits.
The worker may reuse accepted input from the latest successful run at the same source revision/SHA,
but must recheck repository access and compute fresh phase plans. Retry keeps immutable accepted IDs,
not stale plans. Kubernetes observations, credentials and Secret values are outside configuration drift.

Plans are persisted per run/resource/phase with a revision, preconditions, action, managed hashes,
sorted changed field paths and evaluation time. Receipts alone record execution results. Ownership
and desired/applied projections remain in the single ManagedDeclaration inventory. Allocated IDs
permit first creation; missing previously created identities block without recreation or rebinding.

Create/update/no-op require transactional source/lease, ownership, identity and dependency fences.
No-op may write technical fences and GitOps bookkeeping, but never business revisions, timestamps,
resource events or releases. Preconditions are replanned at most three times immediately, then use
the persisted recovery backoff and five-failure bound. Applied projections require the final phase.

API summaries count operations rather than resources and expose actions and field paths only.
Adoption, replacement and removal require the authority defined by the reviewed lifecycle below.
Prune policy can authorize only its concrete unprotected removal plan; protected and ambiguous cases
require user confirmation.

## Catalog references and workload providers

### Catalog and placement rules

Every workload names one ComputeProfile. No manifest names the cluster, because an installation has only one: vPole fills
it in and pins its ID. A manifest that still has `spec.placement.deploymentTarget` or `spec.deploymentTarget` is refused
on that field with the code `FieldRemoved`, and nothing of the snapshot is applied. A snapshot that an earlier version
stored with the field can no longer be read: its run ends with `StoredSnapshotInvalid`, and the resources stay as they
are. A new commit without the field continues normally and restarts nothing.
`placement.isolationScope` is optional; omission selects the group's default scope. Secret uses
`spec.isolationScope`. Additional scopes have immutable tenant-wide names; the system default
scope remains one per group and `IsolationScope/default` cannot be declared. Accepted scope,
resource and reference IDs remain pinned. Scope supports create/no-op; changing its parent group
blocks. Created resources that disappear are not recreated or replaced by same-name objects.

StorageProfile creation takes an immutable globally unique technical name, while display name stays
mutable. Profile values do not change after creation, so a declaration names a profile without a
revision; a manifest with `revision` is rejected. Profile enablement, tenant access, allowed workload
types, target availability and size are checked when a placement selects a profile, and repeated under
a lock in the transaction that stores the placement. A placement that already uses the profile keeps
its stored values, so disabling the profile does not block other changes of the workload. Discovery
validates storage-class availability for new selections and returns typed failures.

`storage.profile` and the selected class are immutable after workload creation.
Redis additionally fixes `storage.sizeGb`. PostgreSQL uses CloudNativePG and permits supported instance
changes and storage growth, rejects shrink and unsupported compute runtime classes. The administrative
role is `postgres`. Version and the accepted bootstrap Secret/key remain immutable.
Compute changes use each owner's admission, quota and revision workflows.

### Grants, phases and updates

SecretBinding has `secret`, `consumer: { kind, name }`, optional `keyMappings` and `usage`.
`usage: Runtime` is the default for WebService/FunctionApp. `usage: Bootstrap` grants PostgreSQL
credential initialization without creating a Kubernetes projection for that grant. For backup storage, `usage: BackupStorage` grants the destination's declared credential keys. `usage: TelemetryExport` does the same for a TelemetryDestination and is never projected into a cluster. The
consumer capability catalog explicitly permits this grant before deployment; later projections use
its retained authorized placement. An empty `keyMappings` grants expected keys with unchanged names. A reference alone grants no access;
current tenant, group/scope and placement admission still apply. The old `webService` field has no alias.
Removing or remapping a key still required by active/retained consumers is blocked. Move consumers to
new references and complete their rollout before removing the old grant/key mapping.

PostgreSQL requires `bootstrapPassword: { secret, key }` plus a Bootstrap grant and issues the
`postgres` administrator connection to database `postgres`. Application roles belong to the owner.
Secrets validates the grant, scope, key and source version, then atomically creates the encrypted
owner-managed credential. GitOps snapshots, plans, receipts, diagnostics and events never receive
plaintext. Missing values block Configure; supplying them wakes eligible runs without a new commit.
Once bootstrapped, source-value rotation is not a runtime dependency and does not change the database
password. PostgreSQL's existing rotation workflow remains authoritative; crash replay cannot reset it.

Workload providers contribute Prepare and Configure. SecretBinding contributes the intervening Bind
operations for consumers that need grants. Redis has no artificial Bind step. Prepare stores an inert
identity, registration and deferred placement; it starts no workload, HTTP route or timer. Configure
accepts complete configuration atomically, after owner admission and quota checks. Previous working
configuration stays in place until an update is accepted. Configuration applied and runtime ready are
separate facts; Function activation additionally requires its runtime validation/promotion workflow.

FunctionApp stores logical Secret/key references rather than Kubernetes names. Secrets resolves native
names and keys at provisioning. Admission, projection readiness and rollout confirmation preserve old
references until older revisions are retired/failed and runtime observations confirm only the ready
active revision still consumes them. Configuration applied alone does not release retained pins.
A no-op creates no Function revision, trigger ID or schedule version. Pending configuration is compared as desired state; runtime status
changes alone are not drift. Explicit resource limits retain the existing Function API semantics
alongside compute profile placement.

WebService and FunctionApp accept `internetAccess: true`, which lets their pods reach public addresses. It is
`false` by default, and removing the field closes the access again. For a Function App this happens
[after the new revision becomes active](../../../../docs/workload-placement.md).

WebService supports Private/Public exposure, with Private as the default. Public exposure follows
current ingress admission and generated-hostname workflows. `replicas` and `autoscaling` are mutually
exclusive; omitting both means one fixed replica. Autoscaling accepts `minReplicas`, `maxReplicas`,
`metric: { type: cpu|memory, targetAverageUtilization }`; observed replica counts are excluded from drift.
Image, ordinary/logical-secret environment, numeric TCP/UDP ports, probes and tags remain managed.
`probes` is required and may be `{}`. Each of `startup`, `liveness` and `readiness` has exactly one of `http`, `tcp` and
`command`; see [health checks](../../WebServices/README.md#health-checks). Probe `port` is numeric text, not a named port.
`ports: []` declares a private [service without ports](../../WebServices/README.md#services-without-ports). Connection environment references and server credentials
are preserved. Custom hostname/connectivity declarations are specified below.
`metrics: { port, path }` declares where the pods serve Prometheus metrics; `path` defaults to `/metrics`, and removing the
field turns the setting off. It [opens no port](../../WebServices/README.md#metrics-and-opentelemetry).
`command`, `args` and `userId` replace the [entrypoint, arguments and user](../../WebServices/README.md#command-arguments-and-user)
of the image; removing a field gives the decision back to the image.

All operations retain revisioned plans, session-consistent reads, real resource/dependency fences,
bounded replanning, receipts and atomic mutation/quota/ownership/revision/release/outbox writes. Manual
configuration changes and deletion are blocked server-side for Git-owned resources; existing DTO/UI
ownership indicators disable those actions. Supported operational actions and PostgreSQL password
rotation retain their ordinary workflow and restrictions. Prune defaults to Retain; reviewed lifecycle
commands provide explicit authority for adoption, deletion, replacement, rename, relocation and detach.

### Complete authoring examples

The [canonical examples](../examples/README.md) contain a minimal snapshot, all thirteen kinds with
fifteen declarations/nineteen phase operations, and isolated before/after lifecycle snapshots.
They document catalog and GitHub prerequisites, the real SDK Function image, out-of-Git Secret values,
manual Build, drift/no-op, adoption, protected deletion, rename, relocation and offline detach.
Compiler regression tests load these YAML files directly instead of duplicating their schemas here.

The Function HTTP trigger route has no leading slash. Timer handlers use `type: timer`, `cron`,
`concurrencyPolicy` (`Allow`/`Forbid`), `misfirePolicy` (`Skip`/`FireOnce`) and
`retry: { maxAttempts, backoffSeconds }`; trigger identities and schedule versions are generated.
Function resources/scaling/handlers are explicit. Redis tags, Function/WebService environment and tags,
Secret purpose and binding key mappings default to empty collections/text; PostgreSQL instances default
to one. Omission resets managed optional fields to their documented defaults, not to their prior value.

## SeaweedFS object storage

`SeaweedFSService` declares a private S3 instance: `resourceGroup`, `placement` (target, compute profile and
optional isolation scope), `mode` (`SingleNode` or `Replicated`), `storage.sizeGb` with a named
StorageProfile, optional `metadata.postgresCluster` and `tags`. Existing PostgreSQL metadata is valid
only for `Replicated`; omitting it selects a dedicated CNPG cluster. The referenced cluster may belong to
another group or source and must be synchronous HA on the same target. Prepare creates an inert instance,
its deferred placement and administrator credential. Configure activates the placement, claims the
metadata database and applies tags. Only tags are managed configuration; every other field is fixed at
creation. Buckets, their credentials and rotation stay manual operations on a Git-owned instance.
Removing the declaration closes S3 access and starts the configured deletion retention; the data and
name remain until the retention job purges them. See the [SeaweedFS snapshot](../examples/seaweedfs/manifests).

## Telemetry

`TelemetryDestination` declares where tenants send OpenTelemetry data: `resourceGroup`, optional `isolationScope` and
`external`. That holds `endpoint`, `protocol` (`Grpc` or `HttpProtobuf`), optional `headers` as
`{ name, secret, key }` and optional `tls: { mode, certificate: { secret, key } }`. The mode is `SystemTrust` (the
default), `CustomCa` with a certificate, or `Insecure` for an `http` endpoint without headers. The rules are those of
the [Telemetry API](../../Telemetry/README.md#settings-of-an-external-destination).

Every Secret key needs a `SecretBinding` with `usage: TelemetryExport`. Prepare registers the destination, so that the
binding can name it. Configure checks the grant and the values, and only then changes the settings of an existing
destination. `telemetry-secret-access-unavailable` means that the grant is missing;
`telemetry-secret-values-missing` means that a value must be supplied.

To change a header to a new key, add the key to the Secret and supply its value first, and change the grant and the
destination in a later commit. Otherwise the new grant replaces the old one while the destination still names the old
key, and its credentials are denied until the value is supplied.

`TelemetryBinding` declares the choice of one service: `service: { kind, name }` and either `destination` with
`signals: { logs, metrics, traces }`, or `optOut: true`. It works for WebService, FunctionApp, PostgresCluster,
RedisService and SeaweedFSService. The destination may be in another group, and both may belong to other sources.

- A manifest that names another service replaces the binding, and so does a destination that is replaced.
- A service that already has a binding made through the API blocks with `telemetry-binding-exists`. Remove that
  binding first; it has no manifest name, so it cannot be adopted.
- The service's own configuration does not wait for the binding. The effective destination is read at run time, and
  a change publishes an event.
- A binding keeps its manifest name after its source is detached, so it still has to go before its service when that is
  removed through Git. A user can remove it through the API.
- Adopt a destination made through the API together with its grants, each as a `SecretBinding`. A grant that stays
  outside the source blocks a later removal of the destination.
- A destination cannot be removed while a binding outside the reviewed plan or a group default uses it.
- The group default has no kind. It is set through the API.

See the [telemetry snapshot](../examples/telemetry/manifests).

## Connectivity, domains and source delivery

The following schemas complete the thirteen-kind contract and participate in reviewed lifecycle execution. All declarations retain tenant-local technical
identity and accepted reference IDs. Missing previously created resources are blockers, not creates.

| Kind                     | Managed fields                                            | Phase and dependencies                                           | Mutation policy                                 |
| ------------------------ | --------------------------------------------------------- | ---------------------------------------------------------------- | ----------------------------------------------- |
| ResourceConnection       | source `{kind,name}`, destination `{kind,name}`, endpoint | Bind after source Prepare and destination endpoint configuration | Create/no-op; identity changes blocked          |
| DomainZone               | label                                                     | Prepare after target admission                                   | Create/no-op; label immutable                   |
| HostnameBinding          | zone, resource `{kind: WebService,name}`, relativeName    | Bind after Public WebService Configure and zone Prepare          | Create/no-op; repair desired ingress attachment |
| SourceRepository         | connection, repositoryId, branch                          | Prepare after current repository/ref admission                   | Create/no-op; location immutable                |
| SourceBuildConfiguration | repository, webService, recipe `{dockerfile}`             | Configure after repository and WebService Prepare                | Editable Dockerfile; associations immutable     |

ResourceConnection uses the existing provider capabilities: WebService, PostgreSQL, Redis and
FunctionApp sources, with WebService, PostgreSQL, Redis and SeaweedFSService destinations. Networking admission
continues to support cross-group and cross-scope references. WebService may declare logical
connection environment references to Host, Port or a provider-published Configuration key;
connections do not grant credentials. Cyclic phase dependencies fail complete preflight.

DomainZone reserves a child label under a deployment target's managed base domain. It does not
implement external-domain ownership verification. Custom zones and hostname bindings have immutable
technical names distinct from DNS names; generated entities retain explicit system identity.
A hostname binding may attach to any Public WebService in the tenant through a narrow owner
capability without acquiring that workload's ownership. Full authoritative alias sets survive
ordinary WebService updates. Missing desired ingress attachment can be repaired; missing-created
binding cannot. Changing a workload with custom bindings to Private is blocked.

SourceRepository is independent of build analysis and candidate selection. A named build
configuration owns an explicit inline Dockerfile, with the repository root as build context.
Analyzer candidates are optional UI authoring inputs, never reconciliation inputs.

WebService image input is either the existing concrete image or
`{sourceBuildConfiguration: <technical-name>}`. Mixed forms are rejected. The image authority mode
and accepted configuration identity are immutable in this stage. GitOps manages that association;
SourceBuilds owns the delivered immutable digest and credentials, excluded from managed projection.

Initialization orders repository Prepare, WebService Prepare, build configuration Configure, then
WebService Configure. The last step can accept a complete configuration as AwaitingFirstArtifact.
It does not start a workload or HTTP routes and must not substitute a fake bootstrap image.
Bindings and desired hostnames may be accepted while awaiting the artifact. The first successful
manual build promotion activates placement and creates the release atomically.

Build is manual-only and resolves the current application branch once. Each job stores immutable
application SHA, Dockerfile, configuration revision and target association. The application SHA
is distinct from the GitOps manifest SHA. There is no separate exact-input Retry API; recovery of
the same job retains its input. GitOps poll/Sync/webhook and recipe changes never enqueue builds.
Promotion requires the latest eligible build generation and unchanged configuration/image-owner
association, uses a verified digest, and preserves current non-image fields. Placement, artifact
state, release, promotion receipt and outbox commit atomically. Failed or superseded builds keep
the previous running artifact; replay cannot create duplicate releases.

## Reviewed lifecycle

Lifecycle uses the existing source execution slot, lease, fencing and durable recovery. Pause
retains ownership and interrupts future GitOps writes; resume requests a fresh branch synchronization.
Previously committed runtime cleanup continues while paused. If a human-confirmed run was interrupted
before its reviewed effects finished, the next synchronization resolves the current branch but waits
for a fresh preview confirmation before further mutations. It never resumes cancelled approval.
Exact terminal action and configuration receipts allow an already completed plan to pass this barrier
when only finalization was interrupted. Policy-authorized prune history does not create human approval
requirements. Detach retains resources, works without
repository access or a first accepted snapshot, and ends in terminal Detached. Source deletion
requires empty ownership and no pending execution; a tombstone preserves audit and idempotency.

Preview intents cover adoption, removal, explicit replacement/rename, repository relocation and
complete-source detach. Repository-backed previews bind an immutable complete compiled snapshot;
detach uses a typed inventory-only input. The server stores action identities, dependency ordering,
source/configuration and inventory revisions, resource versions, ownership and accepted references.
Only the server preview identity/revision is submitted for confirmation. Changed preconditions
invalidate approval; receipt-proven transitions of that same plan are the only allowed advancement.

Workload lifecycle owners provide explicit managed-configuration version vectors: business versions,
placement desired generation/resource revision and canonical configuration hashes. Runtime apply
observations and technical observation fences do not change that configuration authority. The engine
retains managed projection checks and complete dependency sets without merging ordinary runtime
revision tokens back into destructive or metadata-only lifecycle actions. Normal Apply and adoption
keep their ordinary planning preconditions. Provider mutations still use fresh conditional writes
and transactional fences; actual configuration, reference, ownership or source changes invalidate
the remaining plan. Deleting workloads retain their exact deletion-intent checks.

Prune defaults to Retain. PostgreSQL, Redis and Secret deletion always requires confirmation.
A valid empty desired set and simultaneous create/removal of a kind also require confirmation.
Rename is an explicit old-resource/new-address selection, never inferred. The reviewed replacement
closure may change same-source dependents, but manual or foreign ownership blocks it.
Replacement uses normal delete then create workflows; it may lose data and does not migrate it.
Preview reports provider retention, identity loss and downtime. Owners contribute read-only
consequence codes: Redis stops and keeps its volume for seven days (`DeletedResources:Retention`) or until "Erase now",
then deletes it through StatefulSet `WhenDeleted=Delete`. A replacement and the rest of the plan wait for that, for Redis,
SeaweedFS and PostgreSQL. The preview says so with `ReplacementWaitsForErasure` and `PlanWaitsForErasure`, and `erasure` of the action has
the time. PostgreSQL stops and is kept in the same way, and CNPG deletes its volumes with the erasure. An owner can
also warn about a change of an existing resource: it gets the paths of the changed fields without their values, and
Backups uses them to say what happens to old copies when a policy moves to another destination. A code never names a
resource, because a reader of the plan may not see all of them.
Actual volume data retention also depends on the storage class reclaim policy. Secret removal deletes stored versions; replacement
requires new Secret values and PostgreSQL bootstrap. These warnings describe current owner workflows
and do not change storage policies. Secret values and credentials are never copied into plans or
returned by the API. Existing PostgreSQL adoption never reboots credentials.

Owner workflows join the GitOps transaction and authorize only concrete reviewed actions. A delete
request is not finalization: ownership remains until the owning feature proves cleanup complete.
Cascades cannot remove user resources outside the reviewed set. Generated registered children such
as PostgreSQL credentials resolve to their concrete workload owner through an optional owner
capability; they do not become independent declarations or acquire separate Git inventory. Each
original registration keeps its own version vector and metadata fence, including when several rows
map to one owner. Credential and owner unregister operations record separate, contiguous cleanup
proofs against the owner's exact removal receipt. Missing, foreign or protected ownership blocks
the plan. No generic engine kind switches, public YAML apply endpoint, compatibility reader or
distributed rollback is introduced.

Explicit lifecycle execution is admitted through POST `{id}/previews/{previewId}/confirm`.
After a complete accepted snapshot, Prune policy may authorize only a concrete, unprotected
Apply/Remove plan in the current run. This records policy authority and configuration revision;
it never impersonates a user or resolves a different branch head. Empty desired sets, protected
or missing-created removals, ambiguous create/removal, adoption and replacement wait for a stored
server preview to be confirmed before any configuration mutation. Incomplete plans block the run.
Relocation under Retain records metadata-only Retain receipts and keeps pending ownership;
explicit confirmed removal remains available regardless of the default retention policy.
Run and operation reads expose preview ID, authorization type, action/replacement identities and
pending cleanup/confirmation counts. Lifecycle actions have no invented configuration phase.
Pause/resume and guarded source DELETE remain separate commands. Preview reads are bounded and
sanitized. The console reviews this same server-owned plan and follows its persisted execution.

### Preview request examples

An adoption selects exact existing IDs, without ownership transfer of children:

```json
{
    "intent": "Adoption",
    "expectedRevision": 3,
    "resources": [
        {
            "kind": "ResourceGroup",
            "name": "team",
            "resourceId": "0123456789abcdef01234567"
        }
    ]
}
```

An explicit rename maps one original identity to one desired address. The server allocates replacement
IDs and includes any necessary same-source dependency changes; the client does not author that graph.

```json
{
    "intent": "Replacement",
    "expectedRevision": 3,
    "replacements": [
        {
            "original": {
                "kind": "ResourceGroup",
                "name": "old",
                "resourceId": "0123456789abcdef01234567"
            },
            "desired": { "kind": "ResourceGroup", "name": "new" }
        }
    ]
}
```

`ResourceChanges` discovers adoption/removal/replacement needs from the complete repository snapshot.
Its optional `removal` field is the string `Remove` (the explicit request default) or `Retain`.
`Retain` treats omitted declarations and new declarations as independent actions: keep the old IDs
and ownership marked pending removal, and apply the new declarations without inferring a rename.
It preserves the complete observed resource preconditions and still requires confirmation when
create/removal addresses share a kind. When confirmation is needed, automatic reconciliation under
Retain builds this same Retain/Apply preview; it never gains Prune policy authority. A later poll under Retain keeps those
pending resources.

```json
{ "intent": "ResourceChanges", "expectedRevision": 3, "removal": "Retain" }
```

Explicit `Retain` requires the source prune policy to be Retain. Otherwise the API returns
`409 gitops.retain-policy-required` before reading the repository or storing a preview. Change the
source policy through the normal expected-revision update, then request a fresh preview; the
revision/fence change invalidates earlier approvals. A confirmed explicit `Remove` remains allowed
under Retain and does not change the source policy. Confirmation never accepts a removal override.

`Removal` selects exact resources absent from that snapshot. `Relocation` includes a `destination`
with provider, connectionId, externalRepositoryId, branch and manifestDirectory. `Detach` needs only
intent and expectedRevision and never reads the repository. Preview inputs reject unknown fields.
Confirmation sends `{"expectedRevision":1}` to the preview's confirm URL; it cannot override actions.

A confirmed run stores claim, removal request, cleanup wait, release and configuration receipts.
Cleanup proof records exact owner-fence transitions in the same transaction as finalization. Only
contiguous transitions belonging to this plan may advance its approved observations; an external
version change remains stale. This preserves crash recovery without widening approval.

### Service backup declarations

See the [Backups contract](../../Backups/README.md) and
[backup snapshot](../examples/backups/manifests). The service may be manually managed or owned by a
different GitOps source. Resolving its name does not adopt it. Destination credentials remain tenant
Secrets and require a `BackupStorage` binding. Catalog queries, manual backup/restore commands and
operation status are outside desired state. Restored PostgreSQL resources are manual; explicit
preview/adopt preserves their managed password and recovery bootstrap.
