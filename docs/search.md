# Search

Pole search uses two MongoDB projections and a lifecycle fence inside `Pole.Features.Search`.

## Overview

- `SearchDocuments` stores weighted key rows.
- `SearchSourceDocuments` stores one document per source entity for query-time reads.
- `SearchProjectionVersions` stores one retained revision record per source identity.

This split keeps projection building simple while making reads cheaper than grouping row-level matches on every query.

## Projections

### `SearchDocuments`

One row per searchable key.

Example:

```json
{
    "ResourceTypeId": "pole/web-service",
    "SourceApiName": "WebService",
    "SourceSortOrder": 1,
    "SourceId": "ws-1",
    "KeyType": "Name",
    "SearchValue": "blog-microservice",
    "Weight": 100000,
    "Title": "blog-microservice"
}
```

This collection is the raw weighted index used during projection rebuilds.

### `SearchSourceDocuments`

One document per source entity.

Example:

```json
{
    "ResourceTypeId": "pole/web-service",
    "SourceApiName": "WebService",
    "SourceSortOrder": 1,
    "SourceId": "ws-1",
    "Title": "blog-microservice",
    "ResourceGroupId": { "Value": "rg-1" },
    "ResourceGroupName": { "Value": "blog-prod" },
    "SearchKeys": [
        { "Value": "blog-microservice", "Weight": 100000 },
        { "Value": "blog", "Weight": 50000 },
        { "Value": "microservice", "Weight": 50000 },
        { "Value": "blog.example.local", "Weight": 80000 }
    ]
}
```

`SearchKeys` are derived from the row-level projection and collapsed by normalized value to the highest weight for that value.

`ResourceGroupId` is the resource's own group, never the users who can see it, so a role or membership change needs
no reindexing. A ResourceGroup document stores its own ID there. The field is an F# `string option`, which the
driver stores as `{ "Value": "<id>" }`. A document without a group, including a pending operational-status
document, stores `null`.

## Query Path

`GET /api/v1/search` queries `SearchSourceDocuments`.

The search service:

1. Matches source documents of the active tenant by prefix regex on `SearchKeys.Value`, limited to the
   [caller's read scope](#read-scope).
2. Filters `SearchKeys` down to the matched subset.
3. Computes `BestWeight` as the max matched key weight.
4. Sorts by:
    - `BestWeight desc`
    - `Title desc`
    - `SourceSortOrder asc`
    - `SourceId asc`
5. Applies pagination with `$facet`. `PageSize` must be between 1 and 100 and `PageNumber` at least 1; other
   values return 400.

The read scope is part of the first `$match`, before sorting and `$facet`, so every page and `TotalCount` agree.

This avoids the old row-level read pattern:

- match many rows
- sort rows
- group rows back to entities
- sort grouped results again

## Read Scope

`GetSearchRequest` requires `pole/search.read`, which any member has; it is a plain tenant operation without a
resource-group target. What it returns is decided per type: every registered `SearchSourceType` names its owning
feature's resource-group read permission, and the handler resolves `ReadScopeFor(permission)` for each type the
search covers (the requested types, or every registered type). For each type:

- all groups (`AllResourceGroups`) match every document of the type, including one without a group;
- selected groups match only documents whose `ResourceGroupId` is one of them, so an ungrouped document, or a
  pending operational-status document that has no group until its snapshot arrives, never matches;
- an empty selection hides the type.

Types with the same selection share one condition. When no type is visible the filter matches nothing, and the
response is an empty page with `TotalCount` 0, not 403. The scope is resolved for every request, so a role or
membership change applies to the next search without reindexing.

`SearchSourceDocument` stores `ResourceGroupId` as an F# option and cannot implement `IResourceGroupOwned`, so it
cannot use `ForReadScope`. `SearchProjectionFilters.readScope` in `Mongo/SearchFilters.fs` is the one exception that
applies the same all/selected decision; `SearchReadScopeFilterTests` pins its rendered BSON, including the option
mapping.

`SearchSourceTypeRegistry` rejects, at startup, a type whose read permission is not declared with the
`ResourceGroup` scope. `SearchReadPermissionTests` holds the reviewed table of every production type and its
permission, so a new provider fails that test until its mapping is added.

### Index

`IX_SearchSourceDocuments_Tenant_Key_Type_Group` (`TenantId`, `SearchKeys.Value`, `ResourceTypeId`,
`ResourceGroupId`) serves the match: the prefix scan stays within the tenant's keys, and type and group are checked in
the index before a document is fetched. It replaced the unscoped `SearchKeys.Value` indexes, which no tenant-bound
query needs. `explain` on 8,160 documents (four tenants, five types, ten groups and ungrouped documents; 2,040 per
tenant) for the query `orders`:

| Scope                            | Returned |        Before: keys / docs examined | After: keys / docs examined |
| -------------------------------- | -------: | ----------------------------------: | --------------------------: |
| All groups                       |      255 | 2,041 / 1,020 (other tenants' keys) |                   512 / 255 |
| Two groups                       |       50 |        2,041 / 2,040 (whole tenant) |                    316 / 50 |
| Alternate types all / two groups |      173 |                       2,041 / 1,020 |                   693 / 173 |
| One type, two groups             |       10 |                           408 / 408 |                    269 / 10 |
| Empty selection                  |        0 |                               0 / 0 |                       0 / 0 |

An exact query (`orders-type1-1-`) examines 7 keys and 5 documents in every scope. `SearchReadScopeIndexTests`
asserts that every scope uses the index and fetches only the documents it returns.

## Projection Maintenance

Search remains event-driven through a provider-owned adapter flow.

- `Search.Contracts` publishes dependency-light source registration, projection snapshot,
  identity, field, operational-status, and mutation delegate types.
- ResourceGroups, WebServices, RedisServices, Postgres and SeaweedFS register their own
  `SearchSourceType` and consume their own integration events in their Application project.
- Those adapters map provider events to generic Search contract snapshots. They never reference
  Search domain or persistence types and never call Search synchronously from a resource mutation.
- `Search.Application` resolves the registered resource type, normalizes and tokenizes fields,
  applies relevance weights, maps the contract to private Mongo documents, and persists it.
- ResourceDeployments owns operational-status event consumption. It resolves the event's
  `ResourceTypeId` through the Search registry and ignores resource types that are not registered.
- Create/update replaces both projections without erasing a newer operational status. Delete
  removes both projections idempotently. Every identity and Mongo mutation includes `TenantId`.
- Every provider snapshot and delete carries the resource aggregate's monotonic `ResourceRevision`.
  Search applies a logical mutation only when its revision is newer than the retained lifecycle
  record. Deletes leave a tombstone in `SearchProjectionVersions`, so delayed create, update, or
  operational-status events cannot resurrect a deleted projection. The revision fence and both
  projection collections are updated in one MongoDB transaction.

The built-in registrations preserve the HTTP labels and ordering used by the existing endpoint:

| Resource type ID      | API type          | Sort order | Read permission             |
| --------------------- | ----------------- | ---------: | --------------------------- |
| `pole/resource-group` | `ResourceGroup`   |          0 | `pole/resource-groups.read` |
| `pole/web-service`    | `WebService`      |          1 | `pole/web-services.read`    |
| `pole/redis`          | `RedisService`    |          2 | `pole/redis.read`           |
| `pole/postgresql`     | `PostgresCluster` |          4 | `pole/postgres.read`        |
| `pole/seaweedfs`      | `SeaweedFS`       |          8 | `pole/seaweedfs.read`       |

A new provider contributes a `SearchSourceType` with its own resource-group read permission, uses the public projection capabilities from
`Search.Contracts`, and owns its event adapter. Search core does not gain a provider event
reference or a new source-type enum member.

## Revision Ordering

Search does not depend on broker delivery order. Every provider create, update, and delete event
carries the resource aggregate's monotonic `ResourceRevision`. The provider-owned consumer copies
that revision into the Search snapshot or delete capability.

```mermaid
flowchart LR
    A[Resource mutation] --> B[Provider event<br/>TenantId + ResourceRevision]
    B --> C[Provider-owned Search consumer]
    C --> D[Search snapshot or deletion]
    D --> E{Incoming revision<br/>greater than stored?}
    E -- No --> F[Ignore as duplicate or stale]
    E -- Yes --> G[MongoDB transaction]
    G --> H[Advance revision ledger]
    G --> I[Update or remove SearchDocuments]
    G --> J[Update or remove SearchSourceDocument]
```

`SearchProjectionVersions` stores one private lifecycle record per
`(TenantId, ResourceTypeId, SourceId)`:

```text
TenantId
ResourceTypeId
SourceId
ResourceRevision
IsDeleted
```

The comparison rule is deliberately strict:

```text
incoming revision <= stored revision  => ignore
incoming revision >  stored revision  => apply
```

Ignoring an equal revision makes repeated deliveries idempotent. An accepted create or update
advances the ledger and replaces both projections in one transaction. An accepted delete advances
the ledger, removes both projections, and retains the ledger entry with `IsDeleted = true`. The
retained tombstone prevents an older create, update, or status event from recreating a deleted
source.

For example, delivery order does not change the final state:

```text
update revision 3  => accepted
update revision 2  => ignored
delete revision 5  => accepted; tombstone retained
update revision 4  => ignored
delete revision 5  => ignored as a duplicate
```

Operational status has its own stale-update comparison using `ResourceRevision`, observed
generation, and event time. Status may arrive before the logical snapshot; Search temporarily
stores a source with no search keys, and the later logical snapshot fills its metadata without
erasing the status. A status event at or below a retained delete revision is ignored.

Providers must use the aggregate lifecycle revision and increment it for deletion. In particular,
WebServices uses `WebService.Revision`, not `ActiveRevision`, because beginning deletion advances
only the aggregate revision. Every revision lookup and mutation remains tenant-scoped.

## Current Constraints

- Prefix matching only, using normalized values and `^query`.
- No precomputed prefix expansion.
- No semantic search.
- `ResourceGroupName`, `StorageClassName`, and `GroupId` are metadata only and are not used as searchable keys.
