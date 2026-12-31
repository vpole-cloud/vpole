# Tenant quotas

Pole enforces tenant quotas before a resource mutation is committed. Quota admission is shared infrastructure; each resource feature owns only the quota definitions specific to that feature and the profile that maps its domain specification to quota values.

## Model

A quota is identified by a stable, string-backed `QuotaKey`. The current shared quotas are:

- `CpuMillis`: requested CPU in millicores across the workload's admitted instance count.
- `MemoryMi`: requested memory in MiB across the workload's admitted instance count.
- `WorkloadInstances`: the admitted instance count.
- `StorageGb`: the requested size in GiB of all persistent volumes, in one number for every resource type and storage
  profile. See [storage](#storage).

Features may add their own definitions. RedisServices, WebServices, and Postgres currently add resource-count quotas. There is deliberately no central enum or resource-type switch: a new feature must not require editing a shared list of every possible quota.

All persisted quota quantities use `long`. Units belong to the quota definition, while arithmetic stays exact and integral.

## Definitions and profiles

`Quota<TInput>` calculates one quota for a typed input. Shared CPU, RAM, and instance definitions consume `WorkloadQuotaInput`. A feature-specific quota input combines its logical scaling values with the resolved `ComputeProfile` requests; CPU and memory no longer come from WebService, Redis, or PostgreSQL domain specifications. Storage does come from the specification of the resource; SeaweedFS stores its total with the instance when it is created.

For example, `RedisQuotaProfile` combines the resolved per-instance CPU/memory request and the fixed request of the metrics exporter with one admitted Redis instance and `RedisServiceCountQuota`. PostgreSQL multiplies the resolved per-instance requests by its instance count exactly once. WebService admission uses the maximum admitted replica count. Handlers do not calculate quota vectors or know how admission persistence works.

`AddQuotasFeature` registers the shared quotas. Each workload feature registers its own `Quota` and `IQuotaProfile` services in its feature registration. `QuotaCatalog` fails fast for duplicate quota keys, duplicate profiles, unregistered profile keys, and values returned under undeclared keys.

## Placement-aware accounting

Policy and usage are keyed by tenant, not by namespace, RuntimeCell or ResourceGroup.
A resource key identifies the logical resource. Its resource-count quota is charged once.
For placement-backed resources, CPU, memory and workload instances come from the desired
ResourceDeployment. It uses its persisted ComputeProfile requests multiplied by its fixed replicas, or
the maximum replica count when WebService autoscaling is enabled. Changing a ComputeProfile does
not change existing usage until a resource explicitly adopts a new resolved snapshot.

An update compares the old and new usage of the placement and reserves only the difference. Pending and
failed placements remain charged: desired Pole state, rather than live readiness or observed usage, is
authoritative. Deleting the logical resource releases the usage of its placement and its one resource
count in the same transaction that requests the deletion, even if Kubernetes cleanup has not completed.
Repeated deletion must not release capacity owned by another resource.

Logical-resource and physical-deployment revision fences validate the snapshots used to calculate
a delta inside the mutation transaction. If a concurrent update or deletion invalidates those
snapshots, the transaction aborts its usage changes and the executor cancels any reservation.
Retries must reload state before calculating a new delta. Kubernetes ResourceQuota and LimitRange
are optional secondary safeguards outside this accounting path.

## Storage

`StorageGb` counts the size that Pole requests, not the size that a storage provider rounds up to:

| Resource                                      | Volumes                                                                       | Charged            |
| --------------------------------------------- | ----------------------------------------------------------------------------- | ------------------ |
| Redis                                         | One data volume                                                               | `sizeGb`           |
| PostgreSQL                                    | One data volume for each instance, which also holds the WAL                   | size × `instances` |
| SeaweedFS, single node                        | Master 1 GiB, volume server `sizeGb`, filer 1 GiB                             | `sizeGb` + 2       |
| SeaweedFS, replicated with its own PostgreSQL | Three masters of 1 GiB, three volume servers, three metadata volumes of 1 GiB | 3 × `sizeGb` + 6   |
| SeaweedFS, replicated on an existing database | Three masters of 1 GiB, three volume servers                                  | 3 × `sizeGb` + 3   |

A change of the size or of the number of PostgreSQL instances changes the usage. A restore from a backup creates a
database and needs the same storage as one, with the instance count of the source. A managed database inside an existing
cluster adds nothing, and backups are in object storage. The queue volumes of the telemetry exporter belong to the
platform. Web services and functions have no persistent volumes.

Storage is released when the data can no longer be restored:

- PostgreSQL releases it in the transaction that accepts the deletion, as it does for CPU and memory.
- A deleted Redis or SeaweedFS can be restored until its retention time ends, so it stays charged until the erasure has
  confirmed that its volumes are gone. During this time it can also prevent new databases. A deleted Redis is stopped, so
  it releases everything else at once, and a restore needs that again.

A volume can therefore exist in the cluster without being counted: while Kubernetes still removes it, while the cluster
is unreachable, or for good when the storage class has the `Retain` reclaim policy. The platform storage page and
`GET /api/v1/platform/storage/persistent-volumes` show such volumes with their status, former claim and reclaim policy.

Pole does not check whether a storage class can expand volumes. When it cannot, a larger PostgreSQL size stays charged
although the disk keeps its old size, and it cannot be set back, because a smaller size is refused.

The manifest tests of the three features compare the sum of all requested volumes with the charged value. A feature that
adds a volume must charge it.

## Admission lifecycle

Handlers call `IQuotaAdmissionExecutor` with:

1. the tenant id;
2. a feature helper-created `QuotaResourceKey`;
3. an explicit create, update, or delete mutation containing the feature-owned quota input built
   from the resolved compute snapshot and logical scaling values;
4. a callback that persists the resource and its outbox events.

The executor calculates the delta from the registered profile. Positive changes are reserved before the mutation. Inside one Mongo transaction it commits the reservation, applies reductions, persists the resource, and stores outbox events. A returned failure aborts the transaction. If preparation or the transaction fails, the executor makes a best-effort cancellation of the active reservation without masking the original failure.

WebService creation reserves quota before entering the transaction callback;
generated DNS reservations, resource deployments, the logical resource, and
their outbox writes are then persisted in that caller-owned transaction.

The executor is built on two steps that a command can also use directly through `IQuotaUsageReservation`:

- **Reserve:** `ReserveAsync` calculates the delta and reserves only growing usage, before the command's transaction.
  It returns a `ReservedQuotaUsage` or the typed denial.
- **Apply:** `ApplyAsync` commits the reservation and releases reduced usage in the caller's transaction. Call it in
  every attempt. Disposing the `ReservedQuotaUsage` after the transaction cancels a reservation that was not committed.

A stopped server cannot cancel its reservation, which then counts until it expires. A resource is created only once, so
a repeated creation, such as a retried restore or Git operation, cancels the active reservations of the same resource
and takes their place. If the earlier attempt still runs, it finds its reservation cancelled and saves nothing. A
repeated change of an existing resource waits for the expiry, because two different changes can be active together.

A command that runs through `CommandTransactions` needs these steps, because the executor always opens its own
transaction and refuses to run in a scope that joined another one. Growing usage in a joined scope also throws: its
reservation could not follow the owner's commit or rollback. Keeping or releasing usage there is allowed.

A change is checked only against the quotas that it increases. Usage can be above a limit, for example after a platform
admin lowers it. That quota then refuses its own increases until usage drops, but not a change that keeps or lowers it
and increases another quota within its limit.

Feature-owned persistence capabilities handle reservation and committed-usage updates. Resource handlers use `IQuotaAdmissionExecutor` or `IQuotaUsageReservation` instead of calling those capabilities directly.

Reservation persistence returns `ReserveQuotaReservationOutcome` with a lease,
`QuotaExceeded`, or `QuotaReservationConflict`. Commit persistence returns
`CommitQuotaReservationOutcome` with committed, missing, cancelled, or expired cases.
Invalid requests remain argument exceptions. `QuotaExceeded` carries the quota key,
limit, requested delta, and current reserved-plus-committed usage. The executor maps
these concrete failures to the provider-owned `QuotaExecutionError` contract.
The optional `Quotas.Contracts.HttpMapping` companion supplies stable default
ProblemDetails representations for consumers without coupling contracts to HTTP.

## Reservation states and cleanup

A reservation has one explicit persisted state:

- `ActiveQuotaReservationState` requires an expiry time;
- `CommittedQuotaReservationState` requires a commit time;
- `CancelledQuotaReservationState` requires a cancellation time.

Every state has a cleanup time. Mongo queries and indexes use `State.Kind`, `State.ExpiresAtUtc`, and `State.CleanupAfterUtc`. TTL cleanup is a safety mechanism for expired/history records; normal failures are compensated immediately.

## API and tenancy

Platform admins manage policies through `/api/v1/platform/tenants/{tenantId}/quota`. A missing key in the policy means unlimited. Unknown keys and non-positive limits are rejected.

Tenants read current committed usage and active reservations through `/api/v1/tenant-quotas/usage` using `X-Pole-Tenant-ID`. Tenant authorization remains owned by the tenant middleware and Mediator behaviors; quota handlers do not repeat header validation.

## Adding quota support to a feature

1. Add feature-specific `Quota<TSpec>` definitions only when shared definitions do not cover the requirement.
2. Add one `QuotaProfile<TSpec>` that composes the feature's shared and local quotas.
3. Add a small resource-key helper so handlers do not build identity strings.
4. Register the new quotas as `Quota` and the profile as `IQuotaProfile` in the feature registration, as `RedisServicesFeatureRegistration` does.
5. Wrap quota-affecting create, update, delete, and rollback operations in `IQuotaAdmissionExecutor`, or reserve and apply them through `IQuotaUsageReservation`.
6. Keep resource persistence and outbox writes in the executor callback transaction.
7. Test exact profile values, positive and negative deltas, policy denial, compensation, and tenant isolation.

Use `TimeProvider` for quota timestamps. Validate `QuotaSettings` through options validation with `ValidateOnStart`; services must not validate application configuration during arbitrary operations.
