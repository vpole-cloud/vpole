# Pole web UI

The Vite/React UI talks to Pole's authenticated API. Its static module boundary is
in `src/shell/contracts.ts`. `src/modules/index.ts` explicitly composes trusted bundled modules;
the generic shell does not import resource providers.

## Run the console on fake data

```bash
npm ci
npm run dev:sandbox
```

The sandbox serves the whole console with hot reload and needs only Node: no containers, network,
Keycloak or API. Use it for layout, forms and UI states. It does not prove server behavior; for that
run the [Aspire graph](../../../docs/aspire-local-development.md).

The **Sandbox** panel in the corner selects what the console meets:

| Option       | Values                                                                                                                                                                        |
| ------------ | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Content      | typical, empty, many (lists with several pages)                                                                                                                               |
| User         | owner of Alpha who also views the empty Beta, viewer of Alpha, a user without a tenant, platform administrator, owner of Alpha who is also a platform administrator           |
| Deployments  | healthy, creating, starting, not ready, progressing, retrying, retrying for long, failed                                                                                      |
| Requirements | what create forms can choose from: complete, no storage profile, no cluster that takes new applications, network isolation not confirmed; empty content has no resource group |
| API          | normal, slow (two seconds per answer), failing (only the sign-in reads still work)                                                                                            |

`/sandbox/components` shows the shared components in their states, side by side in both themes.

- A write gets a realistic answer, but later reads do not change: a created resource opens as an
  existing example.
- The answers come from the UI-test fakes and fixtures in `ui-tests/support` and are checked against
  `ui-tests/openapi.json`. Restart the sandbox after regenerating that file.
- A request without an answer gets a 501 and is reported in the panel and the terminal, as is an
  exchange the server's contract does not allow. Add the answer to `sandbox/reads.ts` or
  `sandbox/writes.ts`, and new example resources to `sandbox/resources.ts`.
- `ui-tests/sandbox.spec.ts` opens every registered view, every section of one resource per
  registered type and every create form, so a new view or type needs its sandbox answers in the same
  change.
- `src/` must not import `sandbox/`: ESLint rejects it, and `npm run build` fails when any sandbox
  module enters the production build.

## Module ownership

Owner views load lazily behind the shell's scoped Suspense/error boundary. Navigation and resource
registrations remain static; a module download resolves against the current tenant and a failed
download leaves other views usable. Reload reconnects a failed download.

Platform Storage requires platform administration for both reads and writes. A named deployment
target selects storage-class/PV/PVC inventory. Profile edits preserve other target mappings and
send the saved profile revision; changing target, profile or view protects unsaved drafts.

SeaweedFS contributes its list, creation and resource pages (`pole/seaweedfs`) with the sections Overview, Buckets,
Credentials, Configuration and Activity. Only the tags can change after creation. Each bucket has a page at
`/seaweedfs/<id>/buckets/<bucket>`, and the form for a new one is at `buckets/new`. The API has no read of a single
bucket, so that page takes it from the list of the instance. The operator reports how many pods run, but not which
ones: the overview shows the counts and says nothing about restarts. A deleted instance or bucket keeps its page. It
says "Deleted" with a deadline and offers the restore until then, and "Deleting" after it, when the server still uses
one word for both. The credentials of the instance and of a bucket are read on request and disappear when the reader leaves the page.

Telemetry contributes the list, creation and pages of destinations (`pole/telemetry-destination`), and the blocks and forms
with which services and groups choose one. `ServiceTelemetry` stands on Overview of a service and `GroupTelemetry` on
Configuration of a group; both lead to the section `telemetry` of the same page, which has no tab. The host mounts the form
in every section: it shows nothing until it is asked for, keeps a draft while the reader looks at another section, and
the host marks the tab that leads back to it. `texts.ts` has every word for a delivery state and its reason. That state never
changes the status of a service. Secret values are typed only in `NewSecretDialog.tsx`, which clears them after five
minutes away.

Domains contributes its list, reservation and zone pages with the sections Overview and Activity.
Nothing of a zone can change after the reservation. Its page lists the addresses that use it, each with its web
service, group and the persisted status of the service. The list shows `addressCount`, which the server counts for the
same addresses, whether or not the reader may open their services. The card
Domains in the configuration of a web service adds and removes its addresses (`WebServiceDomains.tsx`). Each one is saved on
its own and not with the settings around it. An address comes with a release, so `serviceAddresses.ts`
compares it with the last successful release: "Set up" means that the cluster has the address, and
vPole does not check DNS or the certificate. To replace an address, add the new one and then remove the
old one. The service has to be public, and the address that vPole makes cannot be removed.

WebService Dependencies separates network declarations, optional Secret authorization and explicit
environment references into independent steps. Saved connections and bindings survive reload;
a failed network location remains visible beside an applied one. Provider endpoint metadata
supplies choices without a database-specific switch. Connection fields resolve in the
cluster; Secret keys use server-owned native references. Configuration requires confirmation and
the draft's expected revision. Conflicts preserve the draft and require review before adopting
a newer revision. Disconnect and detach confirmations identify their effects on shared resources.
See [WebService dependencies](../../features/WebServices/README.md#application-dependencies).

Redis contributes its own list, creation and resource pages (`pole/redis`) with the sections Overview, Configuration,
Operations and Activity. The creation page asks for a name, a group, the storage and the compute profile; "More
settings" holds the choices with a default. Configuration works like the one of web services: `useSettingsDraft`
keeps only what the reader changed, and the page asks only about a setting that both sides changed. A save without
another profile keeps the compute values that the service has. Another profile restarts Redis, so the page says what
happens to the data. That text depends on what Redis does by default, because vPole sets no persistence options.
Deletion is confirmed, deleting resources are read-only, and failed reconciliation can be retried.
The Redis dialog lists the connections that go with the service, and only counts those in groups the
user cannot see. It sends back the confirmation of that list; after a 409 it shows the new list.
Native StatefulSet storage size is fixed after creation; Redis updates only compute and tags.
`Deployed` describes reconciliation; application connectivity is verified separately. Resource
catalog links on Overview are rendered from module registrations, including PostgreSQL and Redis.

Modules contribute view registrations, stable resource type identities and contextual commands.
`createAppRegistry` rejects duplicate module/view/resource/command IDs, missing view
references, and duplicate or reserved view paths. Providers own React views, hooks, DTOs and resource behavior. Registration metadata
stays in `.ts` files and components in `.tsx` files so React Fast Refresh works.

The shell exposes explicit auth, active tenant, API connection, navigation, theme and notification
services through `useAppServices`. Feature modules own API functions and DTOs; `src/api.ts` and `src/types.ts` are thin compatibility exports. Only `src/api/transport.ts` calls fetch; tenant
requests use bearer authentication and `X-Pole-Tenant-ID`. View access and disabled actions guide
the user; the server remains authoritative for authorization.

Views remount on user/tenant changes. Cleanup aborts their scoped reads and prevents previous-view
state from entering the new page. A write that was already sent can still finish on the server
after its view closes. `useScopedMutation` aborts the signal of its command, and the view gets no answer;
the command passes that signal on or checks it before each later step, so that no further write is sent.
Completion notifications from a previous tenant are ignored. Neither tokens nor form/secret
values are persisted by the shell. Theme preference is stored in `pole.console.theme`; the next section
explains where the tenant is kept.

The sidebar holds the tenant menu, with the membership role and the default tenant, above the grouped
navigation. The header holds search and the user menu with the theme and sign-out. Below 1001 px the
sidebar moves into a drawer that the **Menu** button opens, and the header names the tenant. A view names
its group and icon in `navigation`; `navigationGroups` in `shell/contracts.ts` fixes the order of the
groups. Icons are components in `ui/icons.tsx`. A view that belongs to another one, such as the storages of
Backups, names it with `navigation: { within: 'backups' }`: it has no entry of its own, the outer view links
to it, and the menu marks the entry of the outer view.

The administration area is for the whole installation and has its own menu, in the order of
`administrationGroups`. A view with `access: 'platform'` belongs to it; the registry then requires an address
under `/admin/` and a group of the area. A platform administrator opens the area at the bottom of the tenant's
menu and returns to the same page of the tenant; without a tenant, the console starts there. The shell checks
the role once for all views of the area: without it the page is not mounted and requests nothing, so a view
adds no check of its own. The server checks the role again. Requests of the area name no tenant.
The page to return to names a resource, so `sessionStorage` holds it only while the area is open for the same
user and tenant.

Actions are authorized only by the effective permissions of `GET /api/v1/tenants/{tenantId}/access`,
read by `hooks/useTenantAccess.ts` and exposed to modules as `tenant.can(permission, { resourceGroupId })`.
Each module declares the backend IDs it checks in its own `permissions.ts` with `tenantPermission` or
`groupPermission` and a literal ID; `ConsolePermissionCatalogTests` requires each ID to exist in the
backend catalog with that scope, and `src/test/permissionCatalog.ts` to equal the catalog. Never
derive authorization from a role name: roles are shown, edited and used for the last-Owner rule only.
`can` returns false before a first accepted read, after a 401/403 refusal or a revocation, and for
another user, tenant or discovered role; a refresh that fails in transport keeps the accepted access,
so actions and permission-keyed drafts survive a failed poll. Detail views pass their resource group.
Command `available:` predicates use the same check. The access query lives with tenant discovery,
so `tenant-access` hints refresh it; a read overtaken by an access change is repeated, never
accepted, and a revocation drops the held read.

The Members view manages invitations and membership with the `pole/tenants.members.manage` and
`pole/tenants.owners.manage` permissions; a platform administrator has only the permissions of their own tenant membership. Platform administrators restore an Owner to a tenant from the Owner recovery view. A signed-in account with no memberships sees “You have no tenant yet” instead of the console, where they can check again and sign out; a platform administrator starts in the administration area instead.
See [tenant invitations](../../features/Tenants/README.md) for the explicit onboarding and acceptance flow.

Modules can register dirty forms with the shell's navigation service. Leaving a module, selecting
another tenant or logging out asks for confirmation; browser unload uses the native warning.
Browser Back/Forward uses a native confirmation when leaving a dirty view. Cancelling keeps the
current view and restores the history position, preserving Forward entries. Resource/section/page
navigation retains mounted drafts without asking for abandonment confirmation.

The navigation service exposes the query of the current page and `setSearch`. The tenant of the browser tab is resolved
only against the current user's tenant discovery results before a view can issue requests. Unavailable
tenants and unknown addresses have explicit states. Switching tenant opens the list of the current view
and remounts it. The default tenant of new tabs is stored only after the tenant is confirmed accessible.

## Pages and addresses

Every page has a path, and all of them have one shape:

| Address                             | Page                               |
| ----------------------------------- | ---------------------------------- |
| `/redis`                            | The list of a view                 |
| `/redis/new`                        | Creation                           |
| `/redis/<resource ID>`              | The resource, at its first section |
| `/redis/<resource ID>/operations`   | Another section of the resource    |
| `/gitops/<source ID>/runs/<run ID>` | One entry of a section             |

The query holds only the state of the page, such as `page`, `search` and other filters. `shell/routes.ts`
matches and builds the addresses and `shell/useConsoleNavigation.ts` owns the browser history; there is no
router library, because the console also has to ask about unsaved changes and fence a tenant change
at the same place.

**Register a page** in the module's `AppView`; `shell/contracts.ts` documents each field:

```ts
{
  id: 'example',
  label: 'Examples',
  path: '/examples',
  navigation: { group: 'Data', icon: ExampleIcon },
  access: 'tenant',
  component: ExampleListPage,
  pages: {
    new: NewExamplePage,
    resource: {
      component: ExamplePage, // receives `id`, `section` and `item`
      sections: [{ id: 'overview', label: 'Overview' }, { id: 'operations', label: 'Operations' }],
    },
  },
}
```

- A `path` may have several segments, and the longest registered one wins, so `/admin` can hold several views.
- `items: true` in a section gives each of its entries a page. The component receives the entry as `item`, and all
  entries belong to the same page of the resource, so a draft in another section stays. The shell does not know which
  entries exist: the section itself says that an entry was not found.
- A view without `pages`, such as Members, has only its own path.
- `reservedSegments` in `shell/routes.ts` lists the first segments that no view may use: `/api`,
  `/private-access` and `/.well-known` can belong to the server, `/assets`, `/healthz` and `/config.js`
  to the console image, and `/invitations`, `/signed-out`, `/sandbox` and `/unavailable-resource` to
  pages outside the views. Extend it when the ingress or the image takes another path.

**Build the pages** from `ui/ResourcePage.tsx`, as `modules/postgres` and `modules/secrets` do:

- `PageHeader` is the heading of every page, with its actions. A list keeps its page number and filters
  in the query through `readListQuery` and `navigation.setSearch`.
- `CreatePage` adds the way back to the list and the check of the creation permission. After an
  accepted creation, open the resource with `{ replace: true }`, so Back does not return to the form.
- `ResourcePage` shows the name of a resource, its status and the links to its sections. `status` is the one
  place for the deployment status, in every section: pass `ResourceStatus`. The state of the resource
  itself appears there only when it is not `Active`. `PlacementSummary` says why a deployment fails and
  offers "Retry now"; pass `onRetry` only when the user may retry and the server accepts it. The module
  leaves out the sections the user may not open, and keeps a section with a draft mounted while another
  one is shown.
- `ResourceNotFound` answers a 404 (`errorStatus` of `useScopedQuery`, which stays during the next background
  read). It says only that the active tenant
  does not have the resource, and offers to look in the user's other tenants.

**Name what is missing** in a creation form at its field. `useResourceChoices` gives each choice a state,
and `RequirementNote` from `ui/Requirement.tsx`, passed to `Field` as `note`, says what is missing, who can add it
and links the page only for a user who can open it. A failed load has its own message and is never shown as something
missing. Disable the submit button only for `blocked`; an open choice is left to the validation of the browser.

**Link to a page** with an ordinary `<a href>` and `navigation.href(viewId, id, section)`, or
`navigation.resourceHref` when only the resource type is known. The shell opens a plain click without a
reload and leaves Ctrl, ⌘ and middle clicks to the browser. An unknown address shows "Page not
found"; a resource type that no module registers shows that its provider is unavailable.

**Unsaved changes** belong to the page that registered them. Leaving the page asks first, also with
Back and Forward and when going from one resource to another. Sections of one resource are one page, so
its drafts stay.

**The tenant belongs to the browser tab** and is never part of an address. `shell/tabTenant.ts` keeps
it in `sessionStorage` per user, so two tabs can work in two tenants and a reload keeps each. `localStorage`
(`pole.activeTenantId`) holds the tenant of the tab used last. It is only the default of a new tab,
which makes a link opened with Ctrl+click appear in the tenant it was clicked in; if the user is not a member of that
tenant, the default tenant of the account is used. A tab whose own tenant was lost says so and asks for another one.
Because a link names no tenant, a page that the active tenant does not have shows "not found" and never whether
another tenant has it. The one exception is the GitHub App setup: the server returns to
`/integrations/connect?github=…&tenant=<id>`, possibly in another tab, and the console moves that ID into the tab's
storage at once. A tenant in any other address is ignored.

The console's server must answer every other path with `index.html`, as `container/nginx.conf`, the
development server and the UI test server do.

## Guide

The Guide at `/guide` holds the articles that explain vPole to its users. A module owns the article about its views:

- The text is `guide/<id>.md` in the module. The first heading is the title and the paragraph below it is the lead.
- `article.ts` beside it registers the text as a `GuideArticle`, and the module lists it in `articles`. The ID is the
  last part of the address, so do not change it. `words` holds what people may search for and neither the title nor
  the summary says.
- `article` of a `ListKind` links an empty list to its article.

`scripts/articles.ts` turns the Markdown into data at build time, and `ArticleText.tsx` renders it, so no HTML reaches
the page. The build refuses HTML, images, nested lists and any link that is not one of these:

- another article, as the relative path of its file, so that the link also works on GitHub:
  `../../tenants/guide/organization.md#roles`;
- a section of the same article, `#limits`;
- an https address.

`src/modules/guide/articles.test.ts` fails for a text without a registration, for a different title, and for a link to
a missing article or section.

Write what the console does today, in plain English, and check every statement in the code. A change that renames a
control or changes a rule also changes the article that names it. State a limit in one article and link to it from the
others.

## Introduction

The introduction explains the shell in a few steps. It starts only when a reader asks for it, on Overview or in the
Guide, and it needs a tenant. It changes nothing and sends no request.

- `shell/introductionSteps.ts` holds the steps and remembers "Not now" and the end per user, in `localStorage`.
- A step names its element with `shellPart`, an identifier on the element itself. Keep it when you change the look or
  the words of the element. A step without its element is left out, so a lost identifier shows only in
  `ui-tests/introduction.spec.ts`.
- `shell/Introduction.tsx` is the dialog. It reads the place of the element in every frame while it is open.
- A step of the menu has `inMenu`: on a narrow screen the shell then shows the menu under the dialog.

A new modal dialog opens, closes and returns the focus through `ui/useModalDialog.ts`.
It also closes together with a section that is only hidden: `onHidden` then ends the question, unless its request still runs.

## Query, draft and mutation lifetimes

Server metadata uses TanStack Query v5 through `src/data/useScopedQuery.ts`. Each authenticated
session owns an isolated QueryClient. Keys include API URL, session identity, tenant and every
resource/filter parameter. Credentials are acquired from `useApiScope.credential()` immediately
before HTTP, including each pagination request. Tokens do not belong in query or React keys.
Logout/account changes cancel and clear the session cache. Tenant changes fence callbacks and
subsequent writes against their captured origin; permission changes separately disable actions
and clear privileged data.

Defaults are explicit: retry false, staleTime zero, five-minute inactive retention, mount/reconnect
refetch enabled and window-focus refetch disabled. Visible polling keeps each existing interval
and coalesces with a running read. Ordinary `refresh()` preserves the last data on failure and
returns null when no current successful result exists. `refreshAfterWrite()` cancels a pre-write
read before requesting authoritative state. Render loaded content by data presence; use
`isInitialLoading` and `isRefreshing` to distinguish initial loading from background work.
See [TanStack defaults](https://tanstack.com/query/latest/docs/framework/react/guides/important-defaults).

Metadata commands use `hasHealthyCurrentQueryData` to distinguish a healthy current cached result
from an initial or failed read. Background fetching alone does not disable a valid command.
Each feature still checks permissions, scope, revision, phase and eligibility. Confirmations capture
the selected command's identity and revision; a changed selection or failed refresh requires review.
The predicate does not establish native observation freshness.

Imperative metadata reads use `fetchScopedQuery` to share the same cache envelope and pending
request as rendered queries. A temporary observer owns the read until completion or scope exit;
exiting its last active owner cancels it without interrupting other active consumers.

Feature hooks own queries and mutations, the address names the open page and section,
and form models own baseline/draft/revision. Background reads do not replace dirty fields.
The WebService configuration keeps only what the reader changed, merges it into the latest revision that it
read and sends that revision as the expected one. It asks only about a setting that both sides changed.
PostgreSQL updates send the draft's expected revision. Redis sends the revision that the page
shows as `If-Match`, for a deletion too; after a 412 it loads the current one and keeps the draft. PostgreSQL
sends only changed fields and requires explicit discard or review/reapply against a newer revision.
An accepted write whose refresh fails is not a failed write: retain the accepted state and retry
its read before permitting another save.

Writes use uncached `useScopedMutation` with an immutable submitted command and origin guards
before each continuation. Git creation uses `creationWorkflow.ts`; accepted service/config/job
IDs survive recoverable failures. An unknown initial create is inspect-only because the API has
no authoritative idempotency/correlation contract; it cannot safely repeat or adopt a matching
resource automatically. Recipe updates explicitly review an observed baseline and send
its revision; so do redeploy, rollback and retry of a deployment.

A form keeps its state when its request is late, refused or interrupted. Prove the cases that it can meet with UI
tests:

- New data arrives while the request runs. The form stays, because closing it aborts its command halfway.
- The last step is refused after earlier ones were accepted. The form says what exists and why the rest failed.
- The user opens another section and comes back while the request runs or after it failed. The page still shows
  that it runs or why it failed.
- The permission is lost while the form has changes. Its actions are off, and nothing asks about changes that can no
  longer be saved.
- The answer is unknown and the user presses the button again. The write takes effect once: a create that the server
  cannot recognize is not repeated, and an update carries its expected revision.
- The user takes an edit back, or saves something that the server treats as unchanged. The form shows no change, asks
  nothing, and stays usable although the revision does not move.

Query invalidation replaces global refresh counters. A provider owns its dependent namespaces
(inventory/detail, group resources, Overview/Search, operations/readiness/endpoints, and related
metadata). `useProviderInvalidation` cancels reads that began before accepted writes. Complete
eligibility keys are centralized in `src/data/queryKeys.ts`. Group choices load all server pages;
resource catalogs retain their page-number or cursor contract.

Passwords, Secret values, Git credentials, connection strings and log output never enter query
or mutation caches, URLs or browser storage. Write-only values and bounded log buffers stay in
local state and clear on their ownership/visibility/permission boundaries. Runtime NDJSON parsing
limits individual frames, unfinished tails and aggregate data independently of network chunks.

E2E uses `resource-row-<id>`, `deployment-<id>`, `operation-row-<id>`, `health-target-<id>`,
`build-row-<id>` and `release-row-<id>` containers. Scope repeated status IDs to their container or
visible panel. Buttons/fields/dialogs use role or label locators. Lint rejects incomplete union
switches, floating promises, concrete module imports in shared data adapters, and raw fetch outside
transport. Test fixtures use `strictFetch` and verify unexpected requests after rendering.

## Resource pages

PostgreSQL contributes its own list, creation and resource pages (`pole/postgresql`) and scoped
inventory, connection-string and password-rotation requests. CloudNativePG provides the workload.
The owner receives the administrative connection to the `postgres` database as `postgres` and
manages application databases and roles. Name, version, group and storage profile are fixed
after creation. Operator-managed storage can grow; updates preserve the resolved compute profile
unless the user selects a replacement. Readiness comes from the current deployment generation.

The PostgreSQL pages store nothing in the browser. Unless the user sets a password, the creation request
carries one that the page generates when the form is sent and then forgets. Revealed credentials and
rotation passwords clear on section/resource, tenant/permission changes or browser blur. Credential reads use `no-store`, require the
credentials permission and
wait for the current deployment generation to be applied. Values never enter URLs or storage.
The screenshot suite captures credential sections before any value is entered or revealed.

Secrets contribute the same pages (`pole/secret`) with the sections Overview, Values, Used by and Activity.
`modules/secrets/delivery.ts` holds every word for a delivery: it joins the resources that may read a Secret with
what reached their clusters, and keeps a known failure while the server tries the same version again. A resource
that the reader may not see is counted but not named. `useClearOnLeave` is the one rule for forgetting entered
values; only the names of the keys stay. Another section or page clears them at once, and 5 minutes without the
focus of the window clear them too. It compares clock times on return and before sending, because a browser slows
down the timers of a hidden tab. The loss of focus does not cancel a request that is being sent.

Web services have a list, a creation page and one page per service (`pole/web-service`) with the sections Overview,
Deployments, Logs, Connections, Configuration and Activity. `modules/web-services` holds:

- `changeModel.ts`: every word for a deployment. It turns a build with its release, or a release without a build,
  into the three steps Build, Release and Rollout. A release that is not the newest one says only what was recorded.
- `ChangeList.tsx` and `ChangePage.tsx`: the section Deployments and one deployment with its facts and the log of
  its build. "Show older" follows the cursor of the server, because a page can be shorter than asked for.
- `ReleaseActions.tsx`: the questions before a rollback and before the same configuration is deployed again. They
  carry the revision that the reader saw. "Roll back to this" stands only on releases that the server would accept,
  and the page of a deployment says why it is absent.
- `pages.ts`: the sections, and where the sections of earlier addresses went. An address such as `/builds#build-<id>`
  opens that deployment.

Connections and Configuration stay mounted after a visit, so a draft survives a look at another section, and leaving
the service with a draft asks first.

`modules/connections` holds what the section Connections of every application shares: the list, the form, the choice
of a resource, and the commands that open and close the access. It gets the application as a `ConnectionSource`. How
the variables of an application follow a connection, and how they are saved, stays in the module of the application;
for a web service that is `connections.ts` and `useConnectionWrites.ts`, for a function `functionConnections.ts` and
`useFunctionConnectionWrites.ts`.

A created service opens on its page, one built from Git on its deployments. `Deployed` reports reconciliation, not
observed application readiness, so the page of a service says "Ready" only from a fresh observation.

Functions have a list and one page per function (`pole/function-app`) with the sections Overview, Runs,
Deployments, Connections, Configuration and Activity. The console calls a revision of a function a release, and an invocation of a timer a run. `modules/functions` holds:

- `model.ts`: the words for a state and a failure, and the sums of the usage. A function is "Ready" again after a
  failed update, so only its newest release tells about the failure. The server counts failed attempts, not failed
  runs, and the page says so.
- `cronText.ts`: a schedule in words, or nothing when the words could be wrong. `data/cronSchedule.ts` finds the last
  and the next planned time. A schedule works in its own zone, and the page names that zone.
- `runModel.ts`: every word for a run, and one text for each reason why the server refuses to repeat it. Another try
  can help after some of them; the others disable the button. The filter "Failed only" lives in the address, and the
  server applies it. The page has at most the 200 newest runs, so it offers no other filter.
- `releaseModel.ts`: what a release changed against the one before it, compared in the console. It names variables
  and never their values.
- `configurationModel.ts`: the settings of a function as the form holds them, what is wrong with them, and the spec that
  a save sends.
- `functionConnections.ts`: the variables that come from a connection. A function has only plain variables and those
  of secrets, so the host and the port are copied. Nothing links a copy to its connection: the page calls a variable a
  copy of the host only while both values are equal, and "Disconnect" leaves the copies.
- `FunctionConnections.tsx`: "Disconnect" first saves the function without the variables of the secret, waits until
  that release is live, and only then removes the access. A sleeping release needs its secrets to start again, so the
  access stays when the new release fails. The page removes the access by itself only while the reader who asked for it
  has it open; after a reload it asks again.
- `AttemptsChart.tsx`: the attempts of 24 hours as columns, with the same numbers as a table.

Functions have no realtime topic, so an open page asks the server again. The message of a failure can come from the
code of the tenant: show it as plain text. The API returns the public address only when the installation has one;
without it the page shows the path and says who can set the address.

Resource groups have a list, a creation page and one page per group (`pole/resource-group`) with the sections
Overview, Resources, Isolation, Configuration and Activity. `modules/resource-groups` holds:

- `mapModel.ts`: which resources are tiles of the map, where they stand and what the map leaves out. The lines
  are decoration; each tile says in words what it uses, and the list beside the map names every connection.
- `useGroupContents.ts`: the reads of Overview, at most 200 resources and 200 connections. The page says when a
  group has more.
- `useResourceStates.ts`: the observed states of at most 50 deployments in one request, once a minute and soon
  after a deployment changed, but at most every ten seconds. An observation counts only for the generation that
  the resource has; without one a resource stays "Deployed", which is not shown as ready.

The list searches names across all pages. The section Resources has its own `page` and `pageSize` in the address.

"New resource" opens the creation page of a type with `?group=<id>`. `data/useRequestedGroup.ts` reads it for every
creation form. A group that is unknown or not permitted is named as unavailable; the form never chooses another one.

Activity shows audit records as sentences: on the page of the tenant, on the page of the installation and in the
section Activity of each resource. "Recent changes" on an overview uses the same sentences. `modules/audit` holds:

- `sentences.ts`: one sentence for each action, with the rules of its placeholders. An action without a sentence,
  or a record without a value that its sentence needs, falls back to its label and first resource.
- `fields.ts`: the names, units and values of recorded fields. An unknown field keeps its recorded name.
- `people.ts`: when the part of an address before `@` may stand for a person. It must mean one person among all
  members and records, so without the complete list the whole address is shown.
- `links.ts`: which resources have a page, and which of those have the section Activity.
- `filters.ts`: filters and the cursor of every page up to the current one in the address. A period such as "Last
  7 days" keeps its start while its pages are open, otherwise each read would ask for another list.

A resource that the reader may not see has no name, ID or link. Names of a GitOps source and its run are read only
when a record is opened; a failed read leaves the recorded IDs.

The console stores no opened resources. Drafts, form contents, secrets and tokens stay in memory.

The list of web services reads every requested page from the tenant API. `page`, `pageSize` (1–100, default 8)
and `search` survive reload/history. Search applies server-side to service name or exact service
ID across all pages, rather than filtering the currently loaded page. Applying search or changing
page size starts at page 1. Superseded reads are aborted and late responses ignored. Refresh/page
errors retain the last loaded results with an explicit error and retry; unavailable pages clamp
to the last page. Drafts remain mounted while catalog parameters change.

Creation uses named active isolation scopes from the selected resource group's tenant API.
`Group default` delegates default-scope resolution to the backend. Selecting another scope sends
its opaque ID; changing groups clears the previous selection and aborts its pending read. Scope
IDs are not entered manually. Default creation stays usable if additional scopes cannot load;
the error and retry remain visible. Resource groups remain in primary navigation and the creation
form.

Links between resources come from `navigation.resourceHref`, which finds the view of a registered
resource type. The group catalog and group contents use real links that support copying and opening
a new browser tab. Unregistered resource types show an explicit unavailable-provider state without guessing resource
endpoints.

Group choices in service forms load every page, rather than just the first six groups. Shared
inventory hooks preserve loaded rows on failures and fence tenant/page responses; the API client
parses problem details and forms display field validation while retaining input.

This completes #12 for the currently registered resource types: ResourceGroup and WebService.
Adding a new UI provider still requires its own registration and pages.
The #90 creation page now offers container-image and Git paths. Git selection can use an
existing linked source or select an accessible GitHub account, paginated repository/branch lists,
analyzed commit and build plan without leaving the service workflow. A missing connection links
to Integrations. The current WebService contract requires an initial image; the form explains
that it runs until the first source-built image is applied. Source linking, service creation,
configuration and queueing are separate durable operations. Failed setup retains the created
service and retries recover accepted configuration/job IDs before sending further writes.

Builds supports source configuration, latest-commit analysis, recipe inspection/editing, queueing,
history, failure codes and linked deployment results. Recipe drafts stay in memory and remain
guarded across refresh, tab/navigation and close. Completed jobs keep their immutable inputs;
editing a recipe affects future builds. Eligible profile loading/empty/error states block invalid
creation; a sole eligible profile or the default supplies the ordinary path. Reconciliation is refreshed while pending; it is separate
from build completion and observed application readiness.
The recipe editor changes the executable Dockerfile and manifest path. The source directory,
detected build commands and start command are reference metadata; command changes belong in the
Dockerfile that the existing executor uses.

#6 adds the header Search control and Ctrl/⌘+K palette on every page of a tenant.
The dialog supports arrow/Enter/Escape navigation, focus restoration, paginated tenant-scoped
Search API reads and provider-registered commands. Resource results use the server's stable
`resourceTypeId` and the same module registry as tree links. A missing UI provider is explicit;
no endpoint is guessed. Query, auth or tenant changes cancel old reads; late results are ignored.
Existing projections cover groups, WebServices, PostgreSQL and Redis; domain/DNS resources will
appear when their backend projections exist. No separate index or cross-tenant search is added.

This does not complete #96's web UI release. GitOps
ownership and source management belong to #88; runtime diagnostics and readiness belong to #8/#95.

`src/auth` owns the session. Every page needs one: Keycloak starts with `login-required`, so a link
opened without a session leads to sign-in and back to the same URL. Two paths differ: `/invitations`
is readable before sign-in, and `/signed-out` does not start Keycloak, so a session that still exists
does not sign the user in again. The shell renders only with a session. A failed start and a session
that ends while the console is open show a page with a button; neither redirects by itself.
These pages, the invitation and the page without a tenant use `ui/EntryPage.tsx`: the logo, one panel and
the field with the sun of `ui/FieldScene.tsx`. The sun is up to come in, low without a session or a
tenant, and absent when sign-in is unavailable. The scene is decoration, so the text always says the same.
`main.tsx` applies the theme before the first page.
`keycloak.ts` turns off the client's own redirect after the start, because `login-required` would
otherwise open sign-in as soon as a session is lost.

The `src/shell` directory owns AppShell, AppContext, module contracts and navigation guards.
Shared components in `src/ui/components.tsx` cover buttons, fields, tables, status, notices,
empty/error states and accessible confirmation dialogs.

### Look

| File                    | Holds                                                                            |
| ----------------------- | -------------------------------------------------------------------------------- |
| `src/ui/tokens.css`     | every color of both themes, corner, font, text size and spacing step             |
| `src/ui/components.css` | the shared parts: buttons, fields, statuses, notices, panels, tables, menus, ... |
| `src/index.css`         | plain elements such as headings, links and the focus outline                     |
| `src/App.css`           | the layout of single pages                                                       |
| `src/shell/shell.css`   | the sidebar, the top band and the page header                                    |

Colors are named by their role. `ui/styleRules.test.ts` rejects a color, corner, font or text size that is
not a token, as well as unknown and unused tokens, and checks the contrast of the color pairs in both
themes. `ui-tests/sandbox.spec.ts` checks the text of every view, section and create form in both themes.

- A state has an icon and a word, never only a color. Teal means observed to be ready, blue means work in
  progress and coral means that something needs attention. Do not use these colors for anything else.
- Yellow marks the current place and the main action on navy. It is never text and never a warning.
- `deploymentStatus.ts` holds all words for the status of a deployment and of its operations. "Deployed"
  says that the configuration was applied; only an observation of the pods may say "Ready".
- The font is Fixel by MacPaw. The console serves it itself, with its license at `/licenses/Fixel-OFL.txt`.

Use `Field` for every native control: it names the control from the label alone and links the hint as a
description while preserving existing validation descriptions. It also marks a required control. Set
`required` on the control for native validation, or on `Field` when the form shows its own message.
Mark a control that the user can leave empty and the form or the API then rejects; leave a list that
always has a value unmarked. Put one `RequiredFieldsNote` in a form that has a mark, and wrap a button
that stands beside fields in `FieldAction`, which keeps it on the line of their controls.

## Verification

The authenticated application owns a cookie-authenticated SignalR connection under `src/realtime`.
The pilot covers source-build configuration/jobs, WebService inventory/details/deployments, and
WebService or unfiltered durable Operations queries. HTTP reads still own cached metadata; change
messages contain identities and versions rather than DTOs or log output. Subscription replacement
is acknowledged before active queries resync. Bursts coalesce for 250 ms, preserve ongoing reads,
and request one trailing read when a notification arrives during a GET. Inactive cached pages are
marked stale; hidden pages release their interests and do not poll pilot metadata.

Confirmed coverage uses a 60-second safety read. Disabled, disconnected or uncovered topics retain
their previous polling intervals. `VITE_REALTIME_ENABLED=false` (`VPOLE_REALTIME_ENABLED=false` in the
[console image](../../../docs/container-images.md)) disables browser realtime; the API
also requires `Realtime:Enabled`. Cookie bootstrap sends the current bearer through shared HTTP
transport without a tenant header. The hub uses cookies with credentials enabled, and browser
logout deletes that session before IdP logout. Tokens never enter hub URLs or notification data.
Credential renewal reconnects without replacing pages or drafts. Revocation cancels and
clears affected metadata and revalidates tenant discovery; credential-free BroadcastChannel messages
coordinate renewal and revocation among tabs for the same API/account. A renewal message carries the
end of the shared session, so when the renewing tab is hidden or closed, another visible tab renews
3–5 seconds before that end. Hidden tabs do not renew. A cookie owned by another
account leaves realtime offline with bearer HTTP fallback until that browser session is resolved.
Production requires the same-site reverse proxy described by the Realtime feature; local HTTP
development must use the same hostname for UI and API so its Lax cookie is available.

Optional client lifecycle diagnostics aggregate only reconnect/fallback counts in the controller
for its current QuerySession and API. Attempts are singleflight and at least ten seconds apart;
false or failed reports retain bounded counts for a later healthy heartbeat. Rotation fences held
callbacks, and logout/dispose drops pending counts. Diagnostic errors never alter authorization,
coverage or ordinary actions. Reports contain no identities or tokens and never enter query caches,
browser storage or URLs. Reporting is best-effort; retry after an uncertain delivery can duplicate
a diagnostic count.

Run `npm test`, `npm run build` and `npm run lint` from this directory. Tests include independent
module composition, registration conflicts, tenant races, image mutation/errors, separate drafts,
dirty-close/navigation/unload guards, restoration, missing resources, URL precedence/history,
unavailable tenant links, server pagination/search, cancelled page reads, errors and Viewer access.
The repository's `BrowserSmokeE2ETests` uses real Keycloak/API/Kubernetes for image deployment,
configuration updates, draft retention, reload, confirmation-dialog focus,
group metadata drafts/saves, tree/provider navigation, both themes and desktop/narrow screenshots
of each section. `SourceBuildE2ETests` also covers browser Git creation, recipe edits
across refresh, real artifact/reconciliation results, search/command navigation and failed builds.
Its prerequisites and cleanup are documented in
[Aspire E2E testing](../../../docs/aspire-e2e-testing.md). Publication requires the full
[local quality gate](../../../docs/agent-delivery.md).

### Lists

`ui/ResourceList.tsx` shows the rows of a list or says why there are none, and `listState` decides which of the
two applies. A list describes itself with a `ListKind`: its words, one sentence about its purpose, and the
permissions to read and to create. `/sandbox/components` shows every state.

| State                 | When                                                      | Offers                              |
| --------------------- | --------------------------------------------------------- | ----------------------------------- |
| Loading               | no answer yet for this page and filter                    | nothing                             |
| Failed                | the read failed and there are no rows to keep             | "Try again"                         |
| This page is empty    | a later page has no rows                                  | "Go to the first page"              |
| No match              | a filter is set and the list without it may have rows     | "Clear filters"                     |
| No ... yet            | a current answer without a filter has no rows             | the create action, if access allows |
| No ... in your groups | the same, for a reader who sees only some resource groups | the create action, if access allows |

- After a failed background read the rows stay, with a notice that they may be out of date.
- A failure stays until a read succeeds (`failure` of `useScopedQuery`), so a retry does not take the controls away.
- An empty answer from before the view opened (`isUnconfirmed`) counts as loading until it is read again. A
  background read of an open list never replaces its message.
- An empty list has its create action in the message, so `showsListTools` hides the one in the header together
  with the search. A user who may not create reads that their access does not include it.
- The create permission is the one that the form needs: `inAnyGroup` for a resource in a group, none for a
  tenant-wide one.
- Overview says "Nothing runs here yet" only when a current answer has no resource group and the reader sees
  every group. Everything that runs belongs to a group, and only an empty group can be deleted.

### The pages of a resource

The PostgreSQL pages are the example for the other resources. Secrets follow it; the rest still have their
earlier pages.

- **One status, beside the name.** `ResourceStatus` with the `current` observation of `useObservedPods` says
  "Ready", "Starting" or "Not ready"; without a fresh observation it stays at "Deployed". `PlacementFailure`
  explains a failure above every section. Nothing else on the page repeats the status.
- **The overview answers questions in their order**: how to connect, what runs now (`RunningInstances`), what
  changed (`RecentChanges`), and closed `Deployment details` with the rest. A `Disclosure` reads its data only
  while it is open.
- **No refresh buttons.** The page rereads its data; "Try again" appears only after a failed read. Shared parts
  hide their button with the `live` property.
- **Rare and dangerous actions** are in the "More actions" menu.
- **The creation page asks for what has no good default.** The rest is under "More settings", which opens by
  itself when a field in it needs a choice or was refused. A line names the defaults, and a panel says what will
  be created. A refusal by a quota (`quotaRefusal`) stands at the field that can lower the request.
- `ChoiceCards` offers common combinations of API values by their purpose. The API values stay the only state:
  `reliabilityOf` derives the choice from them, and any other combination is shown as "Custom".

### Operations and observed health

Tenant overview and group Operations show paginated durable deployment state with whole-scope
reconciliation totals and independently observed deployments. Redis and PostgreSQL have
Operations sections, and a web service shows the same content in Logs; their overview also reports runtime readiness. Deployed and Ready are separate
signals. The page of a deployment of a web service shows its trace and correlation identifiers. Owner-supported retries confirm one selected operation and carry its
expected revision/operation. Closing observations does not cancel accepted server work; reload
fetches durable state. Read errors mark previous evidence stale, unavailable deployments remain visible,
and API/session/tenant changes cancel old reads. Token renewal retains ordinary data and drafts and supplies the latest credential to the next request. Database pod readiness does not establish
application connectivity. Each deployment also offers opt-in runtime logs and Kubernetes warning
events through the shared viewer. Discovery supplies verified instance UIDs and regular/init
container choices; the browser never supplies a namespace or arbitrary pod name. Reads are bounded
and cancel on close, hidden section, tenant or deployment revision/generation changes. Token renewal keeps the current bounded buffer; subsequent requests obtain current credentials.
Replacement requires refreshed discovery and explicit selection; reconnect opens a new recent
window and can overlap output. No runtime output enters browser storage or a platform archive.
See [runtime diagnostics](../../features/ResourceDeployments/README.md#runtime-logs-and-kubernetes-diagnostics).

The page of a deployment and the source settings share an authorized build-log viewer. Follow and reconnect request only later persisted sequences;
pause/close affect browser reads alone. Fixed transport errors retain the displayed prefix and
cursor. The viewer marks server truncation, interrupted capture, expiry and unavailability, renders
plain text, and limits its tail to 256 KiB/512 entries with an explicit discarded-range notice.
Changing session, tenant, service or job aborts old reads and clears the buffer. Token renewal preserves the in-memory buffer and cursor. Logs stay on the
server until their snapshotted retention deadline; output and cursor are not saved in browser storage.

## Backup workflows

Backups answers one question first: which databases can be restored, and from when. `modules/backups` has
three lists in one menu entry: the databases, the S3 storages and the history. A database has a page of its
own, also after it was deleted, because its copies are found and restored there. The address holds the ID of
the database; the ID of its policy leads to the same page.

The API returns policies, archives, operations and databases separately. `protection.ts` joins them into one
entry per database with exactly one status, and it alone decides the status. When a list cannot be read, the
page says so: it never shows a database as protected, unprotected or deleted on a guess. The API
returns only the newest operations of the tenant, so a missing copy is also calculated from the UTC schedule
(`schedule.ts`): it is missed an hour after its planned time when the last good copy followed the same
schedule, otherwise after the second planned time, because the schedule may have changed.

Storage inherits the resource group and isolation scope of the selected Secret, and a database uses only
storage of its own group and scope. Completed copies are read from the storage on demand. A restore creates a
new, manually managed database from a copy or from a chosen time, which the
browser converts from local time to UTC. "Back up now" and a restore keep their idempotency key until the
server accepts them, so a retry after an unknown outcome cannot run twice. Every confirmation is checked
again when the data behind it changes (`BackupConfirmation.tsx`), and a changed policy keeps the draft and
offers to reapply or discard it.

## Realtime query ownership

One account-scoped cookie connection follows the authenticated query session independently of
tenant workspaces and dirty drafts. Visible active queries register their owning metadata topics;
server subscription acknowledgement determines coverage per topic. Reconnect acknowledges first,
then refetches active authoritative HTTP queries. Hints only invalidate metadata and advance scoped
observation fences; they never insert resource DTOs or grant permissions. Bursts coalesce for 250 ms,
keep slow reads alive and schedule one trailing read. Healthy heartbeats do not create HTTP churn.

A resource subscription the server acknowledges `covered:false` keeps its fallback polling. When
the server ends one subscription with `SubscriptionRevoked` because its resource left the caller's
resource groups, the controller drops only that coverage, advances its observation fences and
refetches its reads, whose 404 removes the resource; the tenant, its caches and sibling
subscriptions stay. Tenant-wide `AccessRevoked` still fences the whole tenant.

Covered metadata retains a 60-second safety refresh; disabled or unhealthy transport restores each
screen's existing fallback interval. WebService, Redis and PostgreSQL runtime health/diagnostics
use 30-second covered validation and 20-second uncovered reads. Health evidence becomes stale
at 45 seconds. Admin storage discovery uses one complete sanitized target snapshot, 30-second
covered validation and its existing initial/manual/visibility uncovered behavior. Storage evidence
also expires at 45 seconds; stale or incomplete inventory cannot enable a profile save.

Storage snapshot keys and read epochs include the exact target connection version. Catalog revision
is distinct from connection version: a target catalog hint fences the old native read before target
inventory refresh. Complete prior evidence may remain explicitly stale for the same target, keeping
a dirty profile form mounted through ordinary hints, renewal and rotation. Incomplete responses
cannot replace its last complete rows or class choices. Permission loss clears privileged metadata
and drafts; restoration waits for current fresh admin authority and new reads. Tenant memberships,
ordinary tenant drafts and account discovery retain their independent ownership.

Connection endpoints are declared provider metadata and persisted source/destination topology.
Their queries observe the destination/source provider and committed registration/placement hints;
dependency-field composites retain exact destination identities. Unknown providers retain 20-second
fallback until their metadata capability is known. This path does not claim live EndpointSlice
coverage, endpoint readiness, network enforcement or database connectivity.

Visibility releases observation interests and suspends native/query work. Bearer renewal preserves
ordinary drafts and authorized log reads; tenant/session/permission loss clears sensitive ownership.
Passwords, credentials and runtime/build output remain outside notification payloads, query/mutation
caches, URLs and browser storage. Runtime logs remain short-lived bounded HTTP streams.

## Formatting

Prettier is pinned as a development dependency. Run `npm run format` to format frontend
source, styles and configuration, or `npm run format:check` to verify them. `npm run lint`
also checks formatting. Generated output, lockfiles and public assets are excluded.

The frontend uses two-space indentation, single quotes, no optional semicolons and a
100-column print width. Keep semantic lint rules in ESLint; Prettier owns layout.
