# Telemetry

Telemetry owns the places that tenants send OpenTelemetry data to. A telemetry destination belongs to one
resource group and isolation scope. Its settings are a closed set of kinds; `External` is an OTLP endpoint
outside vPole. vPole does not send anything yet: binding workloads to a destination, the group default and the
GitOps kinds follow in [#198](https://github.com/vpole-cloud/vpole/issues/198), and the collectors that export
the data in [#197](https://github.com/vpole-cloud/vpole/issues/197).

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

## API

Routes are under `/api/v1/telemetry` and need a tenant selected with `X-Pole-Tenant-ID`.

| Method | Route                                  | Permission                           | Behavior                                                              |
| ------ | -------------------------------------- | ------------------------------------ | --------------------------------------------------------------------- |
| POST   | `/destinations`                        | `pole/telemetry.destinations.write`  | Create from `name`, `resourceGroupId`, `isolationScopeId`, `settings` |
| GET    | `/destinations?pageNumber=&pageSize=`  | `pole/telemetry.destinations.read`   | Page of visible destinations, default 20, maximum 100                 |
| GET    | `/destinations/{id}`                   | `pole/telemetry.destinations.read`   | One destination                                                       |
| PUT    | `/destinations/{id}`                   | `pole/telemetry.destinations.write`  | Replace `settings` at `expectedRevision`                              |
| DELETE | `/destinations/{id}?expectedRevision=` | `pole/telemetry.destinations.delete` | Delete at the expected revision                                       |

Viewers read; Members also write and delete. The permissions are `ResourceGroup`-scoped, and a destination outside
the caller's read scope is 404 `telemetry.destination-not-found`. The name is unique in the tenant and, like the
group and scope, cannot change.

## Persistence and events

`TelemetryDestinationWrites` commits the document, resource registration, Secret grants, outbox event and audit
record together. `pole.telemetry/v1/telemetry-destination-changed` carries the destination ID, group, revision and
one of `Created`, `SettingsChanged` or `Deleted`, without settings; a consumer reads the current state. After a
deletion, Secrets removes the grants when it receives `resource-unregistered`. An isolation scope with a
destination cannot be deleted. `ReferenceFence` is reserved for writers that start to use a destination, so they
cannot pass its deletion.

## Tests

- `Telemetry.Tests`: settings rules, transitions, stored shape and the event contract.
- `Telemetry.Tests.Integration`: the API on Mongo, with grants, rollback, concurrency, tenant isolation, audit and the schema.
- `TelemetryDestinationsReadScopeContractTests` and `TelemetryRoleMatrixTests` in `tests/Pole.Tests.Integration`:
  group scope, write access to Secrets and roles.
