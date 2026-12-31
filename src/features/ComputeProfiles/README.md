# Compute profiles

ComputeProfiles is the platform-owned catalog of portable workload compute and Kubernetes
scheduling policy. Tenants select a profile; they do not submit raw CPU, memory, node labels,
tolerations, or runtime classes with each resource.

## Owned model

A profile contains:

- CPU and memory requests and limits;
- optional extended resources and an architecture constraint;
- allowed Pole resource types and either all-tenant or selected-tenant access;
- one or more deployment-target mappings with node selector, required/preferred node affinity,
  tolerations, and an optional runtime class;
- enabled/default state, configuration revision, and a resolution fence.

A name must always mean the same machine shape, so some values are fixed at creation:

| Value                                                                                | After creation                                                                                          |
| ------------------------------------------------------------------------------------ | ------------------------------------------------------------------------------------------------------- |
| Technical name, CPU, memory, architecture, extended resources                        | Fixed.                                                                                                  |
| Node selector, affinity, tolerations and runtime class of an existing target mapping | Fixed.                                                                                                  |
| Target mappings                                                                      | A new target can be added. A mapping can be removed while no placement uses the profile on that target. |
| Display name, description, enabled, default, tenant access, allowed resource types   | Editable.                                                                                               |

To use other fixed values, create another profile.

The profile is reusable policy, not mutable workload state. When a workload resolves a profile,
`ResourceDeployment` stores a complete immutable compute snapshot. Later profile edits therefore
do not silently change existing workloads.

## API and tenant boundary

Platform admins manage the catalog through:

```http
GET    /api/v1/platform/compute-profiles
POST   /api/v1/platform/compute-profiles
GET    /api/v1/platform/compute-profiles/{id}
PUT    /api/v1/platform/compute-profiles/{id}
DELETE /api/v1/platform/compute-profiles/{id}
GET    /api/v1/platform/compute-profiles/{id}/usage
```

`usage` counts what keeps the profile from being deleted: the resources, their tenants, and how many of the
resources are deleted but still kept. The platform role gives no access to a tenant, so the answer names no
resource and no tenant. A backup storage has a placement too and counts as a resource.

`PUT` replaces the editable values and takes the complete list of target mappings:

- a body that names a fixed value, or any other unknown top-level field, is rejected with `400`,
  even when the value is unchanged;
- a changed existing mapping is rejected with `422` (`compute-profiles.target-mappings.invalid`);
- removing a mapping that a placement uses is rejected with `409`
  (`resource-deployments.compute-profile-targets-referenced`), which lists the targets;
- only added mappings are checked against their clusters, so an unavailable cluster does not block
  other edits.

Tenant callers list profiles currently available for a resource type:

```http
GET /api/v1/compute-profiles/available?resourceType=...
X-Pole-Tenant-ID: <tenant-id>
```

Availability requires `pole/compute-profiles.read` (Viewer) in the active tenant, an enabled
profile, an allowed resource type, tenant access, and a mapping for the cluster. A pause of new applications does not empty
the list. Admin authorization does not replace these contextual checks during workload resolution.

## Resolution and adoption

Create requests may omit `ComputeProfileId`; omission selects the current default profile.
Supplying an ID resolves that profile for the tenant, resource type, and already-resolved target.

On update:

- omitted `ComputeProfileId`, or the ID that the deployment already uses, preserves its existing
  snapshot, even when the profile is disabled or closed to the tenant;
- another `ComputeProfileId` is a new selection: the profile must be available.

The rule applies to each placement, so another deployment target of the same resource is always a
new selection. The workload transaction repeats the availability check, increments the profile's
resolution fence and stores the values it read there. A concurrent profile update or deletion
therefore conflicts with the selection instead of leaving a snapshot of a removed profile.

## Persistence and target integrity

The Application project exposes narrow named Mongo capabilities rather than a feature-wide
database context. Create, update, default promotion, and delete are revision-fenced. Promoting a
new default demotes the previous default atomically; the active default cannot be directly
disabled, demoted, or deleted.

Every target mapping owns a transactional `DeploymentTargetReference` with owner type
`compute-profile`. Mapping changes register and unregister those references in the same
transaction as the profile change, preventing target deletion from leaving dangling mappings.
Deletion is also blocked while any `ResourceDeployment` snapshot references the profile, and
removing one mapping while a snapshot uses the profile on that target. Both checks run in the
transaction that changes the profile. A placement fences the profile document in its own
transaction, so a concurrent placement and removal cannot both commit.

Mongo schema and index migrations are self-contained historical contracts. Startup runs target
bootstrap first, then creates the built-in default profile if there is no default profile. Existing
administrator-created defaults are never overwritten. Without a connected cluster, or while the
cluster takes no new workloads, startup goes on without the profile. `CreateDefaultComputeProfileConsumer`
repeats the attempt after every change of the target, so the profile appears without a restart. If
another profile already has the technical name `default`, the server logs a warning and an
administrator chooses the default. Bootstrap resolves the configured target
without workload admission: a fresh target can remain `Unknown` until an administrator attests
NetworkPolicy enforcement through the running API. A new target mapping needs the same admission as a
workload: an enabled target that accepts workloads, and an attestation or an explicit
isolation-not-enforced override. Until then no profile can be created.

## Operation outcomes and HTTP mapping

Owned validation, persistence, resolution, and fencing capabilities return named operation
unions. Mutation endpoints expose their concrete success and error cases and call HTTP mapping
methods directly, including methods from provider-owned `Contracts.HttpMapping` projects.

Resolution retains `ComputeProfileResolutionError` as the shared error group for workload
consumers. Its contract HTTP mappings remain registered while those consumers still use the
dynamic mapper. Calls to DeploymentTargets and ResourceDeployments retain those providers'
existing result contracts until their respective migrations.

## Kubernetes validation and limitations

Target mappings are checked against the selected cluster's node labels and allocatable extended
resources. RuntimeClass selectors participate in that check. Preferred affinity and taints are
not treated as hard capacity filters; this is configuration/capability validation, not a live
scheduler simulation.

WebService, Redis, and native StatefulSet PostgreSQL manifests consume the entire resolved
snapshot. Functions do too, except for CPU and memory, which
[the function sets itself](../Functions/README.md#compute-profile). CloudNativePG supports resources and affinity/tolerations but its Cluster CRD has no
`runtimeClassName`; operator-mode PostgreSQL therefore rejects such a profile explicitly rather
than dropping the setting.

The console manages the catalog in the administration area, under `/admin/compute-profiles`. It shows
extended resources and the presence of node rules, but only the API can set them and choose selected
tenants; a save in the console sends the stored values back unchanged.

## Verification

Coverage lives under `tests/Pole.Tests.Integration/ComputeProfiles` and the adopting feature test
folders. It includes domain normalization, FluentValidation, strict Mongo schema, indexes,
default promotion, target references, tenant/resource availability, resolution fencing, cluster
capability matching, quota values, and generated manifests.

Related documentation:

- [Workload placement](../../../docs/workload-placement.md)
- [Deployment targets](../../../docs/deployment-targets.md)
- [Tenant quotas](../../../docs/quotas.md)
- [Testing](../../../docs/testing.md)

## Technical identity and revision

Creation requires `technicalName`, a unique immutable lowercase DNS label. `displayName` remains
editable. The built-in bootstrap profile is explicitly named `default`; no name-assignment endpoint
or automatic display-label conversion exists. A newly created profile starts at revision 1.
The revision only detects concurrent edits of the profile. Placements, declarations and archives
store the profile ID without it, and no edit history is kept. Updates cannot rename a profile.
