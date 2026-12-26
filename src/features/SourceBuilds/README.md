# Source Builds

Source Builds owns build configurations and immutable-input jobs. Configuration and job APIs are
scoped by `X-Pole-Tenant-ID`; job history can be filtered by configuration or WebService ID even
after those resources are removed. Manual Build is the only queue entrypoint. It resolves the current
application branch once, then persists the immutable SHA, executable Dockerfile, configuration and
repository revisions, and a monotonic build generation. Repository identity does not contain analyzer
candidates or recipes; analysis is an optional authoring aid.

Configurations and builds follow the WebService they build for. Reading configurations and jobs
requires `pole/source-builds.read` and reading build logs `pole/source-builds.logs.read` (Viewer and
above). Creating or changing a configuration and starting a build require `pole/source-builds.write`;
deleting a configuration requires `pole/source-builds.delete` (Member and above).

## Resource-group scope

A configuration stores its WebService's `ResourceGroupId`, which WebServices returns from
`AdmitSourceBuildWebService` inside the creation transaction, over HTTP and from a GitOps declaration
alike. A manual build copies the group of its configuration into the job, and queue admission rejects a
job whose group differs from the admitted WebService's. Neither group changes afterwards, so the
history of a deleted WebService stays visible to the same readers.

Every operation is authorized by the Mediator pipeline. Creating a configuration names the WebService
as its primary target (`pole/web-service`, field `webServiceId`), so a hidden or missing WebService is
`web-services.not-found`. Updating, deleting and starting go through `SourceBuildConfigurationGroupLocator`
(`source-builds.configurations.not-found`), and reading a job or its logs through
`SourceBuildJobGroupLocator` (`source-builds.jobs.not-found`): a hidden configuration or job is the same
404 as a missing one. Both lists are read-scoped: they show only readable groups, the job page and its
total share one filter, and a caller without a readable group gets the 403.

Configuration and job events carry the stored group. The `source-builds` realtime topic is group-scoped
by `pole/source-builds.read` and subscribed per WebService through its `pole/web-service` locator; each
hint uses the group of its event, also after the WebService is gone.

`IX_SourceBuildJobs_Tenant_Group_CreatedAt` (`TenantId`, `ResourceGroupId`, `CreatedAtUtc` desc) serves
the job history for callers who see only some groups; callers who see every group keep the tenant
prefix. `SourceBuildJobReadScopeIndexTests` measures `explain` on 4,000 jobs (four tenants, ten groups,
100 per group and tenant) with pages of 20:

| Scope      | Page 1: returned / keys / docs | Page 3: returned / keys / docs | Total: keys / docs |
| ---------- | -----------------------------: | -----------------------------: | -----------------: |
| All groups |                 20 / 1000 / 20 |                 20 / 1000 / 20 |           1001 / 0 |
| Two groups |                   20 / 21 / 20 |                   20 / 61 / 20 |            201 / 0 |
| One group  |                   20 / 20 / 20 |                   20 / 60 / 20 |            101 / 0 |

Without the group index a selected-groups page and its total scanned and fetched all 1,000 of the
tenant's jobs (1000 keys and 1000 documents for 20 results). Configuration lists are unpaged per-tenant
lists filtered by group after the tenant prefix and need no group index.

Configurations have immutable tenant-unique technical names. Recipe updates require the expected
revision. A no-op creates no revision or event, and GitOps reconciliation never schedules a build.
Git-owned recipe changes go through the managing source. WebServices explicitly select build image
ownership at creation: accepted configuration waits in `AwaitingFirstArtifact` until a verified artifact
is promoted; no starter image or premature workload activation is used.

## Builds of one WebService

`ReadWebServiceSourceBuilds` and `FindWebServiceSourceBuilds` give WebServices the builds of one service, newest first
from any position or by ID. Both check `pole/source-builds.read` in the service's group for the current caller and
return `SourceBuildsNotReadable` without it.

A job stores the first line of its commit message, at most 200 characters, and when the build itself began and ended.
`BuildFinishedAtUtc` does not include the deployment of the image. All three are optional: jobs stored without them stay
readable.

## Application layout

Execution groups queue admission and claims in `Execution/Queueing`, repository preparation in
`Execution/Workspace`, and container tooling in `Execution/ContainerBuild`. Job state and promotion
operations remain in `Execution`; log capture and persistence live together in `Logs`.

## Integration boundary

Source Builds owns the contribution contracts used by target adapters. WebServices implements
`AdmitSourceBuildWebService` to fence its own eligible target inside a Source Builds transaction,
and adapts its deletion event to `CleanupSourceBuildConfigurations`. The cleanup capability and
Mongo filters remain Source Builds-owned; the adapter never reads Source Builds collections.
This follows the platform contribution pattern without coupling Source Builds to target features.
Configuration creation and queueing rely on transactional admission rather than an earlier
existence check that can become stale before the write.

## WebService deletion

Deleting a WebService rejects queued, running, or deployment-waiting builds with HTTP 409
(`source-builds.web-service-has-active-jobs`). Failed and succeeded jobs do not block deletion.
An inactive configuration can remain in place: users need not remove it before deleting the service.

The deletion transaction writes the WebService lifecycle first, then checks tenant-scoped active
jobs before requesting deployment deletion. A rejection rolls back lifecycle, quota, and outbox
changes. Build admission writes the same active WebService document in the job/outbox transaction.
This serializes admission against deletion through the technical `PlanningFence`; existing target
business and active revisions stay unchanged. The first manual configuration binding accepts the
prepared service's configuration atomically. Concurrent stale mutations can return the usual update
conflict. Configuration creation uses the same owner boundary to avoid orphan configurations.

Deleting a configuration while a live WebService remains bound to it returns HTTP 409
(`source-builds.configurations.in-use`). Deletion of the workload and its owner cleanup remain
available; removing a configuration cannot leave an immutable image binding stranded.

Once deleting, the service rejects build admission even while its configuration still exists.
After deployment cleanup, the existing finalizer deletes the service and writes
`WebServiceDeletedEvent` atomically through the outbox. A WebServices event consumer calls the Source Builds-owned cleanup contribution, which deletes only
configurations matching the event tenant and service ID. Duplicate delivery is harmless. Jobs are
never deleted by this consumer, so completed build history remains queryable.

## Execution and promotion recovery

Mongo claims assign a worker ID and monotonically increasing attempt with a two-minute lease.
A heartbeat renews it every twenty seconds using Mongo time. The recovery scan finds queued jobs
and expired pre-promotion attempts; it never takes over a live attempt or rebuilds a deploying or
terminal job. Recovery reuses the job's original SHA and recipe. Each attempt pushes a distinct tag,
and stale attempts cannot persist progress or promote an artifact.

After artifact verification, the worker checks current repository access again without resolving a
new SHA. Promotion transactionally fences the repository, connection, tenant, configuration generation,
job attempt and target image binding. Promotion also requires the original repository ID, SHA, image
reference and verified digest; receipt replay cannot substitute different artifact provenance. Artifact state, placement activation, release, promotion receipt,
job transition to `Deploying`, and outbox commit together. Crash replay returns the original release;
an outdated build cannot overwrite a newer generation or configuration.

## End of a deploying build

A job in `Deploying` waits for its release. The WebServices consumer `CompleteSourceBuildOnDeploymentConsumer`
reports how the release ended through `CompleteSourceBuildJobOnDeployment`, and only a job that is still in
`Deploying` with this release changes:

- the deployment succeeded: the job succeeds;
- the deployment failed for good: the job fails with `WebServiceDeploymentFailed`;
- a newer change replaced the release, for example new replicas or the next build: the job fails with
  `ReleaseSuperseded`. The built image can still run as part of the newer release.

A release reports its end only once, so the consumer repeats a failed delivery after 2, 10 and 30 seconds. A repeated
delivery changes nothing when an earlier attempt was already stored. After the last attempt the message goes to the
RabbitMQ queue `CompleteSourceBuildOnDeployment_error`, like the failed messages of other consumers, and the job stays
in `Deploying` until an operator moves the message back to `CompleteSourceBuildOnDeployment`.

While the deployment repeats a temporary failure, the job keeps waiting and blocks the deletions above. A redeploy
of the WebService replaces the release and so ends the job.

## Retained build output

Source Builds owns a separate `SourceBuildLogs` capture for each claimed job. Capture state is
independent of job status and target apply: `Completed` means the capture closed, including a failed
build, and never establishes deployment success or workload readiness. Archives, recipes, command
arguments, environment maps, Docker config and raw infrastructure exceptions are not emitted by the
capture. Fixed system messages and BuildKit stdout/stderr are saved while the process runs.

`SourceBuildLogs` configuration defaults to `MaxBytes=1048576`, `MaxEntries=2048`,
`MaxEntryBytes=4096` and `RetentionDays=7`. Supported ranges are 4096–4194304 bytes,
16–4096 entries, 256–8192 bytes per entry (within the total cap), and 1–30 days. Limits are validated
at startup and snapshotted per capture. The retained UTF-8 prefix stops growing at either size or
entry count; `Truncated` is explicit and both process pipes continue draining.

The worker renews a two-minute writer lease every thirty seconds. Single-document CAS writes fence
tenant, WebService, job, writer, revision and lease, keep monotonically ordered sequence ranges, and
accept identical duplicate appends without duplication. Ordering reflects serialized capture arrival,
not an exact interleaving of two OS pipes. Recovery runs every minute in batches of at most 100,
seals expired leases as `Interrupted`, and clears expired output while retaining cursor metadata.
Reads enforce retention immediately, even before cleanup. Restart preserves a saved prefix; an
interrupted capture does not schedule jobs. Execution recovery uses its separate lease and preserves
the retained output prefix rather than overwriting a closed capture. Storage failure leaves
an explicit unavailable/interrupted prefix and does not change build outcome or block pipe drainage.

Log readers use `GET /api/v1/source-build-jobs/{id}/logs?webServiceId={id}&afterSequence={n}`.
The persisted job verifies resource ownership, so history remains readable after configuration or
WebService deletion. A response contains at most 32 entries and 64 KiB of text, stable next/last
sequences, capture state, retention and truncation. Ahead cursors return 400; callers never silently
reset them. Browser cancellation affects that read alone, while Builds and Operations share one
plain-text viewer with follow/pause, cursor reconnect and a bounded 256 KiB/512-entry tail. A build
deep link can read an older exact job outside the recent-build page.

Per-invocation redaction runs before persistence and handles known registry username/secret,
combined credentials, common Base64, URL and JSON forms, including values split across reads.
Sanitizer carry is bounded; oversized known inputs disable raw capture with an explicit message.
This is not perfect sanitization of arbitrary application output or arbitrary encodings. Application
logs can contain other sensitive data, and authorized readers should treat captured output accordingly.

## Audit

Creating, updating, deleting a build configuration and starting a manual build write a tenant audit
record in the transaction of the change. The configuration subject carries the group the configuration
stored, so its timeline follows the WebService's read scope. A recipe change records the `dockerfile` field name, never
its content. A manual build records its branch and commit. GitOps declarations record the source run
as the actor. Rejected deletions, unchanged recipes, build progress, recovery and promotion record
nothing. See the [tenant audit log](../Audit/README.md) for the catalog.

## Validation

`SourceBuildDeletionTests` covers active-build rejection with rollback, deletion-window admission,
final deletion/outbox, duplicate cleanup, tenant isolation, retained history, and concurrent
queue/deletion. Existing SourceBuild API and WebService lifecycle tests exercise HTTP and
finalization boundaries. These integration tests require the Mongo replica-set fixture.
