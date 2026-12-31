# Telemetry

Telemetry owns the places that tenants send OpenTelemetry data to. A telemetry destination belongs to one
resource group and isolation scope. Its settings are a closed set of kinds; `External` is an OTLP endpoint
outside vPole. A resource is bound to a destination, opts out, or follows the default of its group.

vPole sends logs, metrics of managed services and web services, CPU and memory of containers, and OTLP that web services and
functions send themselves.

## Settings of an external destination

| Field      | Rules                                                                                                                                         |
| ---------- | --------------------------------------------------------------------------------------------------------------------------------------------- |
| `endpoint` | Absolute HTTP(S) URL without credentials, query or fragment. A gRPC endpoint has no path.                                                     |
| `protocol` | `Grpc` or `HttpProtobuf`.                                                                                                                     |
| `headers`  | At most 16 distinct names, each with a Secret ID and key. Names the exporter sets itself (such as `content-type` or `grpc-*`) are rejected.   |
| `tls`      | `SystemTrust`, `CustomCa` with a certificate from a Secret, or `Insecure` for `http`. Headers need TLS, so credentials never travel in clear. |

Settings hold Secret references only. No response, event or audit record contains a Secret value. Header order
and the case of header names do not matter, so a request that differs only in them is not a change.

## Credentials

Creating or changing a destination grants it exactly the referenced keys, with the `TelemetryExport` usage, in
the same transaction. When the settings drop a Secret or name other keys, the old grant is released first. The
grant serves the control plane only and is never projected into a workload cluster. Every referenced Secret must
be in the destination's group and isolation scope and must have the named keys.

Both operations need `pole/secrets.write` on every referenced Secret, also when only the endpoint changes:
otherwise a caller could send credentials they cannot manage to an endpoint of their choice. Repeating the current
settings keeps the revision and records nothing, but restores a grant that was detached by hand.

Rotated values, a detached grant and a restored grant do not change the destination, so
`ReportChangedTelemetryCredentials` publishes `CredentialsChanged` for every destination of the Secret's group that
references it. Secret events do not name the consumer of a grant, so a change of another consumer's grant is
reported too.

## Effective destination

| Resource's own binding | Group default | Effective result                  |
| ---------------------- | ------------- | --------------------------------- |
| Destination            | any           | Delivered, source `Resource`      |
| Opted out              | any           | Opted out                         |
| none                   | Destination   | Delivered, source `ResourceGroup` |
| none                   | none          | Not configured                    |

The result is computed on every read and never stored, so a later change of the default applies at once to every
resource without its own binding. A delivery selects at least one of logs, metrics and traces.

A resource type can be bound when its feature registers `BindableTelemetryResource` with the type, its manifest
kind and its [sources](#sources): WebServices, Functions, PostgreSQL, Redis and SeaweedFS do. The destination may be in another group of the tenant. That needs
`pole/telemetry.destinations.use` in the destination's group, in addition to `pole/telemetry.bindings.write` in
the resource's group. Opting out and removing a binding name no destination, so they need only the latter. The
permission is checked when the choice is made; losing it later does not stop delivery.

A reader of the resource who cannot read the destination gets `"visible": false` with a null ID and name. A
destination that a binding or a default uses cannot be deleted (409 `telemetry.destination-in-use`); the problem
does not name the users, because they may be in hidden groups.

## Sources

`TelemetrySources` says what a collector can gather from the pods of a resource type. The feature that owns the type
declares it once, with the constants of its manifests:

| Kind               | Containers with logs                       | Metrics endpoints, all at `/metrics`                                                     | OTLP |
| ------------------ | ------------------------------------------ | ---------------------------------------------------------------------------------------- | ---- |
| `WebService`       | Every container of the user                | Port `metrics` with the port and path of the service's setting, or none                  | Yes  |
| `FunctionApp`      | `function-agent`                           | None                                                                                     | Yes  |
| `PostgresCluster`  | `postgres`                                 | `metrics` 9187                                                                           | No   |
| `RedisService`     | `redis`                                    | `metrics` 9121 of the container `metrics`                                                | No   |
| `SeaweedFSService` | `master`, `volume`, `filer`, `s3`          | `master-metrics` 9324, `volume-metrics` 9325, `filer-metrics` 9326 and `s3-metrics` 9327 | No   |

- The signals that a type can send follow from its sources: every type has logs and metrics, and traces need OTLP. A
  binding may still select a signal that the type cannot send, because a group default covers different types.
- CPU and memory are not declared. The kubelet reports them for every container.
- The container of a web service has the name of the service, so its type cannot name it. The agent therefore reads every
  container except `NetworkPolicyWait.WorkloadContainer`, the only one that vPole adds. Another container that vPole adds to
  these pods needs the same exception in the [agent](../../../infrastructure/telemetry-collector/templates/agent-config.yaml).
- Labels alone do not select the right containers. The PostgreSQL metadata cluster of a replicated SeaweedFS carries the
  identity labels of the SeaweedFS service, but it is an internal part: neither its logs nor its metrics port 9187 are
  declared. The Redis exporter's logs, the backup sidecar and the setup jobs of PostgreSQL, and the repair job of a
  replicated SeaweedFS are left out too.
- The declaration opens nothing by itself. The deployment adapter of a type answers `ResolveMetricsPortsAsync`, and vPole
  opens these ports to the [telemetry collector](../../../docs/deployment-targets.md#telemetry-collector) alone.

A type whose endpoints differ per resource declares `MetricsEndpointsPerResource`. The collector finds the port by its
name in the pod, and the path in the annotation `vpole.cloud/metrics-path` of the Service, so a new path never changes a
pod. The server does not start when a type or a manifest kind is registered twice.

Declare every type whose pods carry the identity labels. The collector filters only logs and scraped metrics by type: CPU and
memory metrics and OTLP data of a type without a declaration also go to the default of its group.

## Contracts

`Telemetry.Contracts` serves the collectors of #197. Its callers are workers, so it takes a tenant ID and does no
user authorization:

- `LoadEffectiveTelemetryDestinations`: the effective result for each registered resource of the request whose type
  can be bound.
- `LoadTelemetryDestination`: endpoint, protocol, TLS mode and header names, without Secret values.
- `ReadTelemetryDestinationCredentials`: header values and the certificate. `ToString` does not print them. `Denied`
  means the grant is gone and old values must not be used; `Unavailable` means retry.

`pole.telemetry/v1/effective-destination-changed` says that results may have changed, for one resource or for a
whole group. It carries no result, because events may arrive late or twice: a consumer reads the current state. A
group event also covers resources whose own binding hides the change. `telemetry-destination-changed` covers
changes of the destination itself, so a consumer that caches settings or credentials needs both events.

## Exporter

The [collector chart](../../../infrastructure/telemetry-collector/README.md) gathers data in the cluster and hands it to one
exporter for all tenants. `Telemetry.Runtime` builds the exporter: `TelemetryExporterConfiguration` turns destinations,
credentials, resource IDs and group IDs into files for the OpenTelemetry Collector, and `TelemetryExporterManifest` into Kubernetes
objects.

- **One tenant must not stop the others.** The collector does not start with a setting that it cannot read. So a
  destination with an unusable header value or certificate is left out and reported in `Rejected`. Header values must be
  printable ASCII without a line break, 16 KiB together with their names; of a certificate bundle, only X.509 v3
  certificates with an RSA or a NIST curve key are used.
- **Values of tenants are text.** The collector replaces `${file:...}` and `${env:...}` in its configuration, which could send
  the exporter's own key to an endpoint. Every value of a tenant passes `Literal`.
- **Queues** are on disk, one for each destination and signal. A full queue needs up to 2.3 times its size on disk, so
  together they may hold a third of the volume, unless this gives less than 8 MiB for each. An init container deletes the
  queues of destinations that are gone.
- **Requests** to a destination have at most 1 MiB, because many servers refuse more than 4 MiB. Each queue sends one
  request at a time, so a destination that does not answer keeps only a few of them in memory. The memory limit of the pod
  grows with the number of queues up to 4 GiB. Beyond that, many silent destinations together can make the exporter refuse
  data of everyone until it has memory again; the agent and the applications then repeat it.
- **Size:** each file is one Secret of at most 1 MiB. Destinations are split over several files. The routes of one signal are
  not: with 280 destinations they hold 30,000 IDs, of resources with a choice of their own and of groups whose default a
  resource follows. The limits below for groups that nobody follows are already counted.
- **Groups.** Resources that follow the default of their group are not in the configuration. The exporter has a rule for each
  such group, with the tenant and the group that the collector took from the labels of the pod. So the first data of a new
  resource arrives, and creating one replaces no pod. Resources with a choice of their own are caught before these rules:
  their data goes to their destination, or nowhere when they send nothing or their destination cannot be used. The exporter
  learns such a choice with the next revision, so until then a new resource sends to the default of its group.
- **Queues before the first resource.** A destination also has queues for signals that only groups would send in which nobody
  follows the default, so that the first resource finds them. They get them only while every queue on the volume can have its
  full size of 64 MiB, because a tenant can create any number of groups. Beyond that the exporter leaves such a signal out and
  reports it nowhere. The first resource that follows the default then starts a new revision, and its first data is lost.
- **Groups in which nobody follows the default** have a rule too, but only the 100 oldest groups of a tenant and the 2,000
  oldest of all tenants. Quotas limit resources and not groups, and all tenants share the file: without a limit, one tenant
  could make it too large, and then no change of anybody would reach the exporter. 100 is more groups than a tenant usually
  prepares before their first service, and 2,000 IDs take a twentieth of the file. A group beyond the limits is treated like
  a signal without room.
- The same input gives the same files. A new revision gets new Secrets, and the pods are replaced one by one, with
  45 seconds between them (`SecondsBetweenPods`), so that the senders always know a pod that runs.

`TelemetryExporterReconciler` keeps the exporter equal to the routes that `LoadTelemetryRoutes` returns, on one server at a
time:

- **When.** Consumers only note a change in `TelemetryExporterSchedules`. The schedule joins changes, keeps two minutes
  between rollouts, waits after an urgent change only for the end of the last one, and gives one server a lease for each turn.
  A revision has five minutes to become ready before the next one, so that a tenant cannot stop the exporter with changes
  without end. A full turn every five minutes finds what no event announced.
- **State.** The Secret `vpole-telemetry-exporter-state` has the number of the revision and the destinations in it. It is
  written before the revision: the write fails when another server was faster.
- **A revision that does not start.** The last output of the collector names the exporter that stopped it. Only destinations
  that changed since the last working revision can be left out. Without a name, all of these are left out and tested again one
  by one. Nothing of this output is logged, because it can contain credentials.
- **Unreadable credentials** are not revoked ones: a destination that did not change keeps the settings that the exporter has.
- **Deny by default.** The NetworkPolicy is written before anything else in the namespace, and an init container waits until
  it is in effect. Without the network source, the attested enforcement or the collector chart, the exporter is stopped and
  its configuration deleted. An error while vPole looks for the chart stops nothing.

`GET /api/v1/platform/telemetry/collector` tells a platform administrator what the installation lacks. It counts the
destinations that are left out, and does not name them.

An upgrade of the collector changes `TelemetryExporterSettings.DefaultImage` and the values of the chart together. The state of
the deliveries depends on texts in its log: `TelemetryExporterImageTests` fails when a new version writes them differently.

## Delivery state

A destination, the default of a group and the effective destination of a service have `delivery`: whether data arrives, for
each signal and together. A service counts only the chosen signals that its type can send (`canSend`), because traces of
others can fail at the same destination. `TelemetryDeliveryReader` reads it every 30 seconds, on one server at a time, from
the log of the exporter. Nothing of a line is stored or returned, because it can contain an answer of the destination: only a
reason from the list below.

| State        | Meaning                                                                                                                |
| ------------ | ---------------------------------------------------------------------------------------------------------------------- |
| `NotUsed`    | No service and no default has chosen the destination, or none sends this signal                                        |
| `NoData`     | Nothing was sent since the first use, or since the endpoint, the headers or a credential changed                       |
| `Delivering` | The last attempt worked. It stays without new data, so look at `lastAcceptedAtUtc` too                                 |
| `Failing`    | Data was lost, or requests were repeated for 90 seconds without one that worked. It stays until the next one that does |

A signal that is not used is null. The state of the destination is `Failing` when one signal fails. `checkedAtUtc` is the last
time that vPole read the exporter or found it stopped; when it is old, so is the state.

| Reason                  | Text for users                                                                                                   |
| ----------------------- | ---------------------------------------------------------------------------------------------------------------- |
| `CredentialsRejected`   | The destination rejects the credentials                                                                          |
| `NoAnswer`              | The destination does not answer                                                                                  |
| `CertificateNotTrusted` | The certificate of the destination is not trusted                                                                |
| `AddressNotAllowed`     | vPole does not allow this address                                                                                |
| `SecretNotReadable`     | vPole may not read the credentials any more                                                                      |
| `RateLimited`           | The destination limits the rate                                                                                  |
| `DestinationError`      | The destination has an error. It answers, but cannot take the data now. vPole tries again                        |
| `RequestRefused`        | The destination refuses the data. Check the path of the endpoint, the protocol and the limits of the destination |
| `SettingsUnusable`      | The collector cannot use these settings. Check the header values and the certificate authority                   |
| `CollectorUnavailable`  | The telemetry collector of this installation cannot take this destination now. Ask a platform administrator      |
| `Unknown`               | The delivery fails for a reason that vPole does not know. Check the destination, or ask a platform administrator |

- `RequestRefused` includes an answer that accepts only a part of a request: the rest is lost. An answer that accepts
  everything and has a warning is a delivery.
- `AddressNotAllowed` is a guess. A connection that the network policy closes looks like no answer, so vPole then resolves the
  name itself and compares the addresses with the policy. The cluster can resolve a name differently; the policy decides alone.
- `SettingsUnusable`: the exporter leaves the destination out, because a header value or the certificate authority cannot be
  used, or because the exporter did not start with these settings.
- `CollectorUnavailable`: the exporter is not installed or stopped, has no room for one more destination, or vPole cannot
  decrypt the credentials. The tenant does not learn which one it is. A platform administrator sees it in the
  [installation check](../../../infrastructure/telemetry-collector/README.md#install).
- "Stopped" means that no enabled cluster is connected, or that the exporter has no StatefulSet or no replicas. During a
  rollout, and while its pods or the cluster do not answer, the last state stays and `checkedAtUtc` gets old.
  An exporter that was stopped counts as running again when one of its pods is ready, even if vPole cannot read its log.
- A destination can misreport its own reason, but only within this list.
- The exporter writes differences and not totals, so its restart is neither a success nor a failure.
- vPole reads at most the newest 20,000 lines of a pod, and Kubernetes returns only the newest file of its log. When
  destinations fail very often or answer with much text, older lines can be missed. `checkedAtUtc` does not show this. The
  states then change later, with the next lines.

Who may see the service or the group, but not the destination, gets the state without the reason.

`droppedWithoutHeader` in the answer for a service counts, for each signal, the data that the receiver dropped because the
[header of vPole](../../../infrastructure/telemetry-collector/README.md#identity) was missing, with the first and the last time.
It is null one hour after the last time. A restart of the receiver keeps what vPole has read and loses at most the last 15
seconds. vPole keeps 100 such services of each tenant, so with more of them some are not shown. A few requests that arrive at
the same moment can be missing in a count, and so can data of a service that sends only every 10 to 20 minutes. The IDs of
these services are never in vPole's own metrics.

## GitOps

The kinds `TelemetryDestination` and `TelemetryBinding` are described in the
[repository contract](../GitOps/docs/repository-contracts.md#telemetry). The group default is API-only.

- The providers in `Declarations` call `TelemetryDestinationWrites` and `TelemetryBindingWrites` in the scope of a Git
  actor, so an API request and a manifest share the rules, events and audit records. The source is the audit actor.
- A manifest grants Secret access with its own `SecretBinding`, so these writes get
  `TelemetrySecretGrants.DeclaredSeparately` and neither grant nor release keys.
- A user's change of a managed destination or binding is 409 `telemetry.git-owned`. Responses show the source in
  `gitOps`.
- `DeclarationName` identifies a binding in its manifest. It is null for a binding made through the API. A removal of
  the service through Git deletes such a binding afterwards, but needs a managed one in the same reviewed plan.

## API

Routes are under `/api/v1/telemetry` and need a tenant selected with `X-Pole-Tenant-ID`.

| Method | Route                                            | Permission                           | Behavior                                                                                            |
| ------ | ------------------------------------------------ | ------------------------------------ | --------------------------------------------------------------------------------------------------- |
| POST   | `/destinations`                                  | `pole/telemetry.destinations.write`  | Create from `name`, `resourceGroupId`, `isolationScopeId`, `settings`                               |
| GET    | `/destinations?pageNumber=&pageSize=`            | `pole/telemetry.destinations.read`   | Page of visible destinations, default 20, maximum 100                                               |
| GET    | `/destinations/{id}`                             | `pole/telemetry.destinations.read`   | One destination, with its [delivery state](#delivery-state) and `usedBy`                            |
| GET    | `/destinations/{id}/users?pageNumber=&pageSize=` | `pole/telemetry.destinations.read`   | Group defaults, then services that have chosen it; default 20, maximum 100                          |
| PUT    | `/destinations/{id}`                             | `pole/telemetry.destinations.write`  | Replace `settings` at `expectedRevision`                                                            |
| DELETE | `/destinations/{id}?expectedRevision=`           | `pole/telemetry.destinations.delete` | Delete at the expected revision                                                                     |
| GET    | `/bindings?resourceType=&resourceId=`            | `pole/telemetry.bindings.read`       | The resource's binding, or null, the effective result and `canSend`; with an `ETag`                 |
| PUT    | `/bindings`                                      | `pole/telemetry.bindings.write`      | Set `delivery`; `If-Match` is optional                                                              |
| DELETE | `/bindings?resourceType=&resourceId=`            | `pole/telemetry.bindings.write`      | Follow the group again; `If-Match` is optional                                                      |
| GET    | `/group-defaults/{resourceGroupId}`              | `pole/telemetry.bindings.read`       | The group's default, or 404; both with an `ETag`                                                    |
| GET    | `/group-defaults/{resourceGroupId}/services`     | `pole/telemetry.bindings.read`       | Services that follow the default, have an own destination or are off: counts and the first 10 names |
| PUT    | `/group-defaults/{resourceGroupId}`              | `pole/telemetry.bindings.write`      | Set the default; `If-Match` is optional                                                             |
| DELETE | `/group-defaults/{resourceGroupId}`              | `pole/telemetry.bindings.write`      | Remove the default; `If-Match` is optional                                                          |

Bindings and group defaults follow the [revision conditions](../../../docs/engineering-guidelines.md#revision-conditions):
another version than that in `If-Match` is 412 `telemetry.binding-revision-changed` or
`telemetry.group-default-revision-changed`. While nothing is chosen, the version is the ID of the resource or group with
revision 0, so only one of two first choices wins. The 404 of a group without a default has this `ETag` too; the 404 of a
missing or hidden group has none.

`usedBy` of a destination, `/users` and `/services` are for the console. They show users only in groups where the caller has
`pole/telemetry.bindings.read`. `hiddenUsers` says that there are others, without their number, names or groups; the refused
deletion of a used destination says the same. The `delivery` of a destination includes the signals of hidden users on purpose:
which kinds of data arrive is a property of the destination.

Viewers read; Members also write and delete. The permissions are `ResourceGroup`-scoped, and a destination outside
the caller's read scope is 404 `telemetry.destination-not-found`. The name is unique in the tenant and, like the
group and scope, cannot change.

## Persistence and events

`TelemetryDestinationWrites` commits the document, resource registration, Secret grants, outbox event and audit
record together. `pole.telemetry/v1/telemetry-destination-changed` carries the destination ID, group, revision and
one of `Created`, `SettingsChanged`, `CredentialsChanged` or `Deleted`, without settings; a consumer reads the current state. After a
deletion, Secrets removes the grants when it receives `resource-unregistered`. An isolation scope with a
destination cannot be deleted.

`TelemetryBindingWrites` and `TelemetryGroupDefaultWrites` commit the choice, its event and its audit record
together. They fence the resource registration or the group, and advance `ReferenceFence` of the destination, so
they cannot pass a concurrent deletion. `resource-unregistered` removes a resource's binding and
`resource-group-deleted` a group's default. While a group is being deleted its default can still be read and
removed, but not set.

## Tests

- `Telemetry.Tests`: settings rules, transitions, stored shape, the event contract and the generated exporter.
- `Telemetry.Tests.Integration`: sources of a new type, and the API on Mongo, with grants, rollback, concurrency, tenant isolation, audit and the schema.
- `TelemetryDestinationUsersTests`: the users of a destination, the services of a group, and the queries that a page needs.
- `TelemetryDeliveryStateTests` in both projects: the rules of the state, and the way from an observation to the API.
- `TelemetryExporterImageTests` in `Telemetry.Tests.Integration`: the pinned collector starts with every accepted setting
  and expands none, only unused queues are deleted, and its log has the texts that the delivery state needs.
- `TelemetryCollectorKubernetesTests` in `tests/Pole.Tests.Kubernetes`: the chart and the exporter on a cluster, with forged
  identities, failing destinations and replaced exporters.
- `TelemetryDeclarationTests` in `tests/Pole.Tests.Integration`: apply, resync, blocking, ownership, replacement and
  removal through a repository.
- `TelemetryDestinationsReadScopeContractTests`, `TelemetryBindingGroupAccessTests` and `TelemetryRoleMatrixTests`
  in `tests/Pole.Tests.Integration`: group scope, write access to Secrets, destinations of other groups and roles.
