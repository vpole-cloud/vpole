# Deployment targets

The DeploymentTargets feature owns the connection to the one Kubernetes cluster that an installation of Pole manages: its
encrypted credentials, observed health and workload configuration. It also decides whether the cluster may accept new
workloads.

This page describes the module: its data, API, contracts and events. The behavior behind them, including bootstrap,
connection security, NetworkPolicy attestation and two-phase deletion, is explained in
[Deployment targets](../../../docs/deployment-targets.md).

## Owned data

| Collection                                        | Content                                                                  |
| ------------------------------------------------- | ------------------------------------------------------------------------ |
| `DeploymentTargets`                               | The only cluster, with its connection, health and workload settings.     |
| `DeploymentTargetSettings`                        | A single document that names the default target.                         |
| `DeploymentTargetReferences`                      | Which records of other features use a target. It blocks unsafe deletion. |
| `DeploymentTargetPublicBaseDomainAdmissionFences` | A single document that serializes changes of public base domains.        |

The unique index `UX_DeploymentTargets_OnlyTarget` lets `DeploymentTargets` hold one document. A request, a bootstrap or
a second replica that comes later is refused by the database. The base domain cannot change while a domain zone still
references the target.

The module does not place workloads. [ResourceGroups](../ResourceGroups/README.md) owns runtime cells and namespaces,
and [ResourceDeployments](../ResourceDeployments/README.md) stores the target chosen for each workload.

## API and tenant boundary

All data in this module is platform-wide. No document has a tenant ID, and every tenant shares the same target.

Platform administrators manage the target. `POST` returns `409 deployment-targets.cluster-already-connected` when a
cluster is connected, and the connected cluster cannot be deleted. These routes need no tenant context:

```http
GET    /api/v1/platform/deployment-targets
POST   /api/v1/platform/deployment-targets
GET    /api/v1/platform/deployment-targets/{id}
PUT    /api/v1/platform/deployment-targets/{id}
DELETE /api/v1/platform/deployment-targets/{id}
PUT    /api/v1/platform/deployment-targets/{id}/network-policy
PUT    /api/v1/platform/deployment-targets/{id}/credentials
POST   /api/v1/platform/deployment-targets/{id}/validate
POST   /api/v1/platform/encryption/deployment-target-credentials/rewrap
```

Tenants have one read-only route, the state of the cluster:

```http
GET /api/v1/cluster
X-Pole-Tenant-ID: <tenant-id>
```

It requires `pole/deployment-targets.read`, which every tenant member has, including members of selected resource
groups only. It returns `acceptsWorkloads`, `publicAccess`, `publicBaseDomain` and `networkPolicy`, and never the
cluster identity, connection, health details or network sources. During a pause it still returns public access, because
existing services keep their hostnames, but not the cause. `networkPolicy` is then `null`, which means unknown: its
value would reveal the cause.

No other tenant request, response or problem names the target. An architecture test checks the OpenAPI document for it.

## Contracts for other features

`DeploymentTargets.Contracts` publishes these groups of operations:

- **Lookup** returns a target by ID, or the default target. It also returns disabled targets, so that existing
  placements stay addressable.
- **Admission** decides if a new workload may use a target. It does not apply to a workload that already runs there; see
  [the pause](../../../docs/deployment-targets.md#pause-of-new-applications). Without an explicit target ID it succeeds only when exactly
  one target is eligible; otherwise the caller must ask for a choice. Separate operations cover public ingress and
  domain reservations.
- **Planning and fences** let a caller read a target and confirm inside its own Mongo transaction that the target has
  not changed. GitOps declarations, placements and observation writers use them.
- **References** register or remove the use of a target in the owner's transaction. Runtime cells, compute profiles,
  storage profiles, domain zones, and Private Access sessions and gateways register references.
- **`DeploymentTargetConnectionRules`** says whether Pole itself may connect to an address that a tenant chose: a public
  one, or one that a [CIDR destination](../../../docs/deployment-targets.md#backup-storage) lists with its port. Use it for
  every such connection, at the moment of connecting.
- **`IKubernetesClientProvider`** supplies the Kubernetes client of a target. `GetForCleanupAsync` also works for a
  disabled target, and its callers may remove only resources they own.

Admission rules depend on the reference owner. A compute profile can reference a target before its NetworkPolicy
attestation. A storage profile can also reference a target that does not accept workloads yet; the target must be
enabled and not marked for deletion. Private Access requires attested enforcement, and the isolation override is not
enough for it.

## Events and audit

`DeploymentTargetCatalogChangedEvent` (`pole.deployment-targets/v1/deployment-target-catalog-changed`) carries the
target ID and revision. It is stored in the outbox in the same transaction as the change. Validation publishes it only
when the observed health or capabilities differ from the stored ones.

The module consumes its own event to send [realtime notifications](../Realtime/README.md): the platform topic
`deployment-targets`, and the tenant topics `deployment-target-eligibility`, `compute-eligibility` and
`storage-eligibility`. Tenant notifications contain no target data.

Administrative changes are written to the platform [audit log](../Audit/README.md) under `pole/deployment-target`.
Connection secrets and server addresses are never recorded. Validation is not audited.

## Configuration

| Setting                                      | Default   | Meaning                                                  |
| -------------------------------------------- | --------- | -------------------------------------------------------- |
| `DeploymentTargets:ValidationTimeoutSeconds` | `15`      | Time limit for one cluster probe, from 1 to 120 seconds. |
| `DeploymentTargets:Bootstrap:*`              | See below | Creates the first target when no target exists.          |

See [bootstrap](../../../docs/deployment-targets.md#bootstrap) for the bootstrap settings. Pole does not start with
invalid settings.

Every Kubernetes client of Pole has these fixed limits:

- The headers of an answer must arrive within 30 seconds, also for watches and logs.
- After that, an answer may bring no data for at most 15 seconds. Its total time is not limited, so a long list that
  arrives slowly can finish.
- Open watches and pod logs have no limit after the headers, because they may be quiet for a long time.

A call that reaches a limit ends with a `TaskCanceledException` that contains a `TimeoutException`. Callers treat it as
temporary and try again.

## Tests and limitations

- Tests are in `tests/Pole.Tests.Integration/DeploymentTargets`. They cover the API, bootstrap, connection security,
  admission, reference fences, credential rewrap, audit and the client cache.
- The platform API cannot change the default target.
- Health is not checked on a schedule. It is updated when a target is created, when its credentials are rotated, and by
  the `validate` route.
- The web console manages the one cluster of an installation. With several targets it says so and offers no changes.

Related documentation: [workload placement](../../../docs/workload-placement.md),
[envelope encryption](../../../docs/envelope-encryption.md), [Compute profiles](../ComputeProfiles/README.md),
[Domains](../Domains/README.md) and [Private Access](../PrivateAccess/README.md).
