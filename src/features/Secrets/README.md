# Tenant Secrets

Secrets owns tenant secrets: encrypted, versioned key/value data, the workloads each secret is bound to and
its projection into Kubernetes.

## Control-plane workspace

The console has a cursor-paged list of metadata, a creation page and one page for each Secret with the
sections Overview, Values, Used by and Activity. Values are write-only: creation and replacement send the
complete map. Entered values stay in the memory of the open form. Another section or page, a change of
tenant or permissions and a successful write clear them at once. When the window loses the focus they stay
for 5 minutes, so that values can be copied from another window. They are never stored in the browser.
An entered value is hidden until **Show** beside it is chosen, and hidden again when it is cleared. A pasted value keeps its
lines: hidden, the field says only how many there are. A stored value is never returned, so it cannot be shown.
After a version conflict, load the current version and check every key before sending again. When Git
declares the keys, the form offers only their values. The API client displays fixed problem-code messages
without echoing arbitrary response bodies.

"Used by" joins the bindings with their projections. The status of the page is the worst one among them:

| Status          | Meaning                                                                                  |
| --------------- | ---------------------------------------------------------------------------------------- |
| Values missing  | A key has no value yet                                                                   |
| Delivery failed | A failure that needs somebody's attention, or an unknown failure code                    |
| Retrying        | The cluster or the namespace cannot be reached yet; the next check can succeed by itself |
| Delivering      | A deployment does not have the current version yet                                       |
| Delivered       | Kubernetes accepted the current version for every deployment                             |
| In use          | Resources may read it, but nothing is delivered to a cluster                             |
| Not used        | No resource may read it                                                                  |

The server checks every projection again each minute, also after a failure. "Delivered" does not say that
the application read the value; a consumer that uses the [configuration hash](#configuration-hash)
restarts itself.

"Add resource" offers the generic resource inventory of the group and reads the placements from the
tenant-scoped `GET /api/v1/resource-deployments/?resourceType=...&resourceId=...`; the authoritative write
still checks tenant/group/scope and live placements transactionally. Provider-managed Secrets link to
their owner, protect its binding and restrict generic rotation while permitting additional sharing
bindings. A resource that the reader may not see appears without its name.

Secrets are logical tenant-owned resources with encrypted, immutable value versions and explicit
workload bindings. Multiple workloads can share one Secret within the same tenant, resource group,
and isolation scope. Workload specifications never receive native Kubernetes Secret names.

## Ownership and storage

`Secrets.Domain` owns metadata, binding and version records. `Secrets.Application` owns APIs,
validation, Mongo persistence, indexes, projection reconciliation and cleanup consumers. `Secrets.Events`
publishes only IDs, version/revision numbers and change kinds. `Secrets.Contracts` exposes narrow
managed-owner credential operations and a generated projection reference; there is no HTTP value-reveal API.

The `Secrets` collection contains metadata and bindings; `SecretVersions` contains separate immutable
encrypted value documents. Each JSON key/value map uses the existing envelope encryption service
with authenticated tenant, Secret ID and version context. Temporary serialized plaintext bytes are
cleared after encryption. Previously encrypted versions remain until the Secret is explicitly deleted.
Accepted ObjectId identities and consumer resource types are stored canonically, so casing or
surrounding type whitespace cannot bypass ownership, uniqueness or cleanup. Names are
immutable and case-insensitively unique within a tenant, across all resource groups and scopes.
The resource type is implicit in the Secrets collection, matching the `(tenant, kind, normalized name)`
addressing model. Another resource type may use the same name. Group/scope restrictions still apply
to bindings. Name reuse is allowed only after Secret deletion commits, and creates a new ID with no
inherited bindings or version history. Each secret is also registered as
`pole/secret`, preventing group deletion while secrets remain. A scope-reference guard prevents
additional-scope deletion while a Secret remains, including an unbound Secret.

Every binding has a name, unique in the tenant through an index on the `Secrets` collection. A manifest gives the
binding its own name, and so does a request to the API. A binding made by another feature, such as the grant of a backup
destination, carries its ID as its name. Adoption by GitOps replaces such a generated name once; a chosen name never
changes, so a manifest adopts that binding only under the same name.
`SecretName` is the one rule for chosen names of Secrets and bindings. It accepts neither an ID nor the generated name of
a provider credential, so nobody can take one. Manifests and the API follow it.

## API and authorization

The routes are under `/api/v1/secrets`, except `GET /api/v1/secret-bindings`. All of them require authentication and
`X-Pole-Tenant-ID`, and use the standard tenant Mediator authorization pipeline. Reads require `pole/secrets.read` (Viewer);
create, update, bind and unbind require `pole/secrets.write` and deletion `pole/secrets.delete`
(Member). Binding a provider-managed Secret, such as a database or bucket credential, to another
consumer additionally requires `pole/secrets.managed-bindings.write` (Admin, Owner). A platform
administrator has no tenant access without a membership. Reads expose metadata/key names, never
plaintext, ciphertext, wrapped keys or encrypted version documents.

Every permission applies in a resource group, following the
[resource-group read scope](../../../docs/multitenancy.md#resource-group-read-scope):

- The list declares `ITenantReadScopedOperation`; `LoadSecretPage` takes `ReadScopeFor(request)` and
  pages by cursor over the `TenantId`/`_id` index. It has no group filter.
- Reads address a Secret by ID (`ITenantResourceByIdOperation<Secret>`); every change names it
  (`ITenantResourceByNameOperation<Secret>`). `SecretGroupLocator`
  answers 404 `secrets.not-found` outside the scope; a missing permission in the Secret's group is 403.
  Usage and projections are read through the Secret; bindings only name consumers in its group.
  Creation names its group (`ITenantResourceGroupByNameTarget`).
- `GET /api/v1/secret-bindings` starts from the consumer: it needs `pole/secrets.read` and the read permission
  of the consumer's type in the consumer's group. A hidden consumer is that resource's 404, like a missing one.
  The Secrets are filtered by the caller's read scope as well, although a binding never leaves its group.
- Binding declares the consumer as an additional target: the write permission its type registers (for
  example `pole/web-services.write`) in the consumer's group, found by its kind and name. A hidden consumer is that
  resource's 404, and an unknown kind is a 400 validation problem on `consumer.kind`. Every resource type the console can offer as a consumer
  registers a named locator (an architecture test checks each declared resource type). Removing a binding
  resolves its consumer from the stored Secret (`NamedSecretBindingTargets`) and requires the
  same; a consumer that no longer exists, because its cleanup is asynchronous, adds no target, so
  `pole/secrets.write` alone removes its binding and the Secret can then be deleted. A stored consumer
  type without a named locator is a server error rather than a validation problem.
  `ManagedSecretTargets` adds `pole/secrets.managed-bindings.write` in the Secret's group for a
  provider-managed Secret; a Secret never becomes provider-managed after creation, so the handler
  does no authorization.
- `AddSecretsAuthorization` also registers the Secret as the named type `pole/secret`, so a backup
  or telemetry destination can require write access to its credentials. Every Secret consumer type must have a named
  locator; an architecture test enforces it.
- Usage returns the name of a binding, which often contains the name of its consumer, to every reader of the Secret.
  That reader can read the consumer too: both are in one group, and `OperationAccessArchitectureTests` requires that
  each role with `pole/secrets.read` has the read permission of every resource type.
- Secret writes derive from the stored document and never change its group. Projection, rollout and
  consumer cleanup paths stay tenant-scoped.

| Method | Route                        | Behavior                                                                            |
| ------ | ---------------------------- | ----------------------------------------------------------------------------------- |
| POST   | `/`                          | Create from `name`, `resourceGroup`, optional `isolationScope`, `purpose`, `values` |
| GET    | `/?after=&pageSize=`         | Metadata page `{ items, nextCursor }`, default 50, maximum 200                      |
| GET    | `/?ownerType=&ownerId=`      | The same page with only the credentials that this resource manages                  |
| GET    | `/{id}`                      | Metadata with current version and lifecycle; its `ETag` is the version for a change |
| PUT    | `/{name}`                    | Change `purpose` and `keys`                                                         |
| PUT    | `/{name}/values`             | Replace all `values`; needs `If-Match`                                              |
| DELETE | `/{name}`                    | Delete metadata and all versions; 409 while bindings remain                         |
| POST   | `/{name}/bindings`           | Bind one consumer, with a name for the binding and optional key mappings            |
| DELETE | `/{name}/bindings/{binding}` | Remove the binding with this name                                                   |
| GET    | `/{id}/usage`                | Bindings plus currently affected deployment IDs                                     |
| GET    | `/{id}/projections`          | Per-deployment desired/applied version, health, last attempt and safe failure code  |

`GET /api/v1/secret-bindings?consumerType=&consumerId=&after=&pageSize=` lists the Secrets that one resource may
use: `{ items: [{ secret, binding, projections }], nextCursor }`, default 50, maximum 200. It is a route of its own,
because `bindings` is also a valid name of a Secret. An item has only the binding of that consumer, and the page of a
web service reads it instead of the usage of every Secret.

Create returns the ID and the revision (201). A change, also a new binding, returns them too (200), and a deletion or a removed binding 204. A missing Secret or binding, or on creation a missing group, is 404; duplicate names or consumers, keys in use and a
deletion while bindings remain are 409; other unavailable or foreign references are 422.

A change by name follows the [revision conditions](../../../docs/engineering-guidelines.md#revision-conditions): with
`If-Match`, another version is 412. Only values require it. A request without a version, or with `*`, is 428, because
nobody can read the old values to restore them. A new or removed binding changes the version too. Values are limited to 64 keys and 64 KiB total
UTF-8 value bytes; keys use ASCII letters/digits, `_`, `-`, `.` and at most 128 bytes. Secrets support
up to 256 consumer bindings.

A binding body has the shape of a `SecretBinding` manifest: `name`, `consumer` as `{ kind, name }`, for example
`{ "kind": "WebService", "name": "api" }`, and optional `keyMappings`. Without mappings the consumer gets every key under
its own name; a mapping selects source keys and their names for the consumer. A binding covers every deployment of its
consumer. A consumer has at most one binding per Secret; to change it here, remove it and bind again.

## Commands

`Secrets.Application/Commands` holds one command for each change of a Secret: `CreateSecret`, `ConfigureSecret`,
`SupplySecretValues`, `DeleteSecret`, `BindSecret`, `ConfigureSecretBinding` and `RemoveSecretBinding`. A command names
its Secret, binding and consumer; the Mediator authorizes those names, and the handler changes exactly the resources that
were authorized. It never looks a name up again. GitOps sends the commands with the actor of its operation, and the
endpoints send them for a user.

- **Only a user supplies values.** `SupplySecretValues` is not a command that an automation actor can send, so the
  pipeline refuses it for GitOps. A manifest declares the keys, and the Secret waits for its values.
- **Values name the version that they replace.** Every other command accepts an expected version and works without one.
  Values need it, because nobody can read the old values to restore them after an accidental replacement.
- **Values and keys.** For a Secret that a repository declares, the values must have exactly the declared keys. For any
  other Secret the supplied keys become its keys. A key that a binding maps, or that a running workload uses, cannot be
  left out; the refusal names the key and the binding.
- **Values stay in one type.** `SecretValues` prints as redacted and refuses serialization, and only
  `EncryptSecretVersion` reveals it. An architecture test limits where the type may appear.
- **A binding is addressed by its Secret and its name.** A user needs write access to the consumer too, also to change or
  remove a stored binding. For a credential that a provider manages, a new binding and other keys for an existing one
  need `pole/secrets.managed-bindings.write`; a removal does not. Removing a binding that a running workload uses is
  allowed, so that access can be revoked.
- **Adoption is not a command.** `NameAdoptedSecretBinding` gives a binding its declared name inside the transaction of
  the adoption.

## Application and persistence boundaries

Each read endpoint owns its request, validator, closed outcome and handler, and depends on named persistence capabilities
such as `LoadSecretById` and `LoadSecretPage`. The other endpoints only map a request to a command. Each capability has
one internal Mongo implementation and returns domain values or operation-specific
failures. `RemoveConsumerSecretBindings` owns retry-safe cleanup. HTTP metadata is mapped at the
endpoint boundary; persisted domain bindings are never serialized directly as API responses.

`SecretFactory` owns normalization and initial lifecycle/version/revision. Aggregate key sets,
bindings and mappings are immutable. A binding covers every deployment of its consumer in the Secret's isolation scope.

Expected conflicts have distinct problem codes: `secrets.name-already-exists`,
`secrets.version-changed`, `secrets.version-required`, `secrets.mapped-keys-required`, `secrets.binding-limit-reached`,
`secrets.consumer-already-bound`, `secrets.unknown-keys`, and `secrets.bindings-remain`.
Clients can identify the correction needed without parsing a generic conflict message.

## Consumer capabilities

Resource owners contribute `SecretDeclarationConsumer` through Secrets.Contracts. The capability
declares binding usage, projection policy, placement requirements and whether the control plane may
read explicitly granted keys. Secrets Domain does not select behavior by a provider's resource kind.
Bootstrap grants authorize one-time credential preparation and do not grant runtime projection.

`GrantConsumerSecretAccess` joins the consumer's transaction, fences its registration and validates
the tenant/group/scope and selected keys. A selected key without a value is refused as `ConsumerSecretKeysMissing`, which
names the keys, so that the consumer can say what to correct. `ReadConsumerSecretValues` requires that purpose-specific
grant and returns only the requested current values, with a redacted string representation. Ordinary
runtime consumers have projection-only access. `LoadSecretNames` gives the names of Secrets that a consumer stored by ID, so that
its reads show what its writes take; the consumer decides who may see them. Protocol-specific interpretation, such as pairing S3
access-key fields, belongs to the consumer feature. Secret values never enter events or metadata DTOs.

## Mutation and lifecycle flows

1. Create validates the active group/scope through ResourceGroups' provider-owned contract, acquires
   its transaction write fence, and registers the Secret. Metadata, encrypted version and outbox
   event commit together. Any failure rolls all of them back.
2. Ordinary runtime binding validates the registered consumer and its live placements in the same
   tenant/group/scope. Group and deployment write fences serialize admission with unregistration,
   scope deletion and deployment deletion. A provider may explicitly contribute a purpose-bound
   consumer capability that permits grants before its first placement, as Backups does for retained
   archive credentials. GitOps planning uses that capability rather than assuming every consumer has
   a workload. Provider-managed creation joins the caller transaction after registration and pending
   placement are staged, so it needs no running workload. A `ControlPlaneOnly` capability, as
   Telemetry has, is never projected into a workload cluster; a GitOps plan can still
   verify its grant. A consumer whose key set changes calls `ReleaseConsumerSecretAccess` and then
   `GrantConsumerSecretAccess` in its own transaction; a release is idempotent and refuses a binding that Git owns.
3. Rotation checks the expected current version, preserves explicitly mapped keys, and increments
   the version. An aggregate write conflict serializes rotation with binding and deletion. Every
   version has its own encrypted envelope; a rotation never overwrites an earlier version.
4. Delete requires no bindings, unregisters the Secret, removes its versions and metadata, and
   publishes a metadata-only event in one transaction. Detach bindings explicitly first.
5. ResourceGroups publishes `resource-unregistered` atomically during a consumer's final
   unregistration. The Secrets consumer removes only that tenant/group/type/ID's bindings, retaining
   the Secret, its versions and all other consumers. Duplicate delivery is harmless. This is
   asynchronous: until cleanup is delivered, deletion remains blocked; explicit detach is available.
6. While another consumer uses a managed credential, a GitOps plan that removes or replaces the owner of the
   credential or their resource group is refused. The refusal names the other binding and links to the credential.
   Remove that binding first; a binding that Git declares can leave in the same plan as the owner, but not as the
   group. Plans that keep the owner and the group are not affected, also when the source declares or adopts a binding
   to the credential. A plan never adopts, removes or replaces the credential itself. It also cannot refer to a
   credential whose owner it removes or replaces, or whose owner in the same source is already being deleted. A
   binding that appears after the removal of the owner started does not stop it: the credential then stays as an
   ordinary Secret for its remaining consumers.

Accepted creation, deletion, binding and detach from the API or GitOps, rotation from the API, and
GitOps metadata and key-mapping changes append one `pole/secret` audit record in the same
transaction. Records never hold values, key names or key mappings. A provider-managed credential's
own lifecycle and the cleanup of an unregistered consumer's bindings record nothing (see the
[Audit README](../Audit/README.md)).

Usage resolves deployments through the tenant-aware ResourceDeployments contract and restricts
results to the Secret's scope and selection. Scope/group identities on deployments are immutable;
usage is a current inventory, not a transactionally frozen deployment plan.

## Events, operations and limits

`pole.secrets/v1/secret-changed` carries Secret ID, version, revision and a typed change variant
(`created`, `metadata-updated`, `rotated`, `deleted`, `binding-added`, `binding-removed`), plus tenant/trace context.
Only binding variants carry a required binding ID. The event includes the display name for resource inventory updates; it contains no values, key names or purposes. Secrets have no
search projection; metadata APIs and group inventory provide discovery. No payload is logged by the
feature, and write-body diagnostic strings are redacted.

Configure and back up the shared encryption key ring before use; see
[envelope encryption operations](../../../docs/envelope-encryption.md). This feature has no KEK
rewrap endpoint yet: retain old KEKs for retained immutable versions and backups. Value rotation
creates a new encrypted version but does not eliminate older-key references in history.

Ordinary reveal APIs, cross-scope sharing and platform credentials remain outside this
feature. A successful logical rotation creates desired runtime state; it does not itself prove that
an application has consumed a new credential or restart workloads. WebServices restart their pods through the
[configuration hash](#configuration-hash).

The provider-owned `AdmitConsumerSecretReferences` and `EnsureConsumerSecretProjections` contracts
let WebServices configure explicit logical Secret/key references. Admission requires a current
binding, the same tenant/group/scope, every desired consumer deployment and authorized source keys.
Consumer bindings pin current `Pins.Required`. Declarative reference changes move retired keys to durable
`Pins.Retained`; rotation, metadata edits and alias changes protect both sets. The minute-based recovery
job releases retained pins only after the consumer-owned observer confirms complete current native
rollouts on every placement, with no old or terminating pods or truncated observations. The Mongo
release transaction fences the Secret revision/reference fence and the complete physical deployment
set, revisions and generations. Missing, failed or superseded proof retains pins for retry. These admission changes do not create encrypted versions or
advance projection revisions. Runtime resolution checks exact consumer placement and current
projection authority and returns generated native names and mapped keys, never plaintext values.

## Configuration hash

`ComputeConsumerConfigurationHash` lets a consumer notice that a value it loads by reference has changed. It returns an
HMAC-SHA256 over the consumer, its plain values and the Secret values of keys that `EnsureConsumerSecretProjections`
returned. Names are included, and every part carries its length, so different inputs cannot read the same. The values
do not leave Secrets, and a reader of the workload cannot guess one from the hash, because it needs the key.

Each tenant has one random key in `ConfigurationHashKeys`, created on first use and stored in an envelope that is bound
to the tenant. Neither the key nor the hash is logged or published. Rewrapping the envelope keeps the key and so
restarts nothing; like for Secret versions there is no rewrap endpoint yet, so retain old KEKs. If the document is lost,
the next use creates a new key, which restarts the consumers once. The key stays as long as the tenant's other
Secrets data: Pole does not delete tenants.

## Kubernetes projection flow

Each authorized `(Secret, ResourceDeployment)` has one deterministic native name and durable
`SecretProjections` row. Separate consumers of the same Secret get independent objects, even in the
same namespace. The exact tenant/type/resource/deployment contract resolves the persisted RuntimeCell,
target and namespace; no ambient/default client or caller-supplied native name selects placement.
Bindings select deployments and map permitted keys. Native labels and annotations contain identities
and desired version/revision only, never values. The protected managed credential binding can request
`kubernetes.io/basic-auth`; other shared bindings remain `Opaque` so key remapping is supported.

Reference-only Secret events trigger reconciliation. A minute-based recovery job discovers new dynamic
placements, retries failures and repairs deleted objects or ordinary data/annotation drift. Discovery
uses bounded pages. Every projection has its own lease, storage revision, desired/applied version,
last attempt and explicit state. A failed target retains its previous applied version and cannot roll
back another target. The target adapter returns `SecretProjectionTargetOutcome` for expected availability,
ownership, concurrency and SDK failures; reconciliation stores explicit safe failure codes. Database
and unexpected programming failures, as well as caller cancellation, propagate. SDK request/response exceptions are discarded without
retaining an inner exception because they may contain plaintext HTTP bodies.

The writer resolves the target, reads current metadata and rechecks authoritative bindings/revision
before decrypting immediately for the target write. Temporary UTF-8 plaintext and manifest byte buffers
are cleared afterward. Replacements use Kubernetes resourceVersion; deletion uses UID and resourceVersion
preconditions. A stale claim cannot complete another worker's status or overwrite a newer Mongo revision.
Authority is read from Pole, not trusted from tamperable version annotations. Ownership-label conflicts
are reported rather than overwriting an unrelated native object.

Removing a binding, deployment or Secret leaves the persisted projection location available for cleanup.
A stale event always re-reads current authority. Checks after apply remove a projection revoked during
the write. A Mongo transaction cannot atomically revoke an in-flight Kubernetes request: revocation and
drift repair converge asynchronously. Deleted rows are retained and audited every 30 minutes after the
source disappears, because a delayed old create might finish after another worker's deletion. Active
sources and unsuccessful cleanup continue on the normal recovery cadence. Tombstones are not discarded
based on an assumed request timeout. UID/resourceVersion checks and current binding checks protect a
new authorized object from an old cleanup worker.

Kubernetes Secret data is plaintext to Kubernetes and authorized pods, despite base64 transport encoding.
Configuring etcd encryption and Kubernetes access controls remains the cluster operator's responsibility.

## Managed credentials and PostgreSQL

PostgreSQL is the first adopter. Its create transaction stages the registered PostgreSQL resource and
ResourceDeployment, then creates the encrypted managed Secret and protected owner binding in that same
session. Admission reads and fences the staged records, avoiding a placement-versus-credential startup
cycle. Secrets is the authoritative encrypted store; workloads consume generated projection references.
The internal read operation selects a credential through its tenant-scoped managed owner and exact
credential purpose, not an arbitrary Secret ID. The unique identity is tenant, resource type, resource ID
and purpose. A workload can own several independent Secrets, each with its own versions, protected owner
binding and projections. The purpose is a stable ASCII identifier (`admin`, `bucket:<stable-bucket-id>`)
and is distinct from the Secret's free-text purpose description. PostgreSQL uses `credentials` explicitly;
its read, rotate, adoption, projection and release operations select only that purpose. Reading the
connection string or rotating the password requires `pole/postgres.credentials.read` or
`pole/postgres.credentials.rotate` (Admin, Owner).

`Secret.Management` is required aggregate state. `SecretFactory.Create` constructs an unmanaged Secret;
`CreateManaged` constructs provider ownership together with its binding. `KubernetesSecretType` describes
the native Secret format: the PostgreSQL owner projection uses `kubernetes.io/basic-auth`, while ordinary
and remapped shared projections use `Opaque`. The provider contract represents this as
`ManagedSecretKubernetesType`.

Metadata exposes `managedBy` with owner type, resource ID, credential purpose, sharing policy and protected
binding ID. Generic rotation and detaching that binding return `secrets.managed-by-provider`; use the owner
operation. The provider selects an immutable
sharing policy on creation. `Shareable` credentials allow same-scope sharing through additional bindings,
and those bindings may be detached normally. `OwnerOnly` credentials reject generic and declarative
binding creation/adoption and bootstrap source copying. Only their protected owner binding can authorize
runtime projections; application consumers cannot obtain an administrator Secret through generic access.
Rotation cannot downgrade the sharing policy. PostgreSQL and bucket credentials are shareable; the
SeaweedFS administrator credential is owner-only. Provider release
removes only the selected purpose and its binding atomically. Resource deletion must release every owned
purpose. If other consumers remain, the Secret and encrypted versions are retained
and management is cleared: it becomes an ordinary tenant Secret with the same immutable identity/name.
If no consumers remain, the transaction unregisters and deletes the Secret and versions. Secret writes
serialize deletion with concurrent sharing, so a committed binding cannot be orphaned. The generic
resource-unregistered cleanup also clears management when it removes an owner binding, retaining the
ordinary Secret rather than leaving an uneditable credential if an owner uses that fallback path.
Owner-only fallback cleanup deletes its encrypted Secret instead of making private credentials shareable.

Projection readiness means that Kubernetes accepted the desired Secret version. It does not mean a
running database has adopted that password. The owning PostgreSQL workflow rotates its managed
administrator Secret through CloudNativePG; generic Secret writes cannot bypass the owner workflow.

## Verification

`Secrets.Tests` covers binding/rotation invariants, safe representations, generated manifests, target
SDK fencing/redaction, reconciliation failure isolation and request validation.
`Pole.Tests.Integration/Secrets` covers real Mongo transactions, encrypted immutable storage, tenant
and role authorization, write-only HTTP responses, pagination, same-scope ownership, shared cleanup,
retained-secret deletion guards, transaction rollback, competing mutations, managed-owner lifecycle,
projection claim fencing, status authorization and dynamic selections.
Resource registration, isolation-scope and deployment schema suites cover the modified providers.
