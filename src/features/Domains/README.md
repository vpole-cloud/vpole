# Domains

The Domains feature owns tenant DNS-zone reservations and the hostname bindings attached to exact
physical resource deployments. It records reservation and ingress intent; DNS-provider automation
and external-domain ownership verification are separate capabilities.

Each public deployment target supplies one non-overlapping public base domain. A tenant receives a
generated child zone per target and may reserve additional managed child zones. Every hostname is
globally unique, belongs to one zone and one exact `ResourceDeployment`, and is either generated or
custom. Generated hostnames cannot be removed independently. Custom aliases must remain below a
zone owned by the same tenant and deployment target.

Cross-feature callers use the narrow transactional capabilities in `Domains.Contracts`. They pass
their active Mongo session so hostname reservation, the physical ingress snapshot, the logical
resource revision, and the outbox-visible desired-state mutation commit or roll back together.
Domains does not reference workload application modules; ownership is represented by
`ResourceTypeId`, logical resource ID, and physical deployment ID.

Domain zones are tenant-wide. Reading zones and their reservations requires `pole/domains.read`
(Viewer and above); creating a managed zone requires `pole/domains.write` and deleting one
`pole/domains.delete` (Member and above). Hostname bindings are attached and detached through their
workload's operations and permissions.

The `GET /api/v1/domain-zones/{id}/bindings` API returns a bounded page of reservations
with generic registered-resource names, group IDs and exact persisted deployment apply state.
The list of zones carries `addressCount`, one grouped count over the same tenant-filtered
bindings, so it equals the total of that page.
Zone and binding reads are tenant-filtered; missing registration or placement remains visibly
unavailable. Provider-owned ResourceGroups and ResourceDeployments read contracts supply that
metadata without a workload-provider switch. Hostname conflicts disclose no other owner.

The console has a list of zones, a page to reserve one and a page for each zone with its addresses.
Addresses are added and removed in the Configuration of their web service. Custom-alias replacement uses the existing attach and detach operations
as two durable steps. It reserves the replacement first; a failed detach retains both aliases
and retries do not duplicate the replacement. Generated reservations remain provider-managed.
Reservation and Applied ingress state do not establish DNS, TLS or application reachability.

DNS syntax is implemented in the dependency-light `Pole.Dns` project. Input is normalized to
lowercase ASCII and may contain already encoded `xn--` labels. Unicode-to-punycode conversion,
external apex-domain verification, shared hostnames across targets, and DNS-provider record
creation are outside this feature's current scope.

## Technical identity and planning

Managed zones and custom bindings require immutable tenant-unique technical names, distinct from
DNS labels and relative names. Generated entities have an explicit system identity and no user
technical name. Names follow `ResourceTechnicalName`; DNS normalization still permits apex `@`
and multi-label hostname aliases independently of technical identity.

The named lookup and planning capabilities are tenant-scoped and join the caller's Mongo session.
Planning snapshots include a technical reference fence. Conditional fence writes do not change
business revisions, timestamps or events, and roll back with the caller's transaction. Creation
accepts server-allocated IDs so GitOps inventory and domain reservations can share one commit.

## Declarative zones

`DomainZone` declarations reserve a label under the base domain of the cluster and retain its accepted
ID. The provider creates once and verifies no-op thereafter; changing the DNS label requires a later lifecycle operation. Deleted managed identities are reported as
missing rather than recreated. Domain-specific target admission verifies current public ingress
without treating a zone as a workload. Target revision/configuration and zone reference fences
are checked inside the same transaction as inventory, receipt, reference registration and outbox.
Git-owned reservations expose ownership in the existing API and cannot be removed manually.

## Operation outcomes

Zone, hostname-binding and cleanup capabilities return named outcome unions. Capability delegates
use operation names without an `Outcome` suffix; the corresponding result type carries that suffix.
Provider error groups remain available to workload consumers during their migration. Domain-zone
endpoints expose concrete local errors and call HTTP mapping methods directly. Only provider
contract error mappings remain registered for consumers still using the dynamic mapper.

### Declarative hostname attachments

`HostnameBinding` waits for the named zone and configured Public workload, then joins reservation and owner-managed
attachment in the GitOps transaction. Accepted zone, target and workload IDs remain pinned. The managed projection
separates immutable identity from attachment presence; a missing ingress attachment is repaired without recreating the
binding or adopting its workload. Current zone, target, binding and workload documents receive transactional fences.

Workload owners implement `IHostnameBindingWorkloadCapability`. Active and configured awaiting-artifact workloads may
accept reservations; prepared, Private and unavailable workloads are rejected. Manual deletion checks the binding's
own GitOps ownership. The ordinary dependency cleanup remains available as a safety workflow.

The attachment capability receives the invoking declaration's source, run and immutable commit as explicit provenance.
A release belongs to that invocation even when the workload is owned by another source; no actor identity is invented.
An attachment that changes the workload's hostnames records the owner's hostname audit action with that run as the actor.

Creating and deleting a managed zone, from the API or GitOps, appends one `pole/domain-zone` audit record in the same
transaction. Generated zones and refused or repeated requests record nothing (see the
[Audit README](../Audit/README.md)).
