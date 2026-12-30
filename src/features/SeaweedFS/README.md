# SeaweedFS

SeaweedFS is a tenant-owned S3 service. Creating an instance provisions its own master, volume server, filer and private S3 gateway on one deployment target in the selected isolation scope. Each instance has an independent bucket namespace and administrator credential.

## Provisioning

An instance has a tenant-unique name. `SeaweedFSName` in the Domain is the only name rule: a technical name of at most 30 characters that begins with a letter and ends with a letter or digit. REST, declarations and the Mongo schema accept the same names; `SeaweedFSNameRuleTests` checks them against one table. The name stays reserved until the purge of a deleted instance has finished.

The target needs the SeaweedFS operator and its bucket, IAM and maintenance CRDs, a compute profile without a runtime class and a storage profile with a dynamically provisioned Delete-reclaim storage class. Configure the target network source `seaweedfs/operator` with the controller's namespace and pod labels. Replicated deployments with dedicated metadata also need CloudNativePG and the `postgres/operator` network source. The pinned versions, chart digests and isolated acceptance commands are in the [Kubernetes lab guide](../../../infrastructure/kubernetes-lab/seaweedfs.md).

The Pole target credential needs read, create, update and delete access to the managed Seaweed, Bucket, S3Identity, S3Credentials, S3Policy, S3PolicyBinding and AdminScript resources in workload namespaces. It also needs the usual Secret, pod, NetworkPolicy and PVC permissions, plus read access to storage classes and PVs to verify reclaim. Dedicated metadata uses a CNPG Cluster. Existing metadata uses CNPG DatabaseRole and Database objects and a short-lived PostgreSQL connection check.

| Mode                             | Filer metadata                                     | Workload pods | Persistent storage requested for a volume disk of S GiB |
| -------------------------------- | -------------------------------------------------- | ------------: | ------------------------------------------------------: |
| Single node                      | Embedded filer store                               |             4 |                                               S + 2 GiB |
| Replicated, dedicated PostgreSQL | Three synchronous CNPG instances                   |            15 |                                              3S + 6 GiB |
| Replicated, existing PostgreSQL  | A private database and login on a selected cluster | 12 additional |                                   3S + 3 GiB additional |

Single-node mode depends on its worker and disk. Replicated mode spreads each component across three distinct Kubernetes worker hosts, writes two copies of object data and synchronously commits filer metadata. Recovery requires an available synchronous PostgreSQL quorum, persistent disks and sufficient free space to rebuild the lost copies. The table counts physical provisioning. Two-copy data and repair headroom reduce usable S3 capacity.

Replicated mode defaults to a dedicated CNPG cluster. Choose an existing, eligible PostgreSQL cluster on the same target to reuse capacity. Pole checks tenant ownership, availability and synchronous HA when creating the instance, and the caller needs `pole/postgres.write` in the cluster's resource group, which may differ from the instance's. It provisions a database and login for the filer, grants the filers network access and protects the dependency until final purge. The cluster owner retains responsibility for the PostgreSQL service. The metadata choice is fixed for the lifetime of the SeaweedFS instance.

## Shared commands

`SeaweedFS.Application/Commands` holds what a user and a repository can both ask for, in the
[layout of Redis](../RedisServices/README.md#shared-commands).

| Command              | Sent by                                            | Result                                                                      |
| -------------------- | -------------------------------------------------- | --------------------------------------------------------------------------- |
| `CreateSeaweedFS`    | `POST /seaweedfs`                                  | An active instance. It takes both steps below in one transaction.           |
| `PrepareSeaweedFS`   | GitOps, `Prepare` phase                            | The instance, its registration, administrator key and an inactive placement |
| `ConfigureSeaweedFS` | `PUT /seaweedfs/{name}`; GitOps, `Configure` phase | Tags applied, metadata database claimed, placement active                   |
| `DeleteSeaweedFS`    | `DELETE /seaweedfs/{name}`; GitOps removal         | The instance is deleted but retained, its connections are suspended         |
| `RestoreSeaweedFS`   | `POST /seaweedfs/{name}/restore`                   | A deleted instance is active again, with its connections                    |
| `EraseSeaweedFS`     | `POST /seaweedfs/{name}/erase`                     | A deleted instance and all its buckets are erased now                       |

The body of `POST /seaweedfs` has the shape of a `SeaweedFSService` declaration: the resource group, the placement, the
storage profile and an existing metadata cluster are names. Buckets and credentials belong to a user only and keep the ID;
`ResourceCommandBoundaryTests` lists their endpoints as its exception.

It differs from Redis in these points:

- A command can name an existing PostgreSQL cluster. That name is a second target: a user needs `pole/postgres.write` in the
  group of the cluster. The handler claims the database by the ID that was authorized, and for GitOps by the ID of the
  accepted plan. It never looks the name up again, and it refuses a plan without an ID.
- Postgres accepts only a consumer whose placement is active, so the claim belongs to the activation. An activation must
  therefore name the cluster. A change of tags does not, and needs no permission on it. A user activates an instance with
  `PUT` when its repository source was detached between the two phases.
- The administrator key is encrypted before the transaction starts, and stored in it.
- Only tags can change after creation, so `ConfigureSeaweedFS` reserves no quota. A `PUT` may repeat `mode`, `storage`,
  `placement.computeProfile` and `metadata.postgresCluster`; another value gets 422 `seaweedfs.fixed-after-creation` with
  the `field`. An unknown profile name gets the same answer.
- A deletion keeps the data, the quota and the name until the purge, and the placement stays applied with a closed
  gateway. An instance that was only prepared never ran, so its purge is due at once.
- Only a user can restore, until the stored deadline. After it, or when the instance is not deleted, the answer is 409
  `seaweedfs.restore-unavailable`.
- Only a user can erase, with the permission to delete. The command moves the stored deadline to now, and the retention job
  does the rest, so there is one way to erase. It is allowed for an instance that Git removed: the run of its source waits
  for the same end. An instance that is not deleted gets 409 `seaweedfs.erase-unavailable`, and a repeated request changes
  nothing.

`GET /seaweedfs/{id}` returns the ID and revision as `ETag`. The change, the deletion, the restore and the erasure accept it in `If-Match` and answer
412 `seaweedfs.revision-changed` when the instance has another revision by then, or was replaced by another one with its
name. The console always sends it. A user who saves the tags that the instance already has changes nothing: no revision,
event or audit record, but the version and the ownership of Git are still checked. So a repeated `PUT` does not restart a
failed deployment that Pole no longer retries: change the tags, or retry the deployment. Starting a prepared instance is
recorded even with the same tags.

`DELETE` also closes the instance's connections, so a user confirms them first, as
[for Redis](../ResourceConnections/README.md#deletion-confirmation): `GET /seaweedfs/{name}/deletion` lists them and returns
the `confirmation`, and `DELETE` takes it as `confirmedConnections` or answers 409 `seaweedfs.connections-not-confirmed`.
They are [suspended](../ResourceConnections/README.md#suspended-connections) until the restore, which opens them again and
returns as `lostConnections` those whose endpoint no longer exists. The purge deletes them. Repeating a deletion answers 202
again and moves no deadline.

`SeaweedFSCommandParityTests` compares both routes. `SeaweedFSDeletionTests` does it for the deletion and covers its
connections. `SeaweedFSCommandTests` covers the refusals and the choice of the cluster.

## GitOps

A repository source can own an instance through the `SeaweedFSService` kind. Group, placement, mode, compute, storage and metadata are fixed at creation; tags are the managed configuration. The console and API reject manual tag, delete and restore requests for a Git-owned instance. Buckets, their credentials and rotation remain manual. Removing the declaration starts the same retained deletion as the console. The schema is in the [repository contract](../GitOps/docs/repository-contracts.md#seaweedfs-object-storage).

## Buckets and access

Create a bucket in the Buckets section of the instance; each bucket has a page of its own there. Its workload Secret contains `accessKey` and `secretKey`. Bind the Secret to the workload, which requires `pole/secrets.managed-bindings.write` (Admin, Owner) because the credential is provider-managed, and declare a ResourceConnection to the instance's `s3` endpoint on TCP 8333. Rotation creates a new credential version. Clients using static credentials must pick up the projected version. Managed bucket keys are private to a bucket. Revealing the administrator credential or a bucket credential requires `pole/seaweedfs.credentials.read`, and rotating a bucket credential requires `pole/seaweedfs.credentials.rotate`; both belong to Admin and Owner, who also manage native IAM. Extra native permissions belong to the administrator.

An authorized Private Access grant permits local access using `pole forward seaweedfs/<instance-name>`. Use the forwarded S3 URL with path-style addressing. The grant authorizes network access. S3 authenticates the caller using its own credentials.

## Metrics and rollouts

Every component serves Prometheus metrics at `/metrics`: master on port 9324, volume on 9325, filer on 9326 and the S3 gateway on 9327 (`SeaweedFSMetrics`). Only the [telemetry collector](../../../docs/deployment-targets.md#telemetry-collector) can reach these ports, and the operator is told not to create `ServiceMonitor` objects for them.

A replicated instance needs three nodes that match its compute profile. Its gateways may not share a node, so with exactly three nodes a rollout that starts a new pod first never finishes. The operator leaves the rollout strategy to Kubernetes, which does exactly that. `SeaweedFSGatewayRollout` therefore sets the gateway Deployment to stop one pod before it starts the next, and the operator keeps that setting. A rollout leaves two gateways serving. `SeaweedFS.Tests.Kubernetes` checks both behaviors on a cluster.

## Resource-group read scope

SeaweedFS follows the [resource-group read scope](../../../docs/multitenancy.md#resource-group-read-scope). Instances are the group-owned roots; buckets have no group of their own and belong to their instance's group. An instance's group never changes, and a bucket never moves to another instance: every replacement goes through `SeaweedFSReplacements`, which rejects either change.

- `GET /` declares `ITenantReadScopedOperation`. `SeaweedFSQueries.PageAsync` takes `ReadScopeFor(request)`, narrowed by the optional `resourceGroupId`, and items and `TotalCount` use one `ForReadScope` filter ordered by the tenant-unique name. `GET /capacity` also declares the read scope; any group with `pole/seaweedfs.read` suffices.
- Changes, deletions, the list of connections before a deletion, restores and erasures declare `ITenantResourceByNameOperation<SeaweedFSService>`. Instance reads and the administrator credential declare `ITenantResourceByIdOperation<SeaweedFSService>`, and so do the nested bucket routes (list, create, delete, restore, erase, credentials and rotation), which target the parent instance. `SeaweedFSGroupLocator` answers 404 `seaweedfs.not-found` with `seaweedFSId`, or `resourceName` for a name, outside the scope, before any bucket lookup; a role without the permission in the instance's group gets the standard 403.
- Creation declares `ITenantResourceGroupByNameTarget`. With existing metadata PostgreSQL it also declares the cluster, by its name, as an additional target (`pole/postgresql`, write), because the claim adds a database and login to that cluster: a hidden cluster is `postgres.not-found` and a missing `pole/postgres.write` is 403.
- `AddSeaweedFSAuthorization` registers the permission set and the locator, also under the resource type `pole/seaweedfs`, so a connection can name an instance. The locator finds an instance by ID and by name; a deleted instance keeps its name until its purge has finished. Reconciliation, GitOps, retention and search paths stay tenant-scoped. The `seaweedfs` realtime topic is group-scoped: subscribers need the read permission in the instance's group, and hints carry it.

The list uses the partial index `UX_SeaweedFS_Tenant_Name` and no group index was added. Measured with 20 tenants of 1,000 instances in 20 groups (page skip 20, limit 20): an all-groups page reads 40 keys and 20 documents and its count is a covered count scan (1,001 keys, no documents). A selected scope of three groups reads 261 keys and documents for the page and 1,000 for the count; one group 781 and 1,000; an empty scope 1,000 and 1,000. The previous `Name`, `_id` order needed an in-memory sort of all 1,000 documents even for all groups; listed instances reserve their name, so `Name` alone is unique and the index orders the page. Members of selected resource groups use such a scope; a partial `TenantId`/`ResourceGroupId`/`Name` index would reduce three groups to 42 keys and 20 documents per page and 151 keys for the count. `SeaweedFSReadScopeContractTests` applies the shared API contract, and `SeaweedFSRoleMatrixTests` uses seeded instances and buckets.

## Retention and cleanup

Deleting an instance suspends its connections and closes its S3 gateway during reconciliation. Deleting an individual bucket disables its managed identity and applies an explicit deny policy. Pole retains the data, names and quota until cleanup succeeds. The disks count toward the [storage quota](../../../docs/quotas.md#storage) that all services of the tenant share, so a deleted instance can prevent new databases during its retention. Privileged operations performed directly on the native service can modify or destroy these data.

`DeletedResources:Retention` in Pole.Server configuration says how long deleted data is kept, for every kind of resource that keeps it. It defaults to seven days and must be positive. It replaces `SeaweedFS:DeletionRetention`: a server that still sets the old key ignores it and uses the default, so move the value to the new key. Pole stores the deadline when deletion is requested, so a new value applies only to later deletions. Restore the instance or bucket before that deadline to reopen access, also through the instance's connections. Secret bindings of an instance stay until its purge. Once purge begins, Pole waits for the operator, storage provisioner and any claimed metadata database to finish cleanup before releasing capacity and the name.

"Erase now" (`POST /seaweedfs/{name}/erase`, and `POST /seaweedfs/{id}/buckets/{bucketId}/erase` for one bucket) ends that time early. Nobody can undo it. The answer comes at once, and the erasure starts with the next run of the retention job, within about a minute. An instance takes all its buckets with it, also one that was deleted earlier and still had time left. The same happens at the normal deadline of the instance. Every kind of request refuses an outdated version: a repeated request that sends the version from before the first one gets 412, or 409 `seaweedfs.revision-conflict` for a bucket, so read the resource again. While the instance is deleted, a single bucket cannot be erased.

An instance purge first deletes each bucket through the operator. If the instance is broken and bucket finalizers cannot complete within `SeaweedFS:NativeCleanupTimeout` (one hour by default) after the deletion deadline, Pole stops waiting: it removes the bucket, identity, credential and policy objects without their finalizers and deletes the instance and its volumes. The Delete reclaim policy, required at provisioning, destroys the remaining data. Deleting a single bucket on an active instance always waits for the operator. The UI exposes the deadline and revision-checked operations. The reconciler can move the placement while a request runs; Pole then makes up to three attempts before it answers 409, and every attempt checks the revision that the client sent, if the request has one. Native bucket reconciliation and cleanup share a per-bucket distributed lock and re-read durable lifecycle intent under that lock, so a delayed reconciliation cannot recreate a purged bucket after its name is released.

The tenant API is rooted at `/api/v1/seaweedfs` and uses `X-Pole-Tenant-ID`. Reads require `pole/seaweedfs.read` (Viewer). Creating, changing and restoring instances and buckets require `pole/seaweedfs.write`, and deleting or erasing them requires `pole/seaweedfs.delete` (both Member). Lists, placement, search and health expose resource metadata. The credential endpoints return values only on an explicit reveal. Accepted changes, reveals, key rotations and retention purges are written to the tenant audit log ([Audit](../Audit/README.md)); a reveal returns its credential only after its record commits.
