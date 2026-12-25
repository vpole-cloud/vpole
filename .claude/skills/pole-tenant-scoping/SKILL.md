---
name: pole-tenant-scoping
description: Preserve Pole tenant isolation across APIs, persistence, contracts, events, projections, consumers, and frontend tenant selection.
---

# Pole Tenant Scoping

Use this skill to prevent cross-tenant data leaks and inconsistent tenant authorization in Pole.

Read `docs/multitenancy.md`, the owning feature README, and the nearest tenant-scoped endpoint and persistence operation. Determine tenant ownership from the current feature contract instead of maintaining a global resource-name list in this skill.

## Core Rules

- Preserve `TenantId` on tenant-owned domain documents, contract snapshots, search projections, events, and outbox records.
- Inherit required tenant context from the API root via `RequireTenantContext()`; bind the selection with `[FromTenantHeader]` in C# or `[<Pole.ASP.Helpers.FromTenantHeader>]` in F#. Middleware resolves/canonicalizes it before binding; Mediator rejects missing context and mismatches, including for platform admins.
- Use one `TenantId` per operation, from either header or route as defined in `docs/multitenancy.md`. Platform administration and member management explicitly use `WithoutTenantContext()` and authorize the route tenant without consuming the header. Do not add route-prefix or token-path checks to middleware.
- Give every Mediator request exactly one access classification from `TenantOperations.cs`. A tenant request implements `ITenantOperation` and declares `[RequiresTenantPermission(<Feature>Permissions.X)]`; the feature owns `<Feature>Permissions` (namespace `pole/<feature>`, scope, default role) and registers it with `AddTenantPermissions`. Use `ITenantPermissionEvaluator.Has` only for data-dependent checks. Startup and the Mediator reject missing declarations.
- Combine resource identity filters with tenant filters. Prefer `Builders<T>.Filter.ForTenant(request.TenantId)` plus the resource-specific predicate.
- Group-owned root documents implement `IResourceGroupOwned`, and the feature registers an `IResourceGroupLocator<T>` with `AddResourceGroupLocator` next to its permission set. Every operation with a `ResourceGroup`-scoped permission declares one target: `ITenantResourceByIdOperation<T>` when the request `Id` is the resource (or the parent in a nested route), otherwise `ITenantResourceOperation<T>` with an explicit `ResourceId` (existing resource or nested route; the Mediator returns the feature's 404 outside the read scope and 403 without the permission in its group), `ITenantNamedResourceOperation` (an existing resource whose type the request names at runtime, such as a backup source), `ITenantResourceGroupTarget` (creation in a group), `ITenantResourceByNameOperation<T>` or `ITenantResourceGroupByNameTarget` (a command shared with GitOps that names its resource or group; its handler compares the loaded ID with `AuthorizedNames.IdOf(command, actor)` before it writes), `ITenantResourceByKindOperation` (a resource the request gives by manifest kind and name), `ITenantAllResourceGroupsOperation` (an object outside every group, such as a new resource group; needs the permission in all groups) or `ITenantReadScopedOperation` (list). An operation that touches other group-owned resources also declares them: `ITenantMultiResourceOperation.AdditionalTargets` (`ResourceTarget.Of<T>`, `ResourceTarget.Named` for a type the request names at runtime, `ResourceTarget.ByKind` for a resource given by kind and name, or `ResourceTarget.KnownNamed` for another feature's named type the server chooses, resolved through named locators registered with a `NamedResourceType`; every resource type that a request can name, such as a Secret binding consumer or a backup source, registers one) or `ITenantStoredTargetsOperation` with an `IStoredResourceTargets<T>` resolver registered by `AddStoredResourceTargets` when only stored data identifies them. Error payloads never carry the ID, name or count of a resource the caller cannot already see. Handlers never repeat these checks and load by tenant and ID. User-facing lists and totals filter with `Builders<T>.Filter.ForReadScope(permissions.ReadScopeFor(request))`, which keeps only the groups whose role grants the list's declared permission (narrow a requested group with `Narrow`, never replace the scope); other group fields use `InReadScope` (several fields when a document belongs to several groups, such as a connection; its locator is an `IMultiGroupResourceLocator<T>` registered with `AddMultiGroupResourceLocator`, and the pipeline requires the permission in every group). Worker and consumer queries stay tenant-scoped. A new operation whose permission is Tenant-scoped needs an entry in `TenantScopedOperationClassification` (tenant object or tenant-wide view; a group role opens neither), and one whose permission is `AnyMember` needs an entry in its `AnyMember` list: use that scope only for platform catalogs and for answers limited to the caller's own subject or read scope. There is no pending list or tenant-level fallback: an undeclared group-scoped operation fails closed (500). See `docs/multitenancy.md#resource-group-read-scope`, the WebServices reference slice and Secret bind/detach for multi-resource targets.
- Resolve cross-feature references through provider-owned tenant-aware Contracts; never read another feature's collection directly.
- Preserve tenant context in events with `EventCore.Create(tenantId)`. Consumers should read `context.Message.EventCore.TenantId` instead of trusting a stale ambient request.
- A membership holds a tenant-wide role or none plus roles in single groups; in a group the higher of the two applies. Decide access only through the permission evaluator (`TenantPermissions`, `ITenantPermissionEvaluator.Has`) and the frontend's `tenant.can`, never from a role name, and keep a new tenant-wide view behind a Tenant-scoped permission so a group role does not open it.
- Platform administration grants no tenant access: an administrator joins a tenant like any user. Never add a platform-admin bypass to a tenant permission check, and never run an unscoped tenant-data query. Keep tenant filters explicit unless the endpoint intentionally exposes a platform-wide view.

## API And Frontend

- The SPA sends `X-Pole-Tenant-ID` from the active tenant of the browser tab (`shell/tabTenant.ts`). Never put a tenant ID into a console address.
- Tenant listing and auth-provider calls should not require a tenant header unless the backend endpoint requires it.
- When adding a frontend API call for a tenant-owned resource, thread `tenantId` through `api.ts`, the hook, and the page component.

## Tests

Cover the cheapest boundary that proves the tenant rule:

- Same-id or same-name resources in different tenants do not collide unless the invariant is intentionally global.
- Cross-tenant resource group references are rejected.
- Missing or invalid tenant headers fail for create operations.
- Sensitive actions have role-matrix tests in `tests/Pole.Tests.Integration/Authorization/`.
- Group-owned APIs extend `ResourceGroupReadScopeContractTestBase` (mixed visible/hidden groups, pages and totals, empty selection, nested routes, 404/403, unchanged state, access changes).
- Reads, updates, deletes, and consumers do not touch another tenant's documents.
- Search and outbox projections carry the correct `TenantId`.

Use the `pole-test-runner` skill to select the smallest API, persistence, consumer, or frontend checks that prove the tenant boundary.
