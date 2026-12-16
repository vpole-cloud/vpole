# Skrynia production persistence slice

This standalone harness qualifies the packaged adapter against Pole's production migrations and
ResourceGroup HTTP persistence paths. It uses the same Skrynia package as Pole.Server. From the
repository root, run:

```bash
bash tests/Pole.Tests.Skrynia/run.sh --keep-artifacts
```

The default source is `vendor/skrynia`. The qualified package is
`Skrynia.1.0.0-dev.driver313.20261115.16.nupkg`, SHA-256
`561c74a72a8ba3e28c96f013ba196f76fddefb37b6c3ebd3745d2eef3cb0d7dd`.

The runner verifies the package hash, creates an explicit local NuGet mapping and restores to a
separate package cache. It prints a run directory under `bin/skrynia-qualification` containing the
package manifest, restore/build/test logs and TRX. Known `.3`, `.4`, `.5`, `.7`, `.8`, `.9` and `.12` hashes are enforced for both the
feed and restored cache and cannot be overridden; `--sha256` must agree when supplied. `--artifacts /absolute/local/path` chooses another
supported local filesystem. `--keep-artifacts` preserves test SQLite databases and process logs for
inspection; without it, individual test scratch databases are removed. Do not run overlapping
invocations in the same checkout.

The migration test invokes `AddPolePlatform` plus production `AddServiceMigrations`, including the
Redis/Postgres feature-scoped identities. It verifies every ledger ID and BSON type, migration
metadata and unchanged timestamps after repeat and close/reopen.

The HTTP tests run the real endpoint, tenant middleware, Mediator handler, transaction persistence
and outbox insert in a test-only Kestrel host. Authentication is synthetic; this is not Keycloak or
full Aspire evidence. The optional outbox trigger is held idle, and no broker or Hangfire scheduler
is composed. A wrapper around the real `StoreOutboxWrites` signals after its insert while the
transaction is still open. The parent kills that child with SIGKILL, waits for exit 137 and reopens
the same file. A separate child is killed only after HTTP 201. These cases assert zero or exactly
three linked ResourceGroup, default IsolationScope and pending outbox records, respectively.

## Historical .3 regression

The same unchanged five behavioral tests can reproduce the historical `.3` failure by supplying
`--feed /path/to/historical/packages --version 1.0.0-dev.driver313.20261113.3`. That version's mandatory SHA256 remains
`66894b76d818ed6659fade66da353e443ddabd08d43fc7d56d78dbe1c68374ca`.
The historical unfiltered run has a red contract regression:
`Case_insensitive_duplicate_returns_409_and_preserves_all_three_original_documents` expects HTTP
409 for `same-name` / `SAME-NAME`, but immutable `.3` returns 500. Skrynia rolls back the failed
write and resets the session before Pole's typed abort decision calls `AbortTransactionAsync`;
that call throws `InvalidOperationException: No transaction is active on this session.` The test
checks unchanged group/scope/outbox BSON, one row each, pending event metadata and tenant 200/404
reads before asserting the failing status. This is a qualification blocker, not an expected-pass
exception or a reason to alter the package under the same version. The separately versioned `.4`
fix retains physical rollback but preserves the failed logical transaction until explicit completion,
so Pole's unchanged callback can abort and return its typed 409 result.

Migration/reopen, ordinary cross-tenant HTTP and the two SIGKILL boundaries run independently.
The harness does not claim full Aspire, Keycloak, broker delivery, background consumers or
production release qualification.
