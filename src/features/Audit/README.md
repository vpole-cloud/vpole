# Audit log

Audit owns two logs: who changed which resource, when, and which fields changed.

- The **tenant log** holds changes to a tenant's resources. Handlers append through
  `AppendTenantAuditRecord`, or `AppendTenantAuditRecords` for a batch; Admins and Owners read the tenant history and every member reads
  resource timelines (see [Reading records](#reading-records) for the permissions).
- The **platform log** holds platform operations: compute and storage profiles, deployment
  targets, credential rewraps, users, tenants and quotas. Handlers append through
  `AppendPlatformAuditRecord`; only platform administrators read it. See
  [Platform log](#platform-log).

Both contracts are provider-owned and append inside the same Mongo transaction as the mutation,
so a rolled-back or retried mutation leaves no record and a committed change leaves exactly one.

## Recording a mutation

Each feature contributes one `TenantAuditActions` singleton: a namespace such as
`pole/web-service` and its actions (`pole/web-service.updated`). Every action declares its
visibility (`ResourceReaders` or `Administrators`) and the fields whose old and new values may be
stored. All other changed fields are stored by name only. The catalog is validated at startup:
malformed identifiers, duplicate namespaces and actions outside their owner's namespace fail
the host.

`AppendTenantAuditRecordRequest` carries the tenant, action, an explicit actor, one to eight
subjects and the changes. The first subject is the resource the record belongs to; deployment,
token or hostname actions add a second subject (for example `pole/resource-deployment`) so a
timeline can name the exact deployment. A deployment has the name of its resource. Records written before this rule
name it by its deployment target ID, which the console never shows to a tenant. The contract
rejects a call outside a transaction and throws on invalid input, which aborts the caller's
transaction.

A GitOps creation can write two records: `created` when the resource is prepared and `updated`
when applying its configuration and placements changes a recorded field. They are separate steps, and only
the second knows the placements. A GitOps actor is the source and its run
(`AuditSourceTypes.GitOpsRun`).

Managed services record their accepted changes the same way:

| Namespace               | Actions                                                                                                                             | Values stored                                                                                    |
| ----------------------- | ----------------------------------------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------ |
| `pole/redis`            | `created`, `updated`, `deletion-requested`, `restored`, `erasure-requested`, `purged`                                               | `storage.sizeGb`, `storage.profile`, `computeProfile`                                            |
| `pole/postgresql`       | `created`, `updated`, `deletion-requested`, `restored`, `erasure-requested`, `purged`, `password-changed`, `connection-string-read` | `instances`, `storage.sizeGb`, `storage.profile`, `computeProfile`, `version`, `replicationMode` |
| `pole/function-app`     | `created`, `updated`, `redeployed`, `deletion-requested`, `invocation-retried`, `run-started`                                       | `image.tag`, `computeProfile`, `scaling.minInstances`, `scaling.maxInstances`                    |
| `pole/seaweedfs`        | `created`, `updated`, `deletion-requested`, `restored`, `erasure-requested`, `purged`, `credentials-read`                           | `mode`, `storage.sizeGb`, `storage.profile`, `computeProfile`, `metadata`                        |
| `pole/seaweedfs-bucket` | `created`, `deletion-requested`, `restored`, `erasure-requested`, `purged`, `credentials-rotated`, `credentials-read`               | `version`                                                                                        |

Tags, Function environment variables, Secret references, handlers (including their triggers),
resources and the other scaling settings are recorded by name only. Compute profiles are compared
by ID and recorded by display name, so renaming a profile is not a change. A rejected or aborted
request and a repeated deletion record nothing. An `updated` record is written only when at least
one field changes: an accepted update that changes none (an identical API request, the first
GitOps configuration of a Redis, PostgreSQL or SeaweedFS resource, or a GitOps repair of server-owned
placement settings such as the replica count) re-applies the deployment without a record. The
GitOps run history keeps the fields a repair restored. A retried invocation adds a
`pole/function-invocation` subject named by its ID. Restoring a PostgreSQL backup into a new
cluster is recorded as `pole/backup-policy.restore-requested` (see below); the restore target
writes no `created` record of its own.

A SeaweedFS instance records only tag changes as `updated`; its `metadata` value is `embedded`,
`dedicated-postgresql` or `existing-postgresql`. Bucket records name the bucket first and its
instance second, so they appear on the instance's timeline. `erasure-requested` names the user
who ended the time to restore. Retention records the final `purged` of a bucket or an instance
with the `pole/seaweedfs-retention` system actor, once the data is gone; a retried purge records
nothing. Redis and PostgreSQL record the same, with `pole/redis-retention` and `pole/postgresql-retention`. Revealing the administrator or a bucket credential and rotating a bucket key are visible
to administrators only; the record and the read commit together, so a failed record returns no
credential.

Tenant structure, connections, Secrets and backups are recorded the same way:

| Namespace                      | Actions                                                                                                                             | Values stored                                                                                                                                     |
| ------------------------------ | ----------------------------------------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------- |
| `pole/resource-group`          | `created`, `updated`, `deletion-requested`, `isolation-scope-created`, `isolation-scope-deletion-requested`, `runtime-cell-retried` | `operation`                                                                                                                                       |
| `pole/resource-deployment`     | `retried`                                                                                                                           | `operation`                                                                                                                                       |
| `pole/domain-zone`             | `created`, `deleted`                                                                                                                | `domain`, `label`                                                                                                                                 |
| `pole/resource-connection`     | `created`, `deletion-requested`                                                                                                     | none                                                                                                                                              |
| `pole/secret`                  | `created`, `updated`, `rotated`, `deleted`, `bound`, `binding-updated`, `detached`                                                  | `version`                                                                                                                                         |
| `pole/backup-destination`      | `created`, `deleted`                                                                                                                | `endpoint`, `bucket`, `prefix`                                                                                                                    |
| `pole/backup-policy`           | `created`, `updated`, `deletion-requested`, `backup-requested`, `restore-requested`, `archive-forgotten`                            | `schedule`, `suspended`, `retentionDays`, `destination`, `targetName`, `storageGiB`, `computeProfile`, `storageProfile`, `backupId`, `targetTime` |
| `pole/telemetry-destination`   | `created`, `updated`, `deleted`                                                                                                     | `endpoint`, `protocol`, `tls`                                                                                                                     |
| `pole/telemetry-binding`       | `set`, `removed`                                                                                                                    | `delivery`, `signals`                                                                                                                             |
| `pole/telemetry-group-default` | `set`, `removed`                                                                                                                    | `delivery`, `signals`                                                                                                                             |

Isolation scopes and runtime cells have no page of their own, so their records name the group
first and the scope (`pole/isolation-scope`) or cell (`pole/runtime-cell`, named by its namespace)
second; they appear on the group's timeline. A group's description and tags are recorded by name
only. A deletion request for a group or scope that is already deleting records nothing, and the
request is recorded once whether vPole deletes immediately or waits for its runtime cells. The
generic deployment retry names the owning resource first (by its ID when it is no longer
registered) and the deployment second. A domain zone belongs to the tenant, so its subject has no
group; platform-generated zones are never recorded. A GitOps hostname binding records the same
`pole/web-service.hostname-added` and `hostname-removed` actions as the hostname API, with the run
as the actor, once for each hostname its ingress write changes. Automatic work never records: runtime cell reconciliation and deletion progress,
group finalization and placement fences.

A connection record names its source and destination resources (once for a loopback), each in the group
the connection stored for it, and then the connection. The connection subject records the source's group
and the destination's as an additional group, so it appears on both resource timelines while the
connection itself is visible only to readers of both groups. A connection
suspended, opened again or removed because its resource is deleted, restored or purged records nothing;
nor does a repeated deletion request. A connection that a restore cannot open again is recorded as
`deletion-requested` by the user who restored the resource.
Secret records never hold values, key names or key mappings: `version` is the only stored value (0
for a declared secret whose values are not supplied yet), and a changed purpose, key names or key
mappings is recorded by field name. Binding actions name the consumer after the Secret; a consumer
that is no longer registered is named by its ID. `binding-updated` is a GitOps change to the key
mappings of an existing binding. The lifecycle of a provider-managed credential (its creation,
rotation and release by the owning resource), consumer reference admission, GitOps adoption of an
existing binding and the cleanup of an unregistered consumer's bindings record nothing, and neither
does detaching a binding that is already gone. A user's binding to a shareable managed credential is
recorded like any other.

A backup policy, its source resource and its destination always share one resource group, and
policy records name the source, so they appear on its timeline (for example a PostgreSQL
resource's Activity); policy configuration records also name the destination. A destination's
credential Secret and keys are recorded by field name only, and a policy's destination is
recorded by its name. A destination update never changes stored data, so it is exempt. A restore
names the source, the new target resource (same type and group, named as requested), the names of the
compute and storage profiles that it gets, and the policy, which is named by its ID once deleted; it is recorded when vPole accepts the request, and
a later failure stays visible in the backup operation. A forgotten archive names its source,
possibly already deleted, and its destination. Idempotent replays of manual backups and restores,
unchanged policy updates, repeated deletion requests and the automatic retirement of a policy whose
source is deleted record nothing.

A telemetry destination's headers and certificate are recorded by field name only, without the Secret or
key they use. Repeating its current settings records nothing.

A telemetry binding record names the resource first and a group default record names the group first. The new
destination follows as a subject of its own group, so it is redacted for a reader who cannot see that group; the
changed `destination` field has no value. Cleanup after a deleted resource or group records nothing.

Tenant access is recorded with `Administrators` visibility:

| Namespace                   | Actions                                               | Values stored                   |
| --------------------------- | ----------------------------------------------------- | ------------------------------- |
| `pole/tenant-member`        | `role-changed`, `removed`                             | `role`, `resourceGroupRoles`    |
| `pole/tenant-invitation`    | `created`, `updated`, `resent`, `revoked`, `accepted` | `role`, `resourceGroupRoles`    |
| `pole/private-access-grant` | `created`, `revoked`                                  | `user`, `endpoint`, `expiresAt` |

Members and invitations belong to the tenant, not a group, and are named by email. Updating an
invitation without changing its roles only issues a new link, so it is recorded as `resent`. The
accepting user is the actor of `accepted`, whose record also names the member and, when the
acceptance adds them, their roles; an existing member keeps their roles and none is stored. Deleting a
resource group records `updated` for a pending invitation that loses a role and `revoked` for one left
without any, with the actor `pole/resource-group-deletion`. `resourceGroupRoles` stores only the group
roles that ended or were granted, by group ID; a list of more than 14 ends with the number of the rest. Invitation
tokens and their hashes are never stored. Unchanged roles, the last-Owner refusal, stale revisions,
repeated acceptance and the realtime session, invitation preview and onboarding endpoints record
nothing. A grant record names the target resource (by its ID once no longer registered) and then
the grant, named by its endpoint; the granted user is stored by ID. Revoking a revoked grant
records nothing. Private Access session issue, redemption, closure and cleanup stay in the
feature's own `PrivateAccessAudit` records. They expire with the same retention as audit records:
Audit exposes `AuditRecordExpiry` in its contracts, and a TTL index removes them at
`ExpiresAtUtc`.

GitOps sources requested through the API are recorded with `ResourceReaders` visibility:

| Namespace            | Actions                                                                                                        | Values stored                                                                                |
| -------------------- | -------------------------------------------------------------------------------------------------------------- | -------------------------------------------------------------------------------------------- |
| `pole/gitops-source` | `created`, `updated`, `deleted`, `paused`, `resumed`, `sync-requested`, `retry-requested`, `preview-confirmed` | `branch`, `manifestDirectory`, `pollIntervalSeconds`, `prune`, `run`, `intent`, `repository` |

A source belongs to the tenant, not a group, and is named by its repository display URL, so its
records appear in the tenant history. A retry names the run it retries, and a confirmed preview
its intent and the run it starts; a relocation also records the repository before and after.
Idempotent replays of creation, Sync, Retry and confirmation, unchanged policies, pausing a paused
source with no work in flight, deleting a deleted source and creating a preview record nothing.
Pausing a paused source that still has a run or pending request stops that work and is recorded. Runs of the source are the
automation actor of the changes they make in other features.

Source delivery is recorded with `ResourceReaders` visibility:

| Namespace                         | Actions                                          | Values stored                                   |
| --------------------------------- | ------------------------------------------------ | ----------------------------------------------- |
| `pole/git-provider-connection`    | `connected`, `deleted`                           | `account`, `accountType`, `repositorySelection` |
| `pole/source-repository`          | `linked`, `removed`                              | `repository`, `branch`                          |
| `pole/source-build-configuration` | `created`, `updated`, `deleted`, `build-started` | `dockerfile` (name only), `branch`, `commit`    |

These records belong to the tenant, not a group, and name each subject by its technical name. A
completed GitHub setup records `connected` with the user who confirmed it in the console. Completing setup for an installation already linked to the tenant records only the changed
fields; repeating setup with no such change records nothing. GitHub tokens, setup state and webhook payloads are never recorded. A Dockerfile change is
recorded by field name only. A manual build records the branch and commit it builds; build
progress, recovery and promotion are not recorded. GitOps declarations of
repositories and build configurations record the source run as the actor. Repository analysis,
starting a GitHub setup, provider webhooks, rejected deletions and unchanged recipes record
nothing.

Reading a PostgreSQL connection string is an `Administrators` record written in its own
transaction, which commits before the response is sent. If the record cannot be written, the
request fails with the standard server error and the credential is not returned. The response
carries `Cache-Control: no-store`. A client that disconnects after the commit still leaves the
record, even though it never received the credential: the record means vPole disclosed it, not
that the caller read it.

Actors are a closed hierarchy:

- `AuditUserActor`: the signed-in user. Endpoints bind it with the `CurrentUser` parameter from
  `Pole.ASP.Helpers`, which returns 401 when the `sub` claim is missing.
- `AuditCredentialActor`: a tenant credential such as a WebService deployment token.
- `AuditAutomationActor`: a GitOps source or source-build configuration, with its run and, when
  known, the user who requested it.
- `AuditSystemActor`: a platform component acting without a request.

A command that several entry points share does not name its actor. It runs its writes in
`IActorCommandTransaction`, which calls `IActorTransaction` around them: `EnterAsync` before the writes and
`CompleteAsync` after them, with the command's audit entries. For a signed-in user, `CompleteAsync` appends
those entries with the user from the scope's `IActorContext`. Either call can return `ActorDeclined`; the
transaction then aborts and the command returns it. The Redis, SeaweedFS, ResourceConnections
and Secrets commands use this block; the Telemetry writes call `IActorTransaction` themselves.
The feature that owns another kind of actor registers an `IActorTransactionFactory` for it. GitOps does so for its
operations and removals, whose records name the source and run.

## What is stored

A record holds the tenant, action, time, trace and correlation IDs, subjects, actor, visibility,
changes and, for user and credential actors, the
[request context](#request-context). Values are short display strings, capped at 512 characters; a longer value is
reduced to its field name. Secret values, environment variable names and values, raw tokens and
request bodies are never stored: features record such fields by name only.

Actor emails are copied into the record and stay visible to its readers until the record
expires, even if the user later changes their address or leaves the tenant.

Records expire through a TTL index on `ExpiresAtUtc`. `Audit:RetentionDays` sets the retention
(default 365, allowed 1–3650) and applies to records written after the change. Features that keep
their own audit trail, such as Private Access sessions, use the same retention through
`AuditRecordExpiry`. Records outlive
the resources they describe, and they also outlive a deleted tenant until they expire: the
history is what explains who changed or removed it.

## Request context

Tenant and platform records of user and credential actors also keep where their request came
from. `AuditRequestContextReader` reads it from the current HTTP request when the record is
appended:

- `ClientAddress`: the connection's address after trusted-proxy processing. vPole reads
  `X-Forwarded-For` only through the proxies listed in `Network:TrustedProxies`, so a client
  cannot choose its recorded address; see the
  [installation guide](../../../docs/installation.md#proxies-in-front-of-vpole).
- `UserAgent`: the `User-Agent` header without control characters, at most 256 characters.
- `SessionId`: the identity provider's session (`sid`), only for a user actor whose token it is.
  Keycloak issues it to the console and CLI clients; credentials have none.
- `Network`: attributes of a public client address from the operator's IP databases, described
  below.

Automation, system and consumer records never get a request context, even when background work
still sees the request that started it, because their actor did not send that request.
`Audit:RecordRequestContext` (default `true`) turns recording off; records written while it is off
have none. Old records without the field read as before.

The request context is personal data. Readers with `pole/audit.administrator-records.read` (tenant
Admins and Owners) receive it in both tenant reads,
platform administrators in the platform log, and Viewers and Members get `requestContext: null` on
resource timelines. It expires with its record.

### Network attributes

`Audit:Network:Databases` lists MMDB files in priority order. Each entry has a `Path`, a `Format`
(`geoip2` for MaxMind GeoIP2/GeoLite2 and DB-IP files, `ipinfo` for IPinfo), a `Provider` name and
the `Attribution` text and `AttributionUrl` the provider's licence asks for. Startup fails on a
missing file, format or provider, or on a link that is not `http`/`https`. vPole ships and
downloads no database: the operator chooses one, accepts its licence and keeps it updated.

For a public address, every database is consulted and each attribute comes from the first
database that knows it. The attributes are a closed set: `continentCode`, `countryCode`, `country`,
`region`, `city`, `asn` (as `AS15169`), `asName` and `asDomain`, with names in English. Each
attribute holds the index of its source; a source records the provider, the database type and
build time from the file, and the attribution, so a record keeps crediting the data it used after
the files change. A database that adds no attribute is not a source. Values are plain text of at
most 128 characters.

Private, loopback, link-local, shared (`100.64.0.0/10`), documentation, benchmarking and multicast
addresses are not looked up. A file is read again when its size or modification time changes,
following symbolic links to their target; replace it atomically (write a new file, then rename it
over the old one). A missing or unreadable
file, and a failed lookup, are logged as warnings: the record is written with the attributes from
the databases that answered, or none, and the change is never blocked. Files are read into memory.

The console shows the request context when a record is opened: the address, place and network, the
client and session, and the provider, database and build date of every source. The credit of every
source stands below the list, linked when the source has an `AttributionUrl`, so it is visible
without opening a record.

## Reading records

Every page of the three histories carries `retentionDays`, the installation's `Audit:RetentionDays`. A record
keeps the expiry it got when it was written, so after a change of the setting older records can expire
earlier or later than this number says.

- `GET /api/v1/audit-records` returns the tenant history and requires `pole/audit.tenant.read`
  (Admin and Owner). It filters by `from` (inclusive) and `to` (exclusive), `actorType` with an
  optional `actorId` (a user, credential, source or component ID), and `subjectType`.
- `GET /api/v1/audit-records/resource?resourceType=…&resourceId=…` returns one resource's timeline
  and requires `pole/audit.resource.read` (every role). The type and ID are query parameters
  because type IDs contain `/`.

Both reads are tenant operations: the active tenant context comes from the caller's current
membership, so a platform administrator without a membership receives 403 and with one gets
exactly that role's access. Only callers with `pole/audit.administrator-records.read` (Admin and
Owner) receive `Administrators` records and request contexts; Viewers and Members never do.
Visibility, tenant, expiry and the selection are all applied in the database, so pages never
hold hidden records and never need filtering afterwards. An unknown resource, a hidden one and
another tenant's resource all return the same empty page, and no read returns totals.

Pages are newest first, 50 records by default and at most 200. The cursor is the last record's
time and ID, so records with the same time are neither skipped nor repeated in an unchanged
history. Records past `ExpiresAtUtc` are excluded before the TTL job removes them. The tenant
history uses its tenant-and-time index for every filter: an actor or resource-type filter is
checked against records in time order, so a rare actor over a long retention reads more of the
tenant's index than a page shows. The order is
for display: record times come from each server replica's clock and do not prove commit order.

A resource timeline follows the
[resource-group read scope](../../../docs/multitenancy.md#resource-group-read-scope): it is an
`ITenantReadScopedOperation`, and the subject `$elemMatch` requires type, ID and a group in
`ReadScopeFor(request)` on the same subject. The group is the one each record stored with the
subject when the change was accepted, so a timeline needs no resource document and outlives the
resource. A resource in a group the caller cannot read returns the same empty page as an unknown
one, and a subject recorded without a group (a tenant object such as a domain zone or a GitOps
source) has a timeline only for readers of every group. Every returned record hides its other
subjects in groups the caller cannot read: such a subject keeps its type, has no ID, name or group,
and is marked `hidden`; subjects without a group stay. A subject of several groups (a connection) also
stores its other groups in `AdditionalResourceGroupIds`: it is visible, and its own timeline readable,
only when the caller reads every one of them; the timeline filter requires that no additional group lies
outside the selection. A writer may name additional groups only for a subject that has a group, and
platform records reject them. The tenant history is a tenant-wide view:
`pole/audit.tenant.read` is Tenant-scoped, so only tenant-wide Admins and Owners read it, and it
never hides a subject.

`IX_TenantAuditRecords_Tenant_Subject_Time` still serves the scoped timeline, and the group is
checked on the fetched record. `AuditTimelineReadScopeIndexTests` measures `explain` on 2,000
records (ten resources in ten groups, 200 records each, every record also naming the next
resource), pages of 50 (each query reads one more to find the next page): every group and
selected groups that include the resource read 51 keys and documents for 51 returned, on the first
and a later page, without an in-memory sort. A resource in a hidden group returns nothing after
reading that resource's 400 records. A candidate index with `Subjects.ResourceGroupId` between the
subject ID and the time read 0 keys there and was not used for visible timelines, but each record
stores one group per subject, so it would only speed up requests for resources the caller cannot
see, at the cost of another multikey index entry per subject on every audit write. It is not
added.

The console shows the tenant history on the page Activity, hidden from Viewers and Members, and a
resource's timeline in the section Activity of its page. Function Apps have no console module yet;
their records appear in the tenant history. Each record is a sentence that opens to its details. The
page says that a record is an accepted action, never an applied one, and a field without a recorded
value is shown as "Value is not recorded". A new action needs no console change: until
`modules/audit/sentences.ts` has a sentence for it, the console shows its action ID in words with its
first subject. A successful change in the console refetches open timelines, and the newest page is read
again every minute; there is no realtime topic.

## Platform log

Platform records live in `PlatformAuditRecords`. They have no tenant, no visibility and no
resource group: every record is visible to every platform administrator. A feature contributes a
`PlatformAuditActions` singleton, a namespace and its actions with their value fields; it is
validated like the tenant catalog but separately, so a namespace may appear in both catalogs.
`AppendPlatformAuditRecordRequest` carries the action, an explicit actor, subjects and changes, and
the same limits, redaction and retention apply as for tenant records.

What is recorded:

- `pole/compute-profile`: `created` (also by the bootstrap of the default profile, as the System
  actor `pole/compute-profile-bootstrap`), `updated` and `deleted`. `pole/storage-profile`:
  `created`, `updated` and `deleted`. Making a profile the default
  also writes an `updated` record `isDefault: true → false` for each demoted default, in the same
  transaction. An unchanged update records nothing. Values fixed at creation, such as CPU, memory or
  the storage media type, appear only in `created`.
- `pole/deployment-target`: `created` (also by the bootstrap of the default target, as the System
  actor `pole/deployment-target-bootstrap`), `updated`, `network-policy-attested`,
  `credentials-rotated`, `deletion-requested` when the deletion fence is first set, `deleted` in
  the final delete transaction, and `credentials-rewrap-requested`. Connections are recorded only
  by kind and version: kubeconfigs, tokens, CA data and endpoints are never stored.
- `pole/registry-credential.rewrap-requested`. A rewrap records the requested key
  (`pole/encryption-key` subject) once, before the first credential is rewrapped; a rejected key
  records nothing. Each rewrapped credential is not recorded.
- `pole/user.created`, with the email; first and last name are recorded by name only, and
  nothing from the identity provider is stored.
- `pole/user.account-setup-requested`, when a platform administrator requests the account setup email
  again. The email sent on user creation has no record of its own.
- `pole/tenant.created`, naming the tenant and its owner, also written to the new tenant's own log
  with `Administrators` visibility in the same transaction. A personal tenant is recorded with the System actor
  `pole/personal-tenants` and the correlation ID of the user-creation event; a redelivered event
  records nothing.
- `pole/tenant.owner-recovered`, in both logs, when a platform administrator restores an Owner: it
  names the tenant and the promoted member or the Owner invitation, with the previous role (none
  for a new invitation) and the stated `reason`; replacing a pending invitation adds the group roles
  it offered and an `invitation` change from `Pending` to `Replaced`. A recovery for a member who already is an
  Owner is recorded in the platform log only, with the reason and no role change. An existing
  member who accepts a recovery invitation has the role change in `pole/tenant-invitation.accepted`.
- `pole/tenant-quota.updated`, in both logs, with the old and new value of each changed limit
  (`unlimited` when absent). Identical limits record nothing. A stored limit that is no longer in
  the quota catalog is recorded by name only.

`GET /api/v1/platform/audit-records` returns the platform history with the same filters, paging
and cursor as the tenant history. Its route group requires a platform administrator and has no
tenant context. The history uses the time index for every filter. The console shows it on the
Activity page of the administration area, only to platform administrators.

`GET /api/v1/platform/audit-records/people` returns the user ID and the latest recorded email of every
user with an unexpired platform record, the one with the latest record first, for the filter "Who" of that
page. It returns at most 200 people and says when there are more. It names nobody who is not in the records,
so it is not a list of all users, and it has the same requirement as the platform history. The query groups
the whole log, so it has a time limit of 5 seconds; when it fails, the page keeps its records and its other
filters.

## Endpoint coverage

Every mutating endpoint must declare its audit behavior with `.WithAuditActions(...)` or
`.WithoutAudit(reason)` from `Pole.ASP.Helpers`. `AuditEndpointCoverageTests` composes the
production host and fails on undeclared endpoints, unknown actions or stale allowlist entries.
`AuditEndpointAllowlist` may list endpoints whose recording is still planned, each with its issue.
It is empty: every mutating endpoint is declared.

## Verification

- `Audit.Tests`: catalog validation, record factory limits and redaction, BSON shape and settings.
- `Audit.Tests.Integration`: commit, abort, failure rollback, transaction retry, indexes, paging
  with equal times, visibility, expiry, tenant isolation, filters and the query plan of every read.
- `tests/Pole.Tests.Integration/Audit`: endpoint coverage over the composed host, and the read API
  for every role, platform administrators, tenant isolation, validation and deleted resources.
- `src/api/frontend/src/modules/audit` and `ui-tests/activity.spec.ts`: console states, paging,
  refetch, tenant and role switches, layout, and the platform activity view.
- Platform records: `PlatformAuditRecordReadApiTests`, `ComputeProfileAuditTests`,
  `StorageProfileAuditTests`, `DeploymentTargetAuditTests`, the rewrap tests of deployment
  targets and container registries, `UserControlPlaneTests`, `PlatformTenantAuditTests` and
  `TenantOwnerRecoveryTests`.
- `tests/Pole.Tests.Integration/WebServices/WebServiceAudit*Tests`: WebService actions through
  the API and mediator, actor types, secret markers, idempotent token revocation and records
  surviving deletion.
- `RedisAuditTests`, `PostgresIntegrationTests.Audit_*` and `PostgresCredentialReadHttpTests` in the
  feature integration suites, and `FunctionAppIntegrationTests` and `FunctionInvocationApiTests`
  centrally: managed-service actions, rejected and repeated requests, values, secret markers, the
  credential-read visibility, `no-store` header and forced write failure.
- `ResourceGroups/ResourceGroupAuditTests`, `RetryResourceDeploymentTests`, `DomainZoneApiTests`,
  `GitOps/ResourceGroupGitOpsAuditTests`, `DomainZoneGitOpsTests` and `HostnameBindingGitOpsTests`:
  tenant-structure actions, unchanged and repeated requests, GitOps actors and lifecycle removal.
- `SecretIntegrationTests.Accepted_secret_changes_*`, `ResourceConnectionMutationIntegrationTests`,
  `GitOps/SecretDriftTests`, `FunctionDriftTests`, `ResourceConnectionPlanningTests` and
  `ConnectionLifecycleGraphTests`: Secret and connection actions, refused and repeated requests,
  stored documents free of values and key names, consumer timelines, cascades and GitOps actors.
- `BackupAuditTests` and `BackupApiTests.Retained_placement_*` in `Backups.Tests.Integration`, and
  `GitOps/BackupPolicyDeclarationTests` centrally: backup actions, values, refused, unchanged,
  replayed and automatic requests, credential references and GitOps actors.
- `TelemetryDestinationApiTests` in `Telemetry.Tests.Integration`: destination actions, values, refused
  and unchanged requests, and stored documents free of Secret references.
- `Tenants/TenantAccessAuditTests`, `PrivateAccess/GrantPersistenceTests` and
  `PrivateAccessGrantApiTests.Revoke_*`: member and invitation actions, the accepting actor,
  unchanged, refused and repeated requests, stored documents free of invitation tokens, and grant
  records outside the session audit.
- `GitOps/GitOpsSourceAuditTests` and `RepositorySourceApiCoreTests.Retry_*`: source actions, the
  requesting user, replays, unchanged policies, repeated pause and delete, and preview confirmation.
- `GitProviders/GitProviderApiTests`, `SourceBuilds/SourceBuildApiTests` and
  `GitOps/WebServiceSourceDeliveryTests.BuildOwned*`: connection setup and relinking, repository
  link and removal, configuration and manual build actions, rejected and unchanged requests, and
  GitOps actors.
- `GitOps/RedisDriftTests`, `PostgresDriftTests`, `FunctionDriftTests` and the
  `*LifecycleRuntimeProgressTests`: GitOps actors, no records for no-op runs or rolled-back
  steps, and one `deletion-requested` record per accepted removal.
