# Workload placement

Pole separates tenant organization, isolation, and physical Kubernetes placement:

```text
Tenant
└── ResourceGroup
    ├── IsolationScope (default)
    │   ├── RuntimeCell → DeploymentTarget A → namespace in cluster A
    │   └── RuntimeCell → DeploymentTarget B → namespace in cluster B
    └── IsolationScope (additional)
        └── RuntimeCell → DeploymentTarget A → separate namespace
```

`ResourceGroup` is the tenant-owned organizational aggregate. `IsolationScope` is the
logical isolation boundary. `RuntimeCell` is the durable placement of one scope in one
deployment target and is the authoritative owner of that cluster's namespace.

## Isolation scopes

Resource-group creation inserts the group and its default scope in one Mongo transaction.
It does not admit a deployment target, create a namespace, or create a runtime cell.
Runtime cells and their namespaces are created lazily when a workload resolves placement.

The default scope ID is immutable and stored by the resource group. Additional scope names
are required, normalized for uniqueness within a resource group, and immutable. The default
scope cannot be deleted separately.

Tenant APIs are nested under the owning resource group:

```http
GET    /api/v1/resource-groups/{resourceGroupId}/isolation-scopes
POST   /api/v1/resource-groups/{resourceGroupId}/isolation-scopes
GET    /api/v1/resource-groups/{resourceGroupId}/isolation-scopes/{scopeId}
DELETE /api/v1/resource-groups/{resourceGroupId}/isolation-scopes/{scopeId}
```

Requests bind route, body, and `X-Pole-Tenant-ID` values through `[AsParameters]`.
Deterministic input validation uses FluentValidation. Handler lookups always combine tenant,
resource-group, and child IDs, so cross-tenant and cross-group probes return safe not-found
results.

## Runtime cells and placement

A runtime cell is unique by `(IsolationScopeId, DeploymentTargetId)`. It stores:

- tenant, resource-group, scope, and target IDs;
- immutable Kubernetes namespace;
- desired and observed generation;
- explicit lifecycle state;
- creation and update timestamps.

Resource features resolve placement through `IResourcePlacementService`. The caller supplies
its Mongo session so resource mutation, runtime-cell creation, target-reference registration,
and the first outbox event can share one transaction. A missing scope ID selects the default
scope; the server supplies the ID of the
[only target](deployment-targets.md), because no tenant request names one.

New placement requires an active resource group and scope and a target that accepts new
workloads. An existing cell remains usable when its target
[stops accepting new workloads](deployment-targets.md#pause-of-new-applications);
this allows reconciliation and cleanup without silently moving the workload to another
cluster. Parent revision writes fence placement against concurrent scope or resource-group
deletion.

## Resource deployments and compute

WebService, Redis, and PostgreSQL use `ResourceDeployment` as the durable binding between a
logical resource and its physical placement. The document records the resource identity,
runtime cell, target, namespace, resolved ingress/storage values, reconciliation generation, and
a complete immutable compute snapshot.

Each resource type is registered with a placement capability. A `SingleTarget` resource, such as a
WebService or a database, has one placement for its whole life: the unique placement key does not
contain the runtime cell, so a second placement is refused even in a race. Only `MultiTarget` types,
now backup destinations, have one placement in each runtime cell. Creating a placement with a
capability other than the registered one is an error.

Compute comes from a platform-managed `ComputeProfile`. Resolution is contextual: the profile
must be enabled, accessible to the tenant, allow the resource type, and have a mapping for the
selected target. Omitting a profile on create selects the default. An update that omits the profile,
or names the one the placement already uses, preserves the existing snapshot even when the profile is
no longer available. Another profile, or a placement on another target, is a new selection and is
checked. Storage profiles follow the same rule; growth of a PostgreSQL volume is checked only against
the current size limits. A [restore from a backup](../src/features/Backups/README.md#restore-profiles)
creates a new placement, so it also selects its profiles anew. A profile that a placement uses cannot be
deleted.

Resource mutation compares the expected deployment snapshot and fences a newly selected profile in
the same Mongo transaction as quota usage, logical resource persistence, deployment persistence,
and outbox writes. Concurrent profile changes or resource updates therefore fail cleanly instead
of releasing quota or applying manifests from stale compute configuration.

## Namespace ownership

Runtime-cell namespace names use:

```text
<prefix>-t-<tenant8>-is-<scope24>
```

The prefix is lowercased, restricted to DNS-label characters, trimmed, and limited to 24
characters. The tenant fragment uses eight ObjectId characters and the scope fragment uses
the full 24-character ObjectId. The complete name is at most 63 characters and is stable for
the same scope across deployment targets.

Every namespace carries:

```text
vpole.cloud/tenant-id
vpole.cloud/resource-group-id
vpole.cloud/isolation-scope-id
vpole.cloud/runtime-cell-id
vpole.cloud/deployment-target-id
```

The namespace manager obtains its Kubernetes client from the persisted deployment target.
An absent namespace is created. An existing namespace with the same complete ownership
labels is an idempotent success; missing or different ownership labels produce the sanitized
`NamespaceOwnershipConflict` failure. Namespace delete treats Kubernetes `404` as success.
Provider credentials and raw provider exception messages are never stored in runtime cells
or durable events.

## Lifecycle and recovery

Runtime-cell states are:

```text
Provisioning → Ready
Provisioning/Deleting → Failed
Failed → Provisioning or Deleting
Deleting → Deleted
```

Every operation is generation-fenced. Consumers load the current document and ignore stale
or duplicate events. Successful state changes and their events commit together through the
Mongo outbox. Expected Kubernetes failures become sanitized, retryable state; unexpected
infrastructure failures remain failures so normal delivery retry and observability apply.

The operational API can list/get cells and explicitly retry a failed cell. A bounded Hangfire
job republishes requests for stale provisioning/deleting cells and advances due failed cells.
It also scans lifecycle-indexed deleting scopes to close the crash window between successful
cell persistence and aggregate finalization. The job does not call Kubernetes directly.

Reconciliation and deletion requests use a centralized logical pending key containing the
runtime-cell ID, generation, and operation. The outbox enqueues that key atomically and treats
an already-pending key as a successful no-op. Recovery therefore neither scans nor
deserializes outbox payload JSON, and concurrent recovery cannot create multiple active
requests for the same operation and generation. Publishing or structurally abandoning a
message releases its key so a later recovery pass can enqueue a fresh request.

## Deletion and finalization

Deleting an empty additional scope completes synchronously with `204 No Content`. If the
scope owns unfinished runtime cells, the API returns `202 Accepted`, marks the scope and
cells as deleting, and writes deletion events in the same transaction.

Resource-group membership is authoritative in the ResourceGroups-owned `ResourceRegistrations`
collection. Logical resource creation registers `(TenantId, ResourceTypeId, ResourceId)` in the
same Mongo transaction as the resource; final deletion unregisters it in the same transaction as
the logical delete. A non-empty group returns `409 Conflict`. The indexed membership read and a
parent registration fence prevent both cross-feature scans and registration-versus-deletion races.
See the [ResourceGroups feature guide](../src/features/ResourceGroups/README.md).

For an otherwise empty group, deletion completes synchronously. If runtime cells need
cleanup, the group and all scopes/cells transition to deleting and the API returns `202`.
RuntimeCell placement, including reuse of an existing cell, performs a parent write fence
and cannot commit against that transition. ResourceDeployment creation and mutation use that
caller-owned transaction fence rather than a resource-group namespace lookup.

Each deletion consumer:

1. verifies cell ID, tenant, generation, and deleting state;
2. deletes the namespace through the persisted target;
3. atomically marks the cell deleted, unregisters its `DeploymentTargetReference`, and writes
   `RuntimeCellDeletedEvent`;
4. asks the finalizer to remove the scope when no unfinished cells remain;
5. removes the resource group and writes the final `ResourceGroupDeletedEvent` only after all
   scopes and cells are gone.

Failed cleanup leaves the group, scope, and runtime cell visible. Explicit retry and the
recovery job resume from durable state. There is no force-delete path.

## Deployment-target references

`DeploymentTargetReference` is a transactional referential-integrity index. Runtime cells
register with:

```text
OwnerType = RuntimeCell
OwnerId   = <runtime-cell-id>
```

The reference blocks deployment-target deletion from cell creation until namespace cleanup
succeeds. It is not the placement source of truth; the RuntimeCell is.

## Placement boundary

WebService, Redis, PostgreSQL, and Functions reconcile through `ResourceDeployment`. New resource
features must use the ResourceDeployment placement, mutation, and fence capabilities; they must
not add Kubernetes placement fields to logical resource aggregates. No production-data migration
or backward-compatibility path is included because Pole has not yet deployed the old model.

### Pod security

Every RuntimeCell namespace carries `pod-security.kubernetes.io/enforce: restricted`, so Kubernetes rejects
any pod that does not meet the [restricted standard](https://kubernetes.io/docs/concepts/security/pod-security-standards/#restricted),
whichever controller creates it. Tenants and installation settings cannot change the level: labels under
`pod-security.kubernetes.io/` are not accepted in `AdditionalNamespaceLabels`. The baseline repair restores the
label on an existing namespace.

Kubernetes checks pods only when it creates them. After an upgrade from a version without this level, recovery
re-applies existing deployments within minutes, which restarts their pods with the new settings. If a WebService
image is not allowed to run, its new pod does not start and the rollout stalls: **the old pod keeps running as
before, possibly as root and with an API token**. Kubernetes will not recreate that pod once it is gone. After such
an upgrade, list the pods in runtime cell namespaces that do not set `runAsNonRoot`, then fix their images or
delete them.

The platform identity also needs `create` and `patch` on ServiceAccounts. Target health is not checked on a
schedule, so [validate](deployment-targets.md#networkpolicy-enforcement-readiness) every target after the upgrade:
without these permissions its cells become unavailable while the target still shows its last known health.

- All workloads run as non-root, without added capabilities or privilege escalation, under the default seccomp
  profile.
- Workloads do not receive a Kubernetes API token. The namespace's `default` service account does not mount one
  either, which covers pods created by operators. CloudNativePG uses its own service account, because its
  instances need the API.
- Images that Pole chooses (Redis, SeaweedFS, managed-database probes) and Functions use a read-only root
  filesystem. WebServices do not, because ordinary images write to theirs.
- A WebService runs as a numeric non-root user: the `USER` of its image, for example `USER 1000`, or its own
  [`userId`](../src/features/WebServices/README.md#command-arguments-and-user). Kubernetes cannot verify a user name.
  Such a service can still listen on a port below 1024.

Without such a user, the service does not start. The workload's pods and events report `ImageRunsAsRoot` or
`ImageUserNotNumeric`, and the console explains both ways: set the user ID, or change the Dockerfile.

### Object names and owners

Resources of different kinds share a namespace, and a name is unique only within its kind. So the names of the objects
that belong to one resource start with a prefix of its kind:

| Kind        | Object names                                                                           |
| ----------- | -------------------------------------------------------------------------------------- |
| Web service | `web-{name}`, and the same name with `-config`, `-svc`, `-ing`, `-tls` or `-hpa`       |
| Redis       | `redis-{name}` and `redis-{name}-svc`; the volume claim is `redis-data-redis-{name}-0` |
| Function    | `fn-{ID}-r{revision}`, and the same name with `-agent`                                 |
| PostgreSQL  | `pg-{ID}`; its operator adds suffixes                                                  |
| SeaweedFS   | `sw-{ID}`, `b-{ID}` and `p-{ID}`, some with suffixes                                   |

Objects that vPole adds for connections, policies, projected Secrets and registry access start with `pole-`. A new kind
needs its own prefix. Keep the longest result within 63 characters without shortening the name of the
resource, because two shortened names can be equal.

Web services and Redis replace or delete an existing object only when it carries all identity labels of their
deployment. The TLS Secret of a web service comes from cert-manager without these labels, so its
`cert-manager.io/certificate-name` annotation decides. A delete names the UID and resource version that were checked.
An object of another owner stays unchanged, also when the rest of the deployment is deleted, and the operation fails with
`KubernetesOwnershipConflict`. vPole tries again, because the other object can disappear. This happens when a resource is
deleted and created again with the same name while Kubernetes still removes the old objects. For Redis it also covers the
volume claim, so a new instance never starts with the data of a deleted one.

### Kubernetes authorization identity

RuntimeCell namespaces carry immutable `vpole.cloud/tenant-id`, `resource-group-id`,
`isolation-scope-id`, `runtime-cell-id`, and `deployment-target-id` labels (all under `vpole.cloud/`).
Workload pod templates and Services additionally carry `resource-type`, `resource-id`, and
`resource-deployment-id`. WebService, Redis, PostgreSQL, and Function reconciliation propagate
these identities from persisted placement. Generated selectors use concrete resource/deployment
IDs rather than names or deployment generations. A resource's `Name` is immutable during its
lifetime, but deletion and recreation can reuse that name with a new ID. The new instance must
not match the previous instance's workload selectors or inherit its durable bindings.

Every RuntimeCell namespace has two owned NetworkPolicies before any workload is applied. They deny
all ingress and all egress, except DNS queries to the `kube-dns` pods in `kube-system`. Reconciliation checks the persisted tenant, cell, target, and namespace
and repairs the baseline before applying a workload or positively scaling a Function revision. A baseline or deployment
policy that already matches is not written again; any difference, also in a field that Pole does not know, is repaired.
A failed policy write is a retryable reconciliation failure, never a Ready claim. The baseline selects all
pods in the cell, including pods created later by other controllers. Workload policies select stable tenant/cell/deployment ID labels, so sharing an
IsolationScope or RuntimeCell never grants traffic between resources.

Provider-owned exceptions are narrow: a Public WebService permits only the configured
ingress controller source to its numeric pod target port; its ACME HTTP01 solver policy
permits that same source to solver-labeled pods on port 8089. Functions permit the configured
gateway source to their Agent port 8080. PostgreSQL permits same-deployment replication on
5432 and, for CloudNativePG mode, the configured operator source on 5432 and 8000. Missing
sources fail closed. Policy ownership labels and independent deployment-generation/target-
configuration revisions fence retries and source rotations. A bounded recovery scan selects
Applied deployments for verification after five minutes; the existing outbox, claim, and retry
path re-applies the same desired generation and logical resource revision. Ready RuntimeCells
are likewise checked for baseline repair after five minutes, including empty cells. This is
scheduled repair, not an immediate revocation or convergence guarantee.

A RuntimeCell keeps its generation and stays usable while it is checked. New, changed and failed cells
block their workloads. A failed check is repeated after 30 seconds and again after 60 seconds; the third
failure in a row makes the cell `failed`, about 1.5 minutes after the first one, or about 3 minutes when the
Kubernetes API hangs until each attempt times out. Until then the cell API still reports `ready`, together with the
failure code and the time of the next attempt. The cell fails at once when its namespace or a baseline policy belongs to
someone else, or when its target was removed or disabled. Every deployment, policy write and Function start also
checks the namespace and the baseline itself, so a cell that is being checked opens nothing on its own.

WebServices default to `Private`. A Private service has no public hostname reservation,
Ingress, or public endpoint, and its pods remain behind the RuntimeCell ingress deny rule.
Choosing `Public` requires a public ingress source and resolved ingress configuration on
every selected target. Switching a service from Public to Private removes its public Ingress
and revokes both the application and HTTP01 policy allowances; switching back reserves a
public hostname before applying the public deployment. A target-source change is picked up
by the bounded reconciliation scan, which closes an obsolete allowance before reporting a
missing replacement source.

Egress is opened in the same way. Each deployment has a `pole-egress-{deployment}` policy with the
ports its own pods use between themselves and the
[network destinations](deployment-targets.md#network-destinations) its provider needs. A resource
connection also opens egress from each source deployment to the destination's pod port, and a managed
PostgreSQL database opens it from its owner to the cluster. Everything else, including the internet,
the node network and other namespaces, is denied.

`internetAccess` on a web service or Function App adds
[public IPv4 addresses](deployment-targets.md#network-destinations) to its egress policy. It is off by default.
All revisions of a Function App share one policy, which is open while the active or the pending revision needs it.
Turning it off therefore takes effect at the next check of the deployment after the new revision becomes active, usually
within about six minutes and later if that check fails. If the new revision fails, the access stays open, because the
active revision still has it. A web service rollback keeps the current value, so an old release cannot reopen the internet.

A new policy is created without rules. A second write adds them after the deployment was read again, so a create that
arrives after a deletion never opens traffic. The workload is applied only after both writes. A deletion closes the
policies of the deployment, confirms the baseline of the namespace and then removes them, each with its exact UID and
version. It does not wait for pods: a policy without rules adds nothing to the baseline, which also covers a pod that is
still stopping. A baseline that cannot be confirmed for now is retried.

Closed policies can stay behind in three cases. They allow nothing, and they go with the namespace:

- The runtime cell has failed or is being deleted, or its namespace or a baseline policy belongs to someone else. The
  deletion then finishes without the removal and logs the reason.
- A late create of a deployment that is already deleted is not followed by its removal: vPole stops, the answer to the
  create is lost, the check after it fails, or Kubernetes refuses the removal.
- The deployment was deleted by a version that did not remove policies yet.

The agreed IaC-facing address is `(tenant, resource type, normalized name)`, represented as
`kind + name` (or `kind/name`); typed reference fields may omit the kind. Group and isolation
scope remain ownership/admission constraints, not name qualifiers. Providers enforce naming
uniqueness in their own collections; this change does not introduce a name-resolution API or
claim that every existing provider has completed naming alignment. Internal references and
runtime selectors retain IDs. Human-readable names remain available in resource metadata.
PostgreSQL operator resources propagate the labels through `inheritedMetadata`.
