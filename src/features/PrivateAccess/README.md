# Private access

PrivateAccess owns tenant grants and short-lived session authorization for an exact workload
deployment endpoint. It does not own Redis or PostgreSQL destinations. Providers publish their
server-owned endpoint IDs and service names through `IResourceConnectionDestinationCapability`.

## Control-plane API

Tenant routes require an authenticated user, `X-Pole-Tenant-ID` and the listed permission in
that tenant. `grants.read` and `sessions.create` belong to any member; `grants.manage` belongs to
a tenant-wide Admin or Owner. Platform administrators have no tenant access without a membership.

A grant stores its resource's group (`ResourceGroupId`), read from the resource registration in the
creation transaction; it never changes. The group does not limit the subject: a grant is a narrow
credential that an administrator issued, so its subject lists it, reads it and opens sessions without a
role in that group. It opens only the endpoint and its own metadata (IDs, the current names of its resource
and endpoint, and dates), never the resource or the rest of the group. Losing a group role therefore
keeps the grant; expiry, revocation and the end of the membership end it (`TenantMembershipEndedEvent` revokes the grants issued before it, so
joining again does not bring them back), and an open session closes at its next lease renewal. Another member's
grant is the same 404 as a missing one, also when issuing a session; the session audit records that
attempt. Reading another member's grant needs `grants.manage`. `grants.manage` is
Tenant-scoped: creating, revoking and listing every grant administers members' access in every group,
so only a tenant-wide Admin or Owner holds it, never a group role. The platform
status route requires a platform administrator and takes the tenant ID from its path; it does not
require an active tenant or tenant header.

| Route                                                                          | Access                                                        | Result                                                                                                                                                                       |
| ------------------------------------------------------------------------------ | ------------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `POST /api/v1/private-access/grants`                                           | `pole/private-access.grants.manage`                           | Creates a grant for a current tenant member                                                                                                                                  |
| `GET /api/v1/private-access/grants`                                            | `pole/private-access.grants.read`                             | Lists the caller's active grants with the names below                                                                                                                        |
| `GET /api/v1/private-access/grants/manage`                                     | `pole/private-access.grants.manage`                           | Lists tenant grants, including expired and revoked grants, with the resource group and the resource name (null once unregistered); `subjectUserId` keeps one member's grants |
| `GET /api/v1/private-access/grants/{id}`                                       | `pole/private-access.grants.read`; subject or `grants.manage` | Gets grant metadata                                                                                                                                                          |
| `DELETE /api/v1/private-access/grants/{id}`                                    | `pole/private-access.grants.manage`                           | Revokes a grant                                                                                                                                                              |
| `POST /api/v1/private-access/grants/{id}/sessions`                             | `pole/private-access.sessions.create`; grant subject only     | Issues one session ticket                                                                                                                                                    |
| `GET /api/v1/private-access/resources/{kind}/grants?name={name}`               | `pole/private-access.grants.read`                             | Finds the caller's eligible grant options for an immutable provider resource name, including names containing `/`                                                            |
| `GET /api/v1/platform/private-access/gateways/{tenantId}/{deploymentTargetId}` | Platform administrator                                        | Returns gateway requirement, availability, last contact, protocol and credential metadata for one tenant and target                                                          |

Grant creation accepts subject user ID, resource type and ID, exact deployment ID, endpoint ID,
and UTC expiry. The API never accepts or returns a raw destination address. Grant and session
responses contain metadata only, except the session issuance response, which returns an opaque
one-use ticket once with `Cache-Control: no-store`. Only its SHA-256 hash is persisted.

### Names in the list of own grants

`GET /api/v1/private-access/grants` describes each grant with names, so that the
[`pole` CLI](../../tools/Pole.Cli/README.md) can offer a choice without IDs:

- `resourceKind` is the short kind for the lookup by name: `postgres`, `redis`, `seaweedfs` or `webservice`. It is
  `null` when the resource type publishes none.
- `resourceName` is the name in the resource registration, read for each request. It is `null` once the resource is
  not registered.
- `endpointName` is the provider's display name, or the endpoint ID when the provider publishes none. It is `null`
  while the route cannot be used: the resource is being deleted, the endpoint is gone, or the deployment does not
  serve its applied generation.
- `available` is `true` when all three are present. It is only a hint, because it can change after the answer:
  opening a session makes every check again and refuses with its own error code.

Only the resources of the caller's own active grants are read, with one read of the registrations and one batched
read of placements and endpoints per resource type. A short kind comes from `IResourceConnectionDestinationNameCapability` of the provider. It makes
existing grants addressable by name; it does not decide who may create a grant. The lookup by name ignores case for
`webservice`, whose names are unique without regard to case, and is exact for the other kinds.

## Authorization and lifecycle

Grant writes re-check `grants.manage` against the actor's live membership inside their transaction,
whatever claims the caller also has. Reading another member's grant uses the same live check.
Creation write-fences membership, registration, and exact deployment inside one Mongo transaction
before writing the grant, its tenant audit record, and outbox event.
Grant creation and revocation are tenant audit actions for administrators; the feature's own audit
rows record only session activity. A grant has
explicit Active and Revoked BSON states and a monotonically increasing revision.

Session issuance binds the current grant revision, subject, exact deployment revision and
generation, target, runtime cell, namespace, and provider endpoint to a session. Issuance also
reserves a deployment-target reference until session cleanup completes. The ticket expires within
30 seconds and may be redeemed only once. Every redemption, setup authorization, start, and
renewal checks current grant, membership, resource registration, deployment state and binding,
provider endpoint, and target network-policy enforcement. The target must be enabled, available,
and explicitly attested as enforcing NetworkPolicy; an isolation override does not qualify.

The broker-facing Contracts return leases of at most 10 seconds. Active renewals cannot revive
an expired lease, and the server and Access Gateway enforce lease expiry locally. Setup may request
fresh authorization while a redeemed ticket waits up to 30 seconds for a gateway stream; the
gateway must not dial the destination until the broker has approved that fresh challenge. Renewal never
changes a session's destination binding. Grant revocation, membership removal, target isolation
withdrawal, or changed placement invalidates the next authorization.

Session states are Pending, Redeemed, Active, Terminated, Cleaning, and Cleaned. Cleanup page reads
atomically claim eligible sessions into Cleaning, so a stale read cannot close a renewed lease.
A crashed cleanup run can retry Cleaning sessions. Marking cleanup complete releases the target
reference in the same transaction. Session
documents are eligible for TTL deletion only 30 days after that acknowledgment; audit metadata
remains separate. Audit records never contain tickets, destination credentials, or database data.

An active grant and a placement that serves its applied generation make its endpoint part of the
desired Access Gateway for that tenant and deployment target. A placement serves while it is applied
and while the periodic verification of that same generation is pending or running; a failure, a new
generation or a deletion withdraws it.

Every 5 seconds, reconciliation also checks the isolation of each destination's runtime cell. A clear
answer withdraws the gateway at once: the cell does not serve, its namespace or policy belongs to someone
else, or the target is removed, disabled or no longer attested. When Kubernetes refuses or fails the check, an
existing gateway stays, nothing new is created, and the gateway is withdrawn when no check has succeeded
for about 90 seconds and at least three attempts. A success starts this limit again. The count is kept in the
memory of each server process, so a restart or another replica may start it again. An attempt that ends without any
response, such as a refused connection or a timeout, does not count and leaves the gateway in place; the
[runtime cell's own check](../../../docs/workload-placement.md) counts it, and a failed cell withdraws the gateway.

Deployment targets are handled side by side, and so are up to 4 tenants of a target. One tenant's work on a target
runs one step after another, and a step ends after 30 seconds. A tenant starts nothing more in the same pass after
10 seconds, and a target after 30 seconds. What is left out is counted in the log and waits for the next pass.

- **Every target has fewer than 4 slow tenants:** the work of any other tenant waits at most about 40 seconds for its
  next turn, however many endpoints or gateways the slow tenants have.
- **A target has 4 or more slow tenants:** a pass can take about 60 seconds, and the next pass of all targets waits for
  that. On this target others can also miss a pass. The tenant that missed one and has waited longest is then the
  first. The wait grows with the number of tenants that wait, not with their work.

In a pass, tenants with a new removal of a gateway or endpoints come next, and then the tenant that started longest ago.
A tenant's own work has the same order: first what was left out and has waited longest, then new removals, other new
work and the rest. This order is kept in the memory of each server process.

Reconciliation installs or updates a single restricted gateway
Deployment and exact NetworkPolicies before registering its certificate pin. Revoked or expired
grants remove their routes; when no routes remain, the owned gateway resources and registration
are removed. The gateway opens one outbound mTLS control connection plus one outbound stream
connection per TCP session. There is no session worker Job and no manual enrollment token.

The platform status endpoint derives `Required` from applicable active grants and serving
placements. `Connected` requires a current gateway registration, a matching active broker-owner
lease, and contact within the last 20 seconds. Otherwise availability distinguishes feature or
target disablement, missing NetworkPolicy attestation, provisioning, waiting for first contact,
disconnection, expired gateway identity, and removal. `ProtocolVersion` is the gateway control
protocol (`gateway-v1`), not the container image version. The `tcp-forward` capability is
reported only for that protocol version. Status is a point-in-time observation and does not
include certificate pins, private broker addresses, destination addresses, or database secrets.

## Verification

Focused Mongo integration tests under `tests/Pole.Tests.Integration/PrivateAccess` cover grant
atomicity, tenant roles, one-use tickets, replay, binding and attestation changes, cleanup claims,
and target-reference admission. The repository's complete quality gate remains the publication
check for the integrated server, broker, Access Gateway, frontend, and infrastructure lanes.
