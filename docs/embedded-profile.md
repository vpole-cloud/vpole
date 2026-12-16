# Embedded storage profile

`Pole:Profile=Embedded` runs Pole.Server application persistence, Hangfire and Functions Orleans
against one Skrynia SQLite file. MongoDB remains the default runtime profile. An ordinary build
of Pole.Server supports both profiles. From a clean Pole checkout, restore with the pinned SDK:

```bash
dotnet restore src/api/Pole.Server/Pole.Server.csproj
```

The repository's `NuGet.Config` maps the exact package IDs `Skrynia` and `PCRE.NET` to `vendor/skrynia`. That directory
contains the qualified Apache-2.0 package `1.0.0-dev.driver313.20261115.16` and its license.
The transitive PCRE.NET 1.6.1 archive, including native PCRE2, is also bundled and hash-verified.
Other public dependencies, including MongoDB.Driver 3.13.0, restore from nuget.org. To verify the package
digest and publish the server to `bin/embedded-server/app`, run:

```bash
scripts/build-embedded-server.sh
```

The script checks SHA-256
`561c74a72a8ba3e28c96f013ba196f76fddefb37b6c3ebd3745d2eef3cb0d7dd` in both the source and
the restored cache. The reference package and its upstream metadata are in
[vendor/skrynia](../vendor/skrynia/README.md).

Run the published production entrypoint with the normal Pole external service, encryption-key,
and deployment-target configuration, plus:

```bash
(cd bin/embedded-server/app && \
  Pole__Profile=Embedded Database__FilePath=/absolute/local/path/pole.sqlite \
  dotnet Pole.Server.dll)
```

For local Aspire startup, follow the [Embedded database profile](aspire-local-development.md#embedded-database-profile).

Do not supply `ConnectionStrings:pole-database`: Embedded creates no network Mongo client.
The path must be on a supported local filesystem (for example ext4 or Btrfs, not tmpfs or a network
mount). DI owns exactly one Skrynia client for the host lifetime. All logical databases share that
owner; concurrent owners fail explicitly. Stop the process before another tool opens the file.
Take a coordinated Skrynia backup with the previous version before the first start after an upgrade.
Package `.4` used file format 6. Packages `.5` and `.7` used format 7. Packages `.8`, `.9` and `.12` used
format 8; `.16` uses format 10 and upgrades older files on first open. To roll back, restore a backup
made with the previous package; older adapters reject newer formats.

The profile selects Hangfire.Mongo polling, disables capped notification collections and collection
clone backup, and retains the production workers. Functions keeps its real Mongo storage provider
and binary serializer, uses SingleDocument membership, disables Kubernetes silo discovery, and
binds its silo/gateway to loopback. These are single-process settings, not a multi-replica deployment.
Default MongoDB Hangfire and Orleans settings are unchanged. Hangfire may display a synthetic
`localhost:27017` connection description from the adapter's driver settings; it is not a configured
MongoDB URI or a network connection. The restart proof records owned IPv4 TCP sockets as well as the
actual client/provider types. Socket snapshots corroborate the selected in-process adapter;
they are not continuous network tracing.

RabbitMQ, authentication, encryption and Kubernetes prerequisites remain independent of database
selection. Deployment-target bootstrap and default compute-profile bootstrap still execute. Merely
disabling deployment-target bootstrap on an empty file does not supply the default target required
by compute profiles. Development `/health` includes a real database ping; `/alive` is process liveness.

## Tenant ownership and GitOps queries

The packaged adapter supports the tenant member filter that counts owners and binds a role change
to the selected member. GitOps computes owned and pending-removal counts independently for each
source and looks up resource groups by a case-insensitive, escaped exact name within the tenant.
The production contract tests exercise all three operations on both storage profiles. They include
competing demotion and removal, the persisted membership events, empty inventories, foreign rows
with an overlapping source ID, and names containing regex metacharacters.

```bash
dotnet test tests/Pole.Tests.Integration/Pole.Tests.Integration.csproj \
  --filter 'FullyQualifiedName~TenantOwnerStorageProfileTests|FullyQualifiedName~GitOpsStorageProfileTests'
```

To run the six GitOps journeys, follow the [Aspire E2E setup](aspire-e2e-testing.md#prerequisites-and-run)
and use `--filter FullyQualifiedName~GitOpsRepositoryFlowE2ETests` on each profile.

Driver 3.13.0 writes `FunctionApp.CreatedAtUtc` as an ordered BSON document with `DateTime`,
`Ticks` and `Offset` fields. Package `.8` supports this value in the compound index
`IX_FunctionApps_Tenant_CreatedAt`. The following test uses the production migration and
FunctionApp list query on both profiles. It checks the sort order within one tenant and a
half-open date range containing timestamps one tick apart.

```bash
dotnet test tests/Pole.Tests.Integration/Pole.Tests.Integration.csproj \
  --filter FullyQualifiedName~FunctionAppCreatedAtStorageProfileTests
```

Package `.9` also supports removing an exact hostname string from
`ResolvedPlacement.Ingress.Hostnames` with `$pull`. The mixed GitOps journey uses this update
with a revision increment in one transaction to inject hostname drift and verify its repair.

## Realtime observation expiry

When Pole records or renews interest in a native resource, it caps demand at 60 seconds from the
database clock and at the earliest expiry supplied for that subscription. A later heartbeat retains
that earlier limit. Pole also uses this clock for the 30-second observation lease.

Skrynia `.12` evaluates the production `$min` and `$ifNull` expressions and adds signed seconds
to BSON UTC dates with `$dateAdd`. Every use of `$$NOW` in a database operation sees the same instant.
The expiry regression calls the production store on both MongoDB and Embedded:

```bash
dotnet test tests/Pole.Tests.Integration/Pole.Tests.Integration.csproj \
  --filter FullyQualifiedName~ObservationExpiryStorageProfileTests
```

## Background recovery

Run the shared two-tenant scenarios against MongoDB and the bundled Skrynia package. The integration
fixture starts a MongoDB replica set with Testcontainers and uses a separate local SQLite file for
each Embedded case. Run on a supported local filesystem with Docker or the Podman Docker socket.

```bash
dotnet test tests/Pole.Tests.Integration/Pole.Tests.Integration.csproj --filter FullyQualifiedName~BackgroundRecovery
```

| Production recovery job | Persisted outcome checked on both providers |
| --- | --- |
| `SourceBuildQueueRecoveryJob` | Hangfire contains only the stale queued build and the build with an expired lease, owned by different tenants. Each downstream claim retains its owner and emits one outbox event. A terminal build, a live lease and a fresh build stay out of the queue. |
| `SecretProjectionRecoveryJob` | Two tenants share a consumer ID and a secret name. Each gets its own decrypted synthetic value and namespace. A foreign orphan with the same secret ID is deleted, a recently audited tombstone is skipped, and each change has the owning tenant in its outbox event. |
| `GitSourceRecoveryScanner` | Pending work, an eligible delayed run and a due poll dispatch to their respective owners. A future run and an otherwise eligible record referencing another tenant’s source produce no jobs. Only the due poll advances its generation and writes a request receipt and outbox event. |

These cases invoke the production jobs with real migrations, queries, transactions and Hangfire storage.
The Secrets case captures the manifest at the Kubernetes API boundary. The restart proof below also
triggers all three recurring jobs by registration ID in the running Embedded server and checks their
first execution succeeds. The two-tenant tests capture the exact queued build and Git job arguments
without running external builds or polling Git providers. In the older `.4` package, the stale-build filter rejected `$nor`, the find
projection rejected the `SecretId` alias, and the Git eligibility pipeline rejected `$expr`.
A populated Secret also required support for an index over two fields of the same binding array.

## Repeatable production entrypoint restart proof

```bash
python3 tests/Pole.Tests.Embedded/run.py \
  --published bin/embedded-server/app
```

The standalone observer project stays outside Pole.slnx. The runner builds the server and observer, verifies
the exact restored package and runtime DLL, then launches **Pole.Server.dll itself** twice with the
normal production composition. A test-only `IHostingStartup` adds one evidence observer; it does
not replace registrations, providers or workers, and exposes no HTTP endpoint. A separate local
RabbitMQ container and a minimal TLS Kubernetes bootstrap fixture supply unrelated prerequisites;
this is not proof of Kubernetes workload operation. No MongoDB resource or URI is supplied.

Host 1 calls the public production Functions revision coordinator grain, saves a unique activation
lease and schedules a protected test job through its real Hangfire client. Host 2 checks the same
grain identity/generation/payload with a new coordinator incarnation, completes that activation,
and advances the generation. It loads the same scheduled Hangfire job and arguments, releases it,
and requires one processing attempt, one success and one observed side effect in Host 2. Both
hosts verify HTTP readiness and reject a second file owner. Processes stop normally and the runner
waits for exit before reopening the same file. With `--published`, it also compares the published
server/adapter binaries and starts the documented published entrypoint without any observer until
HTTP readiness. Artifacts, redacted logs and SQLite remain under
`bin/embedded-restart/run-*`; only the runner-owned RabbitMQ container is stopped.

This focused proof does not qualify all Functions execution, background consumers, Aspire,
authenticated UI flows, external clusters, multi-silo operation or production deployment.
