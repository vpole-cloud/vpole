# Redis services

The Redis feature owns the desired state and lifecycle of tenant-scoped Redis services. It
coordinates quota admission, resource placement, durable events, and Kubernetes reconciliation,
while MongoDB remains the source of truth for the resource document.

The browser module provides catalog/search, creation, overview and configuration workspaces.
Read DTOs include the persisted revision and `Prepared`/`Active`/`Deleting`/`Purging` lifecycle, with nullable deployment
metadata. Provider descriptor registration is additive so Redis remains available when other
resource adapters are already registered. Browser provisioning does not imply application readiness.
Native storage resizing is unavailable in the browser. StatefulSet claim retention deletes its owned
PVC when the service is erased, and keeps it while a deleted service has no replicas.
API updates return `redis-services.storage-resize-unsupported` before mutating desired state when
capacity changes, avoiding an accepted request which cannot be applied to an immutable claim template.

CPU, memory, extended resources, and Kubernetes scheduling are resolved from a
[`ComputeProfile`](../ComputeProfiles/README.md) and stored in the resource's immutable
`ResourceDeployment` snapshot. Create uses the default profile when no name is supplied. Update
without an ID, or with the ID already in use, preserves that snapshot; another ID selects that
profile, which must be available. Quota
admission uses resolved requests and the volume size, and StatefulSet manifests are rendered from the persisted
deployment snapshot.

The pod starts Redis after [its network policy is in effect](../../../docs/deployment-targets.md#the-start-of-a-pod),
unless the cluster needs no wait. A StatefulSet does not replace a pod that never became ready, so
`RedisKubernetesResourceManager` deletes a pod that an outdated wait holds.

The pod restarts only when its template changes, for example with another compute profile. Redis writes a snapshot before
it ends, but [some cases lose changes][redis-restart].
The generation and the placement of a release stand on the StatefulSet itself (`RedisInKubernetes.BuildReleaseAnnotations`), so a release that
leaves the pod alone does not interrupt the single replica. `KubernetesWorkloadObservation` reports a rollout as current
when the StatefulSet carries the wanted generation and its pod has the current controller revision.

[redis-restart]: ../../../docs/deployment-targets.md#upgrade-to-a-version-whose-redis-waits-for-its-network-policy

The pod also runs `redis_exporter` (`RedisMetricsExporter`), which serves the metrics of Redis on port 9121 at `/metrics`.
Only the [telemetry collector](../../../docs/deployment-targets.md#telemetry-collector) can reach this port. The exporter has fixed requests of 10m CPU and 32 MiB, which the quota counts on top of
the compute profile; the profile applies to the Redis container alone.

Kubernetes treats the pod as ready only while both containers run. An exporter that keeps crashing therefore takes the
only pod out of the headless Service, and clients can no longer resolve Redis. The exporter has no readiness probe, so
one that runs but answers slowly does not cause this.

The limits of the exporter are higher than its requests. A Redis whose compute profile has equal requests and limits
therefore runs as `Burstable` and not as `Guaranteed`, so Kubernetes stops it earlier when a node runs out of memory.

## Shared commands

`RedisServices.Application/Commands` holds what a user and a repository can both ask for. The commands name the service,
its group and its references, as YAML does. This folder is the reference layout for the other features.

| Command          | Sent by                                                 | Result                                                                |
| ---------------- | ------------------------------------------------------- | --------------------------------------------------------------------- |
| `CreateRedis`    | `POST /redis-services`                                  | An active service. It takes both steps below in one transaction.      |
| `PrepareRedis`   | GitOps, `Prepare` phase                                 | The service, its registration and an inactive placement               |
| `ConfigureRedis` | `PUT /redis-services/{name}`, GitOps, `Configure` phase | Tags and compute profile applied, placement active                    |
| `DeleteRedis`    | `DELETE /redis-services/{name}`, GitOps removal         | The service stops and keeps its volume; its connections are suspended |
| `RestoreRedis`   | `POST /redis-services/{name}/restore`                   | An active service again, with the same volume and address             |
| `EraseRedis`     | `POST /redis-services/{name}/erase`                     | The time to restore is over; the retention job removes it             |

- `RedisReferenceResolver` turns names into resources for a user, through the contracts of the features that own them. For
  GitOps it loads the IDs that the plan accepted, so a name that moved to another resource does not redirect an accepted
  declaration.
- `RedisProvisioning` owns the two steps. Creation by either route therefore ends in the same state: revision 2, one
  `created` and one `updated` event, and one audit record.
- `RedisCommandTransaction` reserves the quota, then enters the actor, writes, applies the usage and completes the actor in
  one transaction. A refusal at any point aborts all of it.
- `RedisCommandError` lists every refusal. `RedisHttpMappings` translates it to a problem, `RedisDeclarationExecution` to
  the diagnostic of a run.

`RedisCommandParityTests` compares the stored state, events and audit records of both routes, and their refusals.
`ResourceCommandBoundaryTests` rejects an endpoint or a declaration that changes a service without a command.

`POST` returns 404 for a group that is missing or hidden from the caller, and 422
`redis-services.reference-unavailable` with `field` and `name` for any other name that is malformed, unknown, disabled or
closed to the tenant. Names can be guessed, so these cases share one answer.

`PUT` takes `tags`, an optional `placement.computeProfile` and an optional `storage`; what is left out stays as it is.
Storage is fixed after creation, so any other size or profile gets 422. GitOps plans a replacement for that change instead.
Saving the values that an active service already has changes nothing: no revision, event or audit record. So a repeated
`PUT` does not restart a failed deployment that Pole no longer retries: change a value, or retry the deployment. A user
can also start a service that GitOps prepared but never configured, and that is recorded even with the same values. A
GitOps run sends the command only for a difference that its plan found, so it always writes.

`GET /redis-services/{id}` returns the ID and revision as `ETag`. `PUT` accepts it in `If-Match` and answers 412
`redis-services.revision-changed` when the service has another revision by then, or was replaced by another one with its
name. Without the header the change applies to the current revision. `DELETE` accepts the header too, and the console
always sends it. When only the reconciler moved the placement in the meantime, a `PUT` makes up to three attempts, and
every attempt checks the header again; a GitOps run plans again instead. See [revision conditions](../../../docs/engineering-guidelines.md#revision-conditions).

`DELETE` also closes the service's connections, so a user confirms them first. `GET /redis-services/{name}/deletion`
lists them and returns a `confirmation`; `DELETE` takes it as `confirmedConnections` and answers 409
`redis-services.connections-not-confirmed` when the connections are not exactly those by then. A service without
connections needs no confirmation. GitOps sends the connections that the approved plan listed instead. See
[deletion confirmation](../ResourceConnections/README.md#deletion-confirmation).

Repeating a deletion changes nothing and answers 202 again. A service that GitOps prepared but never configured can be
deleted as well; it has no data, so the next run of the retention job removes it.

### Deletion, restore and erasure

A deleted service stops and keeps its volume, name and storage quota for `DeletedResources:Retention`, seven days by
default. CPU, memory, instance and service count are free again at once. Redis writes a snapshot before its pod ends,
with the [exceptions of every restart][redis-restart].

- **Restore** works until the deadline, also while Redis still stops. It starts the service with the same volume and
  address. It needs the released quota again: when that is used up, the restore is refused and the service stays
  restorable. Its connections open again in the same transaction; the answer names those that
  [cannot come back](../ResourceConnections/README.md).
- **Erase now** ends that time early, and nobody can undo it. The answer comes at once, and `RedisRetentionJob` starts
  the removal within about a minute, as it does at the deadline. It also works while the stop is not confirmed.
- Once the lifecycle is `Purging`, neither is possible. Storage and name are free after Kubernetes has confirmed the
  removal.

The stop is a new generation of the same placement (`RedisKubernetesResourceManager.StopAsync`), not its removal, so the
regular verification repeats it. It has the same preconditions as every apply: while the cluster is unreachable or
disabled, does not enforce network policies yet, or has no ingress baseline, a deleted Redis can still run. The deployment
is not `Applied` until the stop is confirmed.

An apply from before the deletion can arrive late, because an expired lease does not stop its worker. Two checks keep it
from starting a deleted Redis:

- An apply does not touch a StatefulSet without replicas that carries a newer generation.
- After every apply the adapter reads the lifecycle again. It stops a Redis that was deleted meanwhile, and removes what
  it wrote for one that was erased. If the server process ends between that write and the check, the regular verification
  repeats the stop. After a finished erasure nothing repeats it, and the objects of this one apply can stay in the cluster.

GitOps removes a service in the same way, so its run waits until the erasure. A replacement creates the new service only
after that. Its preview says that there is no Redis until then, and names "Erase now" as the way to go on.

## Repository declarations

`RedisService` accepts `spec.resourceGroup`, optional `placement.isolationScope`, `placement.computeProfile: <name>`,
`storage: { sizeGb, profile: <name> }`, and tags. Catalog references resolve by
technical name once; accepted IDs remain pinned. The provider contributes Prepare and Configure
phases. Prepare allocates an inert logical resource and deferred placement; Configure activates
that placement. No Bind operation is required for Redis.

Group, scope, storage profile/class and size are immutable after creation.
The planner compares actual placement compute and sorted tags to the accepted desired configuration.
The same commit repairs managed drift, while a verified no-op changes no business revision or event.
A missing previously created resource is blocked. A newly selected profile,
scope admission, placement and root versions take transactional write fences before mutation or no-op.
Root, quota, registration, placement, ownership, receipt and outbox changes commit together.

`RedisName` in the Domain is the only name rule: a technical name of at most 30 characters that begins with
a letter and ends with a letter or digit. REST, declarations and the Mongo schema accept the same names;
`RedisNameRuleTests` checks them against one table. `RedisStorageSize` and `RedisTag` next to it do the same for the
storage size and for tags, which must not be blank; `RedisInputRuleTests` checks both entries.

Reads require `pole/redis.read` (Viewer). Create, update and restore require `pole/redis.write`; delete
and erase require `pole/redis.delete` (both Member).

Read DTOs expose GitOps ownership. The UI disables configuration edits and deletion for owned
resources; persistence guards enforce the same restriction. Deployment retries remain available.

## Resource-group read scope

Redis follows the [resource-group read scope](../../../docs/multitenancy.md#resource-group-read-scope)
of the WebServices reference slice. A service's group never changes; the persistence guards reject a
replacement that moves it.

- `GET /` declares `ITenantReadScopedOperation`. `RedisListQuery` takes `ReadScopeFor(request)`,
  narrowed by the optional `resourceGroupId`, and items and `TotalCount` use one `ForReadScope`
  filter ordered by the tenant-unique name.
- The read by ID declares `ITenantResourceByIdOperation<Redis>`; updates and deletion name the service and declare
  `ITenantResourceByNameOperation<Redis>`. `RedisGroupLocator` answers 404 `redis-services.not-found` outside the scope; a role without the permission in the
  service's group gets the standard 403. Creation names its group
  and declares `ITenantResourceGroupByNameTarget`: a hidden group is a 404, as a missing one.
- `AddRedisServicesAuthorization` registers the permission set and the locator together, also under the
  resource type `pole/redis`, so a connection can name the service.
  Reconciliation, GitOps and search paths stay tenant-scoped. The `redis` realtime topic is
  group-scoped: subscribers need the read permission in the service's group, and hints carry it.

The pages use `UX_RedisServices_Tenant_Name`. No group index was added: measured with 20 tenants of
1,000 services in 20 groups, an all-groups page reads 40 keys and 20 documents and its count is a
covered count scan. A selected scope reads the tenant's 1,000 index entries and documents for its
count. Members of selected resource groups use such a scope; a
`TenantId`/`ResourceGroupId`/`Name` index would reduce that count to the selected groups' keys.
`RedisServicesReadScopeContractTests` applies the shared API contract.

## Module boundaries

- `RedisServices.Domain` owns the Redis aggregate, specification, lifecycle states, and state
  transitions.
- `RedisServices.Events` owns durable Redis event contracts.
- `RedisServices.Application` owns HTTP application flows, persistence capabilities, deployment
  integration, and Kubernetes mapping.
- `Pole.Server` is the host composition root. It provides Mongo, broker, tenant, and other
  shared infrastructure and composes the feature.
  Production code has no general `MongoDbContext`.

Redis is tenant-owned. Every identity lookup and mutation fence must include `TenantId`; callers
must not treat an absent tenant as an unscoped query.

## Persistence capabilities

Handler constructors receive named delegates that describe exactly which persistence operations
they may perform. They do not receive `IRedisDbContext`, `IMongoDatabase`, or
`IMongoCollection<Redis>`.

Each capability file keeps three closely related elements together when applicable:

1. The public named delegate used by consumers.
2. Small public input/output records specific to that capability.
3. One internal Mongo implementation class with one `InvokeAsync` method.

The current capability surface is:

| Capability              | Responsibility                                                   | Mongo dependencies                                              |
| ----------------------- | ---------------------------------------------------------------- | --------------------------------------------------------------- |
| `LoadRedisById`         | Tenant-scoped lookup by resource ID                              | Redis collection                                                |
| `LoadRedisByName`       | Tenant-scoped lookup by technical name                           | Redis collection                                                |
| `ReloadRedis`           | The same revision again, inside the command's transaction        | Redis collection                                                |
| `LoadRedisPage`         | Read-scope filtering and pagination                              | Redis collection                                                |
| `PersistCreatedRedis`   | Insert resource and enqueue its created event                    | Redis collection, outbox writer                                 |
| `PersistUpdatedRedis`   | Revision-fenced replacement and updated event                    | Redis collection, outbox writer                                 |
| `BeginRedisDeletion`    | Revision-fenced transition to deleting, kept date, updated event | Redis collection, resource registration, outbox writer          |
| `RedisRetentionJob`     | Transition to purging and removal of the placement               | Redis/deployment collections, transaction runner, outbox writer |
| `FinalizeRedisDeletion` | Delete completed resource/deployments and enqueue deleted event  | Redis/deployment collections, transaction runner, outbox writer |

`RedisFilters` is the pure foundation shared by these operations:

```text
VisibleToTenant(tenantId)
    -> ById(tenantId, redisId)
        -> AtRevision(currentRedis)
        -> InLifecycle<TLifecycle>(tenantId, redisId)
```

Adding a mandatory Redis visibility or ownership predicate should therefore require changing this
hierarchy once rather than finding every handler query.

## Transaction and outbox rules

- Create and update operations participate in the transaction already owned by quota/deployment
  orchestration. Their delegates accept an active `IClientSessionHandle` and must not start a
  nested transaction.
- A successful Redis mutation and its unconditional Redis event are one persistence operation and
  use the same session.
- Deletion finalization is a self-contained cross-collection operation, so it owns the transaction
  around Redis deletion, deployment cleanup, and the deleted event.
- `StoreOutboxWrites` and `MongoRunTransaction` are the shared narrow transaction and outbox
  capabilities used by the persistence operations. Callers return an explicit transaction
  decision to commit or abort their closed outcome.
- Expected revision conflicts use named outcome unions. Mongo availability,
  timeout, and unexpected driver exceptions remain exceptions and reach the standard 5xx path.
- Accepted creation, updates, deletions, restores and erasures, from the API or GitOps, append one `pole/redis`
  audit record in the same transaction. A finished erasure appends one as `pole/redis-retention` (see the [Audit README](../Audit/README.md)).

## DI and raw Mongo access

`AddRedisPersistence` registers the exact typed collections, one internal implementation per
operation, and its exported delegate method group. Production and integration tests use this same
registration method.

Raw `IMongoCollection<Redis>` access is allowed only inside the feature persistence module and
explicit test helpers. Handlers and deployment adapters must consume named capabilities and must
not accept arbitrary Mongo filters or update definitions.

This is intentionally not a generic repository. The delegate signatures use semantic inputs and
return domain values or intention-revealing outcomes; they do not expose `IFindFluent`,
`UpdateResult`, or general query execution.

Redis update, deletion, and Kubernetes apply return named outcomes with concrete
success and failure cases. Redis-owned endpoint errors are flat outcome cases mapped by static HTTP methods.
Redis endpoints call provider-owned contract HTTP mappings directly for deployment,
compute, storage, resource registration, and quota errors.

## Mongo document validation

The `RedisSchemaValidationMigration` makes the Mongo collection an additional enforcement point
for Redis persistence invariants. It creates `RedisServices` with a `$jsonSchema` validator when
the collection is absent and uses `collMod` when it already exists. The validator uses
`validationLevel: strict` and `validationAction: error`.

The migration is a self-contained historical artifact: its collection name, BSON field names,
types, and discriminators are frozen in the migration file. It depends only on the migration
contract and MongoDB driver, not on current Redis domain types or persistence registration. A
persistence rename therefore needs a new migration; only until Pole is first deployed may it change this file instead.
Small BSON schema helpers are nested in the migration for readability and are not shared with
future migrations, so changing a common helper cannot alter this historical contract.

The schema requires the tenant and resource identity, the complete desired-state specification,
tags, events, revision, and lifecycle. It also validates the exact discriminator and fields of the
active, deleting and purging lifecycle variants. This protects every writer, including scripts and future
persistence operations, instead of relying only on request validation.

Unknown fields are allowed outside the closed lifecycle variants. This keeps additive document
changes deployable without a synchronized schema migration; a newly mandatory field must still be
added to the schema's `required` list before writers rely on it. If Pole starts retaining production
data, tightening the schema should use an explicit audit/backfill rollout before switching strict
validation on.

`MongoDocumentContractTester<TDocument>` keeps the schema independent while checking it against
the current domain serialization. It serializes real domain instances with the MongoDB driver and
asks the validated collection to accept them; negative cases mutate the serialized BSON and assert
MongoDB document-validation error `121`. The Redis tests cover both collection creation and
`collMod`, strict/error settings, tenant ownership, and both lifecycle shapes.

## Verification

`RedisServices.Tests` covers the feature without the shared integration harness.
`RedisServices.Tests.Integration` covers Mongo-backed tenant isolation, stale revision conflicts,
rollback, finalization atomicity, idempotency, outbox metadata, and the production registration
path. `RedisServices.Tests.Kubernetes` runs live lifecycle and observation checks using the explicit
target from the reusable lab state. Those tests fail clearly when the required lab is unavailable.

Useful audit searches:

```bash
rg -n "IRedisDbContext|IMongoCollection<Redis>|Builders<Redis>" \
  src/features/RedisServices src/api/Pole.Server
rg -n "IRedisDbContext|MongoDbContext|StoreEventAsync" src tests
```

Related platform rules:

- [Architecture history](../../../docs/architecture-history.md)
- [Engineering guidelines](../../../docs/engineering-guidelines.md)
- [Multitenancy](../../../docs/multitenancy.md)
- [Observability and outbox propagation](../../../docs/observability.md)
- [Testing](../../../docs/testing.md)
