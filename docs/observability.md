# Observability

Pole carries two identifiers through the request and event flow:

- `TraceId` is the OpenTelemetry/W3C trace identifier. It is the technical ID used by tracing backends to connect spans.
- `CorrelationId` is the application workflow identifier. It is useful for support and debugging because clients can provide it with `X-Correlation-ID`.

The public HTTP contract is:

```http
X-Correlation-ID: <client-provided-or-generated-id>
X-Trace-ID: <current-opentelemetry-trace-id>
```

Clients may send `X-Correlation-ID`. Pole returns both headers on every API response. The API does not accept `X-Trace-ID`; trace continuity should come from OpenTelemetry/W3C propagation such as `traceparent`.

## Request Flow

`TraceContextMiddleware` runs near the start of the ASP.NET Core pipeline.

It:

- reads and validates `X-Correlation-ID`;
- generates a correlation ID when the incoming value is missing or unsafe;
- reads the current OpenTelemetry `Activity.TraceId`;
- stores both IDs in `TraceContext`;
- adds both IDs to the logging scope;
- writes `X-Correlation-ID` and `X-Trace-ID` to the response.

`TraceContext` uses `AsyncLocal`, so code called later in the same async operation can read the current IDs without adding tracing parameters to every method.

## Why AsyncLocal

`AsyncLocal` stores a value for the current async execution flow. It is safe for concurrent HTTP requests because each request has its own async context.

This is different from a normal static field, which would be shared by all requests and would let one request overwrite another request's IDs.

Pole uses `AsyncLocal` only as in-process glue. It is not durable storage. When work crosses process or time boundaries, the IDs are also written to event payloads, outbox records, and RabbitMQ headers.

## Event And Outbox Flow

Integration events implement `IPoleEvent`, which exposes `EventCore`. Application event factories
create `EventCore` from the current tenant and trace context before the event is stored. F# event
factory modules initialize the same values explicitly.

When an event is stored in the outbox, Pole writes the IDs in two places:

- inside the serialized event payload;
- on the `OutboxMessage` document as top-level `TraceId` and `CorrelationId` fields.

This duplication is intentional. The payload keeps the event self-contained, while the top-level fields make outbox inspection, retries, and replay debugging easier.

Each outbox document has an explicit delivery state:

- `Pending` stores the attempt count, the next due time, and the last sanitized publish error.
- `Published` stores the successful publish time.
- `Abandoned` is reserved for permanent structural failures such as an unknown persisted event name or malformed payload.

Broker and transport failures remain pending and retry with capped exponential backoff. Pole
delivers events at least once: a process crash after RabbitMQ accepts a publish but before
Mongo records `Published` can publish the same event again. Consumers must therefore remain
idempotent, and no global or per-aggregate event ordering is guaranteed.

Every persisted event has one required, unique `[EntityName]` in the form `owner/vN/name`, where
`N` is a positive integer. For example, Redis publishes
`pole.redis/v1/redis-service-created`. The same identity names the broker topology and the outbox
event type; Pole has no separate persisted-name field or legacy read aliases. The configured event
catalog is validated at startup instead of falling back to CLR type names.

## RabbitMQ Flow

When the outbox processor publishes an event, it restores `TraceContext` from the outbox record and event payload.

MassTransit publish filters then copy both IDs into message headers:

```text
X-Trace-ID
X-Correlation-ID
```

MassTransit consume filters restore `TraceContext` from headers first, then fall back to the event payload. Consumer logs therefore use the same IDs as the original API request.

Derived messages should publish while `TraceContext` is set. For example, the DNS delete filter restores the consumed message context before publishing its follow-up delete event.

The `Pole.Outbox` meter reports bounded delivery counters, publish duration, publish delay, retry delay,
cleanup counts, pending/abandoned counts, and oldest-pending age. Metric tags use stable event
names, outcomes, and failure codes; they do not contain tenant IDs, message IDs, trace IDs,
correlation IDs, exception messages, or payload data.

## Debugging

Use `CorrelationId` when tracing a user-visible workflow across API logs, outbox records, and consumers.

Use `TraceId` when opening the same operation in an OpenTelemetry-compatible tracing backend.

## Realtime and native observation metrics

ServiceDefaults exports `Pole.Realtime`, `Pole.ResourceDeployments`, `Pole.ResourceDeploymentObservations`,
`Pole.StorageObservations` and `Pole.KubernetesWatch`, alongside the existing `Pole.Outbox` meter. A test fails when a
Pole meter is not registered there. OTLP export uses the existing
`OTEL_EXPORTER_OTLP_ENDPOINT` configuration. The new measurements use registered/normalized
bounded topics, scopes, outcomes, recovery categories and a controlled server/client source.
They exclude tenant/resource/target/connection/session/user IDs, native resource versions,
selectors, payloads, URLs, credentials and raw exception messages.

| Instrument family                                                                                   | Meaning                                                                                                                                                        |
| --------------------------------------------------------------------------------------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `pole.realtime.delivery.attempts`, `.recipients`, `.duration`                                       | Server publish outcomes and authorized send recipients; duration includes authorization and SignalR dispatch.                                                  |
| `pole.realtime.commit_to_delivery.duration`                                                         | Time from the outbox write of a change to its last SignalR send, by topic and scope. See [delay of a change](#delay-of-a-change).                              |
| `pole.realtime.connections.transitions`, `.subscriptions.transitions`, `.coverage.transitions`      | Server lifecycle/coverage changes; healthy identical heartbeat coverage is not another transition.                                                             |
| `pole.realtime.reconnects`, `pole.realtime.fallbacks`                                               | Lost connections that the browser replaced, and lost coverage, reported by the browser (`source=client`); server uncovered coverage uses `source=server`.      |
| `pole.observation.reads`, `.sources.transitions`, `.samples`, `.sample.duration`                    | Shared/live/unavailable read selection, source gain/loss and sample outcomes/duration.                                                                         |
| `pole.storage.observation.reads`, `.sources.transitions`, `.samples`, `.sample.duration`            | Admin storage shared/live/unavailable reads, accepted source transitions and committed sample outcomes/duration; read kind is coherent/classes/volumes/claims. |
| `pole.kubernetes.watch.outcomes`                                                                    | LIST/open/EOF/410/malformed/stalled-headers/cancelled/unavailable recovery categories.                                                                         |
| `pole.resource_deployments.reconciliation.attempts`, `.completions`, `.failures`, `.duration`       | Attempts to apply or delete a resource deployment and the duration of the provider's work, by resource type and operation.                                     |
| `pole.resource_deployments.recovery.stale_claims`, `pole.resource_deployments.runtime_cell.wakeups` | Expired claims that recovery released, and deployments that a ready runtime cell woke.                                                                         |
| `pole.outbox.publish.delay`                                                                         | Time from the outbox write of an event to its accepted publish, by event type, including retries.                                                              |
| `pole.outbox.pending.oldest_age`                                                                    | Existing age of the oldest pending outbox event, refreshed by processing/cleanup passes.                                                                       |

Histograms are in seconds and set their own bucket boundaries through `DurationBuckets`, so an exporter needs no
views. `Short` gives useful percentiles from 1 ms to 10 s, `Long` up to one hour. The default boundaries of
OpenTelemetry suit milliseconds and put every value up to 5 s into one bucket. Only `pole.outbox.retry.delay` keeps the
defaults, because retries wait for seconds to minutes.

`pole.realtime.reconnects` counts only lost connections: the transport broke, the server closed it, or a heartbeat
failed. Renewing a session, a new access token and a page that becomes visible again also open a new connection, but
are not counted. A value above zero therefore points to the network, the proxy, Redis or the server.
One more cause is a browser clock that is more than 10 seconds behind: the server then ends the session before the browser
renews it, about every five minutes.
`pole.realtime.fallbacks` still includes the short loss of coverage during a planned renewal.

### End of an observation

One server watches a workload or the storage of a target while somebody looks at it. The console calls this coverage.
Without it, the console reads a workload every 20 s. The storage page has no such interval: it reads again when its
observation is back, when the page becomes visible again, or on a manual refresh.

These ends are normal and are not logged. From that moment the server gives out no result of the old observation, and
its watches close within about a second, or within 10 s when only the viewer is gone:

- nobody looks any more, or the interest of the viewer expired;
- the deployment has a new generation, resource revision or placement, or is deleted;
- the target is disabled, being deleted or has a new connection;
- another server took over the lease, or this server stops.

A periodic verification does not end an observation. The API server ends every watch after 300 s: it is opened again
from its last version and coverage stays (`pole.kubernetes.watch.outcomes` counts it as EOF). If the reopening fails or
brings no answer in 15 s, coverage is lost until a watch is open again, and the observation itself goes on. The same
happens after an error of a watch or an end within its first 30 s. A read that overlaps a change of the watched
controller also loses coverage, until the next change or for at most 30 s.

A failure ends the observation with one warning, and a new observation starts while somebody still looks:

`Observation owner stopped (<part>: <cause>); coverage returns to polling.`

- The part is `Watch`, `Sample` (a read of the current state), `LeaseRenewal`, or `Start` for an error before these.
- The cause is `timed out`, `no complete answer`, or the type of the error with its HTTP status, if it has one. The text
  of the error is left out, because it can contain names and addresses.

A read that fails in the second in which its target is switched off can still be logged as a failure.

An observation can also end by itself, although somebody still looks and nothing changed: after a failure, or because
there is nothing to watch yet. A PostgreSQL cluster in the state `Prepared`, which waits for its complete configuration,
is such a case.

- If it ended within 30 s of its start, the same server starts the next one 30 s after that start. If it ran longer, the
  next one starts at once. With several servers, each makes its own attempt.
- A new generation, resource revision, placement or connection of the target ends the wait: the observation starts within
  about a second. So a prepared cluster gets its live observation about a second after its configuration, without a
  reload of the page.
- During the wait the page has no live updates. The page of a workload still reads its state every 20 s; the storage
  page can keep its last answer or an error until the next attempt.
- The log has nothing about a source that ended normally, and at most one warning in 30 s from each server for a failure
  that repeats.

### Delay of a change

`pole.realtime.commit_to_delivery.duration` shows how long a change waited before the server sent it to the browsers.
Compare it with `pole.outbox.publish.delay`: the rest is the broker, the consumer and the delivery.

- The time starts when the outbox message is written inside the transaction, because the exact time of the commit is
  not available. The rest of that transaction is therefore included.
- The outbox sends this time in the message header `X-Pole-Event-Written-At`, and `EventWriteTimeConsumeFilter` makes it
  available while the message is handled. Only this metric uses it. A message with a missing or unreadable time is
  handled as usual and not measured. The header names its message, because MassTransit copies headers to the messages
  that a consumer publishes, and those must not inherit the time.
- A change is recorded once, after its last recipient, and only if it had one. A platform change that refreshes the
  eligibility of several tenants is recorded once for each tenant.
- Retries of the outbox and redeliveries by the broker are included, with the original write time.
- An event that a consumer writes gets its own time. For `search` the time therefore starts at the update of the search
  index and not at the original change.
- The start and the end can come from two API replicas. The difference between their clocks is added to the value, and a
  negative value is recorded as zero.
- The browser then waits up to 250 ms and reads over HTTP. This metric does not include that.

These counters are operational diagnostics, not durable audit events or a delivery acknowledgement.
An authorized recipient and a successful SignalR send do not prove browser processing. Client
reports are best-effort and rate limited; missing reports are not zero transitions. Measure
commit-to-visible latency and quiet HTTP reduction with browser journals over a stated sample and
baseline. Pod readiness, declared topology and application connectivity remain separate signals.
