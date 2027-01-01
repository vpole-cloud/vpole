# PostgreSQL clusters

Postgres owns the desired state and lifecycle of tenant PostgreSQL clusters, which run on CloudNativePG.
It exposes resource-group-scoped CRUD, administrator credential and rotation endpoints.
`GET /api/v1/postgres/supported-versions` returns the supported version range.

`Postgres.Tests`
owns infrastructure-free domain, credential, quota, HTTP-mapping, manifest, registration, and fake
Kubernetes observation checks. `Postgres.Tests.Integration` owns Mongo and HTTP/outbox checks.
`Postgres.Tests.Kubernetes` runs live CloudNativePG and observation checks against
the reusable lab described in `docs/testing.md`.

Pole provisions each logical PostgreSQL cluster through CloudNativePG.

## Resource-group read scope

PostgreSQL follows the [resource-group read scope](../../../docs/multitenancy.md#resource-group-read-scope)
of the WebServices reference slice. A cluster's group never changes; the persistence guards reject a
replacement that moves it.

- `GET /` declares `ITenantReadScopedOperation`. `PostgresClusterListQuery` takes `ReadScopeFor(request)`,
  and items and `TotalCount` use one `ForReadScope` filter ordered by the tenant-unique name. The list has
  no group filter.
- `GET /managed-database-candidates` also declares `ITenantReadScopedOperation` and offers only clusters in
  the scope. `GET /supported-versions` returns settings and declares the read scope too; any group with
  `pole/postgres.read` suffices.
- The read by ID and the credential endpoints declare `ITenantResourceOperation<PostgresCluster>`; updates and deletion name
  the cluster and declare `ITenantResourceByNameOperation<PostgresCluster>`.
  `PostgresClusterGroupLocator` answers 404 `postgres.not-found` outside the scope; a role without the
  permission in the cluster's group gets the standard 403. Creation names its group and declares
  `ITenantResourceGroupByNameTarget`.
- `AddPostgresAuthorization` registers the permission set and the locator, also under the resource type
  `pole/postgresql` so other features can target a cluster by type, by its ID or by its name. Reconciliation, backups, GitOps
  and search paths stay tenant-scoped. The `postgres` realtime topic is group-scoped: subscribers
  need the read permission in the cluster's group, and hints carry the cluster's group.

The pages use `UX_Postgres_Tenant_Name`. No group index was added: measured with 20 tenants of 1,000
clusters in 20 groups, an all-groups page reads 40 keys and 20 documents and its count is a covered count
scan. A selected scope reads the tenant's 1,000 index entries and documents for its count. Members of
selected resource groups use such a scope; a `TenantId`/`ResourceGroupId`/`Name` index
would reduce that count to the selected groups' keys. `PostgresReadScopeContractTests` applies the shared
API contract.

## Commands

`Postgres.Application/Commands` holds the mutations that GitOps and users share. Each command names a cluster by tenant
and name, checks it, and writes the cluster, its placement, quota usage, audit record and events in one transaction.

| Command             | What it does                                                                                        |
| ------------------- | --------------------------------------------------------------------------------------------------- |
| `CreatePostgres`    | Creates a cluster that is ready to run, with the first password that a user gives.                  |
| `PreparePostgres`   | Creates a prepared cluster and its placement. Nothing runs, but other resources may refer to it.    |
| `ConfigurePostgres` | Changes the instances, storage, replication mode or compute profile, and starts a prepared cluster. |
| `DeletePostgres`    | Stops a cluster and keeps its volumes until the deadline. Its connections are suspended.            |
| `RestorePostgres`   | Makes a deleted cluster active again, with the same volumes, password and address.                  |
| `ErasePostgres`     | Ends the time to restore, so that the retention job removes the cluster and its data.               |

GitOps sends `PreparePostgres`, `ConfigurePostgres` and `DeletePostgres`. A user sends all but `PreparePostgres`:
`POST /postgres`, `PUT` and `DELETE /postgres/{name}`, and `POST /postgres/{name}/restore` and `/erase`. The rules that are easy to break:

- **The first password.** A user gives it with the request, so their cluster is created in one step and stays `Direct`. It
  travels in `PostgresPassword`, which prints as redacted and cannot be serialized, and an automation actor is refused. A
  repository holds no password, so a declared cluster waits for a Secret. `PostgresCreationTests` lists everything else
  that this makes different.
- **Names and accepted IDs.** A user's IDs come only from the authorization of the names in the command. Git has no role
  in a group, so its commands carry the IDs that its plan accepted, and a reused name cannot replace them. An automation
  actor without accepted IDs is refused.
- **The bootstrap Secret** needs only read access in `PreparePostgres`. The password can be used only after a
  `SecretBinding` to this cluster exists, and creating that needs more.
- **What refuses a stale change.** The platform moves the revision of a placement by itself, so a command reads the
  placement again inside its transaction and does not refuse a user for that. A moved `PlanningFence` of the cluster does
  refuse a user: a plan or a managed database started to rely on it. A Git run moves the fence itself before it sends its
  command, so for Git only the revision counts.
- **Equal values** of a user write nothing, but still ask whether Git owns the cluster. A Git run sends the command only
  when its plan found a difference, which can also be in the placement, so it always writes.
- **Records.** A user who starts a prepared cluster gets an audit record, also with the same values. Git starts every
  cluster that it prepared, so its record of the creation is enough.
- **Deletion.** `DeletePostgres` only stops the cluster; see [deletion, restore and erasure](#deletion-restore-and-erasure).
  A user confirms the connections that the deletion closes; Git reviewed them in its plan. A repeated deletion succeeds
  and changes nothing. A prepared cluster has no data, so the next run of the retention job removes it.

`PostgresCommandBoundaryTests` and `ResourceCommandFSharpBoundaryTests` reject a declaration or an endpoint that changes a
cluster without a command. Reading and rotating the administrator password are operations on the credential, so their
endpoints are the only exceptions. A restore creates its cluster with `RestoredPostgresCreator`, because the backup
operation checks the user and records the restore. They are separate from `ResourceCommandBoundaryTests`, which reads only C#.

### Creation over HTTP

`POST /postgres` takes the fields of a `PostgresCluster` declaration and a `password` in place of `bootstrapPassword`. The
group, isolation scope and profiles are names. Without `placement` the cluster gets the default scope of its group and the
default compute profile. A name that is malformed or unknown, or a profile that is disabled or closed to the tenant, gets
422 `postgres.reference-unavailable` with `field` and `name`, one at a time: a later name is not looked at before. A group
that the user may not see gets the same 404 as one that does not exist. A field that the request does not know gets 400.

### Changes and deletion over HTTP

`PUT /postgres/{name}` takes `instances`, `replicationMode`, `placement.computeProfile` and `storage.sizeGb`; what is left
out stays as it is, and a field that it does not know gets 400. A compute profile that is malformed, unknown, disabled or closed to the tenant gets 422
`postgres.reference-unavailable` with `field` and `name`. A smaller `storage.sizeGb` gets 422
`postgres.storage-shrink-unsupported`, because CloudNativePG cannot shrink a volume.

`GET /postgres/{id}` returns the ID and revision as `ETag`. `PUT` and `DELETE` accept it in `If-Match` and answer 412
`postgres.revision-changed` when the cluster has another revision by then, or was replaced by another one with its name.
Without the header they apply to the current revision; the console always sends it. When something else that the command
relies on changed at the same moment, the answer is 409 `postgres.concurrent-change`. See
[revision conditions](../../../docs/engineering-guidelines.md#revision-conditions).

`DELETE` also closes the connections of the cluster, so a user confirms them first. `GET /postgres/{name}/deletion` lists
them and returns a `confirmation`; `DELETE` takes it as `confirmedConnections` and answers 409
`postgres.connections-not-confirmed` when the connections are not exactly those by then. A cluster without connections
needs no confirmation. See [deletion confirmation](../ResourceConnections/README.md#deletion-confirmation).

Repeating a deletion answers 202 again. With the `If-Match` of the first request it answers 412, because the accepted
deletion is a new revision.

### Deletion, restore and erasure

A deleted cluster stops and keeps its volumes, name and storage quota for `DeletedResources:Retention`, seven days by
default. CPU, memory, instance and cluster count are free again at once.

- **Restore** works until the deadline, also while the cluster still stops. It needs the released quota again: when that
  is used up, the restore is refused and the cluster stays restorable. Its connections open again in the same transaction;
  the answer names those that [cannot come back](../ResourceConnections/README.md).
- **Erase now** ends that time early, and nobody can undo it. The answer comes at once, and `PostgresRetentionJob` starts
  the removal within about a minute, as it does at the deadline. It also works while the stop is not confirmed.
- Once the lifecycle is `Purging`, neither is possible. Storage and name are free after Kubernetes has confirmed the
  removal.

The stop is the hibernation of CloudNativePG: `StopAsync` of `PostgresClusterKubernetesResourceManager` writes
`cnpg.io/hibernation=on` to the existing `Cluster` and removes nothing. The operator then deletes the pods and keeps the
volumes. It stops only a healthy cluster: an unhealthy one keeps its pods until it is healthy, or until its erasure. So an
applied stop does not mean that the pods are gone. The read by ID reports how many instances are still ready.

A deletion refuses new sessions as soon as the rules of its connections are removed. A session that was open before can
go on for about three minutes after an ordinary stop: PostgreSQL waits that long for it (`smartShutdownTimeout` of the
operator) and then ends it. What it writes until then is kept.

A cluster that waits to be healthy would keep such a session for as long as it waits. `PostgresStopFenceJob` therefore
gives it one short [fence](https://cloudnative-pg.io/documentation/current/fencing/), which ends PostgreSQL in every
instance and keeps the pods. It runs each minute and finds everything on the `Cluster`, so a failed pass or a restart of
Pole only delays the next step:

| Annotation                                | Meaning                                                                       |
| ----------------------------------------- | ----------------------------------------------------------------------------- |
| `cnpg.io/fencedInstances`                 | The fence, always for all instances                                           |
| `lifecycle.vpole.cloud/fenced-at`         | The fence is the one of Pole and stands since then; removed when it is lifted |
| `lifecycle.vpole.cloud/fenced-generation` | This generation of the stop had its fence, so it gets no other                |

- The fence is set only when the operator reports `WaitingForHealthy` and the network policies in Kubernetes let nobody
  but the instances and the operator reach port 5432. A rule or selector that Pole cannot evaluate counts as open.
- It is lifted after 60 seconds, so in practice within about two minutes, or later when the target is disabled or does not
  answer meanwhile. A cluster that became healthy during the fence then stops.
- A restore removes the fence of Pole in the write that starts the cluster. A fence of somebody else is never changed, and
  Pole then sets none.
- An instance whose instance manager does not answer does not see the fence, so its open sessions can go on until the
  cluster stops or is erased.

An administrator can hibernate a cluster too. Pole therefore stores the generation of its stop in
`lifecycle.vpole.cloud/stopped-generation`, and only an apply of a cluster with this annotation writes `off`. A cluster that
was hibernated already when it was deleted also gets `lifecycle.vpole.cloud/hibernated-before-stop`: its restore leaves it
hibernated, and the administrator starts it.

The same generation decides between a stop and an apply that arrive in the wrong order, because an expired lease does not
stop its worker:

- An apply does not start a cluster that a newer generation stopped, and a stop does not end one that a newer generation
  started.
- After every apply the adapter reads the lifecycle again. It stops a cluster that was deleted meanwhile, and removes what
  it wrote for one that was erased.

The stop has the same preconditions as every apply: while the target is unreachable or disabled, a deleted cluster can
still run. The regular verification repeats the stop.

GitOps removes a cluster in the same way, so its run waits until the erasure. A replacement creates the new cluster only
after that. Its preview says so and names "Erase now" as the way to go on.

A cluster with a [managed database](#replication-and-shared-metadata-hosting) of another resource cannot be deleted. The
answer 409 `postgres.managed-database-dependency` names in `resources` those that the caller may read, and counts the others in
`hiddenResourceCount`. A deleted SeaweedFS needs its database for a restore, so it has to be erased first.

## Backup and recovery

The [Backups feature](../Backups/README.md) owns tenant policies, S3 destinations and operation history.
The PostgreSQL provider configures a Barman Cloud `ObjectStore`, the WAL archiver plugin on the
source CNPG `Cluster`, and a `ScheduledBackup`. Its six-field cron starts with zero seconds.
CloudNativePG 1.30 schedules backups in the operator's local time zone. Run the operator in UTC
(the stock image default) to execute Pole's UTC schedules. Suspending the schedule keeps WAL archiving,
retention and manual copies available. Each manual operation uses its ID in the CNPG `Backup` name, so another worker can resume
observing the same object. Kubernetes resource versions and policy revision annotations fence delayed
writes. Superseded schedules remain suspended until Kubernetes garbage-collects them with the source.

The control plane reads each catalog directly from the tenant's S3 endpoint. The list contains completed
Barman backup IDs and their completion times. Failed requests and unreadable catalog entries produce
an error. The endpoint must be reachable from the control plane as well as from the workload cluster. The control plane
connects only to public addresses and to those in the CIDR destination
[`backup-storage`](../../../docs/deployment-targets.md#backup-storage).
A read accepts at most 2 MiB in one answer, 100 pages and 10,000 copies, and it ends after 30 seconds. A larger list is
unreadable. One tenant reads two catalogs at a time in one server process. Up to 20 more reads wait for at most 10
seconds; the others get a timeout at once.

Recovery creates a new manually managed PostgreSQL resource in the original RuntimeCell. Its persisted
bootstrap selects either the exact backup ID and immediate consistency target, or the requested UTC
timestamp. CNPG replays the available WAL and reports a failed recovery if it cannot reach that target.
The new cluster receives its own administrator password. Its bootstrap keeps using the source archive
as a recovery input. A separate backup policy can enable WAL archiving for the new cluster.

A deleted source keeps its backup policy until the erasure. Its scheduled copies pause, and WAL archiving is reported as
`Unknown`, because no pod runs that could archive. The operator ends a copy that was running with a failure; finished copies
stay. The policy can be deleted without a restore. After a restore the schedule resumes when all instances are ready and
WAL archiving works.

## Workload model

`PostgresCluster` stores the logical database configuration, version, topology, storage choice,
and lifecycle state. Its owning group is `ResourceGroupId` (`resourceGroupId` in the API and events);
the record implements `IResourceGroupOwned` explicitly, and the group never changes after creation. Credentials are managed by the [Secrets feature](../Secrets/README.md). Kubernetes placement and its resolved infrastructure configuration are
stored in `ResourceDeployment`.

`PostgresName` in the Domain is the one name rule of a new cluster: a technical name of at most 30 characters.
Creation through REST, declarations and restores use it.

Provisioning is separate from deletion lifecycle. Manual creation explicitly initializes `Direct` provisioning.
The declarative construction path initializes `Prepared` with a pinned bootstrap Secret/key and managed credential ID. Prepared clusters cannot produce workload manifests, apply ingress or Secrets,
or establish Kubernetes observation sessions. Their placement is deferred and pins the selected catalog revisions.

`PostgresBootstrapInitializer` runs inside the owner mutation transaction. Secrets verifies the bootstrap grant
and copies the initial password into the encrypted owner credential. Only then does the initializer return a
`Configured` replacement for the caller to persist and activate in that same transaction. An initialized credential
is never recopied after password rotation; a missing configured credential blocks instead of restarting bootstrap.
Every logical mutation also checks `PlanningFence`, preserving conflicts with concurrent planning guards.

CloudNativePG manages replica counts and volume growth.

Create resolves the default or requested `ComputeProfile` for the active tenant and target. The
deployment stores the resulting CPU, memory, extended-resource, and scheduling snapshot. Update
without a compute profile, or with the one already in use, preserves that snapshot; another one selects that
profile, which must be available. Growth of a volume is checked against the current size limits of its
storage profile; other updates repeat no storage profile checks. Delete and password rotation fence their mutations against the current snapshot.

A [change over HTTP](#changes-and-deletion-over-http) preserves every value that it leaves out. The browser submits only
changed fields and requires explicit review before reapplying a draft to a newer revision.

Quota admission measures the resolved per-instance CPU and memory requests and the disk size across the
requested instance count, because every instance has its own disk. See [storage](../../../docs/quotas.md#storage).
CloudNativePG supports resources, node selection, affinity, and tolerations.
Its Cluster API rejects profiles that require a runtime class.

The RuntimeCell baseline denies ingress before a PostgreSQL workload starts. Each deployment
gets a replication policy limited to pods with the same tenant, resource, and deployment IDs on
TCP 5432. CloudNativePG mode also requires an explicit target `PostgresOperator` network source
and grants that source TCP 5432 and 8000. Missing operator identity or a failed policy write
blocks reconciliation with a retryable status; Pole does not open an entire platform namespace.

CloudNativePG serves Prometheus metrics of every instance on TCP 9187 at `/metrics` without any configuration by Pole.
Only the [telemetry collector](../../../docs/deployment-targets.md#telemetry-collector) can reach this port.

## Replication and shared metadata hosting

Replication defaults to `Asynchronous`. Three asynchronous replicas do not qualify as a SeaweedFS
metadata host. Select `SynchronousHa` explicitly, with at least three instances, to require placement
on separate Kubernetes hosts and one synchronous standby. Writes wait for that standby; a host or
network outage can therefore pause writes instead of accepting an unsafe asynchronous fallback.
The selected compute profile must leave enough eligible hosts for every instance. Each instance
consumes the configured CPU, memory, and persistent storage, so enabling this mode increases capacity
and storage costs. Repository declarations use `spec.replicationMode: SynchronousHa` and the same
minimum instance count.

A replicated SeaweedFS resource may select an existing, healthy `SynchronousHa` PostgreSQL resource
in its tenant. Resources may belong to different groups or isolation scopes.
The candidate list is a preview: admission and runtime verification recheck the owner, current
placement, three distinct ready hosts, the primary's quorum, and an actual bounded SQL connection.
A pending quorum, credential projection, or SQL probe keeps SeaweedFS pending.

PostgreSQL owns a separate database and login role for each consumer's stable identity. Generated
names use the durable claim ID. The login owns only its database, has no superuser, role creation,
database creation, replication, inherited membership, or RLS bypass privileges, and receives a
separate encrypted owner-only credential. The database uses UTF-8 with C collation. Before use, a
bounded provider Job revokes PUBLIC CONNECT, CREATE and TEMPORARY privileges on that owned database
and verifies the catalog, login, and temporary-table write. It does not alter unrelated databases or
cluster-wide policies. Access to other databases still follows those databases' own PostgreSQL ACLs.

The Job follows the PostgreSQL compute profile, uses a Secret reference, and has a temporary network
grant, bounded resources, and a 60-second deadline. It is an admission/recovery check rather than a
steady workload. The lasting network grant permits TCP 5432 only from that consumer's exact filer
pods and namespace to the selected PostgreSQL deployment.

An active or purging claim prevents deleting its PostgreSQL host, disabling synchronous HA, or
reducing the host below three instances. Manual and repository-managed updates share these guards.
A GitOps plan that removes or replaces the host is refused and names the consumer, also when the same plan
removes the consumer. Remove the consumer first, and the host after the final purge of the consumer. Plans that
keep the host are not affected, and the removal of the host checks the claims again by itself.
When the host stays in the same source, the run that removes the consumer can end as `Blocked` with
`GitLifecycleApprovalStale` after the final purge, although the consumer is gone. Synchronize the source again to
complete it ([#437](https://github.com/vpole-cloud/vpole/issues/437)).
A plan that removes or replaces a cluster is also refused while another consumer uses the credential of the cluster;
see the [Secrets lifecycle](../Secrets/README.md#mutation-and-lifecycle-flows).
SeaweedFS soft deletion retains the claim, role, database and credential so restore can reuse them.
Final purge removes only that consumer's owned database, then its role and credential; it preserves
the host, sibling consumers, and unrelated user data. Purge waits for native deletion to finish.
A durable tombstone and a recurring recovery job retry interrupted provisioning and cleanup,
including delayed native writes after a purge. Credential loss or unavailable encryption blocks
provisioning rather than generating a replacement identity. Retrying a pending consumer converges
on the existing claim; changing its selected host requires a new consumer identity.

## Repository GitOps

`PostgresCluster` declarations use `spec.resourceGroup`,
`placement.computeProfile: <name>`, optional `placement.isolationScope`, and
`storage: {sizeGb, profile: <name>}`. Version is an integer. `instances` defaults to one.
`bootstrapPassword: {secret, key}` supplies the initial password for the SQL superuser `postgres`.
A `SecretBinding` for the `PostgresCluster` consumer
must explicitly declare `usage: Bootstrap`; it grants initialization without creating a runtime
projection of the source Secret.

The provider follows Prepare → Bind → Configure. Prepare creates an inert root and deferred
placement; Configure accepts the latest desired capacity and encrypted credential together in one
revision. Group, scope, target, version, bootstrap reference and storage profile
are immutable. Instance count, storage growth and switching the compute profile follow the ordinary update workflows.

Polling and Sync compare the actual managed placement and capacity with the accepted snapshot,
including at unchanged commits. A verified no-op keeps business revisions, credentials and events
unchanged. Every operation fences the root, registration, placement, scope and current catalog policy.
Configured planning fences only the owner credential metadata: later source value changes cannot
recopy an initial password. Missing created roots or initialized credentials block the run.

The ordinary update and delete paths reject Git-owned configuration inside their transactions.
Detail/list DTOs expose GitOps metadata; the browser keeps configuration read-only while preserving
credential operations.

## Persistence and reconciliation

Mongo persistence and outbox events remain feature-owned. Kubernetes reconciliation routes every
operation through the deployment's persisted target, namespace, storage, and compute snapshot.
PostgreSQL has no separate credential collection or Kubernetes Secret writer. The Secrets feature
owns encrypted immutable versions, explicit bindings, per-deployment runtime projections and their
cleanup. PostgreSQL calls its provider-owned contracts and retains only transient credential values
for the authorized connection-string operation.

## Credential lifecycle

Creation prepares one encrypted managed Secret with `username` and `password` keys and the explicit
basic-auth projection type. Combined credential values are limited to 64 KiB of UTF-8 data;
rotation includes the retained username when validating this limit. Within the existing quota transaction PostgreSQL stages its logical
resource, registration and ResourceDeployment, then asks Secrets to create the owner binding against
that staged placement. The namespace or workload need not be ready. A failure aborts the resource,
Secret, deployment, quota changes and outbox records together.

Reconciliation requests the managed projection for the exact tenant, owner and ResourceDeployment.
Secrets applies its generated native Secret to the persisted target and RuntimeCell namespace.
Only after that projection is ready does PostgreSQL apply the workload using the returned reference;
CloudNativePG reads the projected Secret through `spec.superuserSecret` with `spec.enableSuperuserAccess: true`.
Clients receive a single connection string for the `postgres` superuser and the `postgres` database.
The owner creates application roles and databases. A missing projection
returns a retryable deployment failure. Each projection has its own desired/applied version and
failure status in Secrets; a Kubernetes Secret remains a runtime copy, not the authoritative value.

The password endpoint reads the managed version and prepares a replacement preserving the username.
Rotation and the ResourceDeployment apply request commit in one Mongo transaction with an expected
Secret version. CloudNativePG reconciles the projected superuser password on the cluster.
Generic Secret mutation cannot bypass the owning PostgreSQL rotation policy.

The erasure of the owner releases its managed Secret in the same transaction as resource finalization. A deleted cluster
keeps it for a restore.
If no other consumer remains, Secrets removes the encrypted value and metadata. A Secret still bound
to another consumer remains as an ordinary tenant Secret, with its other projections intact.
Connection-string reads require `pole/postgres.credentials.read` and password rotation requires
`pole/postgres.credentials.rotate`; both belong to Admin and Owner. They resolve credentials through
the owning PostgreSQL identity; callers never supply a native Kubernetes Secret name.

Creation, updates, password changes, deletions, restores and erasure requests append one `pole/postgresql` audit
record in their mutation transaction; GitOps runs are recorded with their source and run. A finished erasure appends one
as `pole/postgresql-retention`. Each disclosed
connection string appends an `Administrators` record that commits before the response, which
carries `Cache-Control: no-store`; if the record cannot be written, the credential is not returned.
Passwords and connection strings never reach a record. See the [Audit README](../Audit/README.md).

Native Kubernetes Secret values are readable by authorized Kubernetes clients and consuming pods.
Encryption of target etcd storage is the cluster operator's responsibility.

Related documentation:

- [Compute profiles](../ComputeProfiles/README.md)
- [Workload placement](../../../docs/workload-placement.md)
- [Tenant quotas](../../../docs/quotas.md)
