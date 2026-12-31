# Pole Functions

Pole Functions runs small event-driven applications from pre-built OCI images. A Function App is a
tenant-owned control-plane resource with immutable revisions, one or more named handlers, and a
scaling policy. Pole currently supports HTTP and timer triggers and can scale active revisions to
zero.

This document is the canonical entry point for the Functions feature. The [.NET SDK and Agent
contract](https://github.com/vpole-cloud/vpole-functions) documents how user code runs inside an image. The
deeper documents describe the [runtime architecture](docs/runtime-architecture.md) and [revision
lifecycle](docs/revision-lifecycle.md).

## Supported scope

| Area             | Current behavior                                                                                       |
| ---------------- | ------------------------------------------------------------------------------------------------------ |
| Packaging        | A pre-built OCI image that implements the Pole Agent protocol                                          |
| Official runtime | .NET SDK and ASP.NET Core Agent host                                                                   |
| Triggers         | HTTP and UTC cron timer                                                                                |
| Delivery         | Timer invocations are at-least-once; HTTP execution avoids an automatic retry after an ambiguous start |
| Revisions        | Immutable revision specs with validated promotion and draining of the previous revision                |
| Scaling          | `minInstances`/`maxInstances`, app and handler concurrency targets, and scale-to-zero                  |
| Topology         | Multiple `Pole.Server` instances coordinated through Orleans                                           |
| Usage            | Per-hour invocation, attempt, outcome, skip, and execution-duration buckets                            |

The current implementation is experimental and API contracts may still change.

## User workflow

1. Build a web application with `Pole.Functions.Sdk` and register named handlers.
2. Publish that application as an OCI image. The first version does not build user source code.
3. Create a Function App through the control-plane API with the image, resources, scaling policy,
   and trigger definitions. Handler names, kinds, and concurrency limits must match the image.
4. Pole creates a Kubernetes Deployment and ClusterIP Service for the revision, starts one instance
   for validation when necessary, and reads Agent metadata.
5. After the revision becomes ready, Pole promotes it atomically and starts routing HTTP and timer
   invocations to it.

Function pods cannot reach the internet unless the revision sets `internetAccess: true`. See
[workload placement](../../../docs/workload-placement.md) for what the setting opens.

The target must have an explicit `FunctionGateway` network source. Before a Function revision
is provisioned, the ResourceDeployment writer installs an ingress policy allowing only that
source to the Function Agent pod port 8080. The shared RuntimeCell deny baseline is rechecked
before revision apply and replica increases. A missing source or failed policy write leaves the
revision retryable; deletion and replica reductions remain available.

A minimal user application looks like this:

```csharp
builder.Services
    .AddPoleFunctions(
        builder.Configuration.GetSection(PoleFunctionsOptions.SectionName))
    .AddHttpHandler("hello", (request, context, cancellationToken) =>
        ValueTask.FromResult(PoleHttpResponse.Text("Hello")))
    .AddTimerHandler("heartbeat", (timer, context, cancellationToken) =>
    {
        Console.WriteLine($"Heartbeat at {timer.ScheduledForUtc:O}");
        return ValueTask.CompletedTask;
    });

var app = builder.Build();
app.MapPoleFunctionsAgent();
app.Run();
```

See the [sample
application](https://github.com/vpole-cloud/vpole-functions/tree/main/samples/Pole.Functions.Sample) and [SDK
documentation](https://github.com/vpole-cloud/vpole-functions) for the complete Agent contract,
authentication, concurrency, shutdown, and attempt semantics.

## Function App specification

The create request describes one initial immutable revision:

- `image`: registry server, image name, and tag;
- `configuration`: plain environment variables and logical Secret ID/key references;
- `resources`: CPU and memory requests and limits;
- `scaling`: minimum and maximum instances, target and hard concurrency per instance, scale-down
  delay (counted from the end of the last call), and activation timeout;
- `handlers`: a unique name, per-handler concurrency limit, and an HTTP or timer trigger.

An HTTP trigger defines a relative route, allowed methods, and `Public` or `Internal` exposure.
Runtime traffic uses:

```text
/functions/{functionRoute}/{handlerRoute}
```

`functionRoute` is a normalized, cluster-wide reservation because it is part of the shared gateway
URL; two tenants cannot claim the same value.

The gateway listens on separate public and internal ports and only matches handlers with the same
exposure. Route parameters such as `users/{id}` are supported; ambiguous method/route combinations
are rejected when the revision is created.

A request whose path matches but whose method does not gets `405 function_method_not_allowed`. Its `Allow`
header lists the methods of every matching route on that listener. An unknown path, or a route that exists
only with the other exposure, gets `404 function_route_not_found`.

`GET /api/v1/function-apps/{id}` returns `publicUrl`: the optional installation setting `Functions:PublicUrl`
followed by `/functions/{functionRoute}`. The route of a public handler follows it. It is null when the setting is empty.
It does not prove that the app has a public handler or answers, and vPole does not check that the address leads to the gateway.

Exposure selects a network listener; it is not end-user authentication. The current gateway does
not authenticate Function callers and deliberately does not forward `Authorization`, `Cookie`,
`Host`, or Pole tenant headers. Other request headers must be in the gateway's configured allowlist.

A timer trigger defines a cron expression, `Allow` or `Forbid` overlap policy, `Skip` or `FireOnce`
misfire policy, and retry attempts/backoff. Clients should send both policies explicitly; omitted
enum values currently bind as `Allow` and `Skip`. Timer schedules use UTC only.

Updating a Function App creates a new revision. It never mutates the active revision in place. A change with the values that
the app runs already creates nothing: no revision, event or audit record, and timers keep their schedule. The comparison is the
one of a repository plan: image, configuration, resources, scaling, handlers in any order, internet access, tags and compute
profile. So a new image under the same tag is not deployed by saving again; use a new tag.

If the newest revision failed, or the placement of the app failed and is not retried, a user's change with equal values is a
new attempt, because the cause may have been fixed outside vPole. A repository does not repeat either by itself. A
[redeploy](#redeploy) starts a new revision without a change.

The pods get `OTEL_SERVICE_NAME` (the name of the Function App) and `OTEL_RESOURCE_ATTRIBUTES`, unless the configuration sets
them. The [rules](../WebServices/README.md#metrics-and-opentelemetry) are the same as for web services, also for OTLP.

Secret references use `secretReferences: { ENV_NAME: { secret, key } }`, with the name of the Secret. Secrets owns
authorization, key pins and runtime projections; configuration and events never contain native Kubernetes Secret names
or values. A reference needs a runtime SecretBinding, and a binding needs the app. So create an app without references,
bind the Secret, then change the app: a creation with a reference is refused. Missing or unauthorized
references reject the configuration transaction. Runtime provisioning waits until every logical
reference has an authorized ready projection, for a [limited time](docs/revision-lifecycle.md#temporary-errors).
Previous keys remain pinned until the new revision is
active and all earlier revision pods, including terminating pods, are gone.

A creation names its `resourceGroup` and optionally `placement: { isolationScope, computeProfile }`; without them the app
gets the default scope of the group and the default profile. A prepared Function identity has no active or
pending revision and cannot start a deployment, route or timer before configuration is accepted.

### Compute profile

The spec of an app sets CPU and memory, and the profile's own CPU and memory are not used. Everything else comes from the
profile: architecture, node selector, node affinity, tolerations, runtime class and extended resources such as GPUs. Every
instance requests the extended resources. Quotas do not count them, as for the other kinds.

A revision gets the profile that its app has when the revision starts. Another profile therefore needs a new revision, which
every change of the profile creates. A new revision starts beside the running one, so it needs its own free GPU or other extended
resource. If no node has room before the activation timeout ends, the new revision fails and the running one keeps serving.
The app keeps the new profile, so choose another one with the next change; saving again or a redeploy tries the same one.

## Control-plane API

All endpoints require authentication and are tenant-scoped. Normal tenant clients include
`X-Pole-Tenant-ID` as described in the [multitenancy documentation](../../../docs/multitenancy.md).

| Method   | Route                                                         | Purpose                                   |
| -------- | ------------------------------------------------------------- | ----------------------------------------- |
| `POST`   | `/api/v1/function-apps`                                       | Create an app and its first revision      |
| `GET`    | `/api/v1/function-apps`                                       | List apps                                 |
| `GET`    | `/api/v1/function-apps/{id}`                                  | Read an app and current revision details  |
| `PUT`    | `/api/v1/function-apps/{name}`                                | Change the app, usually in a new revision |
| `POST`   | `/api/v1/function-apps/{name}/redeploy`                       | Run the newest configuration again        |
| `GET`    | `/api/v1/function-apps/{name}/deletion`                       | Read what a deletion disconnects          |
| `DELETE` | `/api/v1/function-apps/{name}`                                | Start app deletion                        |
| `GET`    | `/api/v1/function-apps/{id}/revisions`                        | List immutable revisions                  |
| `GET`    | `/api/v1/function-apps/{id}/invocations`                      | List timer runs, or only the failed ones  |
| `POST`   | `/api/v1/function-apps/{id}/invocations/{invocationId}:retry` | Retry an eligible failed timer invocation |
| `POST`   | `/api/v1/function-apps/{name}/handlers/{handlerName}:run`     | Run a timer now, once                     |
| `GET`    | `/api/v1/function-apps/{id}/usage`                            | Read hourly usage buckets                 |

A change and a deletion take the version that a read returned as its `ETag` in `If-Match`. A change replaces the whole `spec`
and the tags; without `placement.computeProfile` the app keeps its profile. It gives each Secret by name, so the reads
of revisions show the name in `secretReferences.<ENV>.secret`, or `null` when the Secret no longer exists. They read all names
of an answer at once and check no permission for them: every role that reads or changes an app reads the Secrets of its group
too, which `OperationAccessArchitectureTests` keeps true.

Reads require `pole/functions.read` (Viewer) and invocation history requires
`pole/functions.logs.read` (Viewer). Create, update, redeploy, invocation retry and running a timer require
`pole/functions.write`; delete requires `pole/functions.delete` (both Member).

Every permission applies in the app's resource group, following the
[resource-group read scope](../../../docs/multitenancy.md#resource-group-read-scope):

- The list declares `ITenantReadScopedOperation`; `FunctionAppListQuery` takes `ReadScopeFor(request)`,
  narrowed by the optional `resourceGroupId`, for both items and `TotalCount`.
- Every route under `/{id}`, including revisions, invocations, retries and usage, declares
  `ITenantResourceByIdOperation<FunctionApp>`, and every route under `/{name}`
  `ITenantResourceByNameOperation<FunctionApp>`. `FunctionAppGroupLocator` answers 404
  `function-apps.not-found` outside the scope; a missing permission in the app's group is 403.
  Creation declares `ITenantResourceGroupByNameTarget`.
- `AddFunctionsAuthorization` registers the locator also under the app's resource type
  `pole/function-app`, so binding a Secret to an app requires `pole/functions.write` in its group.
  Secret references in the configuration need such an existing binding in the app's group.
- App writes update individual fields and never change `ResourceGroupId`. Workers, triggers and
  reconciliation stay tenant-scoped. All-groups pages use `IX_FunctionApps_Tenant_CreatedAt`; selected
  groups and their counts use `IX_FunctionApps_Tenant_ResourceGroup`.

`FunctionAppName` and `FunctionRoute` in `Functions.Application/Common` are the rules for a new app, for the API and for
manifests: a technical name of at most 30 characters, and a route of 3 to 63 characters that is not reserved.

The reads of an app return its version as `revision`, and `GET /{id}` also as an `ETag` with the app's ID. The version is
the number of the newest accepted revision, or 0 for an app without one. Every accepted configuration of a user or Git
moves it. A revision that becomes active or fails, scaling, Git plans and a deletion do not.

The reads of an app return `handlerCounts`: how many HTTP and timer handlers its active revision has, or its newest
one when none is active. `revisionNumber` and `isActive` say which revision that is. It is null for an app without a revision.

Create, update and redeploy return `202 Accepted` because Kubernetes provisioning happens asynchronously
through the outbox and a MassTransit consumer. Delete also returns `202 Accepted` after persisting
the deletion intent and event. The app's `ResourceDeployment` then removes the Kubernetes objects, and
the stored documents of the app are deleted after that.

Accepted creation, updates, redeploys, deletion requests, invocation retries and runs of a timer by hand, from the API or GitOps,
append one `pole/function-app` audit record in the same transaction, except a new attempt with equal
values. Image tag, compute profile and instance bounds are stored with values; environment variables, Secret references and
handlers (including their triggers) are recorded by name only. See the [Audit README](../Audit/README.md).

### Redeploy

A redeploy starts the newest accepted configuration again as a new revision, also when that revision failed. The request
has no body: the settings, tags and compute profile stay as they are. With `If-Match` it repeats only
the version that the caller saw. Like a change, it is refused while a revision is pending or the app is being deleted, and
for an app that has no revision yet.

Use it when something outside the configuration changed that instances read only when they start:

- **A rotated Secret.** Running instances keep the old value. An app with zero instances needs no redeploy: it reads the new
  value at its next start, once the value is delivered to the cluster.
- **A changed telemetry receiver of the target.** Every app needs a redeploy, also with zero instances, because its address
  is written into the revision when the revision starts.

It does not promise a new image: a node that already has the image of a tag starts it again. Give a new build a new tag.

A user may also redeploy an app that belongs to a Git repository. It is the only change of such an app by a user, because the
two cases above need no commit and the repeated configuration leaves nothing for Git to repair. It is a new version of the
app, so a Git plan that includes the app and waits for approval becomes outdated, as after any change. Create the plan again.

### Running a timer by hand

`POST /{name}/handlers/{handlerName}:run` with `{ "idempotencyKey": "..." }` starts a timer of the active revision now and
answers `202` with its `invocationId`. The invocation is a normal one: the same payload, attempts, retries and metering.
`ScheduledForUtc` is the time of the request. The schedule keeps its position, so the next planned invocation comes at its
time. When the function cannot start, the invocation waits; there is no time limit for that, as for a planned one.

- **The same key gives the same invocation.** This check comes first, so a repeat after a lost answer finds its invocation also
  when it has finished, another revision is active or the timer is off. It works for as long as the invocation is kept.
- **Overlaps.** With `Forbid`, any unfinished invocation of the timer refuses the request, and planned invocations are skipped
  while the one started by hand is not finished. With `Allow` it starts beside a planned one. With both, a timer
  has at most one unfinished invocation that was started by hand, no matter by whom, so nobody fills the queue. A retry
  is the exception: with `Allow`, a failed invocation started by hand can be retried while a newer one is not finished.
- **`If-Match` compares only the ID of the app in the `ETag`.** Another app that has got the name answers `412`. A newer
  revision does not, unlike in a change or a deletion: the invocation belongs to the active revision in any case, and the
  request replaces nothing.
- **`startedBy`** in the list of invocations is the user who started it, with the ID and email of the audit record, and null for
  a planned one. Everybody with `pole/functions.logs.read` (Viewer) can read it. It is removed with the invocation.

The transaction always updates the timer, also with `Allow`. Every start, planned invocation, promotion and deletion does
that, so MongoDB lets one of them commit and the others look again.

### Finding failed timer invocations

The list returns the newest timer invocations first, 50 by default and at most 200 (`take`). With `failedOnly=true`
it returns only runs that finally failed, with the same order and limit. MongoDB applies the filter before the limit,
so an old failure is found behind any number of newer successful runs. A run that waits for its next attempt or was
skipped is not included, and a run that a person retries leaves the list. It comes back if it finally fails again.

### How long timer invocations are kept

A finished invocation (succeeded, failed, skipped or cancelled) is removed 7 days after it finished. MongoDB
does this in the background, so it can stay about a minute longer. A failed invocation can be retried only until
then: the retry clears the expiry until the invocation finishes again, and a retry of a removed invocation
answers 404 `function-apps.invocation.not-found`. This limit never removes an invocation that waits, runs or has a
planned retry, whatever its age.

Removing an invocation does not start its occurrence again, because the timer keeps its own position in the schedule.
Usage buckets do not depend on invocations and stay.

Invocations that finished before vPole had this limit have no expiry. They stay until their app is deleted,
unless a retry finishes them again.

## Module boundaries

- [Functions.Domain](Functions.Domain/Functions.Domain.csproj) owns Function Apps, revision state,
  trigger specifications, durable timer/invocation state, and metering models.
- [Functions.Application](Functions.Application/Functions.Application.csproj) owns tenant-scoped
  endpoints, validation, Mongo transactions, quota admission, lifecycle transitions, migrations,
  and outbox events.
- [Functions.Events](Functions.Events/Functions.Events.csproj) owns lifecycle event contracts and
  immutable revision snapshots.
- [Functions.Runtime](Functions.Runtime/Functions.Runtime.csproj) owns Kubernetes reconciliation,
  the HTTP gateway, timers, Agent calls, endpoint discovery, Orleans coordination, scaling, and
  usage aggregation.
- [Pole.Functions.Protocol](https://www.nuget.org/packages/Pole.Functions.Protocol) owns the
  language-neutral Agent HTTP/JSON contract.
- [Pole.Functions.Sdk](https://www.nuget.org/packages/Pole.Functions.Sdk) is the official .NET
  handler API and in-process Agent runtime. Its source, sample, and tests live in the separate
  MIT-licensed [Pole.Functions repository](https://github.com/vpole-cloud/vpole-functions).

Function application data is stored in the main Pole Mongo database and scoped by `TenantId`.
Cross-instance runtime coordination is stored separately by the Orleans Mongo provider. See
[runtime architecture](docs/runtime-architecture.md#state-and-storage) for the ownership split.

Tenant quota admission reserves the Function App count, maximum workload instances, and CPU/memory
requests at `maxInstances`; during a rollout it temporarily admits the larger old/new allocation.
Invocation usage is metering, not an invocation-count quota. See [tenant
quotas](../../../docs/quotas.md) for the shared quota model.

Timer meter facts commit with durable invocation transitions. For HTTP, Pole requires the admitted
fact before dispatch but writes started/completed facts best-effort after user code may have begun;
usage is therefore operational telemetry rather than billing-grade accounting.

Usage and the start and end that a timer run shows use the clock of the server, not that of the Pod. See
[times and counting of usage](docs/runtime-architecture.md#times-and-counting-of-usage).

## Dependencies and configuration

The feature uses:

- MongoDB for Function resources, timers, invocations, usage, Orleans membership, and grain state;
- RabbitMQ and the Pole outbox for asynchronous revision provisioning and deletion events;
- Kubernetes Deployments, Services, EndpointSlices, probes, and scale subresources;
- Orleans, co-hosted in every `Pole.Server` instance, for distributed ownership and coordination;
- an RSA signing key for authenticated Pole-to-Agent protocol calls.

The optional `Functions:PublicUrl` is the address of the public gateway for callers. It is validated during startup.

Function runtime options live under `Functions:Gateway`, `Functions:Coordination`,
`Functions:Scaler`, `Functions:Timers`, `Functions:Orleans`, and
`Functions:AgentAuthentication`. Bound gateway, coordination, scaler, timer, and Orleans options are
validated during startup. The Agent authentication section is intentionally opt-in; without it the
Function gateway returns `function_runtime_unavailable`, and the provisioner, scaler,
timer/dispatcher, usage aggregation, and HTTP runtime services are not registered. Agent
authentication secures Pole-to-Pod protocol calls; it does not authenticate callers of a user
Function.

Operational details, ports, storage, RBAC, and failure behavior are documented in [runtime
architecture](docs/runtime-architecture.md#operations).

## Shared commands

`Functions.Application/Commands` holds what a user and a repository can both ask for. The commands name the app, its
group, its compute profile and its Secrets, as YAML does.

| Command                | Sent by                          | Result                                                                                         |
| ---------------------- | -------------------------------- | ---------------------------------------------------------------------------------------------- |
| `CreateFunctionApp`    | `POST`                           | An app that is ready to run: `Prepare` and `Configure` in one step                             |
| `PrepareFunctionApp`   | GitOps, `Prepare` phase          | The app, its registration, its route and an inactive placement                                 |
| `ConfigureFunctionApp` | `PUT`; GitOps, `Configure` phase | A new pending revision, tags and compute profile, a placement to run; nothing for equal values |
| `DeleteFunctionApp`    | `DELETE`; GitOps removal         | The app, its connections and its placement are deleting                                        |

- A user's command uses only the IDs that its authorization found by name, also for Secrets. A command from GitOps uses only the
  IDs of the accepted plan. Without either it is refused.
- Read access to a Secret is enough to name it. A Secret that the user may not read gets the same answer as a missing one, and
  its value still needs a binding for the app.
- A placement keeps its compute profile even when that profile is disabled later. Only a new choice must be available.
- A user's deletion confirms the connections of the app, as for [Redis](../RedisServices/README.md#shared-commands). GitOps sends
  the connections of the approved plan instead.
- A revision that becomes active or fails changes the admitted quota. A user's deletion that meets this change reads the app
  again, at most three times. After another accepted change it is refused only when it expects a version; a user's change is
  refused always.
- The placement stores no ingress settings, because the public address of a function belongs to the gateway.
- GitOps orders handlers by name. A command of a user keeps their order, which changes nothing at run time.

A redeploy repeats a stored configuration instead of taking a new one, so it is no command. It writes the revision with the
same step as `ConfigureFunctionApp`.

`FunctionCommandParityTests` compares the stored state, events, audit records and quota of both routes.
`ResourceCommandBoundaryTests` rejects an endpoint or a declaration that changes an app without a command.

## Repository GitOps

The `FunctionApp` provider follows the [repository contract](../GitOps/docs/repository-contracts.md).
A declaration names one ComputeProfile, with an optional named scope.
The Function route, group and scope cannot change after creation. Explicit resource requests
and limits retain the Function API's precedence over the selected compute profile.

Prepare reserves the resource, route and deferred placement without creating a revision or starting
routes, timers or Pods. Configure admits logical Secret/key references and creates one immutable
revision through the existing quota and outbox workflow. Updates and deletion of a Git-owned app by a user are rejected
by both API handlers and transactional persistence; only a [redeploy](#redeploy) is accepted. Current DTOs include `gitOps`
ownership.

Each poll compares the latest accepted revision (`NextRevisionNumber - 1`), even after a runtime failure
clears active and pending pointers. Managed changes produce a revision while preserving server image
credentials and unchanged trigger identities. A no-op preserves revision numbers, timestamps, timer
schedule versions and resource events. A missing latest revision blocks reconciliation. A changed
configuration waits for an existing pending revision; equal configuration can still complete as no-op.

Secret environment entries use logical IDs after resolution. Secrets owns native projection names and
keys; the runtime waits for those projections and retains previous references until rollout confirmation.

## Current limitations

- Pole accepts a ready image; build-from-source integration is not part of Functions yet.
- The public API stores an image tag and does not currently resolve it to an immutable digest.
- The create API does not expose an image pull-secret field, even though the internal revision model
  can represent one.
- HTTP and timer are the only triggers. RabbitMQ is used by Pole internally but is not a Function
  trigger.
- The official SDK and sample are .NET-only; a project template is not implemented. The protocol
  project is language-neutral, but another language needs its own compatible Agent implementation.
- HTTP request and response bodies are buffered and limited to 1 MiB by default. Streaming,
  WebSockets, and arbitrary header forwarding are not supported.
- Public/internal exposure is a network boundary only. Function caller authentication and forwarding
  standard `Authorization` or cookie credentials are not implemented.
- Timer execution is at-least-once, so handlers must be idempotent or deduplicate by invocation or
  occurrence identity.
- Invocation usage is observable through hourly buckets but is not currently enforced as a request
  or monthly billing quota.
- HTTP attempt state lives in one Agent process. Pole keeps reserve, execute, and status calls on
  the selected Pod and does not retry user code after an ambiguous start.
- Cold starts add activation and image startup latency. A request fails when the configured
  activation or execution deadline is exceeded.
- A request that arrives while its function is being scaled down waits for the end and then, if needed, for a new pod.
  The activation timeout covers both. See
  [calls during a scale-down](docs/runtime-architecture.md#calls-during-a-scale-down).
- A function that is called more often than its scale-down delay keeps all its instances, also the additional ones of
  an earlier peak.
- On most clusters a new pod first
  [waits for its network policy](../../../docs/deployment-targets.md#the-start-of-a-pod), about 6 to 9 seconds on K3s. The
  activation timeout includes this wait. When the timeout ends during it, the
  [reason of the failure](docs/revision-lifecycle.md#why-no-instance-became-ready) is `WaitingForNetworkPolicy`.
- Suspend/resume has no public API.
- An active revision serves while its `ResourceDeployment` is applied, verified or updated, and stops
  when that deployment has failed. During each automatic retry of a failed deployment it serves again. If the only reason
  of the failure is that the cluster does not answer, the pods that run
  [keep serving](docs/runtime-architecture.md#when-the-cluster-does-not-answer), but no pod starts.
- Scaling is owned by the Pole runtime; KEDA, Knative, and Kubernetes HPA are not integrated.
- The console creates, changes, connects and deletes functions and shows their runs and releases. Starting a run by
  hand has no API yet.

## Tests

Integration coverage is split between [Function App control-plane
tests](../../../tests/Pole.Tests.Integration/FunctionApps) and [runtime and protocol
tests](Functions.Tests). Kubernetes manifests are tested without
requiring a live cluster. General server startup can be exercised with the [Aspire local
workflow](../../../docs/aspire-local-development.md); Function Agent signing keys still have to be
configured explicitly.

`FunctionSecretActivationKubernetesTests` uses the selected Kubernetes lab's BuildKit and Harbor
to publish the real authenticated SDK fixture. It exercises the Secret projection target, Function
resource manager, EndpointSlice registry, Agent metadata validation and an authenticated invocation.
The manager advances the deployment from zero to one replica; the provisioner then validates the
SDK and requests promotion. Port forwarding changes only the test transport and retains the real
Pod UID used by Agent authorization. Secret owner reads and baseline readiness are fixture
capabilities; lifecycle callbacks apply Domain transitions in memory. Mongo tests separately cover
durable lifecycle, ownership, quota and outbox transactions.

`FunctionStartProblemKubernetesTests` starts two revisions that cannot become ready, one with an image that the registry of
the lab does not have and one whose program ends at once, and reads the reason from the real pods.
