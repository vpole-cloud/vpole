# Storage profiles

StorageProfiles is the platform catalog of storage choices for stateful workloads: it maps a named profile to
a Kubernetes storage class on each deployment target. It also owns the storage inventory that platform
administrators see for a target: its storage classes, persistent volumes and volume claims.

Tenants pick a profile and a size. They never send a storage class name.

## Owned model

A profile contains:

- a technical name, display name and description;
- a media type (`Unknown`, `HDD`, `SSD`, `NVMe`, `Network`) and a performance tier (`Standard`, `Bulk`,
  `Fast`, `Ultra`), which describe the storage but do not configure it;
- one storage class per deployment target;
- the allowed Pole resource types, and access for all tenants or for selected tenants;
- optional minimum and maximum size in GB;
- enabled and default state, a revision and a resolution fence.

The technical name, media type, performance tier and each existing target mapping are fixed at creation. All
other values can change. A mapping can be added at any time, and removed only while no placement uses the
profile on that target. To use other fixed values, create another profile.

At most one profile is the default. Making a profile the default demotes the previous one in the same
transaction. The default must be enabled. It is only a hint for clients: workload APIs require an explicit
profile ID, and the console preselects the default one.

A profile can be deleted while it is not the default and no placement uses it. Backup archives do not keep a
profile alive: they describe it, and a restore then selects [another profile](../Backups/README.md#restore-profiles).

Every target mapping owns a `DeploymentTargetReference` with owner type `storage-profile`, which changes in the
transaction that changes the profile. While a mapping exists, its target cannot be deleted. A new mapping needs an
enabled target that is not marked for deletion; the target does not have to accept workloads yet. Mappings that an
update keeps are not checked again, so a disabled target does not block other changes.

The catalog is in `StorageProfiles`.
Inventory observation uses `StorageObservationControls`, `StorageObservationDemands` and
`StorageObservationSnapshots`. Demands and unused snapshots expire by TTL.

## API and tenant boundary

The catalog and the inventory are platform-wide. Platform administrators use:

```http
GET    /api/v1/platform/storage/profiles
POST   /api/v1/platform/storage/profiles
PUT    /api/v1/platform/storage/profiles/{id}
DELETE /api/v1/platform/storage/profiles/{id}?revision=...
GET    /api/v1/platform/storage/profiles/{id}/usage

GET    /api/v1/platform/storage/storage-classes?deploymentTargetId=...
GET    /api/v1/platform/storage/persistent-volumes?deploymentTargetId=...
GET    /api/v1/platform/storage/persistent-volume-claims?deploymentTargetId=...
GET    /api/v1/platform/storage/observation?deploymentTargetId=...
```

- `PUT` replaces the editable values and needs the current `revision`. A stale revision returns `409`. A fixed
  or unknown top-level field returns `400`.
- A changed mapping, or a new mapping whose storage class does not exist, returns `422`
  (`storage-profiles.target-mappings.invalid`). Only new mappings are checked against their clusters.
- Removing a mapping that a placement uses returns `409`
  (`resource-deployments.storage-profile-targets-referenced`) and lists the targets.
- `DELETE` also needs the current `revision`. It returns `409` for the default profile
  (`storage-profiles.default-delete-forbidden`) and for a profile that a placement uses
  (`resource-deployments.storage-profile-referenced`).
- A new mapping to a target that was disabled or marked for deletion during the request returns `409`
  (`deployment-targets.reference-change-rejected`) and lists the targets.
- An unavailable target returns `503` (`storage-profiles.discovery-unavailable`).

Tenants list the profiles they can use for one resource type:

```http
GET /api/v1/storage-profiles?resourceType=...
X-Pole-Tenant-ID: <tenant-id>
```

This needs `pole/storage-profiles.read`, which every tenant member has. The list contains enabled profiles
that allow the tenant and the resource type and whose storage class exists on the cluster now. It hides storage
class names and the other tenants that have access. A pause of new applications does not
empty it. The cluster must be enabled and reachable, because its storage classes are read for each request.
Otherwise the answer is `503 storage-profiles.discovery-unavailable`.

The feature stores no tenant-owned documents. A profile only lists the IDs of its selected tenants. Inventory
rows can show the owning tenant and resource, read from Pole metadata, and only administrators see them.

## Resolution by workloads

RedisServices, Postgres and SeaweedFS call `ResolveStorageProfile` when they create a resource. It checks the
profile state, tenant access, resource type, size limits and target mapping, and then checks in the cluster
that the storage class exists. This check always reads the cluster, never the shared inventory snapshot.

An update that keeps the profile of a workload does not repeat this check, so a disabled profile does not block
other changes. Growth of a PostgreSQL volume is checked only against the current size limits. See
[workload placement](../../../docs/workload-placement.md#resource-deployments-and-compute).

`ResourceDeployment` keeps the resolved profile ID and storage class, so later profile edits do not change the
storage of existing workloads. The placement transaction also increments the profile's resolution fence. An
update or deletion that started from an older state then fails with `409` instead of removing a mapping or a
profile that is in use. A placement that started before a deletion fails in the same way.

Declarative workloads name a profile without a revision. See the
[GitOps README](../GitOps/README.md#named-catalogs-and-yaml).

## Events and observation

Catalog changes, their audit records and `StorageProfileCatalogChangedEvent` commit together. The feature
consumes this event itself. It notifies administrators on the `storage-profiles` realtime topic and sends
tenants a hint without profile IDs on `storage-eligibility`. The recorded fields are listed in the
[Audit README](../Audit/README.md#platform-log).

While an administrator watches a target, one API replica observes its storage and stores a sanitized snapshot.
A new snapshot or a change in coverage publishes `StorageObservationChangedEvent`, which becomes a hint on
`storage-observations`. Inventory reads use a fresh snapshot when there is one, and read the cluster directly
otherwise. The protocol is described in [shared observation](../../shared/Observation/README.md).

`StorageProfiles:Observation` configures this. `Enabled` is `true` by default, but observation also needs
`Realtime:Enabled=true`. The limits and rollback behavior are in
[realtime hosting](../../../docs/realtime-hosting.md#coverage-observation-and-rollback), and the metrics in
[observability](../../../docs/observability.md#realtime-and-native-observation-metrics).

## Limitations

- Pole creates no default profile at startup. An administrator must create the first one.
- An inventory larger than the configured limits is reported as unavailable, not as a partial list.

## Tests

`tests/Pole.Tests.Integration/StorageProfiles` covers the domain, API, resolution, deletion, target
references, audit, events and observation. `StorageProfileResolutionFenceTests` in `tests/Pole.Tests.Integration/ResourceDeployments` covers
the placement fence.

Related documentation: [workload placement](../../../docs/workload-placement.md),
[deployment targets](../../../docs/deployment-targets.md), [compute profiles](../ComputeProfiles/README.md).
