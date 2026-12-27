# Quotas

Quotas limits how much CPU, memory, workload instances and other countable resources each tenant can request
through Pole. It owns the tenant limits, the committed usage, the short-lived reservations and the admission
step that workload features run before they store a change.

[Tenant quotas](../../../docs/quotas.md) is the central guide. It explains the quota model, placement-aware
accounting, the admission lifecycle and how a feature adds quota support. This README covers what the feature
folder owns and exposes.

## Module boundaries

Quotas knows no workload type. It defines four shared quotas: `CpuMillis`, `MemoryMi`, `WorkloadInstances` and
`StorageGb`. Redis, PostgreSQL and SeaweedFS charge [storage](../../../docs/quotas.md#storage). Each workload feature defines its own count quotas and one quota profile, and registers
them in its own Application project:

| Feature       | Own quota keys          |
| ------------- | ----------------------- |
| WebServices   | `WebServiceCount`       |
| RedisServices | `RedisServiceCount`     |
| Postgres      | `PostgresClusterCount`  |
| Functions     | `FunctionAppCount`      |
| SeaweedFS     | `SeaweedFSServiceCount` |

`QuotaCatalog` collects these registrations. The host fails to start when two features register the same key
or the same profile input, or when a profile names a key that nobody registered.

Other features use three contracts from `Quotas.Contracts`:

- `IQuotaAdmissionExecutor` runs a create, update or delete together with its quota change. The caller stores
  its resource and outbox records in the callback, inside the same Mongo transaction.
- `IQuotaUsageReservation` reserves the growth first and applies the change later, inside the caller's transaction. A
  command that owns its transaction uses it. Disposing the reservation gives back what was not applied.
- `IQuotaUsageRelease` only gives usage back. The caller passes its own active transaction and must make sure
  that a repeated run does not release the same usage twice. Declarative (GitOps) deletions and the SeaweedFS
  retention job use it.

`Quotas.Contracts.HttpMapping` maps the shared quota errors to HTTP problems. An exceeded limit is `422` with
the code `quotas.reservation.exceeded`. It names the quota, the limit and the requested amount, but not the
current usage, because that number covers resource groups the caller may not see. Reservation conflicts and
expired, cancelled or missing reservations are `409`.

## Owned data and tenant boundary

| Collection            | Content                                                              |
| --------------------- | -------------------------------------------------------------------- |
| `TenantQuotaPolicies` | One document per tenant with its limits.                             |
| `TenantQuotaUsages`   | One document per tenant with committed usage and a revision fence.   |
| `QuotaReservations`   | Active, committed and cancelled reservations. A TTL index cleans up. |

All three are tenant-owned. Limits, usage and active reservations are always read by tenant ID, and they cover
the whole tenant: there are no limits per resource group or deployment target. Only the quota definitions are
platform-wide, and they live in code, not in Mongo.

## API

```http
GET /api/v1/tenant-quotas/usage
X-Pole-Tenant-ID: <tenant-id>

GET /api/v1/platform/tenants/{tenantId}/quota
PUT /api/v1/platform/tenants/{tenantId}/quota
```

- The usage read needs `pole/quotas.read` (Viewer and above). This is a tenant-wide permission, so a role in a
  single resource group does not grant it. The response lists every known quota with its committed usage,
  active reservations and limit. A `null` limit means unlimited.
- The policy routes need a platform administrator. They take the tenant from the route, not from the header.
- `PUT` replaces all limits. A key that is not sent becomes unlimited, and an empty list removes every limit.
  Unknown or repeated keys and limits below 1 are rejected. An unknown tenant returns `404`
  (`quotas.tenant-not-found`).

A policy change is stored together with its `pole/tenant-quota.updated` audit records, one in the platform log
and one in the tenant log. Sending the same limits again records nothing. See the
[Audit README](../Audit/README.md#platform-log).

## Configuration

The `Quotas` section is validated at startup:

| Setting                           | Default | Minimum | Meaning                                             |
| --------------------------------- | ------: | ------: | --------------------------------------------------- |
| `ActiveReservationMinutes`        |       5 |       1 | How long a reservation counts and can be committed. |
| `FinalizedReservationHistoryDays` |       7 |       0 | How long a finished or expired reservation is kept. |

The feature publishes no events and runs no background jobs. An expired reservation stops counting at its
expiry time, before the TTL index removes it.

## Limitations

- Usage comes from the desired state in Pole. It is not measured in the cluster, and Quotas creates no
  Kubernetes `ResourceQuota`.
- Storage has one limit for all storage profiles. A limit for a single profile, such as only fast disks, is not possible.
- A new limit applies to the next admission. It does not stop or shrink workloads that already run. While usage is above
  a limit, Pole refuses only changes that increase that quota; other quotas can still grow within their own limits.
- The console has no page for quota limits or usage yet. Use the API.

## Tests

`tests/Pole.Tests.Integration/Quotas` covers concurrent reservations, exceeded limits, commit and release, the
catalog checks, settings validation and the API. `QuotasRoleMatrixTests` in
`tests/Pole.Tests.Integration/Authorization` covers roles. Each workload feature tests its own quota profile.

Related documentation:

- [Tenant quotas](../../../docs/quotas.md)
- [Compute profiles](../ComputeProfiles/README.md)
- [Workload placement](../../../docs/workload-placement.md)
- [Multitenancy](../../../docs/multitenancy.md)
