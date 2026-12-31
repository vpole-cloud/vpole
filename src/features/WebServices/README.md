# Web services

The WebServices feature owns the logical desired state, release history, deployment tokens, and
lifecycle of tenant-scoped web services. A WebService has exactly one physical `ResourceDeployment`,
placed on the cluster at creation, with its replica count, resolved compute snapshot, runtime cell,
generation, operational status, and optional hostnames. A response carries it as `placement`;
releases and events still carry a list with one item.

| Request                                                                                    | What it does                                                                                                                                                                                                                    |
| ------------------------------------------------------------------------------------------ | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `POST /web-services`                                                                       | Creates the service and answers its `id` and `placement`. The group, `placement.isolationScope` and `placement.computeProfile` are names; without the last two the default scope of the group and the default profile are used. |
| `PUT /web-services/{name}`                                                                 | Replaces the specification, exposure, tags and `replicas`. `placement.computeProfile` is a name; without it the current profile stays. One request makes at most one revision and one release.                                  |
| `GET /web-services/{name}/deletion`, `DELETE /web-services/{name}`                         | Lists the connections that a deletion removes, and deletes the service; see [requests by name](#requests-by-name).                                                                                                              |
| `POST /web-services/{name}/redeploy`, `POST /web-services/{name}/rollback`                 | Start a release again, or an earlier one.                                                                                                                                                                                       |
| `GET /web-services/{id}/hostnames`                                                         | Lists the hostnames of the service.                                                                                                                                                                                             |
| `POST /web-services/{name}/hostnames`, `DELETE /web-services/{name}/hostnames/{bindingId}` | Adds or removes an alias. The service is named, so a name that moved to another service after authorization is refused as not found.                                                                                            |
| `GET /web-services/{id}/changes`                                                           | Lists builds and releases as one history, newest first; see [changes](#changes).                                                                                                                                                |
| `GET /web-services/{id}/changes/{changeId}`                                                | Reads one change by the ID of its build or release, or the one with the newest release as `current`.                                                                                                                            |
| `POST /resource-deployments/{deploymentId}/retry`                                          | Retries a failed apply or deletion, as for every other resource; needs `pole/resource-deployments.write`. The release that waits for the deployment completes, and no new release appears.                                      |

The reads return the version of a service as `configurationRevision`, and `GET /web-services/{id}` also as an `ETag` with
the service's ID. It moves when the configuration changes: a change by a user or Git, another image tag, a rollback to
another configuration, or the first configuration of a prepared service. `activeRevision` moves with every release. The same image tag again, a rollback to an equal
configuration, a finished build, a redeploy, a hostname, the progress of a rollout, a Git plan and a deletion do not move
the version, because they change nothing that an open form holds.

MongoDB remains the source of truth, but application consumers do not receive a feature-wide
database context.

`WebServiceName` in the Domain is the only name rule: a technical name of at most 30 characters that begins with a letter
and ends with a letter or digit, like the name of a Redis service. The API, the domain and declarations use it. A service
that was stored with another name cannot be applied again: its deployment fails with `WebServiceNameInvalid` and is not
retried. What already runs, also its public address, stays unchanged until the service is deleted. Then create it with a
valid name.

CPU, memory, extended resources, and Kubernetes scheduling are resolved from a
[`ComputeProfile`](../ComputeProfiles/README.md) and persisted as an immutable
`ResourceDeployment` snapshot. Create uses the default profile when no name is supplied. Update
without a name, or with the profile already in use, preserves the snapshot; another name selects that profile,
which must be available.
Rollback preserves the currently deployed compute policy. Quota admission measures resolved
requests of the deployment and its admitted replica count. The service stops consuming quota when
deletion is requested, even while its deployment record remains for cleanup; a pending or failed
deployment still consumes quota. See
[tenant quotas](../../../docs/quotas.md#placement-aware-accounting). Generated Kubernetes Deployments
consume only the persisted physical snapshot.

Rollback restores the selected succeeded release's specification while retaining the service's
current exposure mode. If that mode is Public, a historical specification without a numeric TCP
target port is rejected before any deployment, quota, release, or outbox mutation.

Release recovery requires the caller's expected active revision: `POST /{name}/redeploy` carries
`expectedRevision` in the query and `POST /{name}/rollback` carries `targetRevision` and
`expectedRevision` in its JSON body. A changed revision returns conflict before mutation;
transactional service/placement fences still reject changes occurring during recovery. Rollback
accepts only a tenant-owned Succeeded release before the active revision. Every accepted recovery
creates a new revision and release, including rollback to an identical specification.

Redeploy reapplies the current specification without rebuilding source. Rollback restores image
reference, literal configuration, probes, autoscaling, the metrics setting and logical connection/Secret references;
current dependency authority is revalidated. Current tags, desired targets, fixed replicas,
compute, runtime cells, exposure and hostname snapshots are retained. It restores neither database
contents nor Secret versions/values. Image digest is recorded provenance; rendering still uses
the image tag, which can point to different bytes later. Source-build provenance exposes job and
repository IDs for navigation; recovery trace/correlation IDs come from its actual update event.

The Deployments section of the service page shows this history as [changes](#changes), one page at a
time: who made each change and when, its build, release and rollout, and why it stopped. It hides values
and native failure messages. A retryable failure keeps a release Pending, also when the release starts
while the deployment waits for a retry; a notice above the sections shows the current failure. Viewer
can read history, while recovery requires a writer, explicit confirmation and a fresh revision. Polling
and reconnect refresh persisted history; read failures retain the loaded page as stale, and scope
changes cancel and clear it. A conflict refuses the open question, which has to be closed and asked
again about the current release.

A change of the desired state advances one logical resource revision and updates the one deployment in
the same transaction. A deployment that is being deleted gets no new release. Configuration
comparisons use values across serialization boundaries, including literal and logical environment
references. Tags-only updates advance the logical revision without restarting physical reconciliation or
replacing its current claim. A request with identical configuration, tags, exposure, replicas and compute
profile creates neither a revision, a release nor an audit record; redeploy remains the
explicit request to reapply them. The `deployment` of a release identifies the exact deployment, resource
revision and generation that it tracks, so a stale or repeated result does not change the release.

### Changes

`GET /web-services/{id}/changes` needs `pole/web-services.read` and answers "what happened to this service": a build
with the release made from it is one change, and so is a release without a build. A change keeps the ID of its build when
the release arrives. It is ordered by the time of the release request, or of the build while there is no release, so it
moves once.

- **Paging.** `pageSize` is 20 by default and at most 50. `nextCursor` holds a position in both histories: a release
  revision, and the time and ID of a build. A page can be shorter than asked for. A build that gets its release between
  two pages moves to the first page, so a client reads that page again and drops repeated IDs.
- **Cost.** A page takes one lookup of the Git owner and at most four history queries, each limited to one page and served
  by an index:
  `IX_SourceBuildJobs_Tenant_WebService_CreatedAt_Id`, the unique revision index of releases and
  `IX_WebServiceReleases_Tenant_Service_Build`. `WebServiceChangesIndexTests` checks their plans.
- **Builds.** SourceBuilds checks `pole/source-builds.read` in the group itself. Without it `buildsIncluded` is false:
  builds without a release are missing, and no change shows its build or commit title.
- **What changed.** A release stores the `Changes` that its audit record has, from the same function
  (`WebServiceAudit`), so it never shows more: a changed variable appears only as `environmentVariables`. Releases
  stored without the field return `null`.
- **Where it stopped.** `stoppedAt` is `Build`, `Release` (there is an image, but no release) or `Rollout`. A
  `Succeeded` release was taken by Kubernetes; whether its instances are ready is a question for their observation.
- **Rollback.** `rollback` is `Available` or the first reason why the state of the service or the release forbids it, such
  as `ManagedByGit`. The command checks the same rules again. `Available` does not promise success: only the command
  checks what the restored configuration needs at that moment, such as quota, connections and secrets.

Web Services default to `Private`: creation does not reserve a public hostname or create an Ingress,
and no public endpoint is advertised. `Public` is an explicit exposure choice that requires a
configured ingress source and public ingress settings on the selected target. Public hostname
ownership belongs to the Domains feature. Each Public physical deployment receives one immutable
generated hostname under its target's public base domain and may have additional aliases under
tenant-owned zones. Its resolved ingress class, issuer, base domain, and complete hostname set are
snapshotted in `ResourceDeployment`; Kubernetes rendering never rebuilds them from mutable target
or domain state. Releases snapshot the logical exposure mode alongside the spec and deployment
generations, so later completions cannot reinterpret an older Public release as Private or vice
versa.

Changing Public to Private clears each deployment's ingress snapshot and reconciles removal of
its Ingress and public traffic allowances. The generated hostname binding is released only after
that deployment's matching Private apply succeeds; a failed or delayed apply keeps the binding
reserved. Changing back to Public reserves the generated hostname before admitting and applying
the Public deployment. [Workload placement](../../../docs/workload-placement.md) describes the
RuntimeCell network baseline and the target-specific source rules.

Public ingress reconciliation checks the desired deployment generation again after Kubernetes
accepts a Create or Replace. A superseded write is conditionally deleted using only the UID and
resource version returned by that write, then rejected; a missing ingress or a newer mutation
cannot be removed by the stale attempt. If Kubernetes omits that identity, reconciliation rejects
the stale attempt without issuing an unfenced delete.

## Shared commands

`WebServices.Application/Commands` holds what a user and a repository can both ask for. The commands name the service, its
group, its compute profile, its Secrets and its connections, as YAML does.

| Command               | Sent by                                               | Result                                                                    |
| --------------------- | ----------------------------------------------------- | ------------------------------------------------------------------------- |
| `CreateWebService`    | `POST /web-services`                                  | The whole service: running with its first release, or waiting for a build |
| `PrepareWebService`   | GitOps, `Prepare` phase                               | The service, its registration and an inactive placement                   |
| `ConfigureWebService` | `PUT /web-services/{name}`; GitOps, `Configure` phase | The whole configuration, a placement to run and a release                 |
| `DeleteWebService`    | `DELETE /web-services/{name}`; GitOps removal         | The service, its connections and its placement are deleting               |

- A user's command uses only the IDs that its authorization found by name, also for Secrets and connections. A command from
  GitOps uses only the IDs of the accepted plan. Without either it is refused.
- A user creates a service in one transaction, so nothing half-made stays behind a refusal. `creationMode: SourceBuild`
  makes a service without an image, which waits for its build configuration. A declaration needs two steps, because its
  Secret is bound between them; it has a second revision and event after them. A new service cannot name a Secret or
  connection yet, because a binding needs its consumer first.
- Read access to a Secret or connection is enough to name it. One that the user may not read gets the same answer as a
  missing one, and the value of a Secret still needs a binding for the service.
- A connection without a name keeps the stored reference, so that a user who cannot see the connection can still save the
  form. It is kept only for the same variable, value and configuration key. Any other use needs the name, and the refusal
  does not say whether a connection exists.
- A command without any connections keeps all stored ones. It is refused when a new variable or Secret uses the name of a
  kept connection. A manifest that no longer wants its connections says `connectionEnvironment: {}`.
- Equal values store nothing and start no release, and a service from a repository refuses them to a user like any change. New tags alone make a release and leave the pods running.
- A service with its own image needs one in every command, and keeps its registry access only for the same repository. A
  service with a build keeps the delivered image, and a command that names one is refused. A service that still waits for its
  first build can be changed; its release comes with the first image.
- A public service stores the ingress settings of its cluster when it becomes public, and a private one stores none. A
  public service keeps them when the settings of the cluster change later.
- A placement keeps its compute profile even when that profile is disabled later. Only a new choice must be available.
- The keys that the running pods use stay available until the new rollout is confirmed.
- A user's deletion confirms the connections of the service, as for
  [Redis](../RedisServices/README.md#shared-commands), and removes the custom hostnames that no repository owns. GitOps
  sends the connections of the approved plan, and a custom hostname stops its removal.
- A build that finishes, a hostname or a rollout changes the stored service without changing its version. A user's command
  that meets this reads the service again, at most three times. GitOps makes a new plan instead.

`WebServiceCreationTests` and `WebServiceCommandParityTests` compare the stored state, events, audit records, releases and
quota of both routes. `ResourceCommandBoundaryTests` rejects an endpoint or a declaration that changes a service without a
command, and names the endpoints of the operations that only a user has. The adoption of a service
stores the names of its placement, which only a manifest has, in a step of its own.

### Requests by name

`PUT` and `DELETE` accept the `ETag` of the read in `If-Match` and answer 412 `web-services.revision-changed` when the
service has another version by then, or was replaced by another one with its name. Without the header the request applies to
the current version. The console always sends it. See
[revision conditions](../../../docs/engineering-guidelines.md#revision-conditions).

The reads show the name of each Secret and connection beside its ID, also in the release history. The name is `null` when
the Secret or the connection is gone, and when the caller may not read the connection. The writes take only names:

- `connection: null` keeps the stored reference, under the rule above. Otherwise the answer is 400
  `web-services.connection-name-required` with the variable.
- `image` is left out for a service with a build. The console sends it only for a service with its own image.
- A Secret or connection that is missing or hidden is a 404, the same for both cases. A compute profile that cannot be used
  is 422 `web-services.reference-unavailable` with `field` and `name`.

`GET /web-services/{name}/deletion` lists the connections of the service and returns a `confirmation`. `DELETE` takes it as
`confirmedConnections` and answers 409 `web-services.connections-not-confirmed` when the connections are not exactly those by
then. A service without connections needs no confirmation. See
[deletion confirmation](../ResourceConnections/README.md#deletion-confirmation).

The image tag and the deployment tokens keep the ID in their address, because a pipeline stores that address together with
its token. Redeploy and rollback repeat a stored configuration instead of taking a new one, so they are not commands.

## Image requirements

An image must run as a numeric non-root user; see [pod security](../../../docs/workload-placement.md#pod-security).
For example, use `nginxinc/nginx-unprivileged` instead of the stock `nginx` image. An image with a named user, such as
`USER node`, needs `userId`.

## Command, arguments and user

Three optional settings of `spec` replace what the image has. Without them the image decides.

| Setting                             | Effect                                                                                       |
| ----------------------------------- | -------------------------------------------------------------------------------------------- |
| `command: [node]`                   | Replaces the entrypoint. **It also drops the arguments of the image**, so set `args` as well |
| `args: [worker.js, "--queue=mail"]` | Replaces the arguments. Without `command` they go to the entrypoint of the image             |
| `userId: 1000`                      | Runs the application as this user. Root (0) is refused                                       |

- A command has up to 64 values of up to 1024 characters each, and `args` too. An empty list is refused, because Kubernetes
  would read it as no list. `WebServiceCommandSpecValidator` and the manifest reader share the rules.
- There is no shell, and **the process gets exactly the text that was written**. Kubernetes would turn `$$` into `$` and
  replace `$(NAME)`, in a health check in another way than in a container. vPole escapes every `$`, also in the command of a
  health check. To use a variable, start a shell: `[sh, -c, 'exec app --db="$DB_HOST"']`.
- `userId` also starts an image that runs as root by default. It works only if this user may read and write the files that
  the application needs. The image decides about the group; when it does not know the user, the group is 0.
- `command` and `args` are not secret: everyone who may read the service sees them. The audit log names only the setting.

## Application dependencies

The Connections section shows what a service uses. A database and its password are one entry there, but three
independent persisted steps make it work: a directed network connection, a Secret binding and the application
environment references. No transaction covers them. Each press of "Connect" reads what exists and does only the
rest, so a repeated press does not create anything twice, and an entry without one of its halves is "Not complete".
"Disconnect" first saves the service without the variables, then removes the binding and the connection, and never
deletes the database or the Secret. Network policy `Applied` and Secret projection `Ready` acknowledge their own
infrastructure operations; application SQL or Redis operations are still needed to prove connectivity.

`Spec.Config.ConnectionEnvironmentReferences` maps application environment names to a logical
connection ID and `Host`, `Port`, or a published `Configuration` key. ResourceConnections checks
the exact tenant, consumer, desired target coverage and endpoint under the caller's transaction.
A connection gives the service values of its destination, so an update or rollback that starts to use one
needs read access to the connection in its source's and its destination's group; a missing or hidden one
is 404 `resource-connections.not-found`. A new use is a connection, value kind and configuration key the
current configuration does not have; references it already has are kept without this check. The service
and its release history show the IDs of referenced connections to every reader of the service, their names only to a
caller who may read the connection, and never their values.
Runtime resolution uses the exact physical consumer deployment and its current connection snapshot,
with the service DNS and service port of that target. Native service names are not user input.

`Spec.Config.SecretEnvironmentReferences` maps environment names to logical Secret IDs and source
keys. Secrets owns binding authorization, same-group/scope and deployment coverage checks, and native
projection resolution. WebServices receives generated Secret names and mapped keys, never decrypted
values, and renders non-optional Kubernetes `secretKeyRef` environment entries. Required keys are
pinned on the consumer binding without advancing the encrypted version or projection revision.
Rotation must retain those keys; removing references releases the pins. A rotation that changes a referenced
value [restarts the pods](#pod-restarts) at the next periodic verification, within about five minutes. Redeploy
applies it at once.

References are retained in events and release specifications and through source-build image updates.
Apply mutations revalidate current authority; deployment cleanup may retain unchanged references after
independent revocation. Removing network access or a binding does not rewrite saved configuration, and
later applies fail with a typed dependency error until unavailable references are removed or
authorization is restored.

The additive `WebServiceDependencyReferencesSchemaMigration` accepts legacy documents without the
maps and validates new logical reference shapes. Domain reads normalize absent maps to empty maps.

## Persistence boundary

`WebServices.Application` exposes named delegates from its configuration, query, lifecycle,
deployment, release and token workflows for handlers, consumers, SourceBuild integration, and
Kubernetes reconciliation. Every delegate is
implemented by one internal Mongo operation class in the same file. `AddWebServicePersistence`
binds those implementations to their method groups and registers the typed collections.

The shared `Mongo/WebServicesFilters.cs` catalog centralizes tenant ownership, resource identity,
optimistic revision, lifecycle, release and deployment-token predicates. The token-hash lookup is the sole intentional unscoped read: the unguessable bearer token
establishes tenant context, and every subsequent operation is tenant-fenced.

Handlers must not inject `IWebServiceDbContext`, `IMongoDatabase`, or Mongo collections. They
receive semantic capabilities such as `LoadWebServiceById`, `PersistUpdatedWebService`,
`BeginWebServiceDeletion`, and `CompleteWebServiceDeployment`. Cross-feature callers receive only
the capability they require; for example SourceBuild configuration uses the
SourceBuild-owned `SourceBuildWebServiceExists`.

Create/update operations join caller-owned quota/deployment transactions through an active Mongo
session. An unconditional aggregate mutation and its outbox event are one persistence operation.
Release insertion supersedes older pending generations in that same transaction and writes
`WebServiceReleaseSupersededEvent` for each of them. A release ends with this event or with
`WebServiceDeploymentCompletedEvent`, never with both. Self-contained
completion and deletion-finalization operations own their transaction and keep resource, release,
deployment cleanup, and outbox changes atomic. Revision and duplicate-key conflicts are typed
expected outcome errors; Mongo availability and driver failures continue as exceptions.

Transaction-owning flows use closed `RunMongoOutcomeTransaction<TOutcome>` delegates and return
an explicit commit or abort decision. The WebServices registration binds the closed outcome types
it owns; no generic legacy transaction delegate is registered.

Resource-deployment reads and mutations use provider-owned contracts from ResourceDeployments.
Exact and set capabilities preserve the `TenantId + ResourceType + ResourceId` ownership fence,
optimistic physical revision, compute/target fences, and caller-owned transaction without exposing
ResourceDeployments Domain or Application types.

Production code has no general `MongoDbContext`. Raw WebService Mongo access is limited to the
feature persistence directory, historical migrations, and explicit integration-test helpers.

## Environment variables of a pod

A pod gets the variables of its configuration, its connections and telemetry. Kubernetes adds `KUBERNETES_SERVICE_*`.
The variables that it can add for every other Service of the namespace, such as `API_SERVICE_HOST`, are turned off: use
the DNS name of a Service.

## Health checks

`spec.probes` has up to three checks: `startup`, `liveness` and `readiness`. Each one is optional and has exactly one kind:

| Kind                                    | Succeeds when                                                                    |
| --------------------------------------- | -------------------------------------------------------------------------------- |
| `http: { path: /health, port: "8080" }` | The application answers this request with a status from 200 to 399               |
| `tcp: { port: "5432" }`                 | The application accepts a connection                                             |
| `command: [pg_isready, -q]`             | The program ends with the exit code 0. It runs in the container, without a shell |

No kind, two kinds or a wrong value is refused with the name of the field, for example `spec.probes.readiness`.
`WebServiceProbeSpecValidator` holds this rule for the API and for manifests. Use port numbers: the names of generated
container ports are internal and can change. The program gets exactly the text that was written: Kubernetes would replace
`$$` and `$(NAME)`, so vPole escapes every `$`. A command is not secret: everyone who may read the service sees it, also in
its releases.

Without a readiness check Kubernetes counts a container as ready when it has started. So that a version that ends right
after its start does not replace the running one, the Deployment then waits until the instance has run for 10 seconds
(`minReadySeconds`). vPole cannot know whether the application works.

## Services without ports

A private service may have no port mappings (`portMappings: []`, in a manifest `ports: []`), for example a queue worker:

- It has no address, no endpoint for resource connections and no Kubernetes Service, because Kubernetes refuses one
  without ports. With [metrics](#metrics-and-opentelemetry), it gets a Service with only that port.
- When a change removes the last port, the Service of the earlier version is deleted. A Service of another owner with the
  same name stays.
- A public service needs a TCP port, so make it private in the same change.
- A port that a resource connection uses cannot be removed or renamed. The API answers 409
  `web-services.connection-conflict` with the reason `EndpointMissing`, and a Git plan is blocked with
  `ConnectedPortRemoved`. Remove the connection first.

It can still connect to other resources, use secrets and scale automatically.

## Pod restarts

Kubernetes replaces pods when their template changes, so the template holds only what must restart them
(`WebServiceInKubernetes.BuildPodTemplateAnnotations`). The release, its generation and its placement stand on the
Deployment itself. Pods restart when:

- the pod changes: image, ports, the metrics port, probes, compute, references, or a value from a resource connection, which stands in
  the template;
- a value that the pod loads from a Secret or from its literal environment variables changes. The annotation
  `vpole.cloud/configuration-hash` holds a [keyed hash](../Secrets/README.md#configuration-hash) of these names and
  values;
- someone redeploys the service or updates its image tag, also to the same tag. `RestartRevision` records this.
  With the same tag, a node pulls the image again only for the tag `latest`: that is the Kubernetes default;
- a platform administrator changes whether pods
  [wait for their network policy](../../../docs/deployment-targets.md#the-start-of-a-pod), or the image of that wait.

Changes of hostnames, exposure, tags, replicas, autoscaling, internet access or the metrics path keep the pods. A rollback or a retry
restarts them only when the pod differs. The registry pull credential is not part of the hash, because only the node
uses it.

If the hash cannot be computed, for example without the encryption key, the apply fails as retryable
(`ConfigurationHashUnavailable`) and the running pods stay. A service with neither environment variables nor Secret
references needs no hash.

`KubernetesWorkloadObservation` reports a rollout as current when the Deployment carries the wanted generation and
every pod belongs to its current ReplicaSet: the oldest one with the same pod template, as Kubernetes itself decides.

## Metrics and OpenTelemetry

`spec.metrics` tells where the pods serve Prometheus metrics: `port`, and `path` with the default `/metrics`. Without it
the service declares no metrics. The console has both fields in the **Configuration** section of the service, and warns when
the port is public.

The setting adds a container port with the name `metrics` (`WebServiceInKubernetes.MetricsPortName`) and opens it to the
[telemetry collector](../../../docs/deployment-targets.md#telemetry-collector) alone. The path stands on the Service as the
annotation `vpole.cloud/metrics-path`, because the collector reads it there. A service without port mappings gets a
Service with only the metrics port. It is not an endpoint for resource connections.

A port that is also in the port mappings stays as reachable as the mapping makes it, so metrics on the port of a `Public`
service are public. The collector can then also call everything else on that port. Use a separate port for metrics.

When a release changes the port, the pods of the previous release are not scraped until they are replaced.

When the metrics port is also in the port mappings, the container port has the name `metrics` instead of the generated one.

The pods also get two variables, which the OpenTelemetry SDKs read:

- `OTEL_SERVICE_NAME`: the name of the service.
- `OTEL_RESOURCE_ATTRIBUTES`: `vpole.tenant.id`, `vpole.resource_group.id`, `vpole.resource.id` and
  `vpole.resource_deployment.id`.

A variable that the user sets wins. When the user's own plain `OTEL_RESOURCE_ATTRIBUTES` has a `service.name`, vPole leaves
out `OTEL_SERVICE_NAME`, because an SDK would prefer it. An application can send any other values, so these variables are
defaults and never prove who sent the telemetry. `WorkloadTelemetryIdentity` builds them for web services and functions.

When the cluster settings have the [network destination](../../../docs/deployment-targets.md#telemetry-collector)
`telemetry/collector`, `WorkloadOtlpEnvironment` also sends OTLP to the collector:

- `OTEL_EXPORTER_OTLP_ENDPOINT` and `OTEL_EXPORTER_OTLP_PROTOCOL`. The protocol is `http/protobuf`, unless the user sets another one:
  the endpoint follows it.
- `OTEL_EXPORTER_OTLP_HEADERS` with `x-vpole-deployment=<deployment ID>`. The collector drops data without this header.

They are there also without a telemetry destination, so that a new one restarts nothing. The user's own settings stay:

| The user sets                       | vPole does                                                                                                                                                                      |
| ----------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Headers, for all signals or for one | Puts its header before them. Headers from a Secret are joined by Kubernetes, vPole does not read them                                                                           |
| `OTEL_EXPORTER_OTLP_ENDPOINT`       | Adds none of these variables                                                                                                                                                    |
| A protocol from a Secret            | Uses the HTTP endpoint, because it cannot see the value. Set the protocol as plain text                                                                                         |
| An endpoint for one signal          | Leaves this signal alone. Without a protocol for it or for all signals, vPole sets the protocol of the other signals one by one, so the SDK keeps its default for this endpoint |

An application that sets headers in its code has to send this one too. It can read the value from the variable. A signal with an
own endpoint also gets the header of vPole, unless it has own headers: the header is no secret. When the user's plain headers
already contain it, vPole leaves out that entry, because the .NET SDK does not start with the same name twice. vPole cannot
see the headers of a Secret: there, this name or a value of only spaces or line breaks stops an application with that SDK.

Not every SDK reads the variables for one signal. In .NET, `UseOtlpExporter` does and a plain `AddOtlpExporter` does not. Such
an application needs `OTEL_EXPORTER_OTLP_PROTOCOL` when it also has an endpoint for one signal.

A request may have 4 MiB, but a single record must stay below 1 MiB. A larger one gets the status 503, so an SDK repeats the
whole request and can send its other records twice.

## Mongo document validation

`WebServiceSchemaValidationMigration` is a self-contained historical artifact. It embeds the
`WebServices` collection name, BSON field names, nested shapes, numeric types, nullable branches,
and lifecycle discriminators without referencing current domain or persistence types. It creates
the validated collection when absent and otherwise applies the same validator with `collMod`.

Validation uses level `strict` and action `error`. The schema requires the complete currently
serialized aggregate, including tenant scope,
specification, isolation scope, exposure policy, active revision, tags, events, persistence
revision, and lifecycle.
Active and deleting lifecycle objects are closed because their discriminator-specific shape is a
state invariant; ordinary nested objects remain open so additive fields can roll out safely.

`WebServiceProbeKindsSchemaMigration` replaces the part for the probes. It is closed too, because a probe with an unknown
kind cannot be read. It converts nothing, so services that were stored with the earlier shape cannot be read.
`WebServiceProcessSchemaMigration` adds the optional command, arguments and user. A service that was stored without them
keeps those of its image.

`MongoDocumentContractTester<WebService>` verifies the independent schema against real driver
serialization. Tests cover collection creation, `collMod`, strict/error settings, nullable and
populated optional shapes, both lifecycle variants, missing tenant scope, and invalid lifecycle
documents.

`WebServiceReleaseSchemaValidationMigration` and `WebServiceSingleDeploymentReleaseSchemaMigration`
independently validate the release shape, including polymorphic provenance and its one deployment;
`WebServiceReleaseChangesMigration` adds the optional `Changes`. Deployment tokens retain
their own migration and persistence rules.

## Resource-group read scope

WebServices is the reference implementation of the
[resource-group read scope](../../../docs/multitenancy.md#resource-group-read-scope). `WebService`
implements `IResourceGroupOwned`, and its group never changes: the persistence guards reject a
replacement that moves it.

- `GET /` builds `WebServiceListQuery` from `ReadScopeFor(request)` (the readable groups granting
  `pole/web-services.read`), narrowed by the optional
  `resourceGroupId` filter. Items and `TotalCount` use the same `ForReadScope` filter, backed by
  `IX_WebServices_Tenant_Group_Name` on `TenantId`, `ResourceGroupId`, `Name` and `_id`.
- The reads of an existing service and its deployment tokens declare `ITenantResourceByIdOperation<WebService>` with the
  service `Id`. A change, a deletion and its connections, a redeploy, a rollback, and adding or removing a hostname declare
  `ITenantResourceByNameOperation<WebService>` with the service name;
  their handlers use the ID that was authorized, not the name. The Mediator finds the
  service's group with `WebServiceGroupLocator`: a service outside the scope returns 404
  `web-services.not-found`, and a role without the permission in that group returns the standard
  403 permission problem. Handlers load by tenant and ID with `LoadWebServiceById`.
- `CreateWebService` declares `ITenantResourceGroupByNameTarget`: `pole/web-services.write` is
  required in the group with the requested name before the handler runs.
- `GetWebServicesRequest` declares `ITenantReadScopedOperation`.
- `AddWebServicesAuthorization` registers the permission set and the locator together.
- The image-tag update is a credential operation. A deployment token authorizes it for its own
  service without a read scope; a signed-in caller gets the same check through
  `ResourceGroupAuthorizer` (404 outside the scope, `web-services.image-tag.forbidden` without the
  write permission in the group).
- Consumers, reconciliation, GitOps and source-build paths stay tenant-scoped.

`WebServicesReadScopeContractTests` applies the shared API contract.

## Tenant audit records

Every mutating WebService endpoint, the GitOps prepare, configure and remove paths, GitOps
hostname-binding attachments and source-build promotion append a `pole/web-service.*` record in the
same transaction as the mutation (`Auditing/WebServiceAudit.cs`). A hostname-binding attachment
records `hostname-added` or `hostname-removed` once for each hostname its ingress write actually
changes. Actors are the signed-in user, a deployment token,
the GitOps source and run, or the source-build configuration with its requesting user. Values
are stored only for the image tag, replica counts, autoscaling bounds, compute profile names, internet access,
hostnames and token names; other configuration changes, including environment variables and
Secret references, are stored by field name. Deployment, hostname and token actions add a
second subject; a deployment has the name of its web service.

A change that a user or GitOps sends without any difference records nothing.

Replays record nothing: a repeated delete of a service already deleting, a replayed source-build
promotion, and a repeated token revocation, which keeps the original revocation details. Token
issue and revocation run in a transaction, and the raw token is returned only after commit.

Issuing or revoking a token requires `pole/web-services.deployment-tokens.manage` (Admin and Owner).
Listing token metadata requires `pole/web-services.read`. The image-tag endpoint is a credential
operation: a deployment token authorizes itself, while a signed-in user needs
`pole/web-services.write` in the active tenant.

The service's Activity tab shows these records to every tenant member; console changes to the
service refetch it. See the [tenant audit log](../Audit/README.md#reading-records).

## Audit commands

```bash
rg -n "IWebServiceDbContext|IMongoCollection<WebService>|Builders<WebService>" \
  src/features/WebServices src/features/SourceBuilds src/api/Pole.Server
rg -n "IWebServiceDbContext|MongoDbContext|StoreEventAsync" src tests
```

Related rules:

- [Engineering guidelines](../../../docs/engineering-guidelines.md)
- [Multitenancy](../../../docs/multitenancy.md)
- [Observability and outbox propagation](../../../docs/observability.md)
- [Testing](../../../docs/testing.md)

## Autoscaling runtime

Autoscaling uses an owned `autoscaling/v2` HorizontalPodAutoscaler with the declared CPU or memory
resource utilization target. Utilization is relative to the resource request and can exceed 100%.
The first Deployment starts at `minReplicas`; later reconciliation preserves the HPA-managed live
replica count. Switching to fixed replicas removes the owned HPA with UID/resource-version
preconditions before setting the requested replica count. Workload cleanup removes the HPA too.
Prepared services do not create native resources.

The target credential needs `get`, `list`, `watch`, `create`, `update`, `patch`, and `delete` on
`autoscaling/horizontalpodautoscalers` in managed namespaces. Pole does not install a workload
Role/ClusterRole or binding; operators grant these permissions to the supplied target identity.
HPA resource metrics also require the target cluster's resource metrics API.

Observation checks HPA identity and declared policy and watches its changes. A missing or drifted
HPA is not reported as healthy merely because Deployment replicas are ready. Existing periodic
ResourceDeployment verification reapplies the policy, including recreating a missing owned HPA;
live replica counts remain runtime observations and never become desired GitOps configuration.

## Tests

See [test boundaries](docs/test-boundaries.md) for the feature-owned suites, platform testing
helpers, and the guarantees exercised by the shared integration scenarios.
