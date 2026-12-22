# Search

Search lets a tenant member find resources across features with one query and shows only what that member may
read. It owns the search projections in Mongo, the search endpoint and the contracts that other features use
to publish their resources to the index.

[Search](../../../docs/search.md) is the canonical guide for the projections, ranking, read scope, revision
ordering and current constraints. This README only shows what the feature folder contains.

## Module boundaries

The core (`Search.Domain`, `Search.Application` and `Search.Migrations`) is written in F#. `Search.Contracts`
and `Search.Events` are C# projects.

Search does not know concrete resource types. A provider registers a `SearchSourceType` and has its own
consumers that turn its events into search snapshots. ResourceGroups, WebServices, RedisServices, Postgres and
SeaweedFS do this today. ResourceDeployments adds the operational status. Architecture tests keep Search free
of provider references and allow providers to use only `Search.Contracts`.

## API, data and tenant boundary

`GET /api/v1/search` needs the `X-Pole-Tenant-ID` header and `pole/search.read`, which every tenant member
has. Results are limited to the resource groups where the caller may read each resource type.

`SearchDocuments`, `SearchSourceDocuments` and `SearchProjectionVersions` are tenant-owned: every document has
a tenant ID and every query filters by it. The registered resource types are platform-wide and live in code.

Each accepted projection change stores a `SearchProjectionChangedEvent` in the outbox in the same transaction.
Search consumes this event itself and sends a hint on the tenant realtime topic `search`, so open clients can
refresh.

## Tests

`tests/Pole.Tests.Integration/Search` covers projections, revision ordering, paging, read scope, the index and
the outbox. `SearchRoleMatrixTests` in `tests/Pole.Tests.Integration/Authorization` covers roles.
