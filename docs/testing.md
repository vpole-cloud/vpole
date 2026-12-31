# Testing

Pole currently uses a **backend integration-first** testing setup.

Deployment-target changes should cover bootstrap idempotency and replica races, platform-admin authorization, write-only encrypted credentials, kubeconfig input hardening, two-target client routing, revision/connection-version cache behavior, workload admission, health observation fencing, and service-account metadata tamper resistance. The focused Mongo-backed suite is under `tests/Pole.Tests.Integration/DeploymentTargets`.

Resource placement changes should cover default/additional scope ownership, tenant-safe nested
APIs, atomic scope-target get-or-create, placement-versus-deletion races, generation-fenced
reconciliation, namespace ownership labels, reference registration/removal, retry recovery,
and finalization. The focused slice is under
`tests/Pole.Tests.Integration/ResourceGroups`. Namespace manager tests use fake Kubernetes
HTTP responses; a live cluster is not required for this slice.

Resource registration changes should additionally cover stable identity uniqueness, exact
idempotency, tenant and group isolation, caller-owned transaction rollback, registration-fenced
ResourceGroup deletion, paginated listing, and batched group counts. Each resource provider must
prove registration on create and unregistration on final deletion.

Outbox changes should cover state transitions, required versioned event identities, settings
validation, keyed-write deduplication, concurrent Mongo transactions, publish/retry/abandon
lifecycle, cancellation, and bounded terminal cleanup. The focused tests are under
`tests/Pole.Tests.Integration/Database`, `tests/Pole.Tests.Integration/Outbox`, and
`tests/Pole.Tests.Integration/Events`. Most processor tests use a narrow fake publisher, while
the event-identity contract test uses a disposable RabbitMQ Testcontainer to prove real
publish/consume behavior. Mongo persistence and concurrency tests use the existing replica-set
Testcontainer.

The shared integration test suite lives in:

- `tests/Pole.Tests.Integration`

Independently testable feature behavior can live beside the feature in a dedicated test project. The current feature-local suites live in:

- `src/features/Functions/Functions.Tests`
- `src/features/GitProviders/GitProviders.Tests`
- `src/features/SourceBuilds/SourceBuilds.Tests`
- `src/features/RedisServices/RedisServices.Tests`
- `src/features/RedisServices/RedisServices.Tests.Integration`
- `src/features/RedisServices/RedisServices.Tests.Kubernetes`
- `src/features/Postgres/Postgres.Tests`
- `src/features/Postgres/Postgres.Tests.Integration`
- `src/features/Postgres/Postgres.Tests.Kubernetes`
- `src/features/SeaweedFS/SeaweedFS.Tests.Kubernetes`
- `src/features/WebServices/WebServices.Tests` runs the infrastructure-free WebServices checks, including those using a fake Kubernetes client.
- `src/features/WebServices/WebServices.Tests.Integration` starts a Mongo replica set for BSON schema validation, WebService creation, and deployment completion. Create tests send requests through Mediator, substitute the platform Contracts, and verify WebService, release, and outbox writes in Mongo.

## Current approach

Pole uses a **hybrid test layout**. Infrastructure-free feature checks live in sibling `*.Tests`
projects. Feature-owned Mongo and Mediator scenarios live in `*.Tests.Integration`. Central
`Pole.Tests.Integration` retains real cross-feature and HTTP slice guarantees. Live cluster checks
run in `*.Tests.Kubernetes` projects, and full-stack scenarios run in `Pole.Tests.E2E`.

A feature-local test project should reference only the production projects it exercises. Do not reference `Pole.Server`, copy shared integration fixtures, or include test source files from outside the project directory.

Current coverage focuses on:

- handler and mediator flows
- persistence and transaction behavior
- pagination and filtering
- API result-to-HTTP mapping
- manifest generation checks for infrastructure-facing features
- live Kubernetes checks for selected end-to-end resource flows

This keeps tests close to the real application behavior without needing to boot the full local development stack for every test.

## Infrastructure

The integration suite uses:

- **xUnit**
- **Testcontainers**
- **MongoDB 7.0** in a disposable container
- **ASP.NET Core TestHost** for API slice tests
- **Kubernetes official C# client** for cluster-backed tests

MongoDB is started as a **single-node replica set** because the application uses Mongo transactions, and transactions require replica set support.

It does not delete expired records (`ttlMonitorEnabled=false`). Tests use fixed dates, so MongoDB could otherwise remove
a record between the write and the read of a test. A test of a TTL index checks the index and not the deletion.

The integration fixture uses `mongo:7.0` by default. A developer can override only the local
Testcontainers image with `POLE_TEST_MONGO_IMAGE`. This makes MongoDB 7 the standard
integration gate while retaining an explicit MongoDB compatibility check:

```bash
POLE_TEST_MONGO_IMAGE=mongo:8.0 dotnet test tests/Pole.Tests.Integration/Pole.Tests.Integration.csproj -maxcpucount:1 -nodeReuse:false
```

Run that override before claiming MongoDB 8 support, or add it as a separate CI matrix job.

A container that must know its host port before it exists, such as the Mongo replica set member, starts through
`FixedPortContainer`. Nothing can hold that port until the runtime binds it. When the runtime reports it as taken,
the helper removes the failed container and tries a new port, three attempts in total; any other failure is thrown
at once. The output in the raw test report and the exported phase evidence (`ContainerPortTaken`, then
`ContainerStarted` or `Failed`, with the attempt number) show every such start. Use a port assigned by the runtime wherever the container does not need to
know it.

The browser container of the E2E tests is shared by a whole job and starts through `SharedContainerStart`. It tries a
server error (5xx) of the runtime again, three attempts in a round with a new container each time. A failed round does not
decide about the job: the next test that needs the container starts a second and last one. A round may take three minutes.
Every failed attempt is in the phase evidence as `ContainerAttemptFailed` with its number, `status`, `step` and `cause`,
also when a later attempt succeeds, and the job then shows a warning. A `step` that begins with `helper-` belongs to the
cleanup container that Testcontainers starts before the first container of a process. `unlisted` means that the text or
the method is not known; the text itself never leaves CI. `ContainerStartFailure` and `scripts/export_test_evidence.py`
share the words, and a test compares them.

When a Kubernetes test waits too long, `CreateTimeoutExceptionAsync` ends its message with a `Pod states:` line. CI
publishes only this line, as `pods`: the phase and the scheduling, waiting and terminated reasons of up to 12 pods in the
test's namespace that are not ready, with their init containers. The exporter proves each reason with its own list and
shows any other one as `unlisted`. `pull-limit` means that a registry refused a download because of its limit. A wait for a
pod must throw this exception, because an assertion does not say why the pod is not ready.

## Generated feature starter

The [metadata-feature starter](../templates/feature/README.md) is validated through its generated
output, not by compiling template files as a production module. Run
`python3 scripts/check_feature_template.py` with the pinned SDK and a Docker-compatible runtime.
The isolated source snapshot retains production analyzers and runs the full existing architecture
suite plus generated Domain/BSON/event and HTTP/Mongo/outbox tests with no filters or skips.
Reports include source fingerprint, test-run ownership, coverage and checked TRX totals.

The selected local quality gate and the dedicated CI job require this lane when template behavior changes.
Proven template-only formatting uses `check_feature_template.py --format-only`, without build or Mongo suites. It does not need the live
Kubernetes lab and does not replace other publication checks. Plain generator automation tests
prove safe scaffolding only; they are not evidence for transactions or API binding.

## Test layers

The current suite intentionally mixes a few different test layers inside one project:

- integration tests around handlers, mediator flows, and persistence
- API slice tests through `TestHost`
- manifest tests that validate generated Kubernetes resources without requiring a cluster
- live Kubernetes tests that apply resources to an already-running cluster and verify the result through the Kubernetes API

The default choice should still be the cheapest useful boundary. Most behavior should be covered without needing a live cluster.

Use the [feature test contract](feature-test-contract.md) when planning a feature or material
behavior change so tenant isolation, concurrency, retries, placement, cleanup, and skipped
infrastructure lanes are explicit before implementation.

For infrastructure-aware features, normal handler and mediator tests should prefer small fakes or in-memory adapters for external systems. The real infrastructure path should then be covered separately by manifest tests and a small number of live cluster tests.

### Kubernetes test levels

Prove Kubernetes behavior at the cheapest level that can show it:

| Level             | Proves                                                                                                                                       | Where                                                                           |
| ----------------- | -------------------------------------------------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------- |
| T0 fake API       | What Pole sends and how it reacts to API answers: apply, replace, conflicts, ownership, cleanup, status reads, watches, multi-target routing | feature `*.Tests` with `FakeKubernetesApi` from `tests/Pole.Testing.Kubernetes` |
| T1 manifests      | Object shape: names, labels, selectors, ports, env, storage, TLS, ingress                                                                    | `Layer=Manifest` tests, no cluster                                              |
| T2 live lab       | What only real controllers and nodes do: scheduling, images, storage provisioning, NetworkPolicy traffic, ingress traffic, controller timing | `*.Tests.Kubernetes` against the lab                                            |
| T3 E2E on stub    | Full product flows through the UI and API on fake clusters                                                                                   | `Pole.Tests.E2E`, `POLE_E2E_KUBERNETES=stub` (default)                          |
| T4 E2E on the lab | The same scenarios with running workloads, Harbor and BuildKit                                                                               | `Pole.Tests.E2E`, `POLE_E2E_KUBERNETES=lab`                                     |

`FakeKubernetesApi` keeps objects in memory and answers the client like the API server: resource
versions, preconditions, merge and JSON patches, the scale subresource, label and field selectors,
paged lists, watches, finalizers, delete-collection and namespace deletion. It does not implement
server-side apply or strategic merge patches and answers them with 415. It is not a hand-written
response list, so a test states the cluster it starts from and observes what Pole left behind.
`KubernetesApiContract` pins that behavior; it runs against the fake in
`tests/Pole.Testing.Tests/FakeKubernetesApiContractTests.cs` and against the lab in
`tests/Pole.Tests.Kubernetes/KubernetesApiContractTests.cs`. Add a scenario there before a test
depends on new fake behavior. Watch bookmarks and pod logs depend on server timing or running pods,
so the contract does not check them; behavior that depends on them needs T2 or T4 evidence. `src/features/WebServices/WebServices.Tests/WebServiceKubernetesApplyTests.cs`
is the canonical T0 example. New tests use the fake instead of a feature-owned `DelegatingHandler`;
existing hand-written handlers migrate when their tests change.

Controllers do not run unless a host asks for them. Unit tests set workload status explicitly, so the
state under test is visible in the test. `SimulateControllers` makes the fake create ReplicaSets and
pods for Deployments, pods and claims for StatefulSets, bind claims, collect garbage by owner and
finish namespace deletion; it also models container readiness and logs. Only the E2E stub host
enables it; `tests/Pole.Testing.Tests/FakeKubernetesControllerTests.cs` checks it with Pole's own
workload observation.

`FakeKubernetesServer` serves a fake over HTTPS with its own certificate authority and token, so a
separate process reaches it through an ordinary kubeconfig that passes Pole's strict validation.

### Frontend test levels

Prove console behavior at the cheapest level that can show it:

| Level      | Proves                                                                                        | Where                                          |
| ---------- | --------------------------------------------------------------------------------------------- | ---------------------------------------------- |
| Vitest     | Hooks, models, API clients and components in jsdom                                            | `src/api/frontend/src/**/*.test.ts(x)`         |
| UI tests   | The built console in a real browser: navigation, UI states, tenant scoping, layout on a phone | `src/api/frontend/ui-tests`, `npm run test:ui` |
| Aspire E2E | Journeys that need the real backend, Keycloak and clusters                                    | `tests/Pole.Tests.E2E`                         |

Vitest does not stop a test that passes its time limit, and while its `act` call runs, the next tests render
nothing. `src/test/setup.ts` therefore waits for that call before an `afterEach` at the top level of the file
runs; one inside `describe` runs earlier. Await every `act` call and do asynchronous work of a component test
inside one. To move a fake clock by minutes, prefer
`vi.advanceTimersByTime` inside `act` when nothing between the timers waits for an answer: the asynchronous
version takes a turn of the event loop for each timer.

UI tests run the `ui-test` build of the console (`vite build --mode ui-test`) in the pinned Playwright
browser container (`mcr.microsoft.com/playwright:v<version>-noble`, started with podman or docker; set
`POLE_UI_CONTAINER_CLI` to choose). That build signs in through `src/test/uiTestKeycloak.ts` instead
of Keycloak and sends API requests to its own origin, where `FakePoleApi`
(`ui-tests/support/fakePoleApi.ts`) answers them. A test states what the API answers, then checks
what the console shows and what it sent. Any request the test did not declare fails it, and every
request is recorded, so tests assert `Authorization` and `X-Pole-Tenant-ID` directly.
Realtime is off unless a test calls `realtime.enable()`; the ui-test build then connects to a fake
hub (`src/test/uiTestRealtime.ts`) that the test drives as the server would, sending changes,
interrupting the connection or revoking access, and inspecting the console's subscriptions.
`ui-tests/realtime.spec.ts` is the example. `api.holdReads()` keeps a refresh running while a test acts;
`ui-tests/background-refresh.spec.ts` uses it to prove that a refresh does not swallow a click.
`npm run build` fails when the production console imports anything from `sandbox/`, `ui-tests/` or
`src/test/`, and rejects a bundle that contains the ui-test sign-in or realtime hub.

The fake cannot drift from the server unnoticed. `FakePoleApi` checks every exchange against
`ui-tests/openapi.json`, the server's OpenAPI document: a request to an operation the server lacks, a
request body it would not accept, or a fake response it could not send (a missing required field, an
unknown enum value or an extra property) fails the test. `python3 scripts/openapi_snapshot.py --write`
regenerates the document from `Pole.Server` at build time without any infrastructure; the gate and CI
run `--check` and fail when the committed snapshot is stale. Every endpoint must declare its success
response (`Produces<T>()`, `Produces(204)`, a redirect status or typed results), and the check fails
on one that does not, because an undeclared body cannot be checked.

The [console sandbox](../src/api/frontend/README.md#run-the-console-on-fake-data)
(`npm run dev:sandbox`) uses the same fake and fixtures for development by hand. Keep fixtures that
both need in `ui-tests/support`. `ui-tests/sandbox.spec.ts` runs against the sandbox's own dev server
and fails when a registered view, resource section or create form asks for something the sandbox does
not answer; `sandbox/scenario.test.ts` checks its answers against the OpenAPI document in every state.

`ui-tests/shell.spec.ts` is the canonical example. Locate elements by role, label and text rather
than CSS, and assert layout invariants (`ui-tests/support/layout.ts`) instead of screenshots, which
wait for the console redesign. A test waits for the visible result of a scroll, resize or redraw,
never for a frame or a fixed time, and expects an order of items only when the server promises it. Only
a test that proves that nothing moved may wait for frames, as `ui-tests/live-log.spec.ts` does.
Each module spec has a desktop and phone, light and dark matrix of its
screens and notable states: the page fits the viewport, text reaches WCAG 4.5:1 contrast, the
link of the open section stays visible, and long values wrap or scroll within their region. Keep
presentation and UI-state checks here; Aspire E2E keeps the journeys that need real integration and
no longer captures layout screenshots or switches themes. The browser smoke journey still runs at
desktop and phone sizes to prove behavior, not layout.

## Requirements

Before running the integration suite:

- make sure a **Docker-compatible container runtime** is running (Docker or a configured Podman socket)
- make sure the .NET SDK for the repo is installed

On Linux kernels 6.19 through 7.0.13, MongoDB can be affected by an upstream TCMalloc
incompatibility. Prefer running Mongo-backed tests on kernel 6.18 or 7.0.14+. Use the image
override above when checking a specific MongoDB version.

The lab records its Docker-compatible endpoint in state. Container-bearing test assemblies apply
that endpoint and the Aspire runtime before Testcontainers or Aspire starts, so the separate
`dotnet test` process also uses the Podman socket selected by `lab.sh up`. Explicit Docker,
Testcontainers, and Aspire environment variables remain overrides. If the configured container
runtime is not running, Testcontainers will fail before tests start.

Cluster-backed tests use the reproducible [local Kubernetes test lab](../infrastructure/kubernetes-lab/README.md).
Start the lab once before the backend suite. Linked worktrees discover the primary worktree's
shared default state and target without reading the ambient kubeconfig. `POLE_K8S_LAB_STATE` and
`POLE_K8S_LAB_TARGET` are optional overrides for deliberately non-default lab selections.

## Parallelism across worktrees

Test isolation and host capacity are separate constraints. Independent worktrees have isolated test
resources, including Docker/Testcontainers and Kubernetes resources. Kubernetes namespaces and
container ownership use worktree/run identities; see [E2E isolation and cleanup](aspire-e2e-testing.md#parallelism-and-cleanup).

- **Different worktrees:** Docker-backed suites are relatively light and may run concurrently.
  Kubernetes-backed suites can also overlap safely at the resource-isolation boundary, but are heavy.
  Default to one Kubernetes-backed run at a time, including Aspire E2E/Harbor/BuildKit workflows that
  use the lab. The coordinating agent may allow overlap when current CPU, memory and disk capacity
  support it; reduce concurrency when saturation or contention appears.
- **One worktree:** build outputs are shared. Serialize restore/build against builds and tests using
  those outputs. After building, distinct infrastructure-free projects may run in parallel with
  `--no-build --no-restore`; do not split one project into overlapping invocations. Serialize
  infrastructure lanes according to the configured group limits.
- **Shared lab lifecycle:** existing lifecycle locks and worktree-scoped cleanup still apply. Test
  isolation does not authorize resetting shared services or cleaning another worktree's resources.

**Optional host queue.** When a `slot` command is on `PATH`, `quality_gate.py` holds a machine-wide slot
for the solution build with its OpenAPI snapshot, the generated-template check, each backend test group
and the frontend tests, so parallel sessions queue instead of exhausting memory. Other steps, such as
structural checks and the small `ChangeProof` helper build, do not queue. `slot` is a personal tool outside this repository. The gate calls
`slot hold <build|unit|integration|e2e> --label <text>`, waits for `acquired` on its standard output
and closes its standard input to release the slot. Waiting is not counted in step durations. The gate
runs unchanged without the command, in CI, or with `POLE_HOST_SLOTS=off`.

A direct `dotnet test` run does not queue by itself. When `slot` is installed, start tests that need
containers through it, also while the machine looks idle, because another session can start heavy work at any time:

| Direct run                                                                     | Command                                             |
| ------------------------------------------------------------------------------ | --------------------------------------------------- |
| A few integration tests chosen with `--filter`                                 | `slot run test -- <command>`; waits only for memory |
| Integration tests without a filter, or with one that selects most of a project | `slot run integration -- <command>`                 |
| E2E or Kubernetes-backed tests, also with a filter                             | `slot run e2e -- <command>`                         |
| Tests without containers                                                       | No queue                                            |

Put environment variables before `slot`, for example `POLE_E2E_KUBERNETES=lab slot run e2e -- <command>`.
`slot status` shows current work. A queued run can outlast a foreground command limit, so start a whole
suite in the background.

The primary agent tracks active heavy runs across its agents. The quality gate uses per-group
project limits and runs groups in sequence. Each selected profile retains complete suite discovery.

## Publication requirement

Before opening a draft PR, run `python3 scripts/quality_gate.py run --profile draft` on the final tree.
The complete PR diff selects structural-only, generated-template or behavioral lanes under
[the verification criteria](agent-delivery.md#local-and-ci-gate-profiles). Docs and proven formatting
do not require backend/frontend suites. Templates are validated through generated code. Behavioral
changes run every Fast project, the touched features' own test projects and changed frontend checks
without coverage; PR CI then runs the complete Fast/Services/stub-E2E/frontend profile. The full profile adds fresh
Kubernetes and lab E2E verification. A manual full CI run provides it for broad/infrastructure changes. Selected tests
must all pass without skips or filters. The one filter is the gate's own E2E stub lane: it excludes
`Requires=DataPlane` scenarios and proves that it ran every other listed test method (theory cases
count with their method). Unselected lanes are not claimed as passed.

The receipt can retain successful behavioral results across a later committed docs/proven-formatting
delta with the same target and merge base, while recording both source identities and fresh structural checks. Other
source changes and a new merge base require new relevant evidence; [new commits on the target alone do
not](agent-delivery.md#local-and-ci-gate-profiles). `verify` never silently blesses changed sources.
Summaries of failing selected tests must identify the tests and reason.

## Running tests

Run the feature-local Functions suite from the repository root with:

```bash
dotnet test src/features/Functions/Functions.Tests/Functions.Tests.csproj
```

Run the GitProviders and SourceBuilds suites the same way:

```bash
dotnet test src/features/GitProviders/GitProviders.Tests/GitProviders.Tests.csproj
dotnet test src/features/SourceBuilds/SourceBuilds.Tests/SourceBuilds.Tests.csproj
```

Run the Redis and PostgreSQL feature suites from the repository root:

```bash
dotnet test src/features/RedisServices/RedisServices.Tests/RedisServices.Tests.csproj
dotnet test src/features/RedisServices/RedisServices.Tests.Integration/RedisServices.Tests.Integration.csproj
dotnet test src/features/Postgres/Postgres.Tests/Postgres.Tests.csproj
dotnet test src/features/Postgres/Postgres.Tests.Integration/Postgres.Tests.Integration.csproj
```

The Functions, GitProviders, SourceBuilds, Redis, and PostgreSQL unit suites do not require Docker or the
shared integration fixtures. The Redis and PostgreSQL integration suites use feature-owned Mongo
fixtures and owner-provided preparation from Tenants.Testing and ResourceGroups.Testing. Their
live Kubernetes cases run in provider-owned *.Tests.Kubernetes projects, all in the Kubernetes group.

Run the architecture boundary checks from the repository root with:

```bash
dotnet test tests/Pole.Tests.Architecture/Pole.Tests.Architecture.csproj
```

This fast suite parses production C# and F# source without starting infrastructure. It protects
removed Mongo and Result APIs, requires named `*Filters` helpers for runtime Mongo filters, requires
closed `*Outcome` types at mediator endpoint boundaries, and verifies feature-owned DI composition and
feature project-reference boundaries. The `POLE001` analyzer enforces the raw Mongo query API
boundary during builds of explicitly migrated C# application projects; equivalent source checks
cover F# application projects in the architecture suite.

Run the integration suite from the repository root with:

```bash
dotnet test tests/Pole.Tests.Integration/Pole.Tests.Integration.csproj -maxcpucount:1 -nodeReuse:false
```

The extra flags are useful in constrained or sandboxed environments and are safe to keep for local runs too.

The normal repository-wide backend workflow is:

```bash
./infrastructure/kubernetes-lab/lab.sh up
./infrastructure/kubernetes-lab/lab.sh verify
dotnet test
```

The default `full` lab supplies every Kubernetes capability used by the solution, including the
three-cluster placement topology, cert-manager, CloudNativePG, Harbor, and
BuildKit. Lab lifecycle remains explicit: `dotnet test` validates and uses an existing lab but
never creates, resets, or deletes one.

## Optional lifecycle profiling

Set `POLE_TEST_TIMING_DIRECTORY` to a fresh artifact directory to record phase durations without
changing test selection. For example, profile the complete gate with:

```bash
POLE_TEST_TIMING_DIRECTORY="$PWD/.artifacts/test-profile/timings" python3 scripts/quality_gate.py run --profile full
```

The shared Mongo fixture records container, replica-set, client, outbox initialization and disposal.
The central Mongo/Mediator/API bases additionally record database preparation, per-case tenant/user
seed, service registration and construction, route mapping, host startup and cleanup. Database
fixtures record migrations once per database and scoped database disposal; GitOps records its cached
immutable catalog preparation. E2E and Kubernetes record named setup, readiness, cleanup action/group
and browser/namespace disposal phases independently of the bounded HTTP request journal. Mongo statistics contain command names,
counts and durations only; command documents, responses and credentials are never recorded. Command
statistics cover these explicit setup/cleanup phases, not requests inside the test method.

Use the gate's timestamped results directory to join the JSONL phases to TRX case identities:

```bash
python3 scripts/summarize_test_timings.py --results-directory .artifacts/quality/RUN --timings-directory .artifacts/test-profile/timings --output .artifacts/test-profile/report
```

The report includes every discovered .NET case and available frontend durations. Detailed phase
coverage is explicit: tests using other fixtures retain TRX timing but may have no setup breakdown.
Fixture phases remain separate from test phases. Unmatched or ambiguous records are reported rather
than attached to a nearby case. Never add overlapping case intervals or Mongo command durations to
wall time. In xUnit 2, reported execution duration excludes `IAsyncLifetime.InitializeAsync` and
`DisposeAsync`; UTC case intervals and explicit phases expose that otherwise missing lifecycle time.

Profiling is opt-in. Unavailable diagnostic storage does not change a test's exception or outcome.

## Central Integration isolation

`Pole.Tests.Integration` gives each persisted tenant scenario an immutable `IntegrationTestScope`:
tenant ID, user ID, email, unique suffix and a concrete `TestDatabaseScope`. Requests and preparation
helpers receive that context explicitly. Tenant and ResourceGroup preparation uses provider-owned
`Tenants.Testing` and `ResourceGroups.Testing`; no ambient current tenant or shared client headers are
switched between tests.

Four explicit xUnit tenant collections each have one Mongo replica set and a shared database. Schema,
indexes and immutable catalogs are prepared once per database. Tenant records remain until fixture
disposal, and every tenant-local query/assertion uses the case's tenant or owned resource identity.
Globally unique routes, hostnames, provider installation identities and document IDs must also be
unique per case; a different TenantId does not partition those indexes.

Catalog mutations, schema/migration tests and database-wide processors use a dedicated database per case. Such a class is
an `IIsolatedIntegrationTest` and names no collection, so xUnit makes it a collection of its own and gives it to the next
free worker. xUnit starts collections in a random order in each run, and one long collection that starts late keeps the
other workers idle; so split a class that needs more than about six minutes. Any two of these classes can run at the same
time. A test must not depend on state that the whole process shares, such as a static value, a fixed path or a metric of
another instance. Process environment mutation uses an exclusive collection, which runs alone at the end, and the classes
that replace Hangfire's log provider share the collection `HangfireLogging`.

`MongoReplicaSetFixture` borrows its server from a pool and gives it back after the class or tenant collection. A server
has one user at a time, because some tests look at the whole server, for example at its open transactions; so there are
never more servers than workers. When the user leaves an open transaction or a database that was not dropped, or the
server does not answer, the cleanup of the class fails the run and the server is replaced. Look for the cause then and do
not weaken the check. The test framework of the project stops all servers at the end.

`MongoIntegrationTestBase` starts with an empty database; isolated
API/Mediator bases prepare an explicitly selected immutable schema profile. Profiles apply complete
owner migration assemblies with the normal ordering and history, and cannot upgrade after creation.
The full profile remains the default for cross-feature scenarios and shared tenant databases;
identity, target and catalog-only cases use narrower profiles. HTTP hosts, DI providers and their mutable
fakes remain per case. Never reset shared storage or switch a fixture's database handle. A narrowly
scoped database-wide assertion may use a local database lease inside an otherwise tenant-owned test.

The committed xUnit runner defaults work with ordinary `dotnet test`. Gate overrides use standard
xUnit RunSettings: four workers locally and in the dedicated CI job.
Collections serialize their own cases and may
overlap other collections up to that limit. Large GitOps scenarios use concrete classes with shared
explicit helper bases rather than one partial class that serializes the whole family. The fixture
contract test requires a tenant collection for a class that shares a database and refuses one for an isolated class.
Tracked rename maps preserve the original case inventory when a class is split.

## Feature integration suites

Share one HTTP host and one migrated database by default. Give each case its own tenant and unique
IDs, and scope its queries, assertions and fake call counts to them. Run cases that share a host
serially; reset switchable fakes and the clock before each case.

Use a separate host and database for a collection or group of cases when their work would affect
other groups, such as a database-wide job. Use one per case only when its state cannot be scoped:
schema or migration changes, an empty database, host startup or configuration, or a database-wide
result that cannot be attributed to the case. Explain why next to the test. Different fakes, time or
convenience are not reasons.

Never drop, reset or clean a shared database. A host or database created for one group or case is
disposed with it. When a case asserts that its tenant has no documents, also prove that the same
query finds them after a successful operation: a filter with the wrong stored ID type matches nothing.

`SeaweedFSHostFixture` is the reference: an API host and a retention host use separate databases in
one Mongo container, external contracts are routed to the case that owns the tenant, and
`ResetDatabaseAsync` throws. Suites that still reset their database follow this rule when they are
migrated. The central suite keeps its own stricter isolation described above.

## Code coverage

Both local and CI profiles require backend coverage. They use the selected project inventory,
bounded executor and built-in Microsoft Cobertura collector. After restoring/building, the backend
lane can run directly. Prepare the full lab when selecting the full profile.

```bash
python3 scripts/quality_gate.py backend --results-directory .artifacts/backend-new-run
```

Choose a fresh directory inside the worktree for every invocation; old manifests and TRX files are
rejected. The executor records each project's command, outcome and coverage files, then rejects
missing, failed, skipped, empty or aborted suites. `python3 scripts/quality_gate.py run --profile pr` and `full`
invoke this same backend lane; the local `draft` profile runs its selected projects without coverage.

The lane evaluates actual project roles and assembly names in one MSBuild invocation and writes
`coverage.runsettings` plus `coverage-settings.json`. Only production and migration assemblies are
instrumented; tests, test-support libraries and third-party binaries are excluded. Child-process
coverage stays enabled, including product assemblies started by E2E. The manifest records the
settings hash, included assemblies and observed modules; unexpected modules fail the lane.

Focused development checks may still use plain `dotnet test` without coverage. To collect coverage
for one focused project, generate settings in a fresh directory and add the collector:

```bash
rm -rf -- .artifacts/coverage/backend/raw .artifacts/coverage/backend/report
python3 scripts/quality_gate.py coverage-settings --results-directory .artifacts/coverage/backend/settings
dotnet test src/features/GitProviders/GitProviders.Tests/GitProviders.Tests.csproj \
  --no-build --no-restore --settings .artifacts/coverage/backend/settings/coverage.runsettings \
  --collect:"Code Coverage;Format=Cobertura" \
  --results-directory .artifacts/coverage/backend/raw
```

The repository pins ReportGenerator as a local .NET tool. After collecting one or more backend
Cobertura files, restore the tool and merge them into an HTML report:

```bash
dotnet tool restore
dotnet tool run reportgenerator \
  "-reports:.artifacts/coverage/backend/raw/**/*.cobertura.xml" \
  "-targetdir:.artifacts/coverage/backend/report" \
  "-reporttypes:Html;Cobertura;MarkdownAssembliesSummary" \
  "-filefilters:-**/obj/**;-**/*.g.cs;-**/*.generated.cs"
```

Run frontend tests with V8 coverage using:

```bash
npm run test:coverage --prefix src/api/frontend
```

Its HTML report is written to `src/api/frontend/coverage`. CI collects backend coverage during the
complete backend lane and frontend coverage during the Vitest run, writes separate
summaries to the Actions run page, and uploads both HTML reports as 14-day artifacts. Coverage has
no threshold yet; establish a representative baseline before using it as a merge gate.

Line or branch coverage only shows whether code executed, not whether assertions proved the right
behavior. Coverage also depends on which processes inherit the collector environment; verify
observed product modules before attributing coverage to a separately launched Aspire service.
E2E results remain behavioral evidence even when an external process is absent from coverage.

To run the lab contracts and only the cluster-backed webservice tests:

```bash
dotnet test tests/Pole.Tests.Kubernetes/Pole.Tests.Kubernetes.csproj
dotnet test tests/Pole.Tests.Integration/Pole.Tests.Integration.csproj --filter WebServiceKubernetesTests
```

To run only the cluster-backed Postgres tests:

```bash
dotnet test src/features/Postgres/Postgres.Tests.Integration/Postgres.Tests.Integration.csproj --filter PostgresKubernetesTests
```

To run only the cluster-backed Redis tests:

```bash
dotnet test src/features/RedisServices/RedisServices.Tests.Integration/RedisServices.Tests.Integration.csproj --filter RedisKubernetesTests
```

Smaller `minimal`, `multi`, and `topology` profiles remain available for focused development; see
the lab guide for their capability contract. Plain repository-wide `dotnet test` expects the full
profile. Cluster-independent Kubernetes manifest tests can be selected without a lab:

```bash
dotnet test Pole.slnx --filter Layer=Manifest
```

## Entity construction

Factory methods are the standard way to construct entities in both production code and tests.

Prefer factory methods over direct record or class construction because they:

- keep defaults centralized
- reduce breakage during model refactors
- make tests follow the same creation path as the application
- avoid duplicating lifecycle fields and derived defaults in test code

For generated infrastructure identifiers, prefer shared generators and helpers over hand-built strings.

Tests that create external resources should register cleanup immediately through `TestResourceScope`
instead of maintaining nullable identifiers in a large `finally` block. Execute the test body through
`await resources.RunAsync(async () => { ... });` so a body failure and subsequent cleanup failures
are both preserved. Register restoration before changing shared state, including operations whose
response may be lost after acceptance. Cleanup runs in reverse
registration order, continues after individual failures, and reports them together. Use a cleanup
sequence when one resource has ordered deletion and observation steps that must all be attempted.
Use a concurrent cleanup group only for independent resources such as same-run namespaces on
different lab targets.
Kubernetes cleanup must retain the namespace UID and ownership-label checks; do not register deletion
of shared operators, volumes, ingress controllers, or other lab infrastructure.
`OwnedTestNamespace` implements that contract: it deletes with a UID precondition and then deletes the
remaining pods without a grace period, because a terminating namespace admits no new pods. Tests that
verify graceful pod shutdown must observe it before disposal. The namespace controller needs about
20 seconds per namespace on the lab's `default` target regardless of content, and several deletions
take about as long as one, so `KubernetesIntegrationTestBase` only requests deletion and
`KubernetesClusterFixture` waits for every requested namespace concurrently when the collection ends.
A namespace that is not deleted in time fails the collection cleanup and therefore the test run.

## Deterministic E2E contracts

Use `TestWait.UntilAsync` for asynchronous server or Kubernetes probes. It uses a monotonic deadline
and bounds the awaited probe itself; pass its callback token through every HTTP, Kubernetes and
heartbeat request. Use Playwright assertions for visible conditions with a known resource ID,
workspace and section. `NetworkIdle`, option position, global inventory counts and an old Ready
replica do not establish acceptance of the intended operation. Keep real quiet/freshness windows
and the existing latency budgets; a longer timeout is not a synchronization fix.

Bind native readiness to the accepted revision/generation, observed generation, expected spec and
updated/available replicas. Choose profiles and resources by owned IDs, then read back the saved
configuration. Remove owned profiles only after their workloads. Deletion probes accept 404 as
complete and 2xx as pending; unexpected 401/403/5xx terminate that phase with a safe status.

SignalR evidence represents current coverage rather than a union of historical acknowledgements.
Correlate invocation, connection, document and subscription epochs; false/empty acknowledgements
replace previous coverage, and responses after close/unsubscribe cannot restore it. Record HTTP
success, rejection, cancellation and transport failure separately. Intercepted request failures must
fault the phase task immediately, preserving the original exception instead of waiting for a second
timeout.

### Safe failure evidence

`TestResourceScope.RunAsync` activates a bounded `TestPhaseJournal` for the body and cleanup;
`E2eApiClient` records metadata for API attempts in that context. Browser tests create pages through
`BrowserEvidence.NewPageAsync(context)` so the same journal observes page requests until close.
Tests without a resource scope still receive a separate browser journal. Scenario-specific code may
record selection, accepted revision/generation and stream transitions using typed fields. Register
an exact deployment/UID/container request observation before a single Follow action; allow native
actionability waiting to finish before starting the request-completion deadline.

Evidence accepts only phases, monotonic elapsed times, request and attempt numbers, HTTP status, a container's exit code, the listed step and
cause of a failed container start, the stable `code` of a problem response, typed revision/generation values supplied by the authoritative parser, and hashed resource/instance/
container/scenario identifiers. It never records credentials, cookies, headers, complete URLs,
arbitrary request/response payloads, exception messages or workload logs. CI exports a code only when it is a literal in the API source. Files have at most 1024
records: a longer scenario keeps its first 512 and at least its last 256, and a `Truncated` record
between them counts the omitted ones. Storage failures cannot replace the original scenario failure. A missing evidence file is
a diagnostic gap, never proof that a request succeeded or no request happened.

CI always exports allowlisted TRX outcomes plus JSON phase and headroom summaries, including on
failed runs. Failed outcomes include a fixed error category and up to eight source locations
(tracked repository-relative C#/F# filenames with valid line numbers). Unknown exception types
remain `unknown`; absolute paths, method arguments and arbitrary exception text are discarded.
Known Kubernetes failure status names are mapped to fixed integer HTTP codes; resource-scope
failures also record the typed HTTP status directly, without reading exception messages or bodies.
A container that does not start is `container.port-in-use`, `container.exited`, or `container.api` with
the HTTP status of the container runtime and the cause `pull-limit` for a registry that refused a download because of its
limit, `image-pull` for another known pull error or `image-registry` for another error that names the registry of the
browser image or of the cleanup container. A MongoDB that does not start in the E2E fixture is `mongo.startup`
with up to eight errors: the event, the code and one of the causes listed in the export script.
A failed source build or release adds `api`: the failure code and up to eight errors of the API's log, each with the
logger, the exception types and a source location. The script exports such a name only when tracked API source
declares the type, uses the exception or contains the code as a literal; it shows any other name as `unlisted`.
A failure that contains the snapshot of the second API process adds `replica`: its state and exit code.
Raw TRX stdout, stack traces, messages, theory arguments and arbitrary payloads are excluded from
the published failure artifact. Headroom snapshots record free disk/memory and
sanitized node conditions before infrastructure stages and on failure; image-GC warnings remain a
separate infrastructure investigation until linked to a test failure by evidence.

A cancelled job has no TRX report, because the runner writes it at the end. So the test framework of
`Pole.Tests.Integration` keeps one small file for each running test (`RunningTestFiles`) and deletes it when the test
ends. The export writes the tests that are left to `running_tests` of `summary.json` and to the job log, with the seconds
since their start. One test with many minutes hangs; several with a few seconds mean that the job was slow. The files
hold the class, the method and the start, never the values of a theory, and the script exports a name only when tracked
test source declares its parts; otherwise it shows `unlisted`. No name at all means that no test ran at that moment, for
example because a fixture was starting.

A run can also be red although every test passed, because the cleanup of a class or collection failed. The report in
`summary.json` then has `cleanup_failures` with the class or the collection and a fixed category; `mongo.not-clean` means that the class left
an open transaction or a database on its [server](#central-integration-isolation).

## Notes

- Most test projects do not boot Aspire; only the focused E2E project starts the full service graph.
- The default test boundary is integration testing around real Mongo-backed handlers.
- Aspire and browser coverage is documented in [Aspire E2E testing](aspire-e2e-testing.md) and is
  included by plain `dotnet test` when the full lab is ready.
- The normal test command does not start Kubernetes. Start the reusable lab explicitly first.
- Use the full Aspire stack only for production startup wiring and workflows that cross real local services. See [Aspire local development](aspire-local-development.md).

## Harbor contract test

`HarborContractTests` uses the Harbor service declared by the full lab state. No Harbor or BuildKit
test environment variables are required:

```bash
./infrastructure/kubernetes-lab/lab.sh up
dotnet test tests/Pole.Tests.Kubernetes/Pole.Tests.Kubernetes.csproj --filter Category=HarborContract
```

The test port-forwards the lab service, reads the generated mode-`0600` credential file referenced
by state, creates a uniquely named private project and robot credentials through the real Harbor
API, and registers project deletion with `TestResourceScope`. A second test provisions two projects
with the same robot names and checks that cleanup by name deletes only the robots of one of them.
Credentials are never stored in tracked settings.

To also verify a real BuildKit push through the provisioned build robot:

```bash
dotnet test tests/Pole.Tests.Kubernetes/Pole.Tests.Kubernetes.csproj --filter Category=HarborBuildKitContract
```

The test uses the lab's pinned `buildctl` and a temporary port-forward to the shared BuildKit
service.

This contract test builds a hermetic `FROM scratch` image, pushes it to a unique private Harbor
project, verifies the digest returned by BuildKit, and removes the project afterward.

## Gate profiles and concurrency

Infrastructure-free tests of CI configuration, lab state parsing and cleanup helpers live in
`tests/Pole.Testing.Tests`. They run in Fast on every PR.

`python3 scripts/quality_gate.py run --profile pr` selects checks by the complete PR diff; PR CI runs
the same selection as parallel jobs, and agents run it locally only to reproduce CI.
When behavioral suites are required it runs Fast, Services and E2E on stub clusters plus frontend
(Vitest, UI tests, build and lint).
`--profile full` forces all groups, including Kubernetes, and runs E2E on the lab.

The gate sets `POLE_E2E_KUBERNETES` for the E2E project. In `pr` it lists the scenarios, lists those
with `Requires=DataPlane`, runs the suite with `--filter Requires!=DataPlane`, and fails unless the
run executed exactly the listed scenarios minus the excluded ones. In `full` it runs every scenario
with `lab`. The backend manifest and receipt record the mode, filter and excluded scenarios, and
`check-backend-reports` rejects evidence whose mode does not match its profile, so a stub run never
stands in for a lab run. CI uses the same classification; manual
workflow_dispatch and the nightly schedule (00:23 UTC on `master`) force full. Pushes do not cancel
a nightly run. A push that repeats the exact tree its pull request verified
[does not run the behavioral jobs again](agent-delivery.md#local-and-ci-gate-profiles). PR shell tests
exercise local fixtures. The full profile adds the SeaweedFS acceptance test, which creates its own cluster, and live
PostgreSQL backup recovery, which is an E2E scenario on the lab.

CI splits the backend suites of both profiles across parallel jobs. `quality_gate.py backend --lane` selects
a disjoint slice: `fast` (fast and feature Integration projects), `integration` (the central
`Pole.Tests.Integration` with four xUnit workers), `kubernetes` (the central `Pole.Tests.Kubernetes`),
`kubernetes-features` (the Kubernetes projects of features) or `e2e`; `all` is the local default. A pull
request runs `fast`, `integration` and three E2E shards on stub clusters. A full run, manual or nightly, runs `fast`,
`integration`, `kubernetes`, `kubernetes-features` and two E2E shards with every scenario. Only its Kubernetes and
E2E jobs need the lab. Each of them starts its own, checks it for leaked test resources and prints diagnostics
after a failure. `fast` and `integration` check the container runtime for leaked test containers. `--shard INDEX/COUNT` splits the E2E lane by whole test classes: it lists the suite,
assigns classes deterministically by the approximate durations in
`scripts/e2e_shard_weights.json`, which differ for stub clusters and the lab (weights only balance shards; unknown classes use the default),
combines the class filter with the stub filter of the `pr` profile and fails unless the shard executed exactly its
planned scenarios. Each job validates its own reports and uploads only a lane receipt (inventory,
counters and the E2E plan) plus Cobertura data. The `Backend report` job runs
`check-backend-lanes`, which requires every CI job of the profile exactly once from one commit,
each selected project exactly once and disjoint E2E shards that together cover every unexcluded
scenario, then merges coverage.

After [diagnosis](agent-delivery.md#diagnose-before-retrying-a-failed-run), `gh run rerun <run> --failed` repeats only
the failed jobs and the jobs that depend on them, on the same commit. The receipts of the passed jobs stay valid:
the report runs only when every backend job has passed, and it reads the newest receipt of each.

Each backend job uploads its [safe failure evidence](#safe-failure-evidence) as `backend-test-evidence-<job>`, where the
job is `fast`, `integration`, `kubernetes`, `kubernetes-features` or `e2e-<index>`. To download all of them, run
`gh run download <run> -p 'backend-test-evidence-*' -D <dir>`.

Plain `dotnet test` still discovers all .NET projects in Pole.slnx.

Each group runs with a separate project concurrency limit. Local defaults are Fast 4,
Services 2, Kubernetes 1 and E2E 1. CI defaults are 2, 1, 1 and 1 within each backend job. To override local
limits, create ignored `.quality-gate.local.json`, for example
`{"fast": 8, "services": 2}`, or pass `--config /path/to/limits.json`.
Group order prevents Kubernetes and E2E from competing with other test groups.
Measure project durations and host memory before raising heavy limits.
Restore/build use a single `dotnet` invocation each and let MSBuild schedule the dependency graph.
Locally, `buildMaxCpuCount` defaults to `"auto"` (the SDK's CPU-based limit); CI defaults to 2.
Set a positive integer to cap build workers. The local gate records build duration and sampled
host memory/headroom in its receipt. This is separate from test-project concurrency:
`integrationMaxParallelThreads` bounds central Integration xUnit workers (local 4, CI 2; the dedicated
CI `integration` job passes `--integration-max-parallel-threads 4`), using the standard runner setting.
Plain `dotnet test` uses the committed xUnit defaults and still runs all
.NET suites. Existing four-key files remain valid; a combined override is
`{"fast": 8, "services": 2, "buildMaxCpuCount": 8, "integrationMaxParallelThreads": 4}`.

The Architecture suite collects fresh project metadata and F# compiler arguments in one MSBuild
engine per test process, preserving imported/conditional properties and references. It does not
restore or compile projects and needs the solution outputs already built. No persisted metadata
cache is trusted. Test output separates input collection time from F# semantic checking.

Build once before tests. The backend manifest records the selected inventory, configuration
and per-project elapsed seconds. Each profile rejects failed, skipped and missing reports
within that inventory.
