# Service backups

Backups owns backup destinations, policies, manual backups and restores for tenant services. A service provider implements execution, catalog access and recovery for its resource type. The PostgreSQL provider uses CloudNativePG and the Barman Cloud plugin. Its destination is an existing S3-compatible bucket controlled by the tenant.

## Configure a destination and a policy

Create a tenant Secret containing the S3 access key ID and secret access key. Use the same resource group and isolation scope as the source service. Configure a destination with the HTTP(S) endpoint origin, bucket, prefix, Secret name and the two key names. The endpoint has to be reachable from the control plane for catalog reads and from the workload target for backups and recovery. The platform operator has to list its address as the `backup-storage` [network destination](../../../docs/deployment-targets.md#backup-storage) of the target; otherwise WAL archiving, backups and recovery cannot connect. The control plane reaches a private address only if a CIDR destination lists it. Object storage can be on a shared private network. An endpoint reachable only inside the workload cluster is covered by [#113](https://github.com/vpole-cloud/vpole/issues/113).

Creating the destination through the API binds the selected keys to that destination with `BackupStorage` usage in the same transaction. For GitOps, declare a `SecretBinding` with `usage: BackupStorage`, the matching `BackupDestination` consumer, and mappings for its credential keys. The purpose-specific grant permits the control plane to use these keys for that destination. Workload access uses a Secrets-managed Kubernetes projection on the source target. Both paths resolve the currently authorized Secret version. Rotate values through the existing Secret version operation. A failed catalog read, revoked grant or unreadable metadata produces an error on the affected source. A successful empty list means no completed copies were found.

Workload credential rotation is asynchronous: Secret projection and Barman's short credential cache
must converge. WAL status reflects the new credentials after a subsequent archive attempt.

Create one policy per source service, selecting an authorized destination, a five-field UTC cron schedule and the provider's retention setting. PostgreSQL expresses retention in days. CNPG runs scheduled base backups even during Pole downtime. Pausing the schedule leaves WAL archiving, manual copies and active retention running. Setting a new destination on the policy creates a separate archive; previously completed copies remain selectable through their original archive. After source deletion or destination replacement the owner manages cleanup of retired archives.

`BackupName` in the Domain is the one name rule of destinations and policies: a technical name of at most 30 characters.
The API, the console and manifests accept the same names. A name is unique in its tenant for each of the two kinds and never changes.

## Commands

`Backups.Application/Commands` holds one command for each change of a destination or a policy: `CreateBackupDestination`,
`ConfigureBackupDestination`, `DeleteBackupDestination`, `CreateBackupPolicy`, `ConfigureBackupPolicy` and
`DeleteBackupPolicy`. A command names its resources; the Mediator authorizes those names, and the handler changes exactly
the resources that were authorized. It never looks a name up again. GitOps sends the commands with the actor of its
operation and the IDs of its accepted plan. The API sends the same commands with the actor of the user, so both refuse the
same things. Starting a backup, restoring and forgetting an archive are not commands: they are single operations of a user.

- **A destination and the binding of its keys are created together.** A user needs `pole/backups.write` in the group and
  `pole/secrets.write` for the Secret. Keys without a value are refused by their names. A command from Git binds nothing,
  because the repository declares the `SecretBinding`; a user cannot ask for that.
- **A destination never changes.** The same values change nothing. Another value is refused with the name of its field,
  because archives point to the storage.
- **A policy can move to another destination.** The move starts a new archive. The old copies stay in the old storage
  without retention, and the first new copy waits for the schedule.
- **No deletion erases copies.** A deleted policy stops after its running copies, and its archive stays. A destination
  cannot be deleted while an archive uses it. If both are removed from Git, the removal of the destination stays blocked
  until its archives are forgotten.
- **No access key leaves the Secret.** Results, audit records, events, plans and errors contain the names of keys only.

The plan of a Git source warns when a policy is removed (`BackupsStop`) or moves to another destination
(`BackupCopiesStayAfterMove`, `BackupWaitsForSchedule`). The texts are in the console, in `modules/backups/texts.ts`.
One commit can add a destination and move a policy to it. The plan accepts it without a check of the new destination. The run
creates the destination, then checks the database again and that both are in one group and isolation scope
(`destination-in-another-scope`). A refused policy keeps its destination and archive. A policy that no source manages yet
cannot be adopted in the same plan, because a run adopts before it creates (`destination-not-created`): the first commit adds
the destination, and the policy is adopted with the second one.

Day fields follow Pole's shared cron semantics. A field covering every possible day is unrestricted;
when both day-of-month and day-of-week are restricted, either match schedules the run. The PostgreSQL
provider expands these fields and normalizes Sunday to `0` before adding CNPG's seconds field. This
preserves the same schedule despite the operator parser's different treatment of wildcard syntax.

## Durable execution

Policy changes and manual commands commit their work request to the transactional outbox with
the document mutation. Consumers run the tenant-scoped workflow after commit. A continuation
commits its next attempt and another work request together; its consumer schedules a Hangfire
job when the attempt is in the future. The jobs call the same claimed workflow.

A minutely Hangfire recovery job requests at most 100 due policies, 100 due operations and 100 due archive observations,
including expired claims. It recovers lost delivery or enqueue without a polling hosted service.
Duplicate delivery uses the same operation-derived native identity and restore creation receipt.
Completed operations cannot claim execution again. Stored trace and correlation metadata follow
consumer delivery, delayed jobs and recovery. Diagnostics include work and tenant identity plus
the exception type and stack, excluding native response bodies and credential values.

CNPG and Barman continue to own the physical schedule, WAL archiving and active-archive retention.

## Tenant API

Routes are under `/api/v1/backups` and require an authenticated tenant selection through `X-Pole-Tenant-ID`.
Reads require `pole/backups.read` (every role). Creating or changing destinations and policies and
requesting a manual backup require `pole/backups.write`; deleting a destination or policy requires
`pole/backups.delete` (both Member and above). Restoring requires `pole/backups.restore` and
forgetting an archive requires `pole/backups.archives.forget` (both Admin and Owner). Platform
administrators have no tenant access without a membership.

Destinations follow the [resource-group read scope](../../../docs/multitenancy.md#resource-group-read-scope):
the list filters by `ReadScopeFor(request)`, reads, updates and deletes target the destination through
`BackupDestinationGroupLocator` (404 `backups.not-found` outside the scope, 403 for a missing permission
in its group), and creation is authorized in the requested group plus `pole/secrets.write` on the
credential Secret it is granted. The locator is also registered as the named type
`pole/backup-destination` for Secret bindings. A destination's group is part of its immutable identity.
Policies, archives and operations each store the group that authorizes them, and it never changes. A
policy is created in its source resource's group: the body names the source by kind and name, so the
command is authorized through that primary target (`ITenantResourceByKindOperation`; the source's own
404 when it is hidden or missing, 400 at `service.kind` for a kind no feature registered) with
`pole/backups.write` on the destination as an additional target. The source must be registered in the destination's group,
so the policy's group is both. Updating a policy also needs write access to the destination it names.
An archive's group is its placement's (`Placement.ResourceGroupId`), copied from the source when the
policy first created it, and an operation stores its archive's group in the same transaction. Lists of
policies, archives and operations filter by `ReadScopeFor(request)`; reading, changing, stopping and
running a policy go through `BackupPolicyGroupLocator`, catalog reads, restores and forgetting go
through `BackupArchiveGroupLocator`, and a single operation through `BackupOperationGroupLocator`. A
hidden policy, archive or operation is the same `backups.not-found` 404 as a missing one. Because the
group is stored, a retired archive and the history of a stopped policy stay visible to the same
callers after the policy or source is gone. A restore creates the new resource in its archive's group,
the group the restore was authorized in, and the PostgreSQL provider rejects a recovered cluster
elsewhere as an identity conflict.

`IX_BackupOperations_Tenant_Group_Created` (`TenantId`, `ResourceGroupId`, `CreatedAt` desc, `_id`
desc) serves operation history for callers who see only some groups; callers who see every group keep
`IX_BackupOperations_Tenant_Created`. `BackupOperationReadScopeIndexTests` measures `explain` on 4,000
operations (four tenants, ten groups, 100 per group and tenant), pages of 50 (each query reads one more
to find the next page):

| Scope      | First page: returned / keys / docs | Next page: returned / keys / docs |
| ---------- | ---------------------------------: | --------------------------------: |
| All groups |                       51 / 51 / 51 |                      51 / 52 / 52 |
| Two groups |                       51 / 52 / 51 |                      51 / 53 / 52 |
| One group  |                       51 / 51 / 51 |                      50 / 51 / 51 |

Before the group index a selected-groups page scanned the tenant's operations newest first and fetched
each until the page filled (one group of ten: 500 keys and documents for 50 results); before the
redundant `CreatedAt` upper bound in the cursor filter, every later page rescanned from the newest
operation (101 for the second page of all groups). Policy and archive lists are unpaged per-tenant
lists filtered by group after the tenant prefix and need no group index.

| Method      | Route                             | Result                                                                             |
| ----------- | --------------------------------- | ---------------------------------------------------------------------------------- |
| GET, POST   | `/destinations`                   | List or connect destinations                                                       |
| GET         | `/destinations/{id}`              | Inspect a destination                                                              |
| PUT, DELETE | `/destinations/{name}`            | Confirm the values of a destination, which never change, or disconnect it          |
| GET, POST   | `/policies`                       | List or create policies                                                            |
| GET         | `/policies/{id}`                  | Inspect a policy                                                                   |
| PUT, DELETE | `/policies/{name}`                | Change the destination, schedule and retention of a policy, or stop it             |
| GET         | `/archives`                       | Discover current and retained archive identities for the selected tenant           |
| DELETE      | `/archives/{id}?confirmed=true`   | Forget a retired archive and release its credential placement                      |
| GET         | `/archives/{id}/backups`          | Fetch completed provider backup IDs and completion times directly from the catalog |
| POST        | `/policies/{id}/runs`             | Request a manual backup                                                            |
| POST        | `/archives/{id}/restores`         | Confirm a restore from a selected copy or to a timestamp                           |
| GET         | `/operations`, `/operations/{id}` | Inspect durable execution history and progress                                     |

A creation names what it uses: a destination its `resourceGroup`, `isolationScope` (without it the default one of the
group) and the Secret in `credentials`, a policy its database in `service` (`kind` and `name`) and its `destination`. A new
policy is not suspended unless the request says so. A change has to say it: without `suspended` it is refused, because
leaving it out would start a paused schedule. A creation and a change answer the ID and the revision.

A read by ID returns an `ETag`. A change or a deletion sends it as `If-Match`, and another current version answers 412
`backups.version-changed`; without the header the current version changes.
A field that the resource cannot change is refused: 400 when the request does not know it, and 422
`backups.destination-field-fixed` with its name for another value of a destination.

Manual backup and restore commands include an `idempotencyKey`. Retrying the same command returns its original operation. Reusing a key with different parameters produces a conflict. Runtime history and manual operations do not participate in GitOps drift detection.
The operations list returns `items` and `nextCursor`, ordered newest first by creation time and ID.
Use `after` for the next page and `pageSize` (default50, maximum200). Each page remains tenant-scoped;
new operations do not shift older pages. The console distinguishes last successful base-backup time, WAL archiving health and the next scheduled execution.
When an applied schedule is currently observed as enabled but has no future operator timestamp,
Pole calculates its expected next run from UTC cron. A native readiness/health pause, failed observation
or interrupted claim leaves the next run empty while retaining the historical applied revision. Native scheduled-backup history is separate from this health read:
each observation consumes at most 200 Kubernetes objects/events and fifteen seconds. It saves a paged
LIST checkpoint, then follows WATCH changes using the opaque resource version. Expired versions start
a new backfill; accepted history, checkpoint and continuation commit together. Backfill finalization
and source removal interrupt missing running history in bounded batches. A temporary native outage
keeps observation retryable. The live S3 catalog remains authoritative for completed copies.

Changing destination or deleting a policy first suspends the old native schedule. Pole keeps the old
WAL plugin attached while a post-suspension snapshot/WATCH still reports physical base backups or
manual commands remain unfinished. The exact archive, policy revision and publisher fence authorize
the later plugin switch/removal. Ordinary retirement continues observing already submitted copies.
Forgetting archive metadata requires the committed quiescence receipt and finished commands; it never
lists the whole native history synchronously.

This is bounded observation of the operator. CNPG can already have passed its suspension check and
publish a child Backup after Pole's snapshot. Configuration changes use an asynchronous handoff;
the receipt describes the observed native set rather than a transactional scheduler acknowledgement.
Catalog availability and the verified outcome of a restore remain separate signals.

Destination and policy changes from the API or GitOps, and manual backup, restore and
archive-forget requests from the API, append at most one tenant audit record in the same
transaction. Unchanged updates (including every destination update), idempotent replays and
repeated deletions record nothing. Policy records name the source resource, so they appear on its
Activity timeline; credential references are recorded by field name only (see the
[Audit README](../Audit/README.md)).

## PostgreSQL restore

A caller with `pole/backups.restore` in the selected tenant confirms the archive, target and new resource name. Supply exactly one of `backupId` and `targetTime`. A backup ID restores the consistent state at the end of that specific copy. A timestamp includes an explicit UTC offset and supports microsecond precision. The provider checks for a suitable base backup before requesting WAL replay to the selected time. An absent WAL segment or an unreachable target is a failed restore. Recovery succeeds after the new primary reaches the target and is ready.

Restore creates a separate PostgreSQL resource on the source DeploymentTarget, subject to placement, storage and quota admission. Its single owner connection string uses the SQL superuser `postgres` and database `postgres`, with a fresh managed password. It also recovers customer databases and roles. The recovered resource starts under manual ownership and can be explicitly adopted by GitOps later
through preview → adopt without replacing its managed password or recovery origin.

The provider decides which names the new resource can have (`IBackupProvider.ValidateRestoreName`). PostgreSQL applies
[the rule of a new cluster](../Postgres/README.md#workload-model), and the request returns `422`
(`backups.invalid-restore-name`) with that rule as its title.

### Restore profiles

A restore creates a new placement on the retained target, so its compute and storage profiles must be available
now. An archive keeps a short description of the source's profiles from the time the archive was created: ID and
name, requested CPU and memory, media type and performance tier. `GET /archives` returns it, also after a profile
is deleted.

- Without `computeProfileId` or `storageProfileId`, the new resource gets the original profile.
- When an original profile is deleted, disabled, closed to the tenant or otherwise not selectable, the request
  returns `422` (`backups.restore-profile-required`). Its `computeProfile` and `storageProfile` flags name the
  profiles to choose. Pole never picks a replacement.
- A chosen profile can be smaller than the original one. It must pass the same checks as for a new resource. A
  service that cannot run with a runtime class, such as PostgreSQL, rejects such a compute profile
  (`backups.restore-runtime-class-unsupported`).
- The volume size, the profile's size limits and quotas apply as usual.

The request is checked before it is accepted. Creating the resource repeats the check and locks the profiles, so
a profile that is deleted in between fails the operation. Replaying an `idempotencyKey` with other profiles is a
conflict.

Retained archive access uses its destination registration, deployment placement and authorized storage credentials. With this metadata intact, the original PostgreSQL workload and its administrator Secret can be deleted before listing copies or restoring. Deleting a policy preserves the archive and its customer-owned files. The backup list reads metadata on demand and has no persisted duplicate in Pole.

CloudNativePG, the Barman Cloud plugin and their CRDs must be installed on the selected target. The lab exercises the supported combination against S3-compatible storage. [Barman Cloud plugin](https://cloudnative-pg.io/plugin-barman-cloud/docs/usage/) · [CNPG recovery](https://cloudnative-pg.io/docs/1.30/recovery/)

A caller with `pole/backups.archives.forget` can forget an inactive archive by sending
`DELETE /api/v1/backups/archives/{id}?confirmed=true` after its policy reconciles and previously submitted
operations finish. Pole removes the catalog and restore entry and releases the credential placement when
no other archive uses it. S3 objects remain at the original endpoint under the owner's control.

Restore requests can set `storageGiB` to provision a larger volume. The archive response includes the
last observed source volume size, which is the minimum allowed size. This is useful when the source
grew between Pole observations.

CloudNativePG 1.30 evaluates `ScheduledBackup` in the operator's local time zone. Run the operator
in UTC (the stock image default) to execute Pole's UTC schedules.

## GitOps and request examples

`BackupDestination` and `BackupPolicy` are independent declarations. A policy resolves its service and
destination by tenant identity and can be owned by another source than the service. The
[backup snapshot](../GitOps/examples/backups/manifests) declares storage-key metadata, the explicit
`BackupStorage` grant, destination and policy for an existing PostgreSQL service. Secret values are
supplied outside Git. Sync and no-op verification do not include catalog reads or manual operations.

For an archive ID returned by `GET /api/v1/backups/archives`, send one of these bodies to
`POST /api/v1/backups/archives/{id}/restores` with the selected tenant header:

```json
{
    "idempotencyKey": "restore-reviewed-copy",
    "name": "orders-copy",
    "backupId": "20261113T020000",
    "computeProfileId": "6745d2f0c1a4b8e3f0a1b2c3",
    "confirmed": true
}
```

```json
{
    "idempotencyKey": "restore-reviewed-time",
    "name": "orders-at-time",
    "targetTime": "2026-11-13T02:15:00.123456+02:00",
    "confirmed": true
}
```

A successful request returns the durable operation. Follow its ID through `GET /operations/{id}`.
Reuse the same idempotency key after an unknown response for the same reviewed command. An accepted
command followed by a read failure is still accepted. A selected copy can disappear after listing;
missing copies and unreachable times are explicit failures, never substitutions of another target.

Mongo validators freeze the four owned document formats independently of runtime mappings. Execution
variants require their own receipt/backup IDs and claims; PITR time uses BSON document representation
with ticks. Schema validation and index migrations are separate. No catalog copy is stored in Mongo.
