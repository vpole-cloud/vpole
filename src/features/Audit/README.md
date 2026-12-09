# Tenant audit log

Audit owns the tenant audit record: who changed which tenant resource, when, and which fields
changed. Feature handlers append records through the provider-owned `AppendTenantAuditRecord`
contract inside the same Mongo transaction as the mutation, so a rolled-back or retried
mutation leaves no record and a committed one leaves exactly one. Reading the log (API and UI)
is tracked separately (#143); this feature only writes it.

## Recording a mutation

Each feature contributes one `TenantAuditActions` singleton: a namespace such as
`pole/web-service` and its actions (`pole/web-service.updated`). Every action declares its
visibility (`ResourceReaders` or `Administrators`) and the fields whose old and new values may be
stored. All other changed fields are stored by name only. The catalog is validated at startup:
malformed identifiers, duplicate namespaces and actions outside their owner's namespace fail
the host.

`AppendTenantAuditRecordRequest` carries the tenant, action, an explicit actor, one to eight
subjects and the changes. The first subject is the resource the record belongs to; deployment,
token or hostname actions add a second subject (for example `pole/resource-deployment`) so a
timeline can name the exact deployment. WebService deployment subjects are named by their
deployment target ID until the timeline (#143) resolves display names. The contract rejects a call outside a transaction and
throws on invalid input, which aborts the caller's transaction.

Actors are a closed hierarchy:

- `AuditUserActor`: the signed-in user. Endpoints bind it with the `CurrentUser` parameter from
  `Pole.ASP.Helpers`, which returns 401 when the `sub` claim is missing.
- `AuditCredentialActor`: a tenant credential such as a WebService deployment token.
- `AuditAutomationActor`: a GitOps source or source-build configuration, with its run and, when
  known, the user who requested it.
- `AuditSystemActor`: a platform component acting without a request.

## What is stored

A record holds the tenant, action, time, trace and correlation IDs, subjects, actor, visibility
and changes. Values are short display strings, capped at 512 characters; a longer value is
reduced to its field name. Secret values, environment variable names and values, raw tokens and
request bodies are never stored: features record such fields by name only.

Actor emails are copied into the record and stay visible to its readers until the record
expires, even if the user later changes their address or leaves the tenant.

Records expire through a TTL index on `ExpiresAtUtc`. `Audit:RetentionDays` sets the retention
(default 365, allowed 1–3650) and applies to records written after the change. Records outlive
the resources they describe.

## Endpoint coverage

Every mutating endpoint must declare its audit behavior with `.WithAuditActions(...)` or
`.WithoutAudit(reason)` from `Pole.ASP.Helpers`. `AuditEndpointCoverageTests` composes the
production host and fails on undeclared endpoints, unknown actions or stale allowlist entries.
`AuditEndpointAllowlist` lists endpoints whose recording is still planned, grouped by issue.

## Verification

- `Audit.Tests`: catalog validation, record factory limits and redaction, BSON shape and settings.
- `Audit.Tests.Integration`: commit, abort, failure rollback, transaction retry, indexes and an
  index-only timeline query.
- `tests/Pole.Tests.Integration/Audit`: endpoint coverage over the composed host.
- `tests/Pole.Tests.Integration/WebServices/WebServiceAudit*Tests`: WebService actions through
  the API and mediator, actor types, secret markers, idempotent token revocation and records
  surviving deletion.
