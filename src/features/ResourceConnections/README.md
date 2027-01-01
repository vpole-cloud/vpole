# Resource connections

ResourceConnections owns directed network access from one tenant resource to a published
endpoint of another resource. Runtime-cell membership does not grant connectivity: a connection
adds a narrow Kubernetes ingress allowance over the runtime cell's default-deny baseline.

## Scope and identity

A connection has an immutable `Name`, source resource, destination resource, and endpoint ID.
Names are unique within the tenant and this resource kind. A new name is a technical name of at most 30 characters
(`ResourceConnectionName`): lowercase letters, digits and hyphens, starting with a letter and ending with a letter or
digit. REST, GitOps and the console use this one rule. A request and a manifest name resources by kind and name; the
connection stores their stable IDs, so deleting and recreating a resource with the same name never reconnects an old
declaration.

The built-in providers register WebServices, Redis services, PostgreSQL clusters, and Function Apps
as sources. Functions are source-only. Any provider can register a source capability when its pods
publish stable resource-deployment identity labels, and a destination capability when it can read
desired endpoints in the caller's Mongo transaction. ResourceConnections discovers these
capabilities through DI and rejects duplicate resource-type registrations at startup. The built-in
destinations publish:

| Destination                 | Endpoint ID               | Service port             | Pod target port                |
| --------------------------- | ------------------------- | ------------------------ | ------------------------------ |
| Redis                       | `redis`                   | 6379                     | 6379                           |
| PostgreSQL, either provider | `postgres`                | 5432, read-write service | 5432                           |
| WebService                  | Normalized named TCP port | Configured service port  | Configured numeric target port |

F# callers of the connection-deletion contract use its exhaustive C# `Match` bridge. They
handle the cascaded and conflict cases explicitly instead of switching on the union's `Value`
with a wildcard success case.

WebService endpoint names are trimmed and lowercased. Unnamed, ambiguous, non-TCP, and unresolved
named-target entries are excluded. The provider reads the desired resource configuration in the
caller's Mongo transaction; it does not depend on a previous successful Kubernetes apply.

The API accepts resource and endpoint identities. Kubernetes selectors, namespaces, raw addresses,
and arbitrary ports remain server-owned. A connection does not distribute credentials, create
SecretBindings, inject application environment variables or expose public ingress.
The client uses the returned service host and service port and supplies its own authentication.

## Placement and tenant boundary

Both resources must belong to the active tenant. Cross-resource-group and cross-isolation-scope
connections are supported. A connectable resource has exactly one placement, so a connection joins one
source deployment and one destination deployment, both in the only cluster. A missing source or
destination deployment rejects the whole declaration before any policy is written
(`resource-connections.source-has-no-placement`, `resource-connections.destination-has-no-placement`).
The `targets` of a connection list the current location first and then old ones that are being cleaned up,
without naming the cluster.

Creation fences both resource registrations in deterministic order, resolves placements and the
provider endpoint in one Mongo transaction, and inserts the connection with its outbox event.
Placement and endpoint writers acquire the same registration fence. After their tentative writes,
they validate all affected connections in the same transaction:

- Removing the deployment of either end rejects and rolls back the operation.
- A changed placement refreshes the connection. Old policy locations remain as cleanup snapshots,
  including after cleanup succeeds, so later writes at an old location can be found and removed.
- Removing or renaming a referenced WebService endpoint rejects the update with the reason `EndpointMissing`.
- Changing ports under the same endpoint ID refreshes connection snapshots and requests a new
  policy generation.

This registration write closes the race between a new connection and a placement mutation even
when the connection did not exist when the other transaction began. Namespace, workload labels,
and actual placements are resolved from provider-owned contracts rather than client input.

## Resource-group scope

A connection belongs to both resources' groups. Creation copies `SourceResourceGroupId` and
`DestinationResourceGroupId` from the two fenced registrations into the connection in its creation
transaction; neither changes afterwards, also when a resource is deleted. The Mediator pipeline authorizes
every operation, and handlers load by tenant and ID:

- Creation names the source as its primary target and the destination as an additional target, both
  with `pole/resource-connections.write`, through the named locators of their types. A hidden or missing
  resource is its owner's 404 (for example `web-services.not-found`), and a type without a named locator is
  a 400 keyed by the request field.
- Reading and deleting go through `ResourceConnectionGroupLocator`, a two-group locator: a connection with
  either group hidden is the same `resource-connections.not-found` as a missing one, and an action needs
  its permission in both groups (403 otherwise).
- `pole/resource-connection` is a named resource type (read and write), so another feature can require read
  access to a connection it references, as a WebService update and rollback do.
- Conflict problems do not name the connection: the caller may not be able to read it.
- Lists and totals are read-scoped over both group fields, so they count only connections whose two
  groups are readable; the optional source filter narrows that scope.
- Endpoint discovery reads the destination (primary) and, when named, the source (additional) in their
  groups with `pole/resource-connections.read`.

Connection events carry both stored groups. The `resource-connections` realtime topic is group-scoped by
`pole/resource-connections.read`; each hint carries the source's group and names the destination's group
in `AdditionalResourceGroupIds`, so it reaches only recipients who read both groups. A subscription is
covered like any group topic's. The list filters by both groups after the tenant prefix; no group index
was added, because neither group field alone can serve a filter that needs both.

## API

All routes are under `/api/v1/resource-connections` and require the active tenant header
`X-Pole-Tenant-ID` and normal bearer authentication. Creating requires
`pole/resource-connections.write` and deleting `pole/resource-connections.delete` (Member and
above); reads require `pole/resource-connections.read` (Viewer and above). A foreign-tenant
connection is not visible.

| Method and path                                  | Behavior                                                                                                                                                                                                         |
| ------------------------------------------------ | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `POST /`                                         | Create a connection between two resources named by kind and name; return `202 Accepted` while its policies are pending                                                                                           |
| `GET /{id}`                                      | Read current connection and per-target reconciliation state. The `ETag` is its version                                                                                                                           |
| `GET /?pageNumber=1&pageSize=10`                 | List the tenant's connections; optional `sourceResourceType` and `sourceResourceId` filter an exact consumer and must be supplied together; page size is bounded to 100 and the offset must fit a 32-bit integer |
| `GET /endpoints?resourceType=...&resourceId=...` | Discover published endpoint identity, display name, application protocol, TCP service port and non-secret configuration                                                                                          |
| `DELETE /{name}`                                 | Request cleanup; return `202 Accepted` while deletion is pending. `If-Match` is optional; another version is a 412                                                                                               |

### Connections of a group

`GET /api/v1/resource-groups/{resourceGroupId}/connections?pageNumber=1&pageSize=20` lists the connections that start
or end in one group, at most 200 on a page. It returns the type, ID, name and group of both ends, one status and the
first failure code. The status is Failed when the connection fails in one of its places, and no place or deployment
target is named. The read scope is the one of the list: a connection with an end in a hidden group is neither returned
nor counted. A hidden group and a missing one give the same empty page.

Discovery optionally accepts the paired `sourceResourceType` and `sourceResourceId` query
fields. Its topology is `NotEvaluated`, `Eligible`, or `Ineligible` with a fixed reason code.
Both resource identities are authorized in their groups before endpoint or topology reads. `Unsupported`
availability is distinct from a supported provider publishing zero endpoints; unavailable or
deleting provider resources return the same safe missing-resource response, and a hidden or foreign
resource returns its owner's 404 exactly like a missing one. Failures remain
errors, rather than becoming empty catalogs. No credentials, Kubernetes namespaces, selectors
or arbitrary addresses are returned.

Providers contribute through the existing `IResourceConnectionDestinationCapability` and
`LoadAvailableAsync`; static registration validation rejects duplicate resource types. The
endpoint catalog validates stable identities, ports and bounded metadata for both advisory
discovery and transactional admission. PostgreSQL publishes its database name, Redis its
default database index, and named WebService ports remain `tcp` because a name such as `http`
does not prove an application protocol. The frontend renders these contributions generically.
Discovery uses read-only registration and deployment snapshots. Creation and mutation keep
their transaction fences and share the same placement evaluator, so a stale eligible
response never authorizes a connection after topology changes.

Example creation body, with the shape of a `ResourceConnection` manifest:

```json
{
    "name": "orders-cache",
    "source": { "kind": "WebService", "name": "orders" },
    "destination": { "kind": "RedisService", "name": "cache" },
    "endpoint": "redis"
}
```

An unknown kind is a 400 for `source.kind` or `destination.kind`. A missing resource, or one in a group that the user
cannot read, is the 404 of the feature that owns it; the source is checked first. The list of a resource group's resources
returns the `kind` of each one.

The `ETag` is the connection's ID and `Generation`. `Generation` changes with the desired policy, not when a policy is
applied. This also happens without a user's change: when a resource moves or its provider changes the published port,
`RefreshResolvedTarget` raises it. A client that then gets a 412 reads the connection again and asks the user again.

There is no update operation for declaration identity. Create a new connection when those
references change. An accepted declaration has not yet established network access. `Applied`
means the policy was accepted by the target API, not that an end-to-end application request or
CNI convergence has been verified. Target transport failure remains retryable reconciliation
state; it is distinct from invalid placement topology.

Accepted creation and deletion requests, from the API or GitOps, append one
`pole/resource-connection` audit record in the same transaction, naming both resources so it
appears on their timelines. Each resource is recorded in the group the connection stored for it, also
when it is no longer registered (it is then named by its ID). The connection subject carries the source's
group and the destination's as an additional group, so a timeline reader sees it only with both groups. A connection removed with its resource records nothing (see the
[Audit README](../Audit/README.md)).

## Reconciliation and deletion

Outbox consumers apply one policy per destination namespace and connection, named
`pole-connection-{connectionId}`. The destination selector includes tenant, runtime-cell, and
resource-deployment identity. Each allowed source peer combines its namespace identity and pod
identity in the same Kubernetes peer, so an identically labelled pod in another namespace cannot
match. The rule permits TCP to the endpoint's pod target port. A service exposing port 80 with
target port 8080 therefore returns port 80 to clients and permits port 8080 in the policy.

The writer ensures the destination baseline before allowing traffic. It checks current authority
around cluster writes and uses Kubernetes resource versions and UID preconditions to avoid
changing a foreign or newer policy. Periodic recovery retries failed work and rechecks applied
policies for drift. A new generation supersedes older work. The current policy and the clean-up of each old
location are independent; there is no atomic operation across clusters.

Closing access does not depend on opening other access. Egress policies are written first and the ingress policy last.
When the baseline is not ready or Kubernetes refuses a write, the attempt opens nothing more, but still:

- deletes an ingress policy that allows an earlier source or an old port, or selects an earlier destination. One that
  already gives the current source access to the current destination and port stays;
- deletes the egress policies of earlier sources, and the current one when it still opens an old port or destination.

The first failure is reported and retried. A changed desired state stops the whole attempt. So does a transport error or
a timeout, which postpones closing access to the next attempt.

Deleting either logical resource marks its connections `Deleting` within the resource-deletion
transaction before requesting workload deletion. The connections of a resource that can be restored are
[suspended](#suspended-connections) instead. Cleanup uses complete retained placement
snapshots, so it does not need the deleted resource, endpoint catalog, or deployment rows.
Unavailable targets keep cleanup pending. An absent policy or namespace is already cleaned.

After all cleanup succeeds, the public connection is removed transactionally with a hidden cleanup
tombstone. Tombstones retain tenant, connection ID, and current plus retired policy locations in a
separate collection.
They are retained for periodic repair of an older in-flight write or a crash between a policy
write and its authority recheck. They do not reserve the public name, and cannot affect a new
connection that reuses that name with a different ID. This currently has no time-based retention
limit. Successful cleanup and deletion do not promise immediate termination of established TCP
sessions or eliminate the temporary interval before CNI convergence or recovery.
Each recovery cycle revisits these tombstones, so historical deletions retain Mongo metadata and
generate cleanup reads; there is currently no garbage-collection policy.

### Suspended connections

A deleted SeaweedFS instance, Redis or PostgreSQL cluster can be restored for some days. Its connections are `Suspended` for that time,
whoever deleted it, a user or Git. A suspended connection keeps its ID, name, ends and endpoint and stores which of its ends are deleted and
until when they can be restored. Its policies are removed as in a deletion, and a late write of an old generation opens
nothing.

| Event                                            | Result                                                                               |
| ------------------------------------------------ | ------------------------------------------------------------------------------------ |
| One end is restored, the other is still deleted  | The connection stays `Suspended`                                                     |
| The last deleted end is restored                 | The connection is `Active` again, at the address and port that the other end has now |
| The endpoint no longer exists                    | The connection is deleted. The restore succeeds and names it as lost                 |
| An end has no placement at the moment            | The connection stays `Suspended`, and the recovery job tries again                   |
| The retention of an end is over, or it is erased | The connection is deleted, and its name is free after the cleanup                    |
| The other end is deleted for good                | The connection is deleted. The confirmation of that deletion lists it                |
| A user deletes the connection                    | The connection is deleted, as an active one                                          |

A restore needs only the right on the restored resource, because it brings back access that was allowed before. Its answer
names the lost connections whose two groups the caller may read and only counts the others. A lost connection has its own
`pole/resource-connection.deletion-requested` audit record. A connection that Git removed together with the resource is
deleted and not suspended, so a restore neither opens it nor names it as lost.

A new connection from or to a deleted resource is refused with `resource-connections.deployment-deleting`. A deleted
source keeps its placement, so `ResourceConnectionTopologyAdmission` asks the feature that owns it. Discovery reports such
a source as `Ineligible` with `SourceDeleted`.

The other end can be changed meanwhile, also its ports. Only a web service with variables of a suspended connection cannot:
as with any connection that is not active, its change is refused until the restore, or until the variables are removed.

`CascadeConnectionsForResourceDeletion` suspends when the request has `RestorableUntilUtc` and deletes without it.
`RestoreConnectionsForResource` joins the transaction of the restore, after the feature has stored its resource as active.
Both fence the registrations of the ends, so a change of a port and a restore cannot miss each other.

### Shared commands

`CreateResourceConnection` and `DeleteResourceConnection` in the `Commands` folder change a connection for a user and for
Git. The endpoints and the GitOps provider only translate to them and back; `ResourceCommandBoundaryTests` checks it.

- The creation names both resources by kind and name. A user needs `pole/resource-connections.write` in the group of each
  one. The handler connects the IDs that were authorized, and Git the IDs of its accepted plan. Neither looks a name up
  again, so a name that moves to another resource in the meantime changes nothing.
- The deletion addresses the connection by name and needs `pole/resource-connections.delete` in both groups. A user can
  accept a version: the connection's ID and `Generation`. `Revision` also grows when a policy is applied. Git accepts the
  revision and planning fence of its approved plan.
- A repeated deletion without a version answers like the first one and changes nothing. With the version of the first
  request it is refused, because the deletion raised `Generation`.
- `ResourceConnectionCommandError` lists every refusal, and each entry translates it.

### Deletion confirmation

A user who deletes a resource confirms the connections that go with it. Its feature uses two delegates from
`ResourceConnections.Contracts`:

- `LoadResourceDeletionConnections` answers what the dialog shows: a confirmation, the connections whose two groups the
  caller may read, and only the number of the others. The operation that calls it must require the permission to delete the
  resource, because even the number is a fact about hidden groups.
- `LoadResourceDeletionConfirmation` reads the current confirmation inside the deletion's transaction. The command
  refuses when it differs from the one that the user sent, so a connection that appeared or disappeared is reviewed again.

The confirmation is a hash of the resource and its active and suspended connections, hidden ones included. It does not change when a
policy is applied. GitOps keeps its own approval: the plan lists the connections, and the removal checks that list.
[`DeleteRedis`](../RedisServices/RedisServices.Application/Commands/DeleteRedis.cs) is the reference.

### Names in the reads of a source

A source stores connections by ID, while its commands take their names. `LoadReadableConnectionNames` gives a read the
names of those connections whose two groups the caller may read. A connection that is gone and a hidden one are both left
out. The caller then sends no name, and the command keeps the connection that the source already uses.

## Ownership and verification

`ResourceConnections.Domain` owns lifecycle and generation transitions. `ResourceConnections.Contracts`
publishes transaction-joining mutation and deletion operations. Application owns Mongo persistence,
HTTP endpoints, outbox consumers, Kubernetes policies, and the recurring recovery job. Destination
providers own their endpoint knowledge and adapt it to the ResourceConnections capability contract.

Focused tests cover tenant and role boundaries, exact target pairing, immutable identity,
transaction rollback, endpoint refresh, cascade snapshots, stale writes, and recovery. Live CNI
tests use ordinary pods, establish positive controls, and check exact source identity, direction,
service-to-target port mapping, excluded ports, and revocation. A change of this behavior needs a
[full CI run](../../../docs/agent-delivery.md#local-and-ci-gate-profiles) before the merge; focused tests are development evidence.

See [resource groups](../ResourceGroups/README.md), [WebServices](../WebServices/README.md),
[deployment targets](../../../docs/deployment-targets.md), and
[module boundaries](../../../docs/module-boundaries.md).
