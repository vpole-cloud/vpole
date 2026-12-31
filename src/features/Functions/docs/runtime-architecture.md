# Functions runtime architecture

The Functions runtime is part of `Pole.Server`, but it is designed for more than one server
instance. Every instance can accept Function traffic and run background workers. Orleans provides
one logical owner for app/revision coordination while MongoDB and Kubernetes hold durable platform
state.

## Components

```mermaid
flowchart LR
    Client["HTTP client"] --> Gateway["Function gateway\nin Pole.Server"]
    Gateway --> Traffic["FunctionAppTrafficGrain"]
    Gateway --> Revision["FunctionRevisionCoordinatorGrain"]
    Timers["Timer scheduler and dispatcher"] --> Mongo[("Pole Mongo database")]
    Timers --> Revision
    Scaler["Concurrency scaler"] --> Revision
    Provisioner["Revision provisioner"] --> K8s["Kubernetes API"]
    Gateway --> K8s
    Scaler --> K8s
    K8s --> Pods["Function Agent Pods"]
    Slices["EndpointSlice watch"] --> Registry["Local endpoint registry"]
    K8s --> Slices
    Registry --> Gateway
    Registry --> Timers
    Gateway -->|"reserve, execute, observe"| Pods
    Timers -->|"reserve, execute, observe"| Pods
    Revision --> Orleans[("Orleans Mongo state")]
```

The major responsibilities are:

- **Control-plane API** persists Function Apps and immutable revisions, admits tenant quota, and
  publishes lifecycle events through the outbox.
- **Provisioner** creates a Deployment and ClusterIP Service, activates a bootstrap instance,
  validates Agent metadata against the revision, then promotes the revision.
- **HTTP gateway** resolves routes, protects pending memory, applies public rate limiting, acquires
  distributed admission, activates the revision, and talks directly to one Agent Pod.
- **Timer scheduler** materializes due cron occurrences as durable Mongo invocation records.
- **Invocation dispatcher** leases durable invocations and sends them through the same admission,
  activation, and Agent protocol used by HTTP traffic.
- **Scaler** combines distributed admissions, durable queue depth, and Agent in-flight counts to
  choose a replica target.
- **EndpointSlice watcher** keeps a process-local immutable snapshot of ready Agent Pod addresses.
- **Orleans grains** serialize the decisions that must remain safe across multiple `Pole.Server`
  instances.

## Orleans coordination

Each `Pole.Server` hosts an Orleans silo. Production uses Kubernetes membership and the preview
strongly-consistent distributed grain directory; local development uses configured endpoints
without Kubernetes membership. Orleans clustering and grain storage use
`Orleans.Providers.MongoDB` with the same Mongo client that Aspire registers for Pole.

There are two grain types:

### `FunctionAppTrafficGrain`

The grain is keyed by `(tenantId, functionAppId)` and owns the public token bucket for one app. It
prevents independent server instances from each applying their own public rate limit. Decisions are
briefly cached by request ID for idempotency.

Token-bucket state is intentionally in memory. A grain reactivation starts with a fresh burst, so
this is overload protection rather than a durable billing quota.

### `FunctionRevisionCoordinatorGrain`

The grain is keyed by `(tenantId, functionAppId, revisionId)` and coordinates:

- pending request and byte admissions, including per-handler counts;
- single-flight activation from zero;
- one scaler owner at a time;
- quiescing before scale-down;
- fenced scale generations and recovery of uncertain Kubernetes writes.

Short-lived admission counters are held by the active grain and protected by leases. Durable
activation, quiescing, scaling, generation, and recovery state uses an Orleans Mongo grain-storage
provider. When a coordinator is loaded again, a recovery grace period prevents scale-down while prior admissions
and external writes may still be unknown. The first activation of a new revision has no such period.

The distributed grain directory gives one active grain owner. Persistent intents and fencing make
external Kubernetes changes recoverable if that owner or a `Pole.Server` instance fails midway.

## HTTP invocation flow

```mermaid
sequenceDiagram
    participant Client
    participant Gateway as Pole Function Gateway
    participant Traffic as App Traffic Grain
    participant Coordinator as Revision Coordinator Grain
    participant K8s as Kubernetes
    participant Agent as Selected Agent Pod

    Client->>Gateway: /functions/{appRoute}/{handlerRoute}
    Gateway->>Gateway: resolve active revision and validate exposure
    opt public handler
        Gateway->>Traffic: acquire rate token
    end
    Gateway->>Coordinator: acquire admission lease
    opt serving revision is being scaled down
        Gateway->>Coordinator: ask again until the scale-down has ended
    end
    alt revision has no ready endpoint
        Gateway->>K8s: read replicas and scale generation
        Gateway->>Coordinator: begin activation
        Coordinator-->>Gateway: activation lease and generation
        Gateway->>K8s: scale to at least one replica
        Gateway->>Gateway: wait for ready EndpointSlice snapshot
        Gateway->>Coordinator: complete activation
    end
    Gateway->>Agent: reserve immutable attempt
    Gateway->>Agent: execute attempt
    Agent-->>Gateway: 202 Accepted
    Gateway->>Coordinator: release pre-start admission
    loop until terminal state or deadline
        Gateway->>Agent: observe/long-poll attempt
        Agent-->>Gateway: status or result
    end
    Gateway-->>Client: handler response or gateway error
```

The gateway calls a Pod address directly rather than load-balancing reserve, execute, and status
requests through the Kubernetes Service. Agent attempt state is process-local, so all protocol
operations for one attempt must reach the same Pod.

A reserve rejection or transport failure that is known to be pre-start can select another ready
Pod. The Agent starts user code once for an immutable attempt. Once execute might have crossed the
start boundary, Pole observes that attempt on the same Pod; it does not start a replacement attempt
elsewhere. Cancelling the HTTP request stops observation but cannot safely terminate arbitrary
in-process user code.

## Timer invocation flow

Timer work is pull-based inside Pole but not inside user Agents:

1. Every scheduler worker looks for a due `FunctionTimerState`; Mongo atomically grants one schedule
   lease to one worker.
2. A Mongo transaction advances the schedule and creates a deterministic invocation record for the
   occurrence. `Skip` or `FireOnce` controls misfire materialization, and `Forbid` prevents
   overlapping invocations for the trigger.
3. Dispatcher workers lease pending or retryable invocation records while they have
   [free places](#places-and-order-of-timer-runs).
4. The dispatcher acquires the revision admission lease, activates the revision if needed, and
   reserves/executes an attempt on one Agent Pod.
5. Terminal state and metering facts are written to Mongo. Retryable failures become
   `RetryScheduled` according to the revision's backoff policy. A try that no Pod accepted is only postponed and
   counts as no attempt, except [on a replaced revision](#drain-limit-of-a-replaced-revision).
6. Expired leases make abandoned work eligible for recovery by another server instance.
7. A terminal state also sets `ExpiresAtUtc`, 7 days ahead, and a TTL index removes the record then. A manual
   retry clears the field.

`FunctionTimerState.NextOccurrenceUtc` alone remembers which occurrences were already created. It moves forward in
the transaction of step 2, so removed records are never created again, also after a server was off for longer than
the retention. A changed schedule gets a new version and continues with its first occurrence after the change.

This provides at-least-once execution. A process can fail after user code starts but before Pole
durably records completion, so user handlers must tolerate a repeated occurrence.

### Places and order of timer runs

Every sweep (`Functions:Timers:SweepIntervalSeconds`, 1 second) first recovers expired leases, then starts due runs
and does not wait for them. One server handles at most `Functions:Timers:BatchSize` runs at the same time (50 places):

- **Tenants:** a tenant may start another run only while it has fewer runs on this server than there are free places.
  Alone it gets at most half of the places, rounded up. The tenants with the fewest runs go first, so tenants with
  many due runs share the places evenly.
- **Order:** the run whose record has not changed for the longest time goes first. A record changes when the run is
  created, tried or recovered, so new runs and repeated tries line up behind a waiting run. The order and
  the backoff use the clock of the server, never the times that a Pod reports.
- **Servers:** a run is leased only for a free place and starts at once. The others wait in Mongo, where every server
  can take them. The rule counts only the runs of one server, so each server gives a tenant its own share.

How long a due run waits for a server:

- While at most 5 other tenants have runs on a server, a tenant without a run there waits only for the next sweep.
  In general, `m` tenants cannot take all places while `2^m - 1` is less than `BatchSize`. With `BatchSize` 1, one
  long run delays all others.
- More tenants can take all places. Then the run waits for the next free place, which goes to a tenant without a run
  on that server, the longest waiting run first. An attempt keeps its place for up to about 17 minutes by default:
  the activation (at most 120 seconds) and `Functions:Timers:ExecutionTimeoutSeconds` (900 seconds). With more
  waiting tenants than free places, the wait has no fixed limit, but only a finite number of runs goes first.
- The start of a Pod and the admission limits of the revision come on top. A refused run gives its place back and is
  postponed.
- Each claim reads all due runs. With 50,000 of them, one claim takes about 0.1 seconds and a sweep that fills all
  places several seconds.

When a server stops, it starts no more runs and cancels the calls of the running ones. The host waits for them until
its shutdown timeout. An attempt that has not stored its end keeps its lease, and after the lease expires a server
recovers it.

## Scaling and scale-to-zero

All server instances run the scaler loop, but the revision grain leases ownership to only one scaler
at a time. The loop handles deployment targets side by side, up to 4 tenants of a target side by side, and
the revisions of one tenant one after another:

- One turn of a revision ends after 30 seconds. Normally it needs less than 5: all pods are asked for their
  status at the same time, for at most `Functions:Scaler:AgentStatusTimeoutSeconds` (2 seconds) and at most twice.
- A tenant starts no further revision after 10 seconds, and a target after 30 seconds. The next pass starts at once
  and begins with what has waited longest.
- So while every target has fewer than 4 slow tenants, a revision of another tenant waits at most about 40 seconds
  for its next turn, however many slow revisions they have.
- A target with 4 or more slow tenants can extend a pass to about 60 seconds, and the next pass of all targets waits
  for that. On this target others can also miss a pass. Their wait grows with the number of waiting tenants, not with
  their revisions.

Keep `AgentStatusTimeoutSeconds` well below `Functions:Coordination:ScalerOwnershipLeaseSeconds` (10 seconds). The
lease is not renewed during a turn, so a revision whose pod stays silent for that long cannot scale up.

A turn that is ended early loses nothing. The coordinator stores the intent before each scale write, so the next
pass repeats the write with the same generation or finds it done. A quiescing period and the ownership lease expire
by themselves if no scaler continues them.

Demand includes:

- live distributed admissions;
- pending durable timer invocations;
- reserved and started attempts reported by ready Agents.

The desired instance count is the larger of app-wide and per-handler concurrency demand, clamped to
the revision's limits. Serving revisions never go below `minInstances`. With no demand, the scaler
waits for `scaleDownDelaySeconds`.

The delay counts from the last call and not from the last look of the scaler, because most calls are over before the
next look. Every HTTP request and timer attempt passes the coordinator of its revision, on every server. The coordinator
keeps the time when it last admitted or released one, in memory only, so a call costs no write. It tells the scaler
how long ago that was, and checks it again when the scaler wants to close admissions.

A coordinator that was loaded again, for example after its server stopped, does not know the last call. It counts from
its own start, as if a call had just ended. So a restart can delay a stop but never cause one. It also stops nothing for
`Functions:Coordination:RecoveryGraceSeconds` (300 seconds).

This recovery grace applies only to a coordinator that was loaded again. A new revision had no earlier calls, so without
calls it stops after its own `scaleDownDelaySeconds`. The coordinator recognizes a new revision by its missing stored
state, and stores the state at once, because calls alone never do. The next activation finds it and sets the grace. A
revision whose state was lost, or was never stored by an earlier version, counts as new for that one activation: it still
waits for its delay, and the scaler still asks its Pods for running calls.

A revision that is called more often than its delay keeps all its instances, also the additional ones of an earlier peak.

Before decreasing replicas, the coordinator enters **quiescing**: it admits no call to a Pod that may be stopping,
demand and endpoint state are observed again, and only then is the scale write issued. Every write
has a monotonically increasing generation stored both in Orleans and on the Kubernetes Deployment.
This fences a late or retried write from an older scaler owner. If demand reappears before the write, quiescing is
aborted and admissions reopen.

An inactive draining revision scales to zero. It becomes retired only after Kubernetes has
converged to zero and it has no durable invocation left to process.

### Calls during a scale-down

When the scaler announces a scale-down, it also says whether the revision serves. Calls to the serving revision normally
do not fail because of the scale-down:

| State                                       | HTTP request                                | Timer run                                         |
| ------------------------------------------- | ------------------------------------------- | ------------------------------------------------- |
| Announced, nothing written to Kubernetes    | Cancels the scale-down and uses a ready Pod | Cancels it too                                    |
| The write is open, or its result is unknown | Waits and asks the coordinator every 250 ms | Tried again after 1 s, counts as no attempt       |
| Written, Pods are still stopping            | Waits as above                              | Tried again as above                              |
| Ended                                       | Uses a Pod that stayed, or starts a new one | Uses a Pod that stayed, or starts a new one       |
| Any scale-down of a replaced revision       | 503 `revision_scaling`                      | Tried again after the lease, counts as no attempt |

Calls wait for the end and do not start a Pod at once, because a Pod that is stopping can still look ready. When 1 is
written right after 0, Kubernetes may also keep the old Pod, and the gateway cannot tell the two cases apart. The wait
is usually no longer than one or two looks of the scaler (`Functions:Scaler:PollIntervalSeconds`, 2 seconds). Several
waiting calls share one start.

The wait and the start of the new Pod together take at most `activationTimeoutSeconds`. A scale-down that has not
ended by then gives 503 `revision_scaling` with `Retry-After`, and a Pod that is not ready by then gives 503
`activation_failed`. A waiting request counts toward the pending limits of its server.

A revision can be replaced after the announcement. Then a late call can still cancel that one scale-down, but it does
not move the [drain limit](#drain-limit-of-a-replaced-revision).

Known limits:

- If a write to zero never reached Kubernetes and a timer run is waiting, the scaler does not repeat the write, because
  the run counts as demand. The scale-down then ends with its lease, after up to
  `Functions:Coordination:ScaleTransitionLeaseSeconds` (300 seconds). Until then HTTP requests get `revision_scaling`
  at their limit, and timer runs are tried again.
- Every server has its own list of ready Pods. A server that learns a moment later that a Pod is gone can still try it,
  and the caller can get 503 `agents_unavailable`.

### Lost or older Orleans state

After a restore of an older MongoDB backup, or when the Orleans data is lost, the coordinator counts from a number
below the annotation `vpole.cloud/function-scale-generation` of the Deployment. Every start and scale operation passes
the number and the instance count that it read from the Deployment before its decision. The coordinator stores its
number before every write, so an observed number above its own proves the loss. Then it continues from the Deployment:

- It drops its open activation or scale operation, whose lower number Kubernetes can never accept, and takes over the
  instance count.
- The first start or scale-up jumps 1,000,000 numbers ahead, because the previous owner can still hold numbers above
  the annotation. A stop takes only the next number, so it loses against a start of the previous owner that it did not
  see. The jump then follows with the next start.

The check of the write itself never changes: a refused write is not repeated with a newer number. A missing annotation
counts as 0. An unreadable one refuses every write until the revision is replaced, because nobody can tell which
decision is newer. A number that leaves no room for the jump refuses every operation.

Known limits:

- A late start of a previous server that still runs can start a pod after the new owner stopped the revision. No
  request is lost, and the scaler stops the pod again.
- A restored number that has already reached the one on the Deployment does not show the loss. A number one below it
  can reach it when a request cleans up an expired stop.

### Drain limit of a replaced revision

A Pod that is silent, not ready or always reports work must not keep a replaced revision for ever, because the quota
counts only the new one. `FunctionDrainLimit` is the longest time an HTTP request to the revision can need:

| Part                                          | Default | Largest |
| --------------------------------------------- | ------- | ------- |
| `Functions:Gateway:RequestBodyTimeoutSeconds` | 30 s    | 300 s   |
| `activationTimeoutSeconds` of the revision    | per app | 120 s   |
| `Functions:Gateway:ExecutionTimeoutSeconds`   | 120 s   | 900 s   |
| Reserve                                       | 30 s    | 30 s    |

It starts at the stored `drainingSinceUtc`, so a server restart or a replaced Pod does not start it again. A revision
without that moment was replaced before Pole stored it and has already reached the limit.

After the limit:

- The scaler does not ask the Pods, and neither their readiness nor `scaleDownDelaySeconds` matters. Only admissions
  and timer runs that Pole knows keep the revision. The stop itself is the usual one, with quiescing and a new
  generation. It also works while the app's `ResourceDeployment` has failed.
- A running timer attempt continues until it ends or its lease expires.
- A timer try that no Pod answers, or for which no Pod becomes ready, counts as an attempt. So the run ends with its
  retry policy. A refusal, such as no free capacity, still counts as no attempt.
- 24 hours after the replacement no new timer attempt starts. Runs that still wait fail with `revision_unavailable`.
  A revision without a stored moment has no such end.

So a replaced revision can lose timer runs that no Pod answers, timer runs that still wait after 24 hours, and
handler code that runs on after its deadline, when the caller already has its 504.

The settings are read when a server starts. While a rolling restart changes the two gateway timeouts, a server with
the shorter ones can stop a request that another server accepted with the longer ones. Do not update Function Apps
during such a restart.

Writing the usage record before a request starts has no deadline of its own. So a stalled database can push a request
past the limit, and the stop can then end it.

## State and storage

Both categories are in the vPole database that the connection string names, `pole-database` when it names
none, but they have different owners and collections:

| State                                                                    | Owner                                    | Collections                                    |
| ------------------------------------------------------------------------ | ---------------------------------------- | ---------------------------------------------- |
| Apps, revisions, routes, timers, invocations, meter facts, usage buckets | Pole repositories using `MongoDB.Driver` | `FunctionApps`, `FunctionRevisions` and others |
| Orleans membership and revision coordination state                       | Orleans Mongo providers                  | Prefix `Functions_`                            |

`Functions:Orleans:DatabaseName` moves the Orleans collections to another database. Installations with different
databases on one MongoDB server are separate Orleans clusters, although they have the same service and cluster ID:
a silo connects only to the members in its own membership collection. See
[MongoDB databases](../../../../docs/installation.md#mongodb-databases) for an upgrade from a version that used
`pole-orleans`.

Domain state stays in Pole collections because it is queried transactionally by endpoints,
schedulers, migrations, usage aggregation, and lifecycle services. Orleans storage is used for
virtual-actor coordination state whose access must be serialized by a grain. Keeping these models
separate avoids coupling domain queries and indexes to provider-owned grain envelopes.

Timer state transitions and their meter facts share a Mongo transaction. HTTP cannot roll back user
code after execution starts, so admitted metering is a pre-start requirement while HTTP
started/completed facts use a bounded best-effort write. Hourly usage should be treated as
operational telemetry, not an exactly-once billing ledger.

### Times and counting of usage

**The clock of the server decides, never the clock of the Pod.** An attempt starts for usage when the server learns that
it started, and it ends when the server receives its final status. These two times choose the hour of the records and
start their 30 days. A timer run shows the same two times as its start and end, so they are later than the times
in the Pod by the network time.

- **Execution time:** the time that the Pod reports, but at most the time that the server measured from just before it
  sent Execute until it had the final status. A correct clock is never shortened. If the reported end is missing
  or before the start, the measured time counts.
- **Recovered timer run:** its attempt counts from the start that the server saw to the end of its lease, in the hour of
  the recovery.
- **Repeated writes:** the first record of a start or an end stays, whatever time a repetition has.

Every sweep counts up to `Functions:Timers:BatchSize` records in the order of `AggregationDueAtUtc`, each in its own
transaction. A record that fails, for any reason, is due again after 10 minutes, behind all records that are due
by then, so it does not hold up the others. Each failed try writes one `[function-meter-aggregate-failed]` line with
the ID of the record and the error. The record counts later in its original hour, unless the TTL index removes it first,
30 days after its time. A short MongoDB error can therefore delay single records by up to 10 minutes. When a server
stops, or another server has already counted the record, nothing is postponed or logged.

The endpoint registry is deliberately local to each process. Every instance watches the same
Kubernetes EndpointSlices and replaces immutable snapshots. Its lock only serializes concurrent
writes inside that process; it is not a distributed lock and does not need to be one because the
registry does not own activation or scaling decisions.

## Operations

### Listeners

The options define the intended listener roles and default port numbers:

| Listener           | Option                           | Default | Accepted traffic                                   |
| ------------------ | -------------------------------- | ------- | -------------------------------------------------- |
| Control plane      | `Functions:Gateway:ControlPort`  | `8080`  | Pole API and health endpoints                      |
| Public Functions   | `Functions:Gateway:PublicPort`   | `8081`  | `/functions/...` handlers with `Public` exposure   |
| Internal Functions | `Functions:Gateway:InternalPort` | `8082`  | `/functions/...` handlers with `Internal` exposure |

The ports must be distinct, and the host must bind them. Request isolation treats the configured
public and internal ports specially; any other bound endpoint follows the control-plane pipeline.
Ingress and Service configuration must expose only the listeners that should be reachable from each
network boundary.

The Function listeners do not run the control-plane OIDC/tenant middleware. `Public` and `Internal`
mean listener exposure, not caller identity. The gateway strips sensitive headers including
`Authorization`, `Cookie`, `Host`, and `X-Pole-Tenant-ID`; the default forward allowlist is
`Accept`, `Content-Type`, `User-Agent`, and `X-Request-ID`.

### Runtime configuration

- `Functions:Gateway` controls listeners, payload/header/path limits, pending request protection,
  public rate limiting, and HTTP deadlines.
- `Functions:Coordination` controls Orleans call, admission, activation, recovery, scale-transition,
  and scaler-ownership leases.
- `Functions:Scaler` controls reconciliation and Agent status polling.
- `Functions:Timers` controls schedule sweep, schedule/dispatch leases, execution deadline, and
  batch size, which is also the number of [places for timer runs](#places-and-order-of-timer-runs) on one server.
- `Functions:Orleans` controls service/cluster identity, an optional Mongo database, the collection prefix,
  Kubernetes hosting, silo endpoints, and response timeout.
- `Functions:AgentAuthentication` configures issuer, audience, active key ID, RSA private-key path,
  token lifetime, and optional trusted public keys for rotation.

`Functions:AgentAuthentication` must be present in a production deployment. Its private key must be
readable by `Pole.Server`, contain an RSA key of at least 2048 bits, and remain outside tracked
configuration. Pole projects the public trust bundle and Pod UID into Function containers and binds
short-lived JWTs to the tenant, app, revision, target Pod, operation, and attempt.

### Infrastructure prerequisites

- MongoDB must support transactions for Function lifecycle and timer materialization.
- Mongo credentials used by `Pole.Server` must be able to access the vPole database, and the Orleans
  database when `Functions:Orleans:DatabaseName` names another one.
- RabbitMQ and the outbox processor must be available for the revision-created provisioning
  consumer and lifecycle event delivery.
- `Pole.Server` needs Kubernetes permissions for Function Deployments, Services, scale operations,
  and EndpointSlice list/watch.
- Orleans Kubernetes hosting also needs its pod-membership permissions, including pod
  get/list/watch/patch in the server namespace.
- Every `Pole.Server` instance must have network reachability to ready Function Pod IPs on port
  `8080`.
- Function images must run as non-root with a read-only root filesystem, write temporary data under
  `/tmp`, listen on port `8080`, and pass Agent liveness/readiness probes.

The repository's AppHost exposes the three local listeners but does not generate production signing
keys or define the production `Pole.Server` Service/Ingress contract. A deployment must supply those
pieces explicitly.

### When the cluster does not answer

A failed `ResourceDeployment` normally stops its function, because its network policies may be wrong. A check that got
no answer says nothing about them, so then the pods that run keep serving. What operators and tenants see is described
in [deployment targets](../../../../docs/deployment-targets.md#when-the-cluster-does-not-answer).

- **How the reason is stored.** The deployment and its runtime cell each store one boolean: since the last success,
  every failed check only got no answer. Another failure clears it, and only a success sets it again. A record without
  the value stops the function.
- **What counts as no answer.** `KubernetesAnswer.IsMissing` decides where the error is caught, not by the failure
  code, because one code can have both causes. An unknown error counts as an answer. If the check already saw a missing
  or different network policy or pod security level, it is a failure of these rules, whatever the last error was.
- **What a lost first step does.** If the check of the runtime cell, the first step, ends without an HTTP status, a healthy
  deployment stays `Reconciling` until its lease ends, so it serves normally and private access to it goes on. Only a
  deployment that has already stopped its workload saves the failure (`StoppedSinceSuccess`), because otherwise the
  workload would serve again until then.
- **What Functions does with it.** `ResolveForServingAsync` returns a placement with `RunningPodsOnly`, and
  `ResolveForStartAsync` returns none, so no new revision starts.

| Part             | With `RunningPodsOnly`                                                                                 |
| ---------------- | ------------------------------------------------------------------------------------------------------ |
| Gateway          | Uses a ready pod. Otherwise 503 `function_placement_unavailable`, without an activation                |
| Timer dispatcher | Uses a ready pod. Otherwise the run is postponed and counts as no attempt                              |
| Scaler           | Changes nothing. The [drain limit](#drain-limit-of-a-replaced-revision) of a replaced revision applies |

A new failure code of a check needs a decision here: `FunctionServingDuringOutageTests` fails until it has one.

### Failure boundaries

- Activation and scale operations use leases, persistent intents, and generations so another server
  can recover uncertain work.
- A coordination failure before user code starts fails closed instead of bypassing distributed
  admission.
- Scale-to-zero favors safety over speed: incomplete Agent observations, active admissions, or an
  unresolved scale intent postpone scale-down. For a replaced revision, Agent observations do so only until its
  [drain limit](#drain-limit-of-a-replaced-revision).
- HTTP bodies are buffered and bounded before dispatch. Default request and response limits are 1
  MiB; only an allowlist of request headers is forwarded, and hop-by-hop headers are removed.
- Agent deadline cancellation is cooperative. Kubernetes termination is the final boundary for user
  code that ignores cancellation.

For the complete SDK-side attempt and shutdown contract, see the [Functions SDK
documentation](https://github.com/vpole-cloud/vpole-functions).
