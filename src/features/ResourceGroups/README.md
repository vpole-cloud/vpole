# Resource groups

ResourceGroups owns tenant organization and the platform-wide registry that associates logical
resources with a group. It does not own resource-specific state or Kubernetes realization.

## Owned data and boundaries

- `ResourceGroup` stores metadata, lifecycle, its default isolation scope, and a registration
  concurrency fence. It does not embed resources.
- `ResourceRegistration` stores `TenantId`, `ResourceGroupId`, stable `ResourceTypeId`, opaque
  resource ID, display name, optional plugin owner, timestamps, and for a deleted resource the time until which its
  owner keeps the data.
- First-party resource types use the reserved `pole/*` namespace. Third-party registrars are bound
  by trusted application composition to one normalized plugin ID, and their resource-type namespace
  must match that ID.
- Resource owners depend only on `ResourceGroups.Contracts`. They register and unregister through
  an owner-bound `IResourceRegistrar` that requires the owner's active Mongo session.

The unique `(TenantId, ResourceTypeId, ResourceId)` index makes a resource identity stable within
a tenant. The `(TenantId, ResourceGroupId, ResourceTypeId, ResourceId)` index supports membership
guards and ordered listing without scanning concrete resource collections.

## Transaction and deletion rules

Registration is committed in the same transaction as logical resource creation. Unregistration
is committed only with final logical-resource deletion, after infrastructure deletion is ready.
Exact repeated registration and missing unregistration are idempotent. Reusing an identity for a
different group or plugin is a typed conflict.

Every registration mutation advances the parent group's registration fence. ResourceGroup
metadata replacement and deletion compare that fence, so a concurrent registration cannot be
overwritten and cannot race an empty-group deletion.

An owner that keeps the data of a deleted resource records the deadline with `RecordResourceRetention` in the
transaction that deletes, restores or erases it now. The lists of a group and the usage number of a compute profile read it,
but no rule does. It refuses nothing, and it advances neither the fence of the group nor the reference fence of the
registration, so an approved Git plan stays current. PostgreSQL, SeaweedFS and Redis do this.

Web Services, Redis, PostgreSQL, and Functions currently use these contracts. Adding a resource
type requires a stable feature-owned `ResourceTypeId` constant and the same create/final-delete
transaction hooks; ResourceGroups must not reference that feature's Domain, Application, or
Events assembly.

Accepted registration, display-name change and final unregistration write ID-only lifecycle events
in the resource owner's transaction. Repeated no-ops and typed conflicts emit no event. Owning
realtime consumers translate committed events into group and workspace-inventory invalidations;
HTTP remains authoritative for names, counts and resource details. Both topics are group-scoped by
`pole/resource-groups.read`: each hint carries the group from its event (runtime cell events carry
their cell's group), and only readers of that group receive it.

Accepted group creation, metadata changes and deletion requests and isolation-scope creation and
deletion requests, from the API or GitOps, and runtime-cell retries from the API append one
`pole/resource-group` audit record in the same transaction. Repeated deletion requests and the
automatic deletion, finalization and recovery work record nothing (see the
[Audit README](../Audit/README.md)).

## RuntimeCell deletion progress

An owned namespace that still exists after DELETE leaves its RuntimeCell in `Deleting` at the
same generation. Persistence advances a check sequence and atomically stores the next check time
with its outbox request. The five-second due time is rounded up to BSON millisecond precision
before both state and event are created, so JSON dispatch and persisted authority agree exactly.
Scheduled checks validate tenant, generation, sequence and due time; compare-and-swap prevents
concurrent or stale results from advancing the same check twice.

Only confirmed native absence permits the transaction that marks the cell deleted and releases
its deployment-target reference. ResourceGroup finalization follows that commit. The minutely
recovery scanner restores lost dispatches. Actual infrastructure and ownership failures keep their
existing failure/retry path; ordinary deletion progress does not enter that backoff.

## RuntimeCell network baseline

ResourceGroups also owns the RuntimeCell namespace lifecycle. The namespace enforces the
[restricted pod security level](../../../docs/workload-placement.md#pod-security), and its default service
account does not mount an API token; each reconciliation restores both. It also installs two
NetworkPolicies in every RuntimeCell namespace before marking the cell Ready or allowing workload
application: one denies all ingress, the other all egress except cluster DNS. They select all pods in
the cell, including pods introduced later by other controllers. Reconciliation checks policy ownership
before repairing it. It does not write a policy that is already correct, and repeats a write that
conflicts with another check of the same cell. A conflicting owner or failed policy write keeps a new
cell unavailable for workload application.

Ready cells are checked again after five minutes, including cells with no deployments. This verification
(`RuntimeCell.RequestVerification`) keeps the generation, and `RuntimeCell.ServesObservedGeneration` stays
true, so workloads do not wait for it. Three failed attempts in a row, or one conclusive answer such as a
foreign namespace, make the cell failed. Retry delays count consecutive failures, not generations. See
[workload placement](../../../docs/workload-placement.md) for the times. This is bounded repair of recorded desired state, not a
claim that CNI enforcement converges synchronously or that externally deleted policies are
repaired before any packet can arrive.

## Tenant API

`GET /api/v1/resource-groups?pageNumber=1&pageSize=20&search=prod` returns a
`PaginatedResponse<ResourceGroupDto>` of the groups the caller can read; search matches group names.
`GET /api/v1/resource-groups/{id}` reads a group directly for workspace links independently of its
inventory page. Missing, hidden and foreign-tenant IDs all return 404. Both endpoints propagate request cancellation.

Group responses expose `resourceCount`; lists load counts for the complete page with one grouped
registration query. Registrations are listed with:

```http
GET /api/v1/resource-groups/{resourceGroupId}/resources?pageNumber=1&pageSize=20
X-Pole-Tenant-ID: <tenant-id>
```

The endpoint returns a tenant-scoped page ordered by resource type and resource ID. `search` keeps the names that
contain the text, without regard to case, and `resourceType` keeps one type; the total counts what matches. Registration
mutation APIs are intentionally not exposed.

`deployment` is the state of the resource's deployment, read through the ResourceDeployments contract with one
query for each resource type on the page. It never names a deployment target. It is null for a resource without a
deployment or with several, and for a caller without `pole/resource-deployments.read` in the group.

`keptUntilUtc` is set for a deleted resource: until when its data is kept. After this time vPole is erasing the data.

`GET /api/v1/resource-groups/{resourceGroupId}/connections` belongs to
[ResourceConnections](../ResourceConnections/README.md#connections-of-a-group).

Isolation scopes and runtime cells belong to their group and share its permissions. Reads require
`pole/resource-groups.read` (Viewer). Creating or changing groups and isolation scopes and retrying
runtime cells require `pole/resource-groups.write`, and deleting an isolation scope requires
`pole/resource-groups.isolation-scopes.delete` (both Member). Deleting a group requires the Tenant-scoped
`pole/resource-groups.delete` (Admin): it ends every role assigned in the group, so a role in the group
does not grant it.

These permissions follow the [resource-group read scope](../../../docs/multitenancy.md#resource-group-read-scope),
with a group as its own group:

- The list declares `ITenantReadScopedOperation`; `ResourceGroupPageQuery` takes `ReadScopeFor(request)`,
  so items, `totalCount` and the resource counts (loaded only for the page's groups) cover visible groups.
- Reads and updates of a group declare `ITenantResourceByIdOperation<ResourceGroup>`; every route
  under `/{resourceGroupId}` (isolation scopes, runtime cells, registered resources) declares
  `ITenantResourceOperation<ResourceGroup>` on that group. `ResourceGroupLocator` answers 404
  `resource-groups.not-found` outside the scope, and a missing permission in the group is 403.
- Creating a group declares `ITenantAllResourceGroupsOperation`: it needs `pole/resource-groups.write` in
  every group of the tenant (a tenant-wide role), because the new group is outside every existing one.
  Group roles alone, even Admin in each group, get 403.
- Isolation scopes, runtime cells and registrations never change group. Reconciliation, planning and
  deletion paths stay tenant-scoped.

## Compatibility

Issue #54 intentionally has no data migration or dual-read path. Existing development databases
that contain embedded `ResourceGroup.Resources` or enum-based Storage Profile resource types must
be reset; see [Aspire local development](../../../docs/aspire-local-development.md#resetting-data-after-a-schema-breaking-change).

Related platform behavior is documented in [workload placement](../../../docs/workload-placement.md)
and [multitenancy](../../../docs/multitenancy.md).
