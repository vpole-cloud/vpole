# Multitenancy

Pole uses tenant-scoped, shared-storage multitenancy. A tenant is the top-level workspace boundary for users and resources. Each resource group belongs to exactly one tenant, while Kubernetes isolation and physical placement are represented separately by `IsolationScope` and `RuntimeCell`.

The current implementation uses:

- Keycloak for authentication and user identity.
- Pole MongoDB records for users, tenants, tenant membership, tenant roles, and resource ownership.
- The `X-Pole-Tenant-ID` request header to select the active tenant for resource operations.
- A shared Mongo database with `TenantId` fields on tenant-owned documents.

## Model

`Tenant` records are stored in the `Tenants` collection. A tenant contains its member list inline:

- `Id`
- `Name`
- `CreatedAtUtc`
- `Members`

Each `TenantMember` stores:

- `TenantId`
- `UserId`
- `Email`
- `Role`: the tenant-wide role, or null
- `ResourceGroupRoles`: a role in each of some resource groups

`PoleUser` records are stored in the `Users` collection and use the Keycloak user id as `Id`. A user also has a `DefaultTenantId`. Explicit platform-admin user creation provisions Keycloak first, then commits the Pole user and its outbox messages atomically; one consumer creates the personal tenant and another requests the [account setup email](#account-setup-email). Invitation acceptance instead creates the Pole user, invited membership, first default and acceptance receipt atomically, without a personal tenant.

The built-in roles are `Viewer`, `Member`, `Admin` and `Owner`. A role is a set of feature-owned
permissions; see [roles and permissions](#roles-and-permissions). A membership holds at least one role.
The tenant-wide role applies in every resource group, including later ones. A role in one group
(`Viewer`, `Member` or `Admin`; never `Owner`) adds to it there and never reduces it, so the higher of
the two decides. A member without a tenant-wide role is a member of those groups only.

Deleting a resource group needs a tenant-wide Admin or Owner, because it ends the roles assigned in the
group. Tenants consumes `ResourceGroupDeletedEvent` and removes those roles in one transaction; a member
who held no other role leaves the tenant like a removed member, keeping the account. Pending invitations
lose the group's role the same way, and one that offered no other role is revoked. See
[assigning roles](#assigning-roles).

The platform admin role is separate from tenant roles. Pole checks for the `pole-platform-admin`
role through the `roles` claim and uses it only for platform-level actions such as creating tenants
and users, quotas and deployment targets. It grants no access to tenant resources: a platform
administrator who needs to support a tenant is invited like any other user.

## Roles and permissions

Features declare stable permission IDs in their own namespace, such as
`pole/postgres.credentials.read`. The namespace is the feature's short product name, chosen once
(for example `pole/redis` for RedisServices); an ID never changes after release. Each permission states its scope and
the lowest built-in role that receives it:

- `Tenant`: granted by the tenant-wide role only.
- `ResourceGroup`: granted by the tenant-wide role in every group, or by a role in one group there.
- `AnyMember`: granted by any membership, also one of selected groups only. It is for platform catalogs
  and for operations that answer only from the caller's own subject or read scope. The default role must
  be Viewer, and `TenantScopedOperationClassification.AnyMember` lists every reviewed operation.

A feature exposes a `<Feature>Permissions` class or F#
module and registers its set with `AddTenantPermissions`. At startup the catalog rejects malformed
IDs, duplicate IDs, IDs outside the owner's namespace and a namespace declared by two owners.

| Action                                                  | Viewer | Member | Admin | Owner |
| ------------------------------------------------------- | :----: | :----: | :---: | :---: |
| View resource metadata, logs and search                 |  yes   |  yes   |  yes  |  yes  |
| Create, change, deploy and delete resources             |   no   |  yes   |  yes  |  yes  |
| Delete a resource group (tenant-wide role only)         |   no   |   no   |  yes  |  yes  |
| Read or rotate database and storage credentials         |   no   |   no   |  yes  |  yes  |
| Bind a provider-managed secret to another consumer      |   no   |   no   |  yes  |  yes  |
| Create or revoke deployment tokens                      |   no   |   no   |  yes  |  yes  |
| Manage GitOps sources and Git provider connections      |   no   |   no   |  yes  |  yes  |
| Restore or forget backups, manage Private Access grants |   no   |   no   |  yes  |  yes  |
| Read the tenant audit history                           |   no   |   no   |  yes  |  yes  |
| Manage members other than Owners                        |   no   |   no   |  yes  |  yes  |
| Manage Owners                                           |   no   |   no   |  no   |  yes  |

Resource deletion and runtime or build log access use their own permissions with the roles shown.
Private Access grants and deployment tokens remain separate, narrow credentials: they authorize only
their own operations and are never roles. A grant does not depend on a role in its resource's group: a
tenant-wide Admin or Owner may issue one to a member who cannot see the resource, and it opens only that
connection and its own metadata, which includes the current names of the resource and the endpoint, but not
the group. It ends on expiry, revocation or the end of the membership:
`TenantMembershipEndedEvent` revokes the member's grants, so joining again does not bring them back.

Every Mediator request declares exactly one access classification from
`src/shared/Multitenancy/TenantOperations.cs`:

| Classification                                    | Meaning                                                                               |
| ------------------------------------------------- | ------------------------------------------------------------------------------------- |
| `ITenantOperation` + `[RequiresTenantPermission]` | Runs in the active tenant with the declared permission.                               |
| `ITenantMemberOperation` family                   | Member management on the route tenant, evaluated against live membership.             |
| `IPlatformOperation`                              | Requires the platform administrator role; grants no tenant access.                    |
| `ISelfServiceOperation`                           | An authenticated user acting on their own identity, memberships or sessions.          |
| `IPublicOperation`                                | Anonymous; verifies a capability carried by the request, such as an invitation token. |
| `ICredentialOperation`                            | Authenticates its own credential, such as a deployment token.                         |

Endpoint construction fails when a mapped request has no classification or several, when a tenant
operation declares no permission, or when its permission is missing from the catalog. A reflection
test applies the same rule to every request in the feature Application assemblies, including ones a
handler constructs itself. The Mediator rejects the same omissions at runtime (500
`authorization.operation-undeclared`). A caller without the permission receives 403
`tenant.authorization.permission-required` naming the permission. Handlers use
`ITenantPermissionEvaluator.Has` only for data-dependent checks, such as binding a provider-managed
secret. An operation whose permission is resource-group scoped declares its target, and the Mediator
checks the permission in that group instead; see the
[resource-group read scope](#resource-group-read-scope). Transactional membership fences re-check a
live role with the owning feature's permission set.

These rules protect the Pole API. Operators with direct access to Kubernetes, MongoDB or backups can
still read tenant data; that is an infrastructure trust boundary, not an API permission.

## Request Flow

Control-plane resource routes require authentication and an active tenant selected by header:

```http
X-Pole-Tenant-ID: <tenant-id>
Authorization: Bearer <access-token>
```

The API composition roots call `RequireTenantContext()` on their `/api/v1` route groups.
All descendant endpoints require the tenant header by default, including newly added endpoints.
Platform administration, tenant/member management and user registration explicitly opt out with
`WithoutTenantContext()`. This only disables header resolution, not authentication or authorization.
Technical endpoints and callbacks outside the API group do not inherit this requirement.

### Operational access

In Development, the Hangfire dashboard at `/hangfire` requires a Keycloak access token for
`pole.control-plane.api` with the `pole-platform-admin` role. Configure the client to send
`Authorization: Bearer <access-token>` on every dashboard request to the Pole API origin,
including stylesheets, job details and actions. Direct browser navigation without that header
returns 401, including on localhost. A valid token without the platform role returns 403.
The dashboard requires no tenant selection. Hangfire's antiforgery check also applies to job actions.
Staging and Production do not map the dashboard. Job scheduling and execution run in all environments.

| Surface                                                     | Access                                                                                                                               |
| ----------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------ |
| Platform administration, including user and tenant creation | Authenticated platform admin                                                                                                         |
| `/health`, `/alive`, OpenAPI and Scalar                     | Development only                                                                                                                     |
| `/.well-known/pole-cli`                                     | Public CLI authentication discovery                                                                                                  |
| GitHub setup and OAuth callbacks, webhook                   | Setup state and provider verification for callbacks, which link nothing by themselves; signed payload for webhooks                   |
| Realtime                                                    | Bearer-authenticated session creation, dedicated cookie for hub access and session deletion. Disabled session bootstrap returns 404. |
| Private Access streams and gateways                         | Session tickets, gateway client certificates and authenticated peer relays according to the transport route                          |

### Actor

Every dependency-injection scope that sends commands has one actor, read through `IActorContext` from
`src/shared/Actors`. `UserActorMiddleware` runs after authentication and establishes it for each request: a
`UserActor` for the signed-in user, or an `AnonymousActor` without authentication or without a user ID claim. If no
entry point established an actor, reading it throws, because the scope was composed incorrectly. A scope never
changes its actor: work for another one needs its own scope. The actor only says who acts. Membership and roles still
come from the resolved tenant context, which exists only for a user.

`TenantAuthorizationBehavior` authorizes the actor and does not read `HttpContext`. The later
`TenantMemberAuthorizationBehavior`, which decides member operations, still reads the user of the HTTP request.

An `AutomationActor`, such as a GitOps operation, may send only an `ITenantResourceCommand` that its authority covers:
the same tenant, resource kind, name and effect. Another target or effect is refused with `AutomationCommandNotCovered`
(403 `authorization.automation-command-not-covered`). It has no membership, so no permission or resource group is
checked. See [commands of a Git actor](../src/features/GitOps/README.md#commands-of-a-git-actor). The marker does not
authorize a user: a resource-group permission still needs a declared target.

Any other operation of an automation actor, and every operation of an unknown actor, is refused with
`UserActorRequired` (403 `authorization.user-required`). For an `AnonymousActor`:

- a tenant operation is refused with `TenantContextRequired`, or with `UserActorRequired` if its tenant context is
  resolved and matches;
- a platform operation is refused with `TenantPlatformAdminRequired`;
- member operations continue to `TenantMemberAuthorizationBehavior`, which requires an authenticated HTTP user;
- self-service, public and credential operations continue.

### Tenant context resolution

The middleware runs after authentication/authorization and before request binding. It has no
route-prefix list. The underlying metadata has three modes:

| Mode                 | Header absent                      | Header present                                                      |
| -------------------- | ---------------------------------- | ------------------------------------------------------------------- |
| `Required` (default) | 400 validation problem             | Resolve and authorize the selection                                 |
| `Optional`           | Continue without an active context | Resolve and authorize the selection                                 |
| `None`               | Continue without an active context | Ignore the header; it is not an active selection for this operation |

Resolution requires authentication, a nonblank user ID claim, exactly one ObjectId header, an
existing tenant, and tenant membership. The platform-admin claim does not substitute for membership. An authenticated token without
a user ID claim returns 401, including for platform administrators. Missing, blank, malformed, repeated, or comma-joined
headers return the same structured 400 validation problem before ASP.NET binds endpoint arguments.
An unknown tenant returns 404; an unjoined tenant returns 403. Uppercase ObjectIds are accepted and
canonicalized to the persisted tenant identity before binding. Unexpected Mongo failures retain the
standard infrastructure exception path.

Use `[FromTenantHeader]` in C# or `[<Pole.ASP.Helpers.FromTenantHeader>]` in F# for the request's
active selection. This is an ASP.NET header-binding attribute with one centrally owned header name;
it is not a service locator or an ambient-context binder. Middleware validates and canonicalizes the
header first. `ITenantOperation` retains the active `TenantId`, and its declared permission is
evaluated against the resolved membership role. The Mediator rejects an absent resolved context or
a request whose tenant differs from that context. Programmatic callers
must establish the context explicitly; a supplied tenant string and admin claim are not a substitute.

`RequireTenantContext()` also installs `ValidateTenantContextDeclarations`. This bounded endpoint
convention inspects mapped handler parameter types, applies the access-classification rules above
and rejects an `ITenantOperation` request whose effective context requirement is missing, optional
or disabled. It covers C# lambdas and F#
`MapMethod` handlers, including nested group overrides. New API roots must install the default too.
An endpoint that builds its command from the HTTP request declares it with `.Sends<TCommand>()`, and the convention checks
that command in the same way. An endpoint that binds the active tenant without any Mediator request, bound or declared,
fails at startup.

### One tenant per operation

Every operation has one tenant identity with a defined source:

- Ordinary resource requests bind `TenantId` from the header. Middleware resolves membership and
  Mediator checks the request against that verified context before enforcing its permission.
- Platform quota-policy and Owner recovery requests bind `TenantId` from the route.
  `IPlatformTenantOperation` requires an authenticated platform administrator; no tenant header or
  membership is needed, and none is granted.
- Member-management requests bind `TenantId` from the route. `ITenantMemberOperation` checks the
  `pole/tenants` member and Owner permissions in `TenantMemberAuthorizationBehavior`; last-owner
  invariants remain in the member mutation.

Route-scoped operations ignore the tenant header, including stale or malformed values. They do
not carry an additional active/target tenant pair. Platform administration needs no active tenant;
any call to an ordinary resource endpoint still follows that endpoint's normal header contract.
Persistence remains explicitly tenant-filtered and each operation retains its validation and
resource invariants. No administration UI or tenant-switching workflow is introduced here.

### Anonymous deployment credentials

The WebService image-tag endpoint explicitly declares `TenantCredentialMetadata("pole_ci_")` and
`AllowAnonymous`. Only that declared destination may defer active-context resolution when the
request presents a single bearer header with that prefix. This selects the credential flow; it does
not authenticate the token. The feature validates its hash, revocation, resource, allowed operation,
and any supplied tenant assertion. Invalid tokens never acquire tenant membership. Other anonymous
endpoints and normal tenant endpoints cannot use this exception. The request is an
`ICredentialOperation`. Authenticated user calls to the image-tag endpoint still resolve the required
active context, and the handler requires `pole/web-services.write`.

Global fleet operations must use an explicit platform endpoint and must not be
implemented by treating a missing tenant id as an empty MongoDB filter. Internal
workers may still scan tenant-owned collections globally when their workflow
requires it, but events and mutations remain fenced by the document tenant id.

## Resource Scoping

Tenant-owned persisted root models implement the dependency-leaf `ITenantOwned` contract from
`Multitenancy.Primitives` (`Pole.Multitenancy.Primitives`), exposing a non-null `TenantId`. Their concrete Domain properties retain BSON
mapping ownership. `ForTenant<TDocument>` requires that contract and filters through the typed
property expression, so concrete aliases, `_id` mappings, and BSON representations are preserved.
Platform-wide and optionally tenant-scoped documents do not implement this contract.
The primitives project has no runtime dependencies. Tenant execution context, access roles and
HTTP metadata remain in `Multitenancy`; ownership alone does not grant execution authority.

Tenant-owned domain documents include `TenantId`:

- `ResourceGroup`
- `ResourceRegistration`
- `IsolationScope`
- `RuntimeCell`
- `WebService`
- `Redis`
- `PostgresCluster`
- `TenantDomainZone`
- `HostnameBinding`
- `SearchDocument`
- `SearchSourceDocument`
- `SearchProjectionVersionDocument`
- `OutboxMessage`

Tenant-scoped requests implement `ITenantOperation` and declare their permission.
`TenantAuthorizationBehavior` requires a user actor, explicit tenant selection and the permission.
Handlers take tenant id from the request and must combine resource identity filters
with tenant filters.
`Builders<T>.Filter.ForTenant(request.TenantId)` rejects a missing tenant id
instead of producing an unscoped filter.

When creating a resource that references another resource, the referenced resource must be loaded from the same tenant. For example, web service, Redis, and Postgres creation must validate that the target resource group has the same `TenantId` as the active tenant.

Resource registration identities and ResourceGroup membership queries always include `TenantId`.
The unique identity index is tenant-prefixed, so tenants may use the same provider resource ID
without colliding, while a resource cannot be registered into two groups within one tenant.

### Resource-group read scope

Root documents that always belong to exactly one resource group implement `IResourceGroupOwned`
(`ITenantOwned` plus `ResourceGroupId`) from `Multitenancy.Primitives`: WebService, Redis,
FunctionApp, PostgresCluster, Secret, SecretProjection, BackupDestination, BackupPolicy,
BackupOperation, PrivateAccessGrant, ResourceDeployment, ResourceRegistration, IsolationScope,
RuntimeCell, SourceBuildConfiguration, SourceBuildJob, TelemetryDestination, TelemetryBinding and
TelemetryGroupDefault. A BackupArchive stores its group in its
placement (`Placement.ResourceGroupId`), a ResourceConnection stores the groups of its source and its
destination (see [documents of two groups](#documents-of-two-groups)), and an audit record stores the
group of each subject when the change was accepted; a subject of two groups also stores its other group
in `AdditionalResourceGroupIds` and is redacted unless the reader sees both. F# records implement it explicitly with a mapped
property named `ResourceGroupId`; the driver cannot map the interface to a differently named member.
A document's group never changes after creation. WebService, Redis and PostgresCluster persistence
guards reject a replacement that moves it, and BackupDestination treats it as immutable identity. The
other implementations never write the field after creation: their writes update other fields or replace
the document with a domain transition of the stored one. A store that adds a write path must keep it so.

`TenantReadScope` is the set of groups whose resources a caller may see in one tenant. It has two
explicit cases: `AllResourceGroups` and `SelectedResourceGroups`. An empty selection matches nothing;
it never means "every group". `ITenantPermissionEvaluator.ReadScope` resolves the scope from the
caller's verified membership. `Narrow(requestedGroupId)` intersects it with a group the caller asked
for, so a request parameter can narrow the scope but never widen it.

User-facing queries of group-owned documents filter with
`Builders<T>.Filter.ForReadScope(scope)`. It renders the tenant and group condition in one filter
through the concrete property mapping, so string, ObjectId and `BsonElement`-aliased fields keep their
representation; an empty selection renders `{ "$in": [] }`. Lists and their totals use the same
filter, so every page agrees with `TotalCount`. A document shape that identifies its group in another
field, such as `ResourceGroup` by its own `Id`, uses `InReadScope(field, scope)`; it is the single
implementation of the all/selected decision for persisted resources. Search is the one exception: its documents
store the group as an F# option, so `SearchProjectionFilters.readScope` applies the same decision per searchable
type, with the read scope of that type's owning read permission (see [search](search.md#read-scope)). User-facing list query types take a `TenantReadScope`
instead of a tenant ID. Worker, reconciliation and consumer queries stay tenant-scoped and never
take a read scope: they do not act for a user.

#### Declared targets and the pipeline check

An operation whose `[RequiresTenantPermission]` names a `ResourceGroup`-scoped permission declares
exactly one target from `ResourceGroupAuthorization.cs`. `TenantAuthorizationBehavior` checks the
permission there, after validation and the active-tenant checks, and handlers never repeat it:

- `ITenantResourceOperation<TResource>` with `ResourceId`: an existing resource. Nested routes
  (deployments, hostnames, tokens, releases) target their parent. The feature's
  `IResourceGroupLocator<TResource>` finds the group within `ReadScope`; a missing resource or one
  outside the scope gets the feature's own 404. Otherwise `Has(permission, group)` decides.
- `ITenantNamedResourceOperation` with `ResourceType`, `ResourceId` and `ResourceTypeField`: an
  existing resource whose type the request names at runtime, such as the resource of a telemetry
  binding. It resolves through the named locators (see [multi-resource operations](#multi-resource-operations)):
  a hidden or missing resource is that type's own 404, an unregistered type is a 400 keyed by
  `ResourceTypeField`. When the server fixes the type, such as a feature naming another feature's type
  it cannot reference, `ResourceTypeField` is `null` and an unregistered type is a server error.
- `ITenantResourceGroupTarget` with `ResourceGroupId`: a creation in a group, checked with
  `Has(permission, ResourceGroupId)`. Group existence stays with the handler.
- `ITenantResourceByNameOperation<TResource>` with `ResourceName` and `ITenantResourceGroupByNameTarget` with
  `ResourceGroupName`: the same two checks for a command that names its resource or the group of a new one
  (see [targets given by name](#targets-given-by-name)).
- `ITenantResourceByKindOperation` with `PrimaryResource` and `PrimaryResourceKindField`: an existing resource that the
  request gives by its manifest kind and name, such as the source of a new connection or backup policy (see
  [targets given by kind and name](#targets-given-by-kind-and-name)).
- `ITenantAllResourceGroupsOperation`: an object outside every existing group, such as a new resource
  group. The permission must be granted in every group of the tenant (`ReadScopeFor(permission)` is
  `AllResourceGroups`), which means a tenant-wide role; group roles alone, even Admin in each
  group, get 403. Use it only for a new group or another object that no group contains.
- `ITenantReadScopedOperation`: a group-scoped list. `ReadScopeFor(operation)` is the tenant plus only
  the readable groups whose role grants the operation's declared permission; every group stays
  `AllResourceGroups` only when the tenant-wide role grants it. The Mediator returns 403 when that
  scope is empty, and the handler filters with the same scope, so a list guarded by a higher-role
  permission never shows a group whose role does not grant it. Both compute it from the declared
  permission, so the handler never repeats the permission name.

A request whose `Id` is the targeted resource (or, in a nested route, its parent) declares
`ITenantResourceByIdOperation<TResource>`, which supplies `ResourceId => Id`; a request whose resource
ID has another name implements `ResourceId` explicitly. A declared operation gets no
tenant-level check, so a member of selected groups only needs no tenant-wide role. The 403 is the standard
`tenant.authorization.permission-required` problem; the 404 uses the `ResourceNotFoundProblem` the
feature registers with its locator through `AddResourceGroupLocator<TResource, TLocator>` next to
its permission set. A locator is one small query: `ForReadScope` plus the ID, projecting
`ResourceGroupId`. Handlers then load by tenant and ID as before.

##### Targets given by name

A command shared by REST and GitOps names its resource. For a user, the feature's locator resolves the name within
`ReadScope`: it implements `IResourceNameLocator<TResource>`, and `AddResourceGroupLocator` then serves both kinds of
operation. The resource group's own locator is registered with `isResourceGroup: true`. A missing name and a hidden one
get the same 404 of the owning feature, with the name in `resourceName` or `resourceGroupName`. This also holds for a
creation in a group: by ID, a group outside the caller's scope is a 403.

A name can move to another resource, even in another group, between the check and the write. The pipeline therefore
records the ID it authorized for that command instance in the scoped `AuthorizedNames`. The handler must refuse to
change a resource, or create one in a group, whose ID differs from `AuthorizedNames.IdOf(command, actor)`. For an
automation actor the value is null: its authority covers the name, and its own preconditions pin the ID. For any other
actor a missing record throws, because the pipeline did not authorize that command instance: a handler must pass on
the instance it received, not a copy.

A command can also name another resource that it uses, such as the existing PostgreSQL cluster for a new instance's
metadata. It declares `ResourceTarget.KnownByName(type, name, access)` as an
[additional target](#multi-resource-operations). The check is the same as by ID: the permission of that type, in the
group of the resource that has the name. The handler reads the authorized ID from
`AuthorizedNames.TargetIdOf(command, target, actor)` and uses that ID, never the name, when it writes. For an automation
actor the value is null, and its authority does not cover this second resource: the handler takes the ID from the
actor's accepted plan.

##### Targets given by kind and name

A request can also choose the type of a resource, as a manifest does: `{ kind, name }`, a `ResourceReference`. The
primary target is then an `ITenantResourceByKindOperation`, and another resource is `ResourceTarget.ByKind(reference,
access | permission, field)`. The type states its kind once, in the `NamedResourceType` it registers.

- An unknown kind, or one whose locator does not find resources by name, is a 400 keyed by the request field. The
  pipeline checks every kind of a request before it looks for any resource, so this answer says nothing about what
  exists.
- A hidden and a missing resource get the same 404 of the feature that owns the kind, with the name in `resourceName`.
- The handler learns the type and the ID from authorization: `AuthorizedNames.ResourceOf(command, actor)` for the primary
  resource and `AuthorizedNames.TargetOf(command, target, actor)` for another one. A target with another kind, name,
  access or permission than the authorized one throws. For an automation actor both are null, and the handler takes
  the type and ID from the actor's accepted plan.

Which kinds an operation supports stays a rule of its feature.

##### Documents of two groups

A resource connection belongs to its source's and its destination's groups. It stores
`SourceResourceGroupId` and `DestinationResourceGroupId`, copied from the two registrations in the
creation transaction and never changed. Its lists, totals and by-ID reads filter with
`Builders<T>.Filter.InReadScope(scope, source, destination)`, which requires every named field to be in
the scope, so a connection is visible only when both groups are readable. Its locator implements
`IMultiGroupResourceLocator<T>` and is registered with `AddMultiGroupResourceLocator`: it returns the
groups primary first, or null when the connection is missing or either group is hidden, and the pipeline
then requires the operation's permission in every returned group. A locator that implements
`IMultiGroupResourceNameLocator<T>` finds the connection by name under the same rules. A resource type registers exactly one kind
of locator; registering both kinds for one type fails at startup. A delete therefore needs the delete
permission in both groups; with it in only one the answer is the 403, and with either group hidden the
feature's 404. Creation declares the source as its named primary target and the destination as a named
additional target, both with the write permission. Endpoint discovery declares the destination as its named
primary target and, when the request names a source, the source as an additional read target.

#### Realtime subscriptions and delivery

Realtime hints follow the same read scope as the HTTP reads they refresh. A topic for group-owned
resources is registered with `RealtimeTopic.GroupScoped`, naming its `ResourceGroup`-scoped read
permission and, when clients subscribe per resource, the resource type (or stable named type) whose
locator finds the group. Startup and `RealtimeTopicArchitectureTests` reject a group topic whose
permission is not group-scoped or whose type has no locator, and every production topic must be
classified there. Tenant topics remain for tenant-wide data. Members, domains and git are registered with
`RealtimeTopic.TenantScoped`, naming the Tenant-scoped permission of their views, so a member of selected
groups only is not covered. A read that such a member has, like a WebService's hostnames, polls instead.
Search and eligibility name no permission and serve any member. `tenant-access` is a User topic and stays
available after the final membership ends.

The hub builds the caller's evaluator from the live membership with the same catalog and
`IResourceGroupAccessResolver` as the HTTP pipeline. A subscription with a resource ID locates the
resource within `ReadScopeFor(permission)`; a hidden, missing or malformed ID is acknowledged
`covered:false` with no interest, so the client cannot tell them apart and falls back to polling.
A topic-wide subscription needs a non-empty `ReadScopeFor(permission)`. The client never supplies a
group. `operations`, `workspace-inventory` and `resource-connections` take resource IDs only as list
filters over several resource types, so they accept any ID like the HTTP list endpoints.

Each change carries the group read from its committed event; it is immutable, never client input.
Source-build hints carry the group the configuration or job stored, so a removed WebService's builds
reach the same readers as before. A resource of two groups names its other group in
`RealtimeChange.AdditionalResourceGroupIds`: a connection change carries the source's group as
`ResourceGroupId` and the destination's as its additional group. Delivery rechecks every recipient
against current access: a change requires `Has(permission, group)` for its group and every additional
group, and a change without a group reaches only recipients whose read scope is every group. The publisher
rejects additional groups on a change without a primary group or outside a group topic. When a per-resource subscription's resource leaves
the caller's scope, delivery or the next heartbeat removes only that subscription and sends
`SubscriptionRevoked(subscription)`; the tenant's `AccessRevoked` fence is reserved for losing the
membership. The console then drops that subscription's coverage and refetches its reads, whose 404
removes the resource. See [realtime hosting](realtime-hosting.md#resource-group-scope).

#### Multi-resource operations

An operation that changes or reads more than one group-owned resource keeps one primary target and
also declares the others; the pipeline checks every one before the handler runs, primary first, and
handlers do no authorization:

- `ITenantMultiResourceOperation.AdditionalTargets` lists targets from the request:
  `ResourceTarget.Of<TResource>(id, permission)` for a typed resource, `ResourceTarget.Named(type, id,
access | permission, field)` when the request names the type at runtime (a Secret binding's
  `consumerType`; an unregistered name is a 400 keyed by `field`), or `ResourceTarget.KnownNamed(type,
id, access | permission)` when the server chooses a named type: another feature's type from its
  contracts, or a stored consumer type. `ResourceTarget.KnownByName(type, name, access)` is the same for a command that
  gives the resource's name; the type's locator must find resources by name, otherwise the request fails with a server
  error. `ResourceTarget.ByKind(reference, access | permission, field)` is for a request that gives the kind and name.
  An unregistered known type is a server error, never a 400 that
  blames a request field. A named type resolves through the registry of named locators, keyed by the stable
  resource type (`pole/web-service`, `pole/function-app`, `pole/postgresql`, `pole/redis`, `pole/seaweedfs`,
  `pole/backup-destination`, `pole/secret`, `pole/resource-connection`, `pole/telemetry-destination`); `ResourceAccess.Read`/`Write` maps
  to the read/write permission the type registers. Every resource type a feature declares registers a name, because a
  request can name any of them by its type or kind, such as the end of a connection or the consumer of a Secret.
- `ITenantStoredTargetsOperation` marks targets that only stored data identifies, such as the consumer
  of the binding a detach names. Its `IStoredResourceTargets<TOperation>` resolver, registered with
  `AddStoredResourceTargets<TOperation, TResolver>()`, runs after the primary target passed and may load
  that resource by tenant and ID; an empty result means no other resource is involved. A detach whose stored
  consumer no longer exists (consumer cleanup is asynchronous) has no extra target: bindings stay within the
  Secret's group and groups never change, so the Secret's own write permission covers it.

A hidden or missing additional target answers with that resource's own 404 problem; a missing permission
is the standard 403 naming the permission; an unregistered type named in the request is a 400 validation
problem keyed by the request field, never a 500. A type read from stored data without a named locator is a
server error (fail closed); the architecture tests require a named locator for every declared resource type. A named type registers with
`AddResourceGroupLocator<TResource, TLocator>(notFound, new NamedResourceType(type, read, write))`, and
startup rejects a named type whose permissions are not `ResourceGroup`-scoped. Secret bind and detach
(consumer write), the managed-binding permission on a provider-managed Secret, backup-destination
creation (write on its credential Secret), telemetry-destination creation and update (write on every
referenced Secret), a telemetry binding or group default that names a destination (use on the destination,
which may be in another group) and SeaweedFS creation on existing metadata PostgreSQL (write on
the cluster, which may be in another group of the tenant) use these declarations. So does a WebService update
or rollback that starts to use a connection: it needs read access to that connection, in both of its
groups. References the service already stores are not checked again, so a caller who cannot read the
destination can still change the rest of the service.

Startup (the endpoint convention) and `OperationAccessArchitectureTests` reject a group-scoped
operation without exactly one target, a target on a tenant-scoped permission, and a targeted resource
type without a registered locator, additional targets without a primary target, and stored targets
without a registered resolver. The architecture tests also require a named locator for every resource type
a feature declares, a registered locator and a resource-group permission for every typed
`ResourceTarget.Of<TResource>` target in production code, and production registration of every
stored-target resolver. Every feature declares its targets: there is no pending list and no fallback to
the tenant-level check. A group-scoped operation without a target fails closed at runtime with 500
`authorization.operation-undeclared`. A backup policy is authorized in its source resource's group with
its destination as an additional target, archives and operations by their stored group, a resource's Activity timeline by the group each record stored with the
resource, a build configuration and its jobs by the WebService group they stored, and a connection in
both of its stored groups (see the feature READMEs). A credential operation such as the WebService
image-tag update is not authorized by the pipeline; its signed-in path calls the same
`ResourceGroupAuthorizer`.

`MembershipResourceGroupAccessResolver` answers every group check from the roles of the live membership.
Tests may substitute `IResourceGroupAccessResolver` to limit a caller to selected groups without storing
a membership; an operation that re-checks the stored membership needs a stored one.

#### What an error may say about another resource

A refused request must not describe a resource the caller cannot read:

- A 404 names only a resource whose ID the caller sent or already reads in its own resource. A WebService and
  its releases show the IDs of the connections they reference to every reader of the service, also when the
  connection itself is hidden, so the 404 of an update or rollback names the connection.
- A conflict or validation problem names the caller's own resource and input. It names or counts something
  else that caused it only when the operation's permission already covers that, such as the bindings of a
  domain zone being deleted. A connection conflict reports only its code and text, and a
  quota rejection reports `limit` and `requested` but not the tenant's current usage, which combines
  every group. The outcome records keep these values for logs and internal callers.
- A missing and a hidden resource give the same problem.

#### How each read is scoped

| Read                                                                                                                                                                                             | Scope                                                                              |
| ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ | ---------------------------------------------------------------------------------- |
| WebServices, Functions, PostgreSQL, Redis, SeaweedFS, Secrets, backups, telemetry destinations, bindings and group defaults, source builds, resource groups, resource deployments and operations | The resource's group; lists and totals through the read scope                      |
| Resource connections                                                                                                                                                                             | Both stored groups                                                                 |
| Search results                                                                                                                                                                                   | The group of each result, by its type's own read permission; any member may search |
| A resource's Activity timeline                                                                                                                                                                   | The group stored with the record; a subject in a hidden group is redacted          |
| Realtime topics of group-owned resources                                                                                                                                                         | The group carried by each hint                                                     |
| Private Access sessions and own grants                                                                                                                                                           | The grant's subject, as any member, whatever their role in the resource's group    |
| Domain zones and bindings, GitOps, Git providers and repositories, quotas, Private Access grant management, tenant Activity, members                                                             | The whole tenant; a Tenant permission, so a group role never opens them            |
| Compute, storage and deployment-target catalogs offered to a tenant                                                                                                                              | Any member                                                                         |
| Platform administration                                                                                                                                                                          | Platform administrators only, without access to tenant data                        |

#### Tenant-scoped operations and group-only members

`TenantContext.Role` is nullable: null is a member who holds roles only in resource groups. Without a
tenant-wide role, `ITenantPermissionEvaluator.Has` grants no Tenant-scoped permission, so a group-only
member reaches any-member operations, and operations that declare a resource-group target in their groups.
Tests store such a membership, or seat the caller with `TestResourceGroupAccess.GrantGroupOnly`.

Every other tenant operation requires a Tenant-scoped permission, so a group role never grants it. The
reviewed table `TenantScopedOperationClassification` lists each one as a tenant object (domain zones,
GitOps sources, Git provider connections and repositories) or a
tenant-wide view that combines every group (the tenant audit history, zone bindings, GitOps runs,
resources and lifecycle previews, adoption candidates, quota usage, Private Access grant management and
resource group deletion). `OperationAccessArchitectureTests` fails on
an unlisted or stale entry, and `TenantWideViewsGroupOnlyTests` proves over HTTP that a group-only
member is refused the tenant-wide views.

Hostname ownership is intentionally unique across tenants. Tenant filters protect zone and binding
access, while a global canonical-hostname index prevents two tenants or deployment targets from
claiming the same DNS name.

Generated domain-zone labels include the full canonical tenant ObjectId after a shortened name
slug. The first eight ObjectId characters are a timestamp and cannot distinguish tenants created
together. Changing the tenant name or public base domain of an existing generated zone remains a
generated-zone mismatch.

## Kubernetes Isolation

Every resource group owns one default `IsolationScope`, created atomically with the group.
Additional scopes provide separate isolation boundaries without changing tenant ownership.
A `RuntimeCell` represents one scope placed in one Kubernetes deployment target and is the
authoritative owner of that target's namespace.

Runtime-cell namespace names are generated from the configured prefix, tenant id, and full
isolation-scope id:

```text
<prefix>-t-<tenant8>-is-<scope24>
```

The normalized prefix is at most 24 characters, and the complete name is a DNS label of at
most 63 characters. The same scope therefore receives the same namespace name in different
clusters. Namespace identity is still cluster-local because each runtime cell records its
deployment target.

Runtime-cell namespaces are labeled with:

- `vpole.cloud/tenant-id`
- `vpole.cloud/resource-group-id`
- `vpole.cloud/isolation-scope-id`
- `vpole.cloud/runtime-cell-id`
- `vpole.cloud/deployment-target-id`

All scope and runtime-cell queries combine tenant, resource-group, and object identity.
Events carry `EventCore.TenantId`; consumers never depend on ambient HTTP tenant context.

WebService, Redis, PostgreSQL, and Functions persist their workload placement in
`ResourceDeployment`. New placement code must use the ResourceDeployment placement capabilities;
see [workload placement](workload-placement.md).

## API Surface

Tenant and user control-plane endpoints:

- `GET /api/v1/tenants`: returns tenants where the current user is a member, including role and default-tenant flag.
- `GET /api/v1/tenants/{tenantId}/access`: returns the current user's effective permissions in that
  tenant. See [effective permissions](#effective-permissions).
- `POST /api/v1/tenants`: creates a tenant owned by the current user; requires platform admin policy.
- `GET /api/v1/tenants/{tenantId}/members`: lists members for a tenant.
- `POST /api/v1/tenants/{tenantId}/invitations`: invites a member by email.
- `POST /api/v1/tenant-invitations/accept`: accepts a verified recipient’s invitation without an active tenant.
- `PUT /api/v1/tenants/{tenantId}/members/{memberId}`: replaces a member's roles.
- `DELETE /api/v1/tenants/{tenantId}/members/{memberId}`: removes a member.
- `POST /api/v1/platform/tenants/{tenantId}/owner-recovery`: restores an Owner; requires platform admin
  policy. See [Owner recovery](#owner-recovery).
- `POST /api/v1/users`: creates a Keycloak user, Pole user, and personal default tenant, and emails the
  user a link to set a password and verify the address. Requires platform admin policy.
- `POST /api/v1/users/{userId}/setup-email`: sends that email again; requires platform admin policy. See
  [Account setup email](#account-setup-email).

Tenant member endpoints are protected by mediator authorization:

- Listing members requires tenant membership with `Viewer` or higher.
- Inviting, updating, and deleting members requires `Admin` or higher; invitations always require live tenant authority.
- Granting `Owner`, changing an existing `Owner`, or removing an existing `Owner` requires `Owner`.
- A platform administrator follows the same rules: without a membership every member and invitation
  request returns 403, and with one they have exactly that role's authority. No request removes or
  demotes the last Owner. Invitation issuance, resend and acceptance recheck live tenant Owner/Admin
  authority for the current grant.

### Account setup email

User creation stores an account setup request in the same transaction as the user. An outbox consumer then
asks Keycloak to send the email, so a mail failure is retried and never undoes the user. The link is valid
for seven days and leads to the console root, taken from `Invitations:FrontendUrl`.

The email asks only for what the account misses: a password, a verified address or both. An account that has a
password is never asked to set another one, and one that also has a verified address receives nothing. When
the link has expired, or every delivery retry failed, a platform administrator requests the email again. The
API answers `202` once the request is stored; delivery errors, including a missing `Invitations:FrontendUrl`,
appear in the server log and the message bus error queue.

Delivery is at least once, so a user can occasionally receive more than one copy. Each link works once, but a
new email does not cancel earlier links: until it expires, an unused link that asks for a password can still
change the password, even if the user has set one through another link.

### Assigning roles

A member update, a new invitation and an invitation update take the complete assignment: `role`, the
tenant-wide role or null, and `resourceGroupRoles`, a list of `{ resourceGroupId, role }`. Both fields
are required, so a request never clears a role by leaving it out. An assignment has at least one role, at
most one role in each group, at most 100 groups and no `Owner` in a group; anything else returns 400.

- Assigning any role, in a group too, needs the tenant-wide `pole/tenants.members.manage` permission, and
  an Owner role also `pole/tenants.owners.manage`. An Admin of single groups assigns nothing. The
  transaction that writes the roles checks the caller's live membership again.
- A role is granted only in an active group of the tenant. An unknown, foreign or deleting group returns
  400 `tenants.resource-groups.unavailable` with the refused IDs and without the reason. The write fences
  each group (`AdmitResourceGroups`), so it commits before the deletion begins or is refused.
- A member has a `revision` that changes with every role change. An update names it as `expectedRevision`;
  a stale one returns 409 `tenants.member.revision-conflict`, so one administrator never overwrites
  another's change unseen. A member update may keep a role in a deleting group, which ends with the group.
- An invitation is accepted as a whole: while one of its groups is being deleted, its preview, setup and
  acceptance return 410 and a resend returns 400. Once the group is deleted the same link grants the rest.
  An email that was due in between is not sent: the delivery shows as failed and an administrator resends
  the invitation after the deletion.

In the console, Members shows each member's and invitation's access with the group names, and an
administrator changes it with "Edit access": a tenant-wide role or none, and a role in each chosen group.
The invitation form takes the same access. When a change ends a member's last role in a group, the
console lists that member's active Private Access grants to resources of those groups and offers to
revoke each; it reads them from `GET /api/v1/private-access/grants/manage?subjectUserId=` when the
administrator has `pole/private-access.grants.manage`. The grants stay otherwise: a Private Access grant
does not depend on a group role and ends on expiry, revocation or the end of the membership. The
group deletion dialog states that the group's roles end, that a member left without a role leaves the
tenant and keeps their account, and that a pending invitation left without a role is revoked.

### Owner recovery

A tenant whose Owners are all unreachable is recovered by a platform administrator with
`POST /api/v1/platform/tenants/{tenantId}/owner-recovery` and the body `{ "email", "reason" }`. The
reason is mandatory: one line of at most 500 characters after trimming. The operation never removes
or demotes anyone and gives the administrator no membership. Recovery is for someone else: an email
equal to the caller's own email claim or to the stored email of the caller's membership in the
tenant, compared normalized, returns 422 `tenants.owner-recovery.self-target` and writes nothing. An
administrator who needs access is invited by an Owner like anyone else.

- A current member with the (normalized) email is promoted to Owner, even when an invitation for
  the email is also pending; that invitation is left unchanged. Roles in single groups are kept. A
  member who already is an Owner is left unchanged; only the platform log records the request, with its
  reason and no role change.
- Anyone else receives an Owner invitation in the email's invitation slot. The invitation records
  the administrator as its issuer and carries the authority of the recovery operation instead of a
  member's live role. Only its acceptance grants membership; tenant Owners can revoke it like any
  other invitation. A recipient who already is a member, for example under an older email address,
  becomes an Owner on acceptance, with a membership change hint and the role change in the
  acceptance audit record. A member's invitation accepted by an existing member only marks the
  invitation accepted: the member keeps exactly their roles, tenant-wide and in groups, and no role
  change is recorded. An administrator changes an existing member in the member list.
- An invitation still pending and unexpired for the email is replaced, whoever issued it: the slot is
  rotated like a resend, with a new secret, so its earlier link stops working, the Owner role, the
  administrator as issuer, a new seven-day expiry and the next revision. The response then has
  `replacedInvitation: true`. An expired, revoked or accepted invitation leaves the slot free, as
  for a member's invitation, so a new invitation is issued in it and nothing counts as replaced.

The change, its delivery request and change hints, and two `pole/tenant.owner-recovered` audit
records, one in the platform log and one in the tenant log with `Administrators` visibility, commit
in one transaction. Both name the tenant and the promoted member or the invitation and store the
previous role (none for a new invitation) and the reason; a replacement adds the group roles that the
earlier invitation offered and an `invitation` change from `Pending` to `Replaced`. Invitation secrets never appear in audit or outbox payloads. An
unknown tenant returns 404 and invalid input 400; neither changes or records anything. A pending
invitation that changes concurrently returns 409 `tenants.invitation.revision-conflict`. The
console offers the operation in the Owner recovery view to platform administrators.

### Effective permissions

`GET /api/v1/tenants/{tenantId}/access` is a self-service operation (`ISelfServiceOperation`): the
caller reads only their own live membership, so the route names the tenant and no
`X-Pole-Tenant-ID` header is needed. The response is computed by the evaluator the pipeline uses:

```json
{
    "tenantId": "…",
    "role": "Member",
    "tenant": ["pole/domains.read", "…"],
    "resourceGroups": { "all": ["pole/redis.write", "…"], "groups": {} }
}
```

`role` is the tenant-wide role, or null for a member of selected groups only. `tenant` lists the
permissions checked without a group (Tenant and AnyMember), `resourceGroups.all` the ResourceGroup-scoped
permissions granted in every group, and `groups` maps a group ID to the permissions that a role in that
group adds to `all`. Every array is sorted. A caller without a membership,
platform administrators included, receives 403 `tenant.authorization.membership-required`; an
unknown tenant answers the same way, so the response does not reveal whether a tenant exists.

Frontend tenant behavior:

- The SPA loads `GET /api/v1/tenants` after login.
- The active tenant belongs to the browser tab: `sessionStorage` keeps its ID for each user, and
  `localStorage` (`pole.activeTenantId`) only the default of a new tab. Neither grants access; the console
  checks both against the user's tenants.
- Console addresses never name a tenant. The return from a GitHub App setup is the only one that does, and the
  console removes it at once. See [pages and addresses](../src/api/frontend/README.md#pages-and-addresses).
- It sends `X-Pole-Tenant-ID` on resource API calls.
- The tenant menu shows the active tenant and role, or "Selected groups" without a tenant-wide role.
- It authorizes actions only from the access read, through `tenant.can(permission, { resourceGroupId })`.
  The console never infers permissions from a role name; roles appear only for display, role
  editing and the last-Owner rule. `can` grants nothing before a first accepted read, after a
  401/403 refusal or a revocation, or for another user, tenant or discovered role. A refresh that
  fails in transport keeps the accepted access. The API still decides every request.
- An entry point whose form chooses the group, such as "New service", is offered when at least one group
  grants the permission: `tenant.can(permission, inAnyGroup)`. The form lists only the groups that grant
  it. Creating a resource group belongs to no group, so it is checked without a context and needs the
  permission in every group.
- A view of the whole tenant (Domains, GitOps, Integrations, Members) is wrapped in `TenantAccessGate` and hidden
  from navigation when the access read says the permission is missing. While access is still unknown
  (`tenant.accessUnknown`) nothing is denied and the view loads.

Membership mutations and their `Tenants.Events` outbox hints commit atomically, including personal
tenant creation. The own-subject `tenant-access` realtime subscription remains available after
membership removal, allowing `GET /api/v1/tenants` and the access read to discover additions, removals and role changes.
The frontend accepts permissions only from a current authoritative read; a response begun before
an access change cannot restore old membership. Removal clears that tenant's cached data, and
restoring a blocked tenant requires a fresh membership read. Discovery also refreshes every
60 seconds on visible screens when realtime is unavailable. Hints contain no roles or membership lists.

## Adding Tenant-Scoped Features

For a new tenant-owned feature:

1. Add `TenantId` and implement `ITenantOwned` on the tenant-owned persisted root document.
2. Add `TenantId` to create/update/delete events through `EventCore.Create(tenantId)`.
3. Map resource endpoints under the API group with `RequireTenantContext()` and add a non-nullable
   `[FromTenantHeader]` member to request models. Route-scoped administration/member endpoints
   explicitly use `WithoutTenantContext()` and retain their operation-specific authorization.
4. Declare the feature's permissions, implement `ITenantOperation` with `[RequiresTenantPermission]`
   on tenant request models and classify every other request. Add role-matrix tests for sensitive
   actions in `tests/Pole.Tests.Integration/Authorization/`.
5. Validate all cross-resource references with both id and tenant id.
6. Filter reads, updates, deletes, and consumer lookups by tenant id. For a group-owned document,
   implement `IResourceGroupOwned`, register its locator with the permission set, declare a target on
   every group-scoped operation, filter user-facing lists with `ForReadScope`, and extend
   `ResourceGroupReadScopeContractTestBase` in `tests/Pole.Tests.Integration/Authorization/` for its
   API. Register its realtime topic with `RealtimeTopic.GroupScoped` and publish changes with the
   resource's immutable group from the event.
7. Include `TenantId` in search projections, outbox messages, and any denormalized read model.
8. Add tests for same-id or same-name resources in two tenants, cross-tenant reference rejection, and missing or invalid tenant headers.

Tenant membership additions require [explicit invitation acceptance](../src/features/Tenants/README.md).
Invited users receive their first accepted tenant as their default without a personal tenant.
