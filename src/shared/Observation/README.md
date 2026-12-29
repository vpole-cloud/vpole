# Demand-driven observation lifecycle

`Pole.Observation` contains the execution mechanics shared by runtime observation and platform
storage discovery. It has no dependency on feature projects, Kubernetes models, SignalR, Mongo,
provider selectors or serialized integration events. It is not a monitoring/history service.

## Ownership

- `ObservationCoordinator<TKey,TContext,TOwner>` scans durable demand, bounds active owners,
  cancels obsolete work, and releases ownership with a bounded cleanup token.
- `ObservationOwner` consumes source transitions separately from native sampling. Positive hints
  coalesce; only one sample runs at a time, and hints arriving during a sample cause one trailing
  sample. Source loss persists its fence before cancellation, without waiting for a native GET.
  A sample that finds another binding withdraws the source; the next hint tries the same source again,
  at the latest the 30-second confirmation, unless the watch reported a loss or another source.
  It returns after a [normal end](../../../docs/observability.md#end-of-an-observation) and throws
  `ObservationFailedException` with the failed part after a failure.
- An observation that ended by itself soon after its start waits before it starts again
  (`ObservationPolicy.RestartInterval`, counted from its previous start). The coordinator remembers this in memory, so
  each server makes its own attempts. "By itself" means that nobody stopped it and that it still had its lease when it
  released it; a release that fails counts too. Another context, or a context that was gone in between, ends the wait.
  A waiting observation holds no lease and takes no place of the maximum number of sources.
- `IObservationCoordination` and `IObservationSession` are feature adapters. A workload adapter
  owns placement/generation and native controller identity, but not the deployment revision, which a
  periodic verification raises without a change of the workload; a storage adapter owns target
  connection versions and the complete StorageClass/PV/PVC inventory. Adapters also own metrics.
- `ObservationReadBudget` is one process-wide budget used by native HTTP reads and initial LISTs.
  It checks cancellation after noncooperating reads and includes queue time in the deadline.
  A read of many resources first takes one of its own two places, so it never holds the whole budget.
- `ObservationWakeup` is a local optimization. Durable demand remains authoritative after restart
  or when the request and the owner execute on different API replicas.

Subscriptions originate from active visible UI interests. Final unsubscribe/expiry stops ownership;
continuous metrics, dashboards, history and alerts belong to the monitoring stack. Storage discovery
is platform-admin scoped and covers the target inventory, including PVCs across namespaces.

## Transactional adapter

`Pole.Database.Observation.MongoObservationStore<TContext,TControl,TDemand,TSnapshot>` implements the
shared Mongo protocol using concrete feature-owned document types.
Feature-local stores remain the public typed boundaries and retain collection names, BSON documents,
indexes, validation, sanitized payload mapping and integration event identities.

Common document interfaces describe metadata without BSON inheritance or discriminators.
Collections, operation results, snapshot factories and outbox callbacks are typed; BSON documents
are confined to `MongoObservationExpressions` and `MongoObservationPipelines`. The store describes
transaction steps using named typed filters and updates; `MongoObservationFilters` composes typed
builders with server-clock predicates. Feature-owned `*Filters` retain tenant/platform scope and
context pins. Each control transition is one server-side pipeline stage including version/fence
increments and `$$NOW`; extraction must never split it into separate writes. Literal assignments
are escaped with `$literal` before insertion into pipelines. Feature field expressions and typed
assignments are rendered with the concrete document serializers. Historical BSON round-trip and
raw-document persistence tests protect existing ObjectId, UTC, null and field-name representations.

`IMongoObservationDefinition` supplies a scope, pinned context, transactional context fence,
snapshot acceptance rule, and outbox callback. Tenant workload scopes include BOTH tenant and
physical deployment identity; platform storage scopes use the deployment target. Never drop the
scope when building queries. Context checks and outbox writes use the SAME caller session as the
control/snapshot writes. These callbacks must not perform Kubernetes/network side effects.

The store owns original-session-bounded demand renewal, server-clock lease deadlines, retained
epoch/source/observation counters, transaction retry fencing, final checks after awaited outbox
work, and delayed snapshot cleanup. It intentionally retains counters after snapshot expiry.
A feature must sanitize its payload BEFORE submitting it; no raw Kubernetes specs, arbitrary
metadata, credentials, Secret values or logs belong in these snapshots/outbox notifications.

## Timing and behavior

`ObservationPolicy` owns the existing timing contract: 250 ms coalescing, 30-second leases renewed
every 10 seconds, 30-second confirmation, 30 seconds between the starts of an observation that ends by
itself, 45-second freshness, 60-second demand heartbeat bound,
five-minute idle payload retention, and four native reads with a 15-second total budget.
Mongo uses `$$NOW` for persistence deadlines; `TimeProvider` drives local scheduling only.
An older sample cannot withdraw a newly recovered source. Persistence CAS remains the final guard
against old owners, changed contexts and late responses even when a provider ignores cancellation.

No Orleans/Hangfire ownership layer is involved. `ResourceDeployments:Observation:Enabled` and
`StorageProfiles:Observation:Enabled` retain their existing rollback behavior: disabling shared
ownership removes acknowledged coverage and callers use the existing bounded live-read fallback.
HTTP routes, SignalR topics and polling intervals are unchanged.

## Verification

The Integration observation family covers both real Mongo adapters, expiry/takeover/rollback,
provider/native reads, production DI, owner source loss, burst/trailing samples and stale responses.
`SharedObservationLifecycleTests` owns engine/read-budget cases that do not require Mongo; feature tests
retain ownership, tenant, storage completeness and protocol-specific checks. Architecture tests
protect feature/project dependency direction. Run a current solution build before test commands.
A change here needs a [full CI run](../../../docs/agent-delivery.md#local-and-ci-gate-profiles) before the
merge; focused tests do not replace live Kubernetes, Aspire E2E or other publication lanes.
